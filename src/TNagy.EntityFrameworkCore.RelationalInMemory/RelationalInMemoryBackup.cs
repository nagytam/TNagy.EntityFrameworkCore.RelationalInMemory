using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Xml;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Storage;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Writes and reads an XML snapshot of a database: its tables and indices, and every row.
/// </summary>
/// <remarks>
/// Format (version 1):
/// <code>
/// &lt;RelationalInMemoryBackup version="1" database="..." createdUtc="..."&gt;
///   &lt;Schema&gt;&lt;Object type="table|index" name="..."&gt;CREATE ...&lt;/Object&gt;&lt;/Schema&gt;
///   &lt;Table name="..."&gt;&lt;Row&gt;&lt;Column name="..." type="integer|real|text|textb64|blob" /&gt;&lt;/Row&gt;&lt;/Table&gt;
/// &lt;/RelationalInMemoryBackup&gt;
/// </code>
/// Text that XML cannot carry unchanged (control characters, carriage returns, which XML parsers normalise,
/// and unpaired surrogates) is stored base64-encoded as <c>textb64</c>. A column with a NULL value has
/// <c>null="true"</c> and no content. The AUTOINCREMENT counters are stored as the <c>sqlite_sequence</c> table,
/// written after every user table and restored after the rows.
/// </remarks>
internal static class RelationalInMemoryBackup
{
    internal const string FormatVersion = "1";
    private const string RootElement = "RelationalInMemoryBackup";
    private const string SequenceTable = "sqlite_sequence";

    internal static void Backup(DbConnection connection, Stream destination, Func<DbTransaction> transaction)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            CloseOutput = false,
        };

        using var writer = XmlWriter.Create(destination, settings);
        writer.WriteStartDocument();
        writer.WriteStartElement(RootElement);
        writer.WriteAttributeString("version", FormatVersion);
        writer.WriteAttributeString("database", new SqliteConnectionStringBuilder(connection.ConnectionString).DataSource);
        writer.WriteAttributeString("createdUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        var tx = transaction();
        var objects = Query(connection, tx,
            "SELECT type, name, sql FROM sqlite_master WHERE type IN ('table','index') AND sql IS NOT NULL AND name NOT LIKE 'sqlite_%' ORDER BY type DESC, name");

        writer.WriteStartElement("Schema");
        foreach (var row in objects)
        {
            writer.WriteStartElement("Object");
            writer.WriteAttributeString("type", (string)row[0]);
            writer.WriteAttributeString("name", (string)row[1]);
            writer.WriteString((string)row[2]);
            writer.WriteEndElement();
        }

        writer.WriteEndElement();

        foreach (var table in objects.Where(o => (string)o[0] == "table").Select(o => (string)o[1]))
        {
            WriteTable(writer, connection, tx, table);
        }

        // AUTOINCREMENT counters live in sqlite_sequence. It is written last, so that restoring it after the rows
        // keeps ids that were deleted before the backup from being handed out again.
        if (TableExists(connection, tx, SequenceTable))
        {
            WriteTable(writer, connection, tx, SequenceTable);
        }

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteTable(XmlWriter writer, DbConnection connection, DbTransaction tx, string table)
    {
        writer.WriteStartElement("Table");
        writer.WriteAttributeString("name", table);

        var columns = Query(connection, tx, $"PRAGMA table_info({Quote(table)})").Select(c => (string)c[1]).ToList();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT * FROM {Quote(table)}";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                writer.WriteStartElement("Row");
                for (var i = 0; i < columns.Count; i++)
                {
                    WriteColumn(writer, columns[i], reader, i);
                }

                writer.WriteEndElement();
            }
        }

        writer.WriteEndElement();
    }

    internal static void Restore(DbConnection connection, Stream source, Func<IDbContextTransaction> beginTransaction)
    {
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        });

        reader.MoveToContent();
        if (reader.LocalName != RootElement)
        {
            throw new InvalidDataException($"Not a {RootElement} file.");
        }

        var version = reader.GetAttribute("version");
        if (version != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported backup format version '{version}'. Expected '{FormatVersion}'.");
        }

        // Disposing an uncommitted transaction rolls it back, so any failure below leaves the database unchanged.
        using var transaction = beginTransaction();
        var tx = transaction.GetDbTransaction();
        var cleared = false;

        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                switch (reader.LocalName)
                {
                    case "Object":
                        var type = reader.GetAttribute("type") ?? throw new InvalidDataException("A schema object has no type.");
                        var name = reader.GetAttribute("name") ?? throw new InvalidDataException("A schema object has no name.");
                        var sql = reader.ReadElementContentAsString();
                        CreateObjectIfMissing(connection, tx, type, name, sql);
                        break;

                    case "Table":
                        if (!cleared)
                        {
                            ClearAllTables(connection, tx);
                            cleared = true;
                        }

                        var table = reader.GetAttribute("name") ?? throw new InvalidDataException("A table has no name.");
                        if (table == SequenceTable)
                        {
                            // The sequence exists only if the target has an AUTOINCREMENT table. Otherwise there is nothing to restore.
                            if (!TableExists(connection, tx, SequenceTable))
                            {
                                reader.Skip();
                                break;
                            }

                            // Inserting rows has already moved the counters up. Replace them with the backed-up values.
                            ExecuteNonQuery(connection, tx, $"DELETE FROM {Quote(SequenceTable)}");
                        }

                        ReadTable(reader, connection, tx, table);
                        break;
                }
            }
        }

        if (!cleared)
        {
            ClearAllTables(connection, tx);
        }

        var violations = Query(connection, tx, "PRAGMA foreign_key_check");
        if (violations.Count > 0)
        {
            var first = violations[0];
            throw new InvalidDataException(
                $"The backup violates a foreign key: table '{first[0]}', row {first[1]}, parent '{first[2]}'. Nothing was restored.");
        }

        transaction.Commit();
    }

    private static void ReadTable(XmlReader reader, DbConnection connection, DbTransaction tx, string table)
    {
        if (reader.IsEmptyElement)
        {
            return;
        }

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Table")
            {
                return;
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Row")
            {
                ReadRow(reader, connection, tx, table);
            }
        }
    }

    private static void ReadRow(XmlReader reader, DbConnection connection, DbTransaction tx, string table)
    {
        var names = new List<string>();
        var values = new List<object>();

        if (!reader.IsEmptyElement)
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Row")
                {
                    break;
                }

                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Column")
                {
                    continue;
                }

                var name = reader.GetAttribute("name")!;
                if (reader.GetAttribute("null") == "true")
                {
                    names.Add(name);
                    values.Add(DBNull.Value);
                    if (!reader.IsEmptyElement)
                    {
                        reader.ReadElementContentAsString();
                    }

                    continue;
                }

                var type = reader.GetAttribute("type") ?? "text";
                var content = reader.IsEmptyElement ? string.Empty : reader.ReadElementContentAsString();
                names.Add(name);
                values.Add(ParseValue(type, content));
            }
        }

        var sql = new StringBuilder($"INSERT INTO {Quote(table)} (");
        sql.Append(string.Join(", ", names.Select(Quote)));
        sql.Append(") VALUES (");
        for (var i = 0; i < names.Count; i++)
        {
            sql.Append(i == 0 ? "@p" : ", @p").Append(i);
        }

        sql.Append(')');

        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql.ToString();
        for (var i = 0; i < values.Count; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@p" + i;
            parameter.Value = values[i];
            command.Parameters.Add(parameter);
        }

        command.ExecuteNonQuery();
    }

    private static void WriteColumn(XmlWriter writer, string name, DbDataReader reader, int ordinal)
    {
        writer.WriteStartElement("Column");
        writer.WriteAttributeString("name", name);

        if (reader.IsDBNull(ordinal))
        {
            writer.WriteAttributeString("null", "true");
            writer.WriteEndElement();
            return;
        }

        var value = reader.GetValue(ordinal);
        switch (value)
        {
            case long integer:
                writer.WriteAttributeString("type", "integer");
                writer.WriteString(integer.ToString(CultureInfo.InvariantCulture));
                break;

            case double real:
                writer.WriteAttributeString("type", "real");
                writer.WriteString(real.ToString("R", CultureInfo.InvariantCulture));
                break;

            case byte[] blob:
                writer.WriteAttributeString("type", "blob");
                writer.WriteString(Convert.ToBase64String(blob));
                break;

            default:
                var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                if (IsXmlSafe(text))
                {
                    writer.WriteAttributeString("type", "text");
                    writer.WriteString(text);
                }
                else
                {
                    writer.WriteAttributeString("type", "textb64");
                    writer.WriteString(Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
                }

                break;
        }

        writer.WriteEndElement();
    }

    private static object ParseValue(string type, string content) => type switch
    {
        "integer" => long.Parse(content, CultureInfo.InvariantCulture),
        "real" => double.Parse(content, CultureInfo.InvariantCulture),
        "blob" => Convert.FromBase64String(content),
        "textb64" => Encoding.UTF8.GetString(Convert.FromBase64String(content)),
        "text" => content,
        _ => throw new InvalidDataException($"Unknown column type '{type}'."),
    };

    /// <summary>True when XML 1.0 can carry the text unchanged: no control characters, no carriage return, no unpaired surrogate.</summary>
    internal static bool IsXmlSafe(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\t' || c == '\n')
            {
                continue;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    i++;
                    continue;
                }

                return false;
            }

            if (char.IsLowSurrogate(c) || c < 0x20 || c == '\r' || c == '\uFFFE' || c == '\uFFFF')
            {
                return false;
            }
        }

        return true;
    }

    private static void CreateObjectIfMissing(DbConnection connection, DbTransaction tx, string type, string name, string sql)
    {
        var exists = Query(connection, tx,
            $"SELECT 1 FROM sqlite_master WHERE type = '{type.Replace("'", "''")}' AND name = '{name.Replace("'", "''")}'").Count > 0;
        if (exists)
        {
            return;
        }

        ExecuteNonQuery(connection, tx, sql);
    }

    private static void ClearAllTables(DbConnection connection, DbTransaction tx)
    {
        var tables = Query(connection, tx,
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'").Select(t => (string)t[0]).ToList();

        foreach (var table in tables)
        {
            ExecuteNonQuery(connection, tx, $"DELETE FROM {Quote(table)}");
        }

        if (TableExists(connection, tx, SequenceTable))
        {
            ExecuteNonQuery(connection, tx, $"DELETE FROM {Quote(SequenceTable)}");
        }
    }

    private static bool TableExists(DbConnection connection, DbTransaction tx, string table) =>
        Query(connection, tx, $"SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '{table.Replace("'", "''")}'").Count > 0;

    private static void ExecuteNonQuery(DbConnection connection, DbTransaction tx, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<object[]> Query(DbConnection connection, DbTransaction? tx, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        using var reader = command.ExecuteReader();

        var rows = new List<object[]>();
        while (reader.Read())
        {
            var row = new object[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
