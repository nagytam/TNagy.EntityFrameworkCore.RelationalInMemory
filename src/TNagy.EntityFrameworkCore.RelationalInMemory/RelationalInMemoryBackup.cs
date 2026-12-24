using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Xml;
using TNagy.EntityFrameworkCore.RelationalInMemory.Data;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Writes and reads an XML snapshot of a database: its tables and indexes, every row, and the AUTOINCREMENT counters.
/// </summary>
/// <remarks>
/// Format (version 1):
/// <code>
/// &lt;RelationalInMemoryBackup version="1" database="..." createdUtc="..."&gt;
///   &lt;Schema&gt;&lt;Object type="table|index" name="..."&gt;CREATE ...&lt;/Object&gt;&lt;/Schema&gt;
///   &lt;Table name="..."&gt;&lt;Row&gt;&lt;Column name="..." type="integer|real|text|textb64|blob" /&gt;&lt;/Row&gt;&lt;/Table&gt;
///   &lt;Sequences&gt;&lt;Sequence table="..." value="..." /&gt;&lt;/Sequences&gt;
/// &lt;/RelationalInMemoryBackup&gt;
/// </code>
/// Text that XML cannot carry unchanged (control characters, carriage returns, which XML parsers normalise,
/// and unpaired surrogates) is stored base64-encoded as <c>textb64</c>. A column with a NULL value has
/// <c>null="true"</c> and no content. The sequences are written after the rows and restored after them, so ids
/// that were deleted before the backup are not handed out again.
/// </remarks>
internal static class RelationalInMemoryBackup
{
    internal const string FormatVersion = "1";
    private const string RootElement = "RelationalInMemoryBackup";

    internal static void Backup(DbConnection connection, Stream destination, Func<DbTransaction> transaction)
    {
        var session = ((RelationalInMemoryConnection)connection).Session;

        if (!session.IsSuperuser)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.PermissionDenied, "Only the superuser may back up the database.");
        }

        if (session.HasPackageVariables())
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Backup does not yet include packages with variables.");
        }

        if (session.HasUnscriptableObjects())
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                "Backup does not yet include partitioned, inherited or graph tables, or disabled indexes.");
        }

        if (session.HasSystemVersionedTables())
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                "Backup does not yet include the history of system-versioned tables.");
        }
        // A backup holds every row, whatever security policies hide.
        using var unfiltered = session.IgnoringSecurityPolicies();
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
        writer.WriteAttributeString("database", connection.Database);
        writer.WriteAttributeString("createdUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        // The schema and sequences are read in the same transaction as the rows, so the snapshot is consistent.
        _ = transaction();
        var objects = session.SchemaObjects();

        writer.WriteStartElement("Schema");
        foreach (var schemaObject in objects)
        {
            writer.WriteStartElement("Object");
            writer.WriteAttributeString("type", schemaObject.Type);
            writer.WriteAttributeString("name", schemaObject.Name);
            if (schemaObject.AfterRows)
            {
                writer.WriteAttributeString("afterRows", "true");
            }

            writer.WriteString(schemaObject.Sql);
            writer.WriteEndElement();
        }

        writer.WriteEndElement();

        foreach (var table in objects.Where(o => o.Type == "table").Select(o => o.Name))
        {
            WriteTable(writer, connection, transaction(), table, session.GeneratedColumns(table));
        }

        writer.WriteStartElement("Sequences");
        foreach (var (table, value) in session.Sequences())
        {
            writer.WriteStartElement("Sequence");
            writer.WriteAttributeString("table", table);
            writer.WriteAttributeString("value", value.ToString(CultureInfo.InvariantCulture));
            writer.WriteEndElement();
        }

        foreach (var (name, state) in session.SequenceStates())
        {
            writer.WriteStartElement("Sequence");
            writer.WriteAttributeString("name", name);
            writer.WriteAttributeString("value", state.Next.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("start", state.Start.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("exhausted", state.Exhausted ? "true" : "false");
            writer.WriteEndElement();
        }

        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteTable(XmlWriter writer, DbConnection connection, DbTransaction tx, string table, IReadOnlySet<string> generated)
    {
        writer.WriteStartElement("Table");
        writer.WriteAttributeString("name", table);

        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT * FROM {Quote(connection, table)}";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                writer.WriteStartElement("Row");
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    // A generated column is computed from the others when the row is restored, so its value is not written.
                    if (!generated.Contains(reader.GetName(i)))
                    {
                        WriteColumn(writer, reader.GetName(i), reader, i);
                    }
                }

                writer.WriteEndElement();
            }
        }

        writer.WriteEndElement();
    }

    internal static void Restore(DbConnection connection, Stream source, Func<DbTransaction> beginTransaction)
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

        var session = ((RelationalInMemoryConnection)connection).Session;
        if (!session.IsSuperuser)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.PermissionDenied, "Only the superuser may restore the database.");
        }

        using var unfiltered = session.IgnoringSecurityPolicies();

        // Disposing an uncommitted transaction rolls it back, so any failure below leaves the database unchanged.
        using var transaction = beginTransaction();
        var tx = transaction;
        var cleared = false;
        var afterRows = new List<string>();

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
                    case "Schema":
                        CreateSchema(reader, session, connection, tx, afterRows);
                        break;

                    case "Table":
                        if (!cleared)
                        {
                            ClearAllTables(session, connection, tx, afterRows);
                            cleared = true;
                        }

                        var table = reader.GetAttribute("name") ?? throw new InvalidDataException("A table has no name.");
                        ReadTable(reader, connection, tx, table, session.GeneratedColumns(table));
                        break;

                    case "Sequences":
                        RestoreSequences(reader, session);
                        break;
                }
            }
        }

        if (!cleared)
        {
            ClearAllTables(session, connection, tx, afterRows);
        }

        // Objects that would stop the rows from being written, such as a read-only table.
        foreach (var sql in afterRows)
        {
            ExecuteNonQuery(connection, tx, sql);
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

    private static void CreateSchema(XmlReader reader, InMemorySession session, DbConnection connection, DbTransaction tx, List<string> afterRows)
    {
        if (reader.IsEmptyElement)
        {
            return;
        }

        var existing = session.SchemaObjects();
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Schema")
            {
                return;
            }

            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Object")
            {
                continue;
            }

            var type = reader.GetAttribute("type") ?? throw new InvalidDataException("A schema object has no type.");
            var name = reader.GetAttribute("name") ?? throw new InvalidDataException("A schema object has no name.");
            var deferred = reader.GetAttribute("afterRows") == "true";
            var sql = reader.ReadElementContentAsString();
            if (existing.Any(o => o.Type == type && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (deferred)
            {
                afterRows.Add(sql);
            }
            else
            {
                ExecuteNonQuery(connection, tx, sql);
            }
        }
    }

    private static void RestoreSequences(XmlReader reader, InMemorySession session)
    {
        if (reader.IsEmptyElement)
        {
            return;
        }

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Sequences")
            {
                return;
            }

            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Sequence")
            {
                continue;
            }

            var value = long.Parse(reader.GetAttribute("value") ?? throw new InvalidDataException("A sequence has no value."), CultureInfo.InvariantCulture);
            if (reader.GetAttribute("name") is { } name)
            {
                var start = long.Parse(reader.GetAttribute("start") ?? throw new InvalidDataException("A sequence has no start."), CultureInfo.InvariantCulture);
                session.SetSequenceState(name, value, start, reader.GetAttribute("exhausted") == "true");
                continue;
            }

            session.SetSequence(reader.GetAttribute("table") ?? throw new InvalidDataException("A sequence has no table."), value);
        }
    }

    private static void ReadTable(XmlReader reader, DbConnection connection, DbTransaction tx, string table, IReadOnlySet<string> generated)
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
                ReadRow(reader, connection, tx, table, generated);
            }
        }
    }

    private static void ReadRow(XmlReader reader, DbConnection connection, DbTransaction tx, string table, IReadOnlySet<string> generated)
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

        for (var k = names.Count - 1; k >= 0; k--)
        {
            if (generated.Contains(names[k]))
            {
                names.RemoveAt(k);
                values.RemoveAt(k);
            }
        }

        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"INSERT INTO {Quote(connection, table)} ({string.Join(", ", names.Select(n => Quote(connection, n)))}) VALUES ({string.Join(", ", names.Select((_, i) => "@p" + i))})";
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

    private static void ClearAllTables(InMemorySession session, DbConnection connection, DbTransaction tx, List<string> afterRows)
    {
        // A read-only table of this database is opened for the restore, and closed again after the rows.
        foreach (var locked in session.SchemaObjects().Where(o => o.AfterRows))
        {
            ExecuteNonQuery(connection, tx, $"ALTER TABLE {Quote(connection, locked.Table!)} READ WRITE");
            if (!afterRows.Contains(locked.Sql))
            {
                afterRows.Add(locked.Sql);
            }
        }

        foreach (var table in session.SchemaObjects().Where(o => o.Type == "table"))
        {
            ExecuteNonQuery(connection, tx, $"DELETE FROM {Quote(connection, table.Name)}");
        }
    }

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

    /// <summary>Quotes an identifier the way the connection's emulated dialect does.</summary>
    private static string Quote(DbConnection connection, string identifier) =>
        Dialect.Quote(connection is RelationalInMemoryConnection emulated ? emulated.Compatibility : RelationalInMemoryCompatibility.PostgreSql, identifier);
}
