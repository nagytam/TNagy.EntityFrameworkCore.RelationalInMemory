using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Schema;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>COPY, XML schema collections and property graph definitions.</summary>
internal sealed partial class Executor
{
    // ---- XML schema collections ----

    private static XmlSchemaSet Schemas(string xsd)
    {
        var set = new XmlSchemaSet { XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xsd), new XmlReaderSettings { XmlResolver = null });
        set.Add(null, reader);
        set.Compile();
        return set;
    }

    private QueryResult CreateXmlSchema(CreateXmlSchemaStmt s)
    {
        var key = "xmlschema:" + s.Name;
        if (_catalog.FindObject(key) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already an XML schema collection named {s.Name}.");
        }

        var xsd = Convert.ToString(Value(s.Schema), CultureInfo.InvariantCulture) ?? "";
        try
        {
            Schemas(xsd);
        }
        catch (Exception exception) when (exception is XmlException or XmlSchemaException)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Invalid XML schema: {exception.Message}");
        }

        _catalog.SetObject(key, new XmlSchemaDef(s.Name, xsd, s.Sql, _catalog.NextOrdinal()));
        return QueryResult.Empty();
    }

    /// <summary>True when the text is well formed and valid; a root element the schema does not declare is invalid.</summary>
    private object ValidXml(string xml, string collection)
    {
        if (_catalog.FindObject("xmlschema:" + collection) is not XmlSchemaDef definition)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No XML schema collection named {collection}.");
        }

        var valid = true;
        var settings = new XmlReaderSettings { ValidationType = ValidationType.Schema, Schemas = Schemas(definition.Schema), XmlResolver = null };
        settings.ValidationFlags |= XmlSchemaValidationFlags.ReportValidationWarnings;
        settings.ValidationEventHandler += (_, _) => valid = false;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            while (reader.Read())
            {
            }
        }
        catch (XmlException)
        {
            return 0L;
        }

        return valid ? 1L : 0L;
    }

    // ---- COPY ----

    private QueryResult Copy(CopyStmt s)
    {
        DemandSuperuser("read or write files");
        // SQL run against a test database must not reach the rest of the machine's files.
        var temporary = Path.GetFullPath(Path.GetTempPath());
        var path = Path.GetFullPath(s.Path);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(temporary) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw Unsupported($"COPY reads and writes files under the temporary directory only ({temporary}), not {s.Path}.");
        }

        s = s with { Path = path };
        try
        {
            return s.From ? CopyFrom(s) : CopyTo(s);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"COPY could not use {s.Path}: {exception.Message}");
        }
    }

    private QueryResult CopyTo(CopyStmt s)
    {
        var columns = s.Columns is null ? "*" : string.Join(", ", s.Columns);
        var query = s.Query ?? (QueryStmt)Parser.ParseStatement($"SELECT {columns} FROM {s.Table}", DialectScope.Current);
        var result = RunQuery(query, outer: null);
        var text = new StringBuilder();

        string Field(object? value)
        {
            if (value is null)
            {
                return s.Csv ? "" : "\\N";
            }

            var written = value is byte[] bytes ? "\\x" + Convert.ToHexString(bytes) : Convert.ToString(value, CultureInfo.InvariantCulture)!;
            if (!s.Csv)
            {
                return written.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r").Replace(s.Delimiter.ToString(), "\\" + s.Delimiter);
            }

            // An empty string is quoted, so it is not read back as NULL.
            return written.Length == 0 || written.IndexOfAny([s.Delimiter, '"', '\n', '\r']) >= 0 ? "\"" + written.Replace("\"", "\"\"") + "\"" : written;
        }

        void Line(IEnumerable<object?> values) => text.Append(string.Join(s.Delimiter, values.Select(Field))).Append('\n');

        if (s.Header)
        {
            Line(result.Columns);
        }

        foreach (var row in result.Rows)
        {
            Line(row);
        }

        File.WriteAllText(s.Path, text.ToString());
        return QueryResult.Empty(result.Rows.Count);
    }

    private QueryResult CopyFrom(CopyStmt s)
    {
        var rows = Read(File.ReadAllText(s.Path), s.Csv, s.Delimiter, s.Escapes ?? !s.Csv, s.EmptyIsNull ?? s.Csv).Skip(s.Header ? 1 : s.Skip).ToList();
        var columns = s.Columns ?? _catalog.Get(s.Table!).Def.Columns.Where(c => c.Generated is null).Select(c => c.Name).ToList();
        var insert = Parser.ParseStatement(
            $"INSERT INTO {s.Table} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", columns.Select((_, i) => "@c" + i))})", DialectScope.Current);
        if (s.Conflict is { } conflict && insert is InsertStmt statement)
        {
            insert = statement with { IgnoreConflicts = conflict == "IGNORE", ReplaceConflicts = conflict == "REPLACE" };
        }
        foreach (var row in rows)
        {
            if (row.Count != columns.Count)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"COPY expected {columns.Count} values but read {row.Count}.");
            }

            Nested(Enumerable.Range(0, row.Count).ToDictionary(i => "c" + i, i => (object?)row[i])).Run(insert);
        }

        return QueryResult.Empty(rows.Count);
    }

    /// <summary>The rows of a CSV file, or of PostgreSQL's text format with backslash escapes and \N for NULL.</summary>
    private static IEnumerable<List<string?>> Read(string text, bool csv, char delimiter, bool escapes, bool emptyIsNull)
    {
        var row = new List<string?>();
        var field = new StringBuilder();
        var (quoted, wasQuoted, isNull, started) = (false, false, false, false);

        void End()
        {
            row.Add(isNull || (emptyIsNull && !wasQuoted && field.Length == 0) ? null : field.ToString());
            field.Clear();
            (wasQuoted, isNull) = (false, false);
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            started = true;
            if (escapes && c == '\\' && i + 1 < text.Length)
            {
                var next = text[++i];
                isNull |= next == 'N' && field.Length == 0 && !quoted;
                field.Append(next switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => next });
            }
            else if (quoted)
            {
                if (c != '"')
                {
                    field.Append(c);
                }
                else if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append(text[++i]);
                }
                else
                {
                    quoted = false;
                }
            }
            else if (csv && c == '"')
            {
                (quoted, wasQuoted) = (true, true);
            }
            else if (c == delimiter)
            {
                End();
            }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                End();
                yield return row;
                row = [];
                started = false;
            }
            else
            {
                field.Append(c);
            }
        }

        if (started)
        {
            End();
            yield return row;
        }
    }

    // ---- property graphs ----

    private QueryResult CreatePropertyGraph(CreatePropertyGraphStmt s)
    {
        var key = "graph:" + s.Definition.Name;
        if (_catalog.FindObject(key) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a property graph named {s.Definition.Name}.");
        }

        foreach (var table in s.Definition.Vertices.Select(v => v.Table).Concat(s.Definition.Edges.Select(e => e.Table)))
        {
            _catalog.Get(table);
        }

        _catalog.SetObject(key, s.Definition with { Ordinal = _catalog.NextOrdinal() });
        return QueryResult.Empty();
    }
}
