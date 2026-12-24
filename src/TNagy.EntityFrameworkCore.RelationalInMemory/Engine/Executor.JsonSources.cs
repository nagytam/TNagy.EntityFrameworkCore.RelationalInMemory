using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The rows of JSON sources: SQLite's json_each and json_tree, PostgreSQL's json_each, json_object_keys, json_to_record and
/// json_populate_record families, and JSON_TABLE with wildcard paths, ordinality and nested columns.
/// </summary>
internal sealed partial class Executor
{
    // ---- paths ----

    /// <summary>A step of a path: a member name, an index, or a wildcard (null name, null index).</summary>
    private sealed record PathStep(string? Member, int? Index, bool Array, bool FromEnd = false);

    private static List<PathStep> ParsePath(string path)
    {
        RelationalInMemoryException Invalid() => new(RelationalInMemoryErrorCode.InvalidValue, $"Invalid JSON path: {path}");

        var text = path.Trim();
        if (text.StartsWith("lax ", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..].TrimStart();
        }

        if (!text.StartsWith('$'))
        {
            throw Invalid();
        }

        var steps = new List<PathStep>();
        var i = 1;
        while (i < text.Length)
        {
            if (text[i] == '.')
            {
                i++;
                if (i < text.Length && text[i] == '*')
                {
                    steps.Add(new PathStep(null, null, false));
                    i++;
                }
                else if (i < text.Length && text[i] == '"')
                {
                    var close = text.IndexOf('"', i + 1);
                    if (close < 0)
                    {
                        throw Invalid();
                    }

                    steps.Add(new PathStep(text[(i + 1)..close], null, false));
                    i = close + 1;
                }
                else
                {
                    var start = i;
                    while (i < text.Length && text[i] != '.' && text[i] != '[')
                    {
                        i++;
                    }

                    steps.Add(start == i ? throw Invalid() : new PathStep(text[start..i].Trim(), null, false));
                }
            }
            else if (text[i] == '[')
            {
                var close = text.IndexOf(']', i);
                if (close < 0)
                {
                    throw Invalid();
                }

                var inside = text[(i + 1)..close].Trim();
                var fromEnd = inside.StartsWith("#-", StringComparison.Ordinal);
                if (inside == "*")
                {
                    steps.Add(new PathStep(null, null, true));
                }
                else if (int.TryParse(fromEnd ? inside[2..] : inside, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                {
                    steps.Add(new PathStep(null, index, true, fromEnd));
                }
                else
                {
                    throw Invalid();
                }

                i = close + 1;
            }
            else
            {
                throw Invalid();
            }
        }

        return steps;
    }

    /// <summary>The values the path selects. A JSON null is a match that holds a null node.</summary>
    private static List<JsonNode?> PathMatches(JsonNode? root, List<PathStep> steps)
    {
        var matches = new List<JsonNode?> { root };
        foreach (var step in steps)
        {
            var next = new List<JsonNode?>();
            foreach (var node in matches)
            {
                if (step.Array && node is JsonArray array)
                {
                    if (step.Index is { } index)
                    {
                        var at = step.FromEnd ? array.Count - index : index;
                        if (at >= 0 && at < array.Count)
                        {
                            next.Add(array[at]);
                        }
                    }
                    else
                    {
                        next.AddRange(array);
                    }
                }
                else if (!step.Array && node is JsonObject members)
                {
                    if (step.Member is null)
                    {
                        next.AddRange(members.Select(m => m.Value));
                    }
                    else if (members.TryGetPropertyValue(step.Member, out var value))
                    {
                        next.Add(value);
                    }
                }
            }

            matches = next;
        }

        return matches;
    }

    /// <summary>The SQL value of a JSON scalar: true and false are 1 and 0, and an object or array is its text.</summary>
    private static object? JsonSqlValue(JsonNode? node)
    {
        if (node is not JsonValue scalar)
        {
            return node?.ToJsonString();
        }

        if (scalar.TryGetValue<string>(out var text))
        {
            return text;
        }

        var raw = scalar.ToJsonString();
        if (raw is "true" or "false")
        {
            return raw == "true" ? 1L : 0L;
        }

        return raw.IndexOfAny(['.', 'e', 'E']) < 0 && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole)
            ? whole
            : double.Parse(raw, CultureInfo.InvariantCulture);
    }

    private static bool IsTextType(string type) =>
        type.Contains("char", StringComparison.OrdinalIgnoreCase) || type.Contains("text", StringComparison.OrdinalIgnoreCase)
        || type.Contains("clob", StringComparison.OrdinalIgnoreCase) || type.StartsWith("json", StringComparison.OrdinalIgnoreCase);

    /// <summary>A JSON value as a column of the declared type.</summary>
    private object? Typed(JsonNode? node, string type, EvalContext context)
    {
        if (node is null)
        {
            return null;
        }

        var raw = node.ToJsonString();
        if (type.StartsWith("json", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        if (node is JsonArray array && type.EndsWith(']'))
        {
            return ArrayValues.Format(array.Select(JsonSqlValue));
        }

        if (node is not JsonValue)
        {
            return IsTextType(type) ? raw : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"A JSON object or array is not a {type}.");
        }

        var value = raw is "true" or "false" && (IsTextType(type) || type.StartsWith("bool", StringComparison.OrdinalIgnoreCase)) ? raw : JsonSqlValue(node);
        return Evaluator.Eval(new CastExpr(new Literal(value), type), context);
    }

    // ---- json_each, json_tree and the record functions ----

    private static readonly string[] SqliteJsonColumns = ["key", "value", "type", "atom", "id", "parent", "fullkey", "path", "json", "root"];

    private static bool IsJsonSourceFunction(string name) =>
        name is "JSON_TREE" or "JSON_EACH" or "JSONB_EACH" or "JSON_EACH_TEXT" or "JSONB_EACH_TEXT" or "JSON_OBJECT_KEYS" or "JSONB_OBJECT_KEYS"
        || name.EndsWith("_TO_RECORD", StringComparison.Ordinal) || name.EndsWith("_TO_RECORDSET", StringComparison.Ordinal)
        || name.Contains("_POPULATE_RECORD", StringComparison.Ordinal);

    /// <summary>The table whose rows json_populate_record(NULL::table, json) makes.</summary>
    private TableDef PopulatedType(Call call) =>
        call.Args is [CastExpr { Operand: Literal { Value: null } } cast, _] && _catalog.Find(cast.TypeName) is { } table
            ? table.Def
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"{call.Name} is supported as {call.Name}(NULL::table_name, json) only.");

    private List<ScopeColumn>? JsonFunctionColumns(FromSource source)
    {
        var name = source.Function!.Name;
        if (!IsJsonSourceFunction(name) || _catalog.FindObject("function:" + name) is FunctionDef)
        {
            return null;
        }

        IEnumerable<string> columns;
        if (source.ColumnDefinitions is { } definitions)
        {
            columns = definitions.Select(d => d.Name);
        }
        else if (name.Contains("_POPULATE_RECORD", StringComparison.Ordinal))
        {
            columns = PopulatedType(source.Function).Columns.Select(c => c.Name);
        }
        else if (name.EndsWith("_OBJECT_KEYS", StringComparison.Ordinal))
        {
            columns = [source.Alias.Equals(name, StringComparison.OrdinalIgnoreCase) ? name.ToLowerInvariant() : source.Alias];
        }
        else if (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
        {
            columns = SqliteJsonColumns;
        }
        else
        {
            columns = ["key", "value"];
        }

        var renamed = source.ColumnAliases;
        return columns.Select((c, i) => new ScopeColumn(
            source.Alias,
            renamed is not null && i < renamed.Count ? renamed[i] : c,
            Hidden: ReferenceEquals(columns, SqliteJsonColumns) && c is "json" or "root")).ToList();
    }

    private List<object?[]>? JsonFunctionRows(FromSource source, object?[] args)
    {
        var name = source.Function!.Name;
        if (!IsJsonSourceFunction(name) || _catalog.FindObject("function:" + name) is FunctionDef)
        {
            return null;
        }

        var populate = name.Contains("_POPULATE_RECORD", StringComparison.Ordinal);
        if (args.Length < (populate ? 2 : 1))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{name} is missing an argument.");
        }

        var document = args[populate ? 1 : 0];
        if (document is null)
        {
            return [];
        }

        var root = ParseJson(document);
        var context = ConstantContext(_sourceOuter);
        if (populate || source.ColumnDefinitions is not null)
        {
            var columns = source.ColumnDefinitions
                ?? PopulatedType(source.Function).Columns.Select(c => (c.Name, Type: c.StoreType)).ToList();
            var set = name.EndsWith("SET", StringComparison.Ordinal);
            var records = set
                ? root as JsonArray ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{name} needs a JSON array.")
                : new JsonArray(root?.DeepClone());
            return records.Select(record =>
            {
                var members = record as JsonObject
                    ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{name} needs JSON objects.");
                return columns.Select(c => Typed(
                    members.TryGetPropertyValue(c.Name, out var exact) || members.TryGetPropertyValue(c.Name.ToLowerInvariant(), out exact) ? exact : null,
                    c.Type,
                    context)).ToArray();
            }).ToList();
        }

        if (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
        {
            return JsonWalk(name == "JSON_TREE", Convert.ToString(document, CultureInfo.InvariantCulture)!, root,
                args.Length > 1 ? Convert.ToString(args[1], CultureInfo.InvariantCulture) : "$");
        }

        var obj = root as JsonObject ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{name} needs a JSON object.");
        if (name.EndsWith("_OBJECT_KEYS", StringComparison.Ordinal))
        {
            return obj.Select(m => new object?[] { m.Key }).ToList();
        }

        var asText = name.EndsWith("_TEXT", StringComparison.Ordinal);
        return obj.Select(m => new object?[]
        {
            m.Key,
            m.Value is null ? (asText ? null : "null") : asText && m.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : m.Value.ToJsonString(),
        }).ToList();
    }

    /// <summary>SQLite's json_each (one level) and json_tree (every level). The ids number the rows of the walk.</summary>
    private static List<object?[]> JsonWalk(bool tree, string document, JsonNode? json, string? path)
    {
        var rows = new List<object?[]>();
        if (path is null)
        {
            return rows;
        }

        var steps = ParsePath(path);
        var matches = PathMatches(json, steps);
        if (matches.Count == 0)
        {
            return rows;
        }

        long id = 0;
        void Add(object? key, JsonNode? node, long? parent, string fullKey, string container)
        {
            var type = node switch
            {
                null => "null",
                JsonObject => "object",
                JsonArray => "array",
                JsonValue v when v.TryGetValue<string>(out _) => "text",
                _ => node.ToJsonString() switch
                {
                    "true" => "true",
                    "false" => "false",
                    var number => number.IndexOfAny(['.', 'e', 'E']) < 0 ? "integer" : "real",
                },
            };
            var value = JsonSqlValue(node);
            rows.Add([key, value, type, node is JsonObject or JsonArray ? null : value, id++, parent, fullKey, container, document, path]);
        }

        static string Member(string parent, string name) =>
            name.Length > 0 && char.IsAsciiLetter(name[0]) && name.All(char.IsAsciiLetterOrDigit) ? $"{parent}.{name}" : $"{parent}.\"{name}\"";

        static IEnumerable<(object Key, JsonNode? Node, string FullKey)> Children(JsonNode? node, string fullKey) => node switch
        {
            JsonObject o => o.Select(m => ((object)m.Key, m.Value, Member(fullKey, m.Key))),
            JsonArray a => a.Select((v, i) => ((object)(long)i, v, $"{fullKey}[{i}]")),
            _ => [],
        };

        void Descend(object? key, JsonNode? node, long? parent, string fullKey, string container)
        {
            var own = id;
            Add(key, node, parent, fullKey, container);
            foreach (var child in Children(node, fullKey))
            {
                Descend(child.Key, child.Node, own, child.FullKey, fullKey);
            }
        }

        var root = matches[0];
        // The key of the row the path selects is its last step.
        object? rootKey = steps.Count == 0 ? null : steps[^1].Member ?? (steps[^1].Index is { } last ? (long)last : (object?)null);
        if (tree)
        {
            var text = path.Trim();
            var container = steps.Count == 0 ? text : text[..Math.Max(1, text.LastIndexOfAny(['.', '[']))];
            Descend(rootKey, root, null, text, container);
        }
        else if (root is JsonObject or JsonArray)
        {
            foreach (var child in Children(root, path.Trim()))
            {
                Add(child.Key, child.Node, null, child.FullKey, path.Trim());
            }
        }
        else
        {
            Add(null, root, null, path.Trim(), path.Trim());
        }

        return rows;
    }

    // ---- JSON_TABLE ----

    private static IEnumerable<JsonTableColumn> Leaves(IReadOnlyList<JsonTableColumn> columns) =>
        columns.SelectMany(c => c.Nested is { } nested ? Leaves(nested) : [c]);

    private static bool NeedsPathMatching(JsonTableSpec spec, object root) =>
        Convert.ToString(root, CultureInfo.InvariantCulture)!.Contains('*')
        || spec.Columns.Any(c => c.Nested is not null || c.Ordinality || c.Exists || c.OnEmpty is not null || c.OnError is not null || c.Path?.Contains('*') == true);

    private List<object?[]> MatchedJsonTableRows(JsonTableSpec spec, object document, object root, EvalContext context)
    {
        var path = Convert.ToString(root, CultureInfo.InvariantCulture)!;
        return NestedRows(spec.Columns, PathMatches(ParseJson(document), ParsePath(path)), context);
    }

    /// <summary>The rows of one COLUMNS list. Sibling NESTED paths are unioned; a parent with no nested row keeps one row of NULLs.</summary>
    private List<object?[]> NestedRows(IReadOnlyList<JsonTableColumn> columns, List<JsonNode?> items, EvalContext context)
    {
        var width = Leaves(columns).Count();
        var rows = new List<object?[]>();
        for (var n = 0; n < items.Count; n++)
        {
            var own = new object?[width];
            var nested = new List<(int Offset, List<object?[]> Rows)>();
            var offset = 0;
            foreach (var column in columns)
            {
                if (column.Nested is { } inner)
                {
                    nested.Add((offset, NestedRows(inner, PathMatches(items[n], ParsePath(column.Path!)), context)));
                    offset += Leaves(inner).Count();
                }
                else
                {
                    own[offset++] = column.Ordinality ? (long)(n + 1) : JsonColumnValue(column, items[n], context);
                }
            }

            if (nested.All(g => g.Rows.Count == 0))
            {
                rows.Add(own);
                continue;
            }

            foreach (var (at, group) in nested)
            {
                foreach (var child in group)
                {
                    var row = (object?[])own.Clone();
                    child.CopyTo(row, at);
                    rows.Add(row);
                }
            }
        }

        return rows;
    }

    private object? JsonColumnValue(JsonTableColumn column, JsonNode? item, EvalContext context)
    {
        var path = column.Path ?? $"$.\"{column.Name}\"";
        var matches = PathMatches(item, ParsePath(path));
        if (column.Exists)
        {
            return Evaluator.Eval(new CastExpr(new Literal(matches.Count > 0 ? 1L : 0L), column.Type), context);
        }

        object? Otherwise(JsonOnClause? clause, string problem) => clause?.Kind switch
        {
            "ERROR" => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"JSON_TABLE: {problem} for column {column.Name}."),
            "DEFAULT" => Evaluator.Eval(new CastExpr(clause.Value!, column.Type), context),
            _ => null,
        };

        if (matches.Count == 0)
        {
            return Otherwise(column.OnEmpty, "no value");
        }

        if (column.Type.StartsWith("json", StringComparison.OrdinalIgnoreCase))
        {
            return matches.Count == 1 ? matches[0]?.ToJsonString() ?? "null" : "[" + string.Join(", ", matches.Select(m => m?.ToJsonString() ?? "null")) + "]";
        }

        if (matches.Count > 1 || matches[0] is JsonObject or JsonArray)
        {
            return Otherwise(column.OnError, "not a scalar value");
        }

        try
        {
            return Typed(matches[0], column.Type, context);
        }
        catch (Exception exception) when (exception is RelationalInMemoryException or FormatException or OverflowException)
        {
            return Otherwise(column.OnError, "a value of the wrong type");
        }
    }
}
