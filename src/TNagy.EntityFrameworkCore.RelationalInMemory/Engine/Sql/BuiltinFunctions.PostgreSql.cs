using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>PostgreSQL's string, date and time, array and JSON functions, some of which other dialects share.</summary>
internal static partial class BuiltinFunctions
{
    private static readonly HashSet<string> ReservedWords = new(StringComparer.Ordinal)
    {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "both", "case", "cast", "check", "collate", "column",
        "constraint", "create", "current_date", "current_time", "current_timestamp", "current_user", "default", "deferrable",
        "desc", "distinct", "do", "else", "end", "except", "false", "fetch", "for", "foreign", "from", "grant", "group",
        "having", "in", "initially", "intersect", "into", "lateral", "leading", "limit", "localtime", "localtimestamp", "not",
        "null", "offset", "on", "only", "or", "order", "placing", "primary", "references", "returning", "select",
        "session_user", "some", "symmetric", "table", "then", "to", "trailing", "true", "union", "unique", "user", "using",
        "variadic", "when", "where", "window", "with",
    };

    private static void RegisterPostgreSql(Dictionary<string, List<Entry>> f)
    {
        // ---- strings ----
        Add(f, "INITCAP", In.Pg | In.Ora, 1, 1, a => InitCap(S(a[0])));
        Add(f, "TRANSLATE", In.Pg | In.Ora, 3, 3, a => Translate(S(a[0]), S(a[1]), S(a[2])));
        Add(f, "BTRIM", In.Pg, 1, 2, a => S(a[0]).Trim(a.Length > 1 ? S(a[1]).ToCharArray() : [' ']));
        Add(f, "ASCII", In.Pg | In.My | In.Ora, 1, 1, a => S(a[0]) is { Length: > 0 } t
            ? (long)(DialectScope.Current is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb
                ? char.ConvertToUtf32(t, 0)
                : Encoding.UTF8.GetBytes(t)[0])
            : 0L);
        Add(f, "CHR", In.Pg | In.Ora, 1, 1, a => L(a[0]) is > 0 and <= 0x10FFFF and var code
            ? char.ConvertFromUtf32((int)code)
            : throw Invalid("requested character is not valid"));
        Add(f, "STARTS_WITH", In.Pg, 2, 2, a => Bool(S(a[0]).StartsWith(S(a[1]), StringComparison.Ordinal)));
        Add(f, "SHA256", In.Pg, 1, 1, a => SHA256.HashData(Bytes(a[0])));
        Add(f, "SHA384", In.Pg, 1, 1, a => SHA384.HashData(Bytes(a[0])));
        Add(f, "SHA512", In.Pg, 1, 1, a => SHA512.HashData(Bytes(a[0])));
        Add(f, "TO_HEX", In.Pg, 1, 1, a => L(a[0]) is var n && n < 0 && n >= int.MinValue
            ? ((uint)(int)n).ToString("x", CultureInfo.InvariantCulture)
            : n.ToString("x", CultureInfo.InvariantCulture));
        Add(f, "OCTET_LENGTH", In.Pg | In.My | In.Ora | In.Lite, 1, 1, a => (long)Bytes(a[0]).Length);
        Add(f, "BIT_LENGTH", In.Pg | In.My, 1, 1, a => 8L * Bytes(a[0]).Length);
        Add(f, "QUOTE_IDENT", In.Pg, 1, 1, a => QuoteIdent(S(a[0])));
        Add(f, "QUOTE_LITERAL", In.Pg, 1, 1, a => QuoteLiteral(S(a[0])));
        Add(f, "QUOTE_NULLABLE", In.Pg, 1, 1, a => a[0] is null ? "NULL" : QuoteLiteral(S(a[0])), strict: false);
        Add(f, "NUM_NULLS", In.Pg, 1, int.MaxValue, a => (long)a.Count(x => x is null), strict: false);
        Add(f, "NUM_NONNULLS", In.Pg, 1, int.MaxValue, a => (long)a.Count(x => x is not null), strict: false);
        Add(f, "VERSION", In.Pg, 0, 0, _ => "PostgreSQL 17.0 (TNagy.EntityFrameworkCore.RelationalInMemory emulation)");

        // ---- dates and times ----
        Add(f, "CLOCK_TIMESTAMP STATEMENT_TIMESTAMP TRANSACTION_TIMESTAMP", In.Pg, 0, 0, _ => Stamp(Now));
        Add(f, "MAKE_DATE", In.Pg, 3, 3, a => Date(new DateTime(I(a[0]), I(a[1]), I(a[2]))));
        Add(f, "MAKE_TIME", In.Pg, 3, 3, a => TimeSpan.FromTicks(Ticks(I(a[0]), I(a[1]), D(a[2]))).ToString(@"hh\:mm\:ss\.fffffff", CultureInfo.InvariantCulture));
        Add(f, "MAKE_TIMESTAMP", In.Pg, 6, 6, a => Stamp(new DateTime(I(a[0]), I(a[1]), I(a[2])).AddTicks(Ticks(I(a[3]), I(a[4]), D(a[5])))));
        // TO_TIMESTAMP(text, format) is the shared function; TO_TIMESTAMP(number) counts seconds from the Unix epoch.
        Add(f, "TO_TIMESTAMP", In.Pg, 1, 2, a => a.Length == 1 && a[0] is long or double
            ? Stamp(DateTime.UnixEpoch.AddTicks(checked((long)(D(a[0]) * TimeSpan.TicksPerSecond))))
            : NotHandled);
        Add(f, "DATE_BIN", In.Pg, 3, 3, a =>
        {
            var stride = Stride(S(a[0]));
            var (source, origin) = (Time(a[1]), Time(a[2]));
            var offset = (source - origin).Ticks % stride;
            return Stamp(source.AddTicks(-(offset < 0 ? offset + stride : offset)));
        });
        Add(f, "TIMEZONE", In.Pg, 2, 2, a => ScalarFunctions.TryInvoke("AT_TIME_ZONE", [a[1], a[0]], DialectScope.Current, out var r) ? r : null);

        // ---- arrays ----
        Add(f, "ARRAY_APPEND", In.Pg, 2, 2, a => ArrayValues.Format([.. Items(a[0]), a[1]]), strict: false);
        Add(f, "ARRAY_PREPEND", In.Pg, 2, 2, a => ArrayValues.Format([a[0], .. Items(a[1])]), strict: false);
        Add(f, "ARRAY_CAT", In.Pg, 2, 2, a => a[0] is null ? a[1] : a[1] is null ? a[0] : ArrayValues.Format([.. Items(a[0]), .. Items(a[1])]), strict: false);
        Add(f, "ARRAY_POSITION", In.Pg, 2, 3, a =>
        {
            if (a[0] is null)
            {
                return null;
            }

            var items = Items(a[0]);
            for (var i = a.Length > 2 ? Math.Max(0, I(a[2]) - 1) : 0; i < items.Count; i++)
            {
                if (NotDistinct(items[i], a[1]))
                {
                    return (long)i + 1;
                }
            }

            return null;
        }, strict: false);
        Add(f, "ARRAY_POSITIONS", In.Pg, 2, 2, a => a[0] is null ? null
            : ArrayValues.Format(Items(a[0]).Select((item, i) => (item, i)).Where(p => NotDistinct(p.item, a[1])).Select(p => (object?)(long)(p.i + 1))), strict: false);
        Add(f, "ARRAY_REMOVE", In.Pg, 2, 2, a => a[0] is null ? null : ArrayValues.Format(Items(a[0]).Where(x => !NotDistinct(x, a[1]))), strict: false);
        Add(f, "ARRAY_REPLACE", In.Pg, 3, 3, a => a[0] is null ? null : ArrayValues.Format(Items(a[0]).Select(x => NotDistinct(x, a[1]) ? a[2] : x)), strict: false);
        Add(f, "ARRAY_TO_STRING", In.Pg, 2, 3, a => a[0] is null || a[1] is null ? null
            : string.Join(S(a[1]), Items(a[0]).Select(x => x ?? (a.Length > 2 ? a[2] : null)).Where(x => x is not null).Select(S)), strict: false);
        Add(f, "STRING_TO_ARRAY", In.Pg, 2, 3, a =>
        {
            if (a[0] is null)
            {
                return null;
            }

            var text = S(a[0]);
            var parts = text.Length == 0 ? []
                : a[1] is null ? text.EnumerateRunes().Select(r => r.ToString()).ToArray()
                : S(a[1]).Length == 0 ? [text]
                : text.Split(S(a[1]));
            var nullText = a.Length > 2 && a[2] is not null ? S(a[2]) : null;
            return ArrayValues.Format(parts.Select(p => p == nullText ? null : (object?)p));
        }, strict: false);
        Add(f, "REGEXP_SPLIT_TO_ARRAY", In.Pg, 2, 3, a => ArrayValues.Format(PosixRegex(S(a[1]), a.Length > 2 ? S(a[2]) : "", out _).Split(S(a[0]))));
        Add(f, "REGEXP_MATCHES", In.Pg, 2, 3, a =>
        {
            var rows = RegexpMatches(a);
            return rows.Count switch
            {
                0 => null,
                1 => rows[0],
                _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "REGEXP_MATCHES returns several rows here; read it with FROM."),
            };
        });

        // ---- JSON ----
        Add(f, "JSON_ARRAY_LENGTH", In.Pg | In.Lite, 1, 1, a => Json(a[0]) is JsonArray array
            ? (long)array.Count
            : DialectScope.Current == RelationalInMemoryCompatibility.Sqlite ? NotHandled : throw Invalid("cannot get array length of a non-array"));
        Add(f, "JSONB_ARRAY_LENGTH", In.Pg, 1, 1, a => Json(a[0]) is JsonArray array ? (long)array.Count : throw Invalid("cannot get array length of a non-array"));
        Add(f, "JSON_TYPEOF JSONB_TYPEOF", In.Pg, 1, 1, a => Json(a[0])?.GetValueKind() switch
        {
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => "null",
        });
        Add(f, "JSONB_SET", In.Pg, 3, 4, a => JsonbWrite(a, insert: false));
        Add(f, "JSONB_INSERT", In.Pg, 3, 4, a => JsonbWrite(a, insert: true));
        Add(f, "JSON_EXTRACT_PATH JSONB_EXTRACT_PATH", In.Pg, 2, int.MaxValue, a => TryWalk(Json(a[0]), a.Skip(1).Select(S), out var node) ? node?.ToJsonString() ?? "null" : null);
        Add(f, "JSON_EXTRACT_PATH_TEXT JSONB_EXTRACT_PATH_TEXT", In.Pg, 2, int.MaxValue, a => !TryWalk(Json(a[0]), a.Skip(1).Select(S), out var node) ? null
            : node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString());
        Add(f, "JSONB_PRETTY", In.Pg, 1, 1, a => Json(a[0])?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 4, NewLine = "\n" }) ?? "null");
        Add(f, "JSON_STRIP_NULLS JSONB_STRIP_NULLS", In.Pg, 1, 1, a => StripNulls(Json(a[0]))?.ToJsonString() ?? "null");
        Add(f, "JSONB_PATH_QUERY", In.Pg, 2, 2, a => JsonPathAll(a[0], S(a[1])) is var found && found.Count > 1
            ? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "JSONB_PATH_QUERY returns several rows here; read it with FROM.")
            : found.Count == 0 ? null : found[0]?.ToJsonString() ?? "null");
        Add(f, "JSONB_PATH_QUERY_FIRST", In.Pg, 2, 2, a => JsonPathAll(a[0], S(a[1])) is { Count: > 0 } found ? found[0]?.ToJsonString() ?? "null" : null);
        Add(f, "JSONB_PATH_QUERY_ARRAY", In.Pg, 2, 2, a => new JsonArray(JsonPathAll(a[0], S(a[1])).Select(n => n?.DeepClone()).ToArray()).ToJsonString());
        Add(f, "JSONB_PATH_EXISTS", In.Pg, 2, 2, a => Bool(JsonPathAll(a[0], S(a[1])).Count > 0));

        // ---- geometry ----
        Add(f, "POINT", In.Pg, 2, 2, a => string.Create(CultureInfo.InvariantCulture, $"({D(a[0])},{D(a[1])})"));
    }

    private static string InitCap(string text)
    {
        var result = new StringBuilder(text.Length);
        var inWord = false;
        foreach (var c in text)
        {
            result.Append(inWord ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c));
            inWord = char.IsLetterOrDigit(c);
        }

        return result.ToString();
    }

    private static object? Translate(string text, string from, string to)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var i = from.IndexOf(c);
            if (i < 0)
            {
                result.Append(c);
            }
            else if (i < to.Length)
            {
                result.Append(to[i]);
            }
        }

        return result.Length == 0 && Dialect.EmptyStringIsNull(DialectScope.Current) ? null : result.ToString();
    }

    private static string QuoteIdent(string name) =>
        Regex.IsMatch(name, "^[a-z_][a-z0-9_$]*$") && !ReservedWords.Contains(name)
            ? name
            : "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string QuoteLiteral(string text)
    {
        var quoted = "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
        return text.Contains('\\') ? "E" + quoted.Replace("\\", "\\\\", StringComparison.Ordinal) : quoted;
    }

    private static long Ticks(int hour, int minute, double second) =>
        hour is >= 0 and < 24 && minute is >= 0 and < 60 && second is >= 0 and < 60
            ? hour * TimeSpan.TicksPerHour + minute * TimeSpan.TicksPerMinute + (long)Math.Round(second * TimeSpan.TicksPerSecond)
            : throw Invalid("time field value out of range");

    /// <summary>The length of an interval written as text, such as '15 minutes' or '1 day 2 hours'. Months and years have no fixed length.</summary>
    private static long Stride(string text)
    {
        var total = 0L;
        var matches = Regex.Matches(text, @"(\d+(?:\.\d+)?)\s*([a-zA-Z]+)");
        foreach (Match match in matches)
        {
            var unit = match.Groups[2].Value.ToLowerInvariant().TrimEnd('s') switch
            {
                "week" => 7 * TimeSpan.TicksPerDay,
                "day" => TimeSpan.TicksPerDay,
                "hour" or "hr" => TimeSpan.TicksPerHour,
                "minute" or "min" => TimeSpan.TicksPerMinute,
                "second" or "sec" => TimeSpan.TicksPerSecond,
                "millisecond" => TimeSpan.TicksPerMillisecond,
                "microsecond" => 10,
                _ => throw Invalid($"timestamps cannot be binned into intervals containing '{match.Groups[2].Value}'"),
            };
            total = checked(total + (long)(double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * unit));
        }

        return total > 0 ? total : throw Invalid($"stride must be greater than zero: '{text}'");
    }

    private static IReadOnlyList<object?> Items(object? array) => array is null ? [] : ArrayValues.Parse(S(array));

    private static bool NotDistinct(object? a, object? b) => a is null || b is null ? a is null && b is null : SqlValue.Compare(a, b) == 0;

    private static Regex PosixRegex(string pattern, string flags, out bool global)
    {
        global = flags.Contains('g');
        var options = RegexOptions.CultureInvariant;
        foreach (var flag in flags)
        {
            options |= flag switch
            {
                'i' => RegexOptions.IgnoreCase,
                'g' or 'c' => RegexOptions.None,
                _ => throw Invalid($"invalid regular expression option: {flag}"),
            };
        }

        return new Regex(pattern, options, TimeSpan.FromSeconds(2));
    }

    /// <summary>The rows of REGEXP_MATCHES: a text array of the captured groups (or the whole match) of the first match, or of each with flag g.</summary>
    internal static List<string> RegexpMatches(object?[] args)
    {
        var regex = PosixRegex(S(args[1]), args.Length > 2 ? S(args[2]) : "", out var global);
        var matches = regex.Matches(S(args[0])).Take(global ? int.MaxValue : 1);
        return matches.Select(m => ArrayValues.Format(m.Groups.Count == 1
            ? [m.Value]
            : m.Groups.Values.Skip(1).Select(g => g.Success ? (object?)g.Value : null))).ToList();
    }

    // ---- JSON ----

    private static JsonNode? Json(object? value) => value is string or byte[] ? ScalarFunctions.JsonRoot(value) : ScalarFunctions.ToJsonNode(value);

    /// <summary>Follows object keys and array indexes. False when a step does not exist; a JSON null that is found is a null node.</summary>
    private static bool TryWalk(JsonNode? node, IEnumerable<string> path, out JsonNode? found)
    {
        found = null;
        foreach (var step in path)
        {
            if (node is JsonObject obj && obj.TryGetPropertyValue(step, out var member))
            {
                node = member;
            }
            else if (node is JsonArray array && int.TryParse(step, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i)
                && (i < 0 ? i + array.Count : i) is var at && at >= 0 && at < array.Count)
            {
                node = array[at];
            }
            else
            {
                return false;
            }
        }

        found = node;
        return true;
    }

    private static string JsonbWrite(object?[] args, bool insert)
    {
        var root = Json(args[0]);
        var path = Items(args[1]).Select(S).ToList();
        var value = Json(args[2])?.DeepClone();
        var flag = args.Length > 3 ? SqlValue.Truth(args[3]) == true : !insert;
        if (path.Count > 0 && TryWalk(root, path.SkipLast(1), out var parent))
        {
            var last = path[^1];
            if (parent is JsonObject obj)
            {
                if (insert && obj.ContainsKey(last))
                {
                    throw Invalid("cannot replace existing key");
                }

                // JSONB_INSERT always adds a missing key; JSONB_SET only with create_if_missing.
                if (insert || flag || obj.ContainsKey(last))
                {
                    obj[last] = value;
                }
            }
            else if (parent is JsonArray array && int.TryParse(last, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
            {
                var at = index < 0 ? index + array.Count : index;
                if (insert)
                {
                    array.Insert(Math.Clamp(flag ? at + 1 : at, 0, array.Count), value);
                }
                else if (at >= 0 && at < array.Count)
                {
                    array[at] = value;
                }
                else if (flag)
                {
                    array.Insert(at < 0 ? 0 : array.Count, value);
                }
            }
        }

        return root?.ToJsonString() ?? "null";
    }

    private static JsonNode? StripNulls(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Where(p => p.Value is not null).Select(p => KeyValuePair.Create(p.Key, StripNulls(p.Value)))),
        JsonArray array => new JsonArray(array.Select(StripNulls).ToArray()),
        _ => node?.DeepClone(),
    };

    /// <summary>A lax SQL/JSON path with member, index and wildcard steps. Filters and methods are not supported.</summary>
    internal static List<JsonNode?> JsonPathAll(object? document, string path)
    {
        var text = path.Trim();
        if (text.StartsWith("lax ", StringComparison.Ordinal))
        {
            text = text[4..].Trim();
        }

        var steps = text.StartsWith('$')
            ? Regex.Matches(text[1..], @"\G(?:\.(?<name>\*|[A-Za-z_]\w*|""[^""]*"")|\[\s*(?<index>\*|-?\d+)\s*\])", RegexOptions.None, TimeSpan.FromSeconds(2))
            : null;

        if (steps is null || steps.Sum(s => s.Length) != text.Length - 1)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unsupported JSON path: {path}");
        }

        var nodes = new List<JsonNode?> { Json(document) };
        foreach (Match step in steps)
        {
            var name = step.Groups["name"];
            var index = step.Groups["index"];
            var next = new List<JsonNode?>();
            foreach (var node in nodes)
            {
                if (name.Success && node is JsonObject obj)
                {
                    if (name.Value == "*")
                    {
                        next.AddRange(obj.Select(p => p.Value));
                    }
                    else if (obj.TryGetPropertyValue(name.Value.Trim('"'), out var member))
                    {
                        next.Add(member);
                    }
                }
                else if (index.Success && node is JsonArray array)
                {
                    if (index.Value == "*")
                    {
                        next.AddRange(array);
                    }
                    else if (int.Parse(index.Value, CultureInfo.InvariantCulture) is var at && at >= 0 && at < array.Count)
                    {
                        next.Add(array[at]);
                    }
                }
            }

            nodes = next;
        }

        return nodes;
    }
}
