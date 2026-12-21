using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// PostgreSQL-style arrays. The engine keeps an array as its text literal, such as <c>{1,2,"a b"}</c>; the operators
/// read the literal back. Strings are always quoted in the literal, so a text element such as '1' keeps its type.
/// </summary>
internal static class ArrayValues
{
    /// <summary>Writes the canonical literal of an array.</summary>
    public static string Format(IEnumerable<object?> items)
    {
        var sb = new StringBuilder("{");
        var first = true;
        foreach (var item in items)
        {
            if (!first)
            {
                sb.Append(',');
            }

            first = false;
            sb.Append(FormatElement(item));
        }

        return sb.Append('}').ToString();
    }

    private static string FormatElement(object? item) => item switch
    {
        null => "NULL",
        long or double => Convert.ToString(item, CultureInfo.InvariantCulture)!,
        bool b => b ? "true" : "false",
        _ => Quote(Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty),
    };

    private static string Quote(string text) =>
        "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>The elements of an array literal. Quoted elements are text; bare NULL is NULL; bare numbers are numbers.</summary>
    public static IReadOnlyList<object?> Parse(string text)
    {
        var s = text.Trim();
        if (s.Length < 2 || s[0] != '{' || s[^1] != '}')
        {
            throw Invalid(text);
        }

        var items = new List<object?>();
        var end = s.Length - 1;
        if (s[1..end].Trim().Length == 0)
        {
            return items;
        }

        var i = 1;
        while (true)
        {
            while (i < end && char.IsWhiteSpace(s[i]))
            {
                i++;
            }

            if (i < end && s[i] == '"')
            {
                i++;
                var element = new StringBuilder();
                while (true)
                {
                    if (i >= end)
                    {
                        throw Invalid(text);
                    }

                    var c = s[i++];
                    if (c == '\\')
                    {
                        if (i >= end)
                        {
                            throw Invalid(text);
                        }

                        element.Append(s[i++]);
                    }
                    else if (c == '"')
                    {
                        break;
                    }
                    else
                    {
                        element.Append(c);
                    }
                }

                items.Add(element.ToString());
            }
            else
            {
                var start = i;
                while (i < end && s[i] != ',')
                {
                    i++;
                }

                var token = s[start..i].Trim();
                if (token.Length == 0 || token.Contains('{') || token.Contains('}'))
                {
                    throw Invalid(text);
                }

                items.Add(Bare(token));
            }

            while (i < end && char.IsWhiteSpace(s[i]))
            {
                i++;
            }

            if (i >= end)
            {
                return items;
            }

            if (s[i] != ',')
            {
                throw Invalid(text);
            }

            i++;
        }
    }

    private static object? Bare(string token)
    {
        if (string.Equals(token, "NULL", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }

        return token;
    }

    /// <summary>The elements of an array value, or null for NULL. A value that is not an array is an error.</summary>
    public static IReadOnlyList<object?>? ItemsOf(object? value) => value switch
    {
        null => null,
        string text => Parse(text),
        _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "An array operator needs an array operand."),
    };

    private static RelationalInMemoryException Invalid(string text) =>
        new(RelationalInMemoryErrorCode.InvalidValue, $"Malformed array literal: {text}");
}

/// <summary>JSON values, kept as their text, and the PostgreSQL and MySQL JSON operators on them.</summary>
internal static class JsonValues
{
    /// <summary>True when the text is a JSON array or object. A PostgreSQL array literal such as {a,b} is not.</summary>
    public static bool IsDocument(string text)
    {
        var s = text.TrimStart();
        if (!(s.StartsWith('[') || s.StartsWith("{\"", StringComparison.Ordinal) || s.StartsWith("{ ", StringComparison.Ordinal)))
        {
            return false;
        }

        try
        {
            JsonNode.Parse(s);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Parses JSON text. Malformed JSON is an error, as in PostgreSQL.</summary>
    public static JsonNode? Parse(object value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Invalid input syntax for type json: {text}");
        }
    }

    /// <summary>Canonical JSON text of a value (the cast to json).</summary>
    public static string Normalize(object value) => Parse(value)?.ToJsonString() ?? "null";

    /// <summary>The element under a key (string) or an index (long, negative counts from the end). Missing or JSON null is null.</summary>
    public static JsonNode? Child(JsonNode? node, object key)
    {
        switch (key)
        {
            case string name when node is JsonObject obj:
                return obj.TryGetPropertyValue(name, out var value) ? value : null;

            case long index when node is JsonArray array:
                var position = index < 0 ? array.Count + index : index;
                return position >= 0 && position < array.Count ? array[(int)position] : null;

            default:
                return null;
        }
    }

    /// <summary>The text of a JSON value: strings unquoted, other values as their JSON text.</summary>
    public static object? AsText(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return node.ToJsonString();
    }

    /// <summary>PostgreSQL containment: an object contains the pairs of another; an array contains the elements of another.</summary>
    public static bool Contains(JsonNode? container, JsonNode? target)
    {
        switch (target)
        {
            case JsonObject want when container is JsonObject have:
                return want.All(pair => pair.Value is not null
                    && have.TryGetPropertyValue(pair.Key, out var value)
                    && value is not null
                    && Contains(value, pair.Value));

            case JsonArray wanted when container is JsonArray have:
                return wanted.All(item => item is not null && have.Any(candidate => Contains(candidate, item)));

            case JsonArray:
                return false;

            case not null when container is JsonArray have:
                return have.Any(candidate => Equal(candidate, target));

            default:
                return Equal(container, target);
        }
    }

    private static bool Equal(JsonNode? a, JsonNode? b) =>
        a is null ? b is null : b is not null && a.ToJsonString() == b.ToJsonString();

    /// <summary>True when a JSON object has the key, or a JSON array or string holds it as a string element.</summary>
    public static bool HasKey(JsonNode? node, string key) => node switch
    {
        JsonObject obj => obj.ContainsKey(key),
        JsonArray array => array.Any(item => item is JsonValue v && v.TryGetValue<string>(out var text) && text == key),
        JsonValue v => v.TryGetValue<string>(out var text) && text == key,
        _ => false,
    };
}

/// <summary>Collation names and the case rule each one implies.</summary>
internal static class Collations
{
    /// <summary>
    /// Whether a collation ignores ASCII letter case: true for NOCASE and names ending or containing _ci,
    /// false for BINARY, C, POSIX and names ending _cs or _bin, and null when the name does not say, so the dialect's default applies.
    /// </summary>
    public static bool? IgnoresCase(string name)
    {
        var upper = name.ToUpperInvariant();
        if (upper == "NOCASE")
        {
            return true;
        }

        if (upper is "BINARY" or "C" or "POSIX" or "UCS_BASIC")
        {
            return false;
        }

        if (upper.EndsWith("_CI", StringComparison.Ordinal) || upper.Contains("_CI_", StringComparison.Ordinal))
        {
            return true;
        }

        // SQL Server names carry a case flag and an accent flag: Latin1_General_CS_AS is case-sensitive.
        if (upper.EndsWith("_CS", StringComparison.Ordinal) || upper.Contains("_CS_", StringComparison.Ordinal)
            || upper.EndsWith("_BIN", StringComparison.Ordinal) || upper.EndsWith("_BIN2", StringComparison.Ordinal))
        {
            return false;
        }

        return null;
    }
}

/// <summary>The array, JSON and overlap operators of the emulated dialects.</summary>
internal static class ExtendedOperators
{
    /// <summary>Applies one of the array or JSON operators to two non-null values. A boolean result is 1 or 0, as elsewhere.</summary>
    public static object? Apply(string op, object a, object b, RelationalInMemoryCompatibility dialect)
    {
        var result = Compute(op, a, b, dialect);
        return result is bool flag ? (flag ? 1L : 0L) : result;
    }

    private static object? Compute(string op, object a, object b, RelationalInMemoryCompatibility dialect)
    {
        switch (op)
        {
            case "&&":
                return ArraysOverlap(ArrayValues.ItemsOf(a)!, ArrayValues.ItemsOf(b)!);

            case "@>":
                return JsonValues.IsDocument(Text(a)) || JsonValues.IsDocument(Text(b))
                    ? JsonValues.Contains(JsonValues.Parse(a), JsonValues.Parse(b))
                    : ArrayContains(ArrayValues.ItemsOf(a)!, ArrayValues.ItemsOf(b)!);

            case "<@":
                return JsonValues.IsDocument(Text(a)) || JsonValues.IsDocument(Text(b))
                    ? JsonValues.Contains(JsonValues.Parse(b), JsonValues.Parse(a))
                    : ArrayContains(ArrayValues.ItemsOf(b)!, ArrayValues.ItemsOf(a)!);

            case "?":
                return JsonValues.HasKey(JsonValues.Parse(a), Text(b));

            case "?|":
                return ArrayValues.ItemsOf(b)!.Any(key => JsonValues.HasKey(JsonValues.Parse(a), Convert.ToString(key) ?? string.Empty));

            case "?&":
                return ArrayValues.ItemsOf(b)!.All(key => JsonValues.HasKey(JsonValues.Parse(a), Convert.ToString(key) ?? string.Empty));

            case "->":
                return JsonElementAt(JsonValues.Parse(a), b, dialect, asText: false);

            case "->>":
                return JsonElementAt(JsonValues.Parse(a), b, dialect, asText: true);

            case "#>":
                return JsonAtPath(JsonValues.Parse(a), b, asText: false);

            case "#>>":
                return JsonAtPath(JsonValues.Parse(a), b, asText: true);

            default:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown operator {op}.");
        }
    }

    private static string Text(object value) => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    private static bool ArraysOverlap(IReadOnlyList<object?> a, IReadOnlyList<object?> b) =>
        a.Any(x => x is not null && b.Any(y => y is not null && SqlValue.Compare(x, y) == 0));

    private static bool ArrayContains(IReadOnlyList<object?> container, IReadOnlyList<object?> target) =>
        target.All(t => t is not null && container.Any(c => c is not null && SqlValue.Compare(c, t) == 0));

    /// <summary>
    /// <c>-&gt;</c> and <c>-&gt;&gt;</c>. In the MySQL family a string that starts with $ is a JSON path; elsewhere it
    /// is an object key. A number is an array index. JSON null and a missing element are both SQL NULL.
    /// </summary>
    private static object? JsonElementAt(System.Text.Json.Nodes.JsonNode? node, object key, RelationalInMemoryCompatibility dialect, bool asText)
    {
        var result = key is string path && path.StartsWith('$') && Dialect.JsonPathOperators(dialect)
            ? WalkPath(node, path)
            : JsonValues.Child(node, key);
        return asText ? JsonValues.AsText(result) : result?.ToJsonString();
    }

    private static object? JsonAtPath(System.Text.Json.Nodes.JsonNode? node, object path, bool asText)
    {
        var current = node;
        foreach (var segment in ArrayValues.ItemsOf(path)!)
        {
            if (segment is null)
            {
                return null;
            }

            var key = segment is string text && long.TryParse(text, out var index) && current is System.Text.Json.Nodes.JsonArray
                ? (object)index
                : segment;
            current = JsonValues.Child(current, key);
        }

        return asText ? JsonValues.AsText(current) : current?.ToJsonString();
    }

    /// <summary>Walks a MySQL path such as <c>$.a.b[0]</c>.</summary>
    private static System.Text.Json.Nodes.JsonNode? WalkPath(System.Text.Json.Nodes.JsonNode? node, string path)
    {
        var current = node;
        var i = 1;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                var start = ++i;
                if (i < path.Length && path[i] == '"')
                {
                    var close = path.IndexOf('"', i + 1);
                    if (close < 0)
                    {
                        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Invalid JSON path: {path}");
                    }

                    current = JsonValues.Child(current, path[(i + 1)..close]);
                    i = close + 1;
                    continue;
                }

                while (i < path.Length && path[i] != '.' && path[i] != '[')
                {
                    i++;
                }

                current = JsonValues.Child(current, path[start..i]);
            }
            else if (path[i] == '[')
            {
                var close = path.IndexOf(']', i);
                if (close < 0 || !long.TryParse(path[(i + 1)..close], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Invalid JSON path: {path}");
                }

                current = JsonValues.Child(current, index);
                i = close + 1;
            }
            else
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Invalid JSON path: {path}");
            }
        }

        return current;
    }
}
