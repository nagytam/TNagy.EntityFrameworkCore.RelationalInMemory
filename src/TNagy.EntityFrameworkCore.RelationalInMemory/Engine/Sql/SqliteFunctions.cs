using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// The built-in functions of SQLite that have no counterpart in the other dialects, and the SQLite meaning of the few
/// JSON functions whose result differs there: typeof, hex, quote, printf, the date and time functions, and so on. The
/// evaluator consults this table only in the SQLite dialect.
/// </summary>
internal static class SqliteFunctions
{
    private static readonly DateTime UnixEpoch = DateTime.UnixEpoch;

    public static bool TryInvoke(string name, object?[] args, SqliteConnectionState? state, IReadOnlyList<Expr> argExprs, out object? result)
    {
        result = null;
        switch (name.ToUpperInvariant())
        {
            case "SIGN":
                // sign: -1, 0 or 1 as an INTEGER; NULL for a value that is not a number.
                ScalarFunctions.Arity(name, args, 1, 1);
                result = args[0] is null || args[0] is byte[] || args[0] is string text && !Evaluator.IsNumericText(text)
                    ? null
                    : (object)(long)Math.Sign(SqlValue.ToDouble(Evaluator.ToNumber(args[0]!)));
                return true;

            case "CHANGES":
                ScalarFunctions.Arity(name, args, 0, 0);
                result = state?.Changes ?? 0L;
                return true;

            case "TOTAL_CHANGES":
                ScalarFunctions.Arity(name, args, 0, 0);
                result = state?.TotalChanges ?? 0L;
                return true;

            case "LAST_INSERT_ROWID":
                ScalarFunctions.Arity(name, args, 0, 0);
                result = state?.LastInsertRowId ?? 0L;
                return true;

            case "TYPEOF":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = TypeName(args[0]);
                return true;

            case "HEX":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = args[0] is null ? string.Empty : Convert.ToHexString(BytesOf(args[0]!));
                return true;

            case "UNHEX":
                ScalarFunctions.Arity(name, args, 1, 2);
                result = args[0] is null ? null : UnHexBytes(Evaluator.TextOf(args[0]!), args.Length > 1 && args[1] is not null ? Evaluator.TextOf(args[1]!) : string.Empty);
                return true;

            case "QUOTE":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = Quote(args[0]);
                return true;

            case "CHAR":
            {
                var sb = new StringBuilder();
                foreach (var arg in args)
                {
                    var code = arg is null ? 0L : ToLong(arg);
                    if (code >= 0 && code <= 0x10FFFF && (code < 0xD800 || code > 0xDFFF))
                    {
                        sb.Append(char.ConvertFromUtf32((int)code));
                    }
                }

                result = sb.ToString();
                return true;
            }

            case "UNICODE":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = args[0] is null || Evaluator.TextOf(args[0]!).Length == 0 ? null : (object)(long)char.ConvertToUtf32(Evaluator.TextOf(args[0]!), 0);
                return true;

            case "PRINTF":
            case "FORMAT":
                ScalarFunctions.Arity(name, args, 1, int.MaxValue);
                result = args[0] is null ? null : Printf(Evaluator.TextOf(args[0]!), args.Skip(1).ToArray());
                return true;

            case "RANDOM":
                ScalarFunctions.Arity(name, args, 0, 0);
                result = Random.Shared.NextInt64();
                return true;

            case "RANDOMBLOB":
            {
                ScalarFunctions.Arity(name, args, 1, 1);
                var bytes = new byte[Math.Max(1L, ToLong(args[0] ?? 0L))];
                Random.Shared.NextBytes(bytes);
                result = bytes;
                return true;
            }

            case "ZEROBLOB":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = new byte[Math.Max(0L, args[0] is null ? 0L : ToLong(args[0]!))];
                return true;

            case "LIKELY":
            case "UNLIKELY":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = args[0];
                return true;

            case "LIKELIHOOD":
                ScalarFunctions.Arity(name, args, 2, 2);
                result = args[0];
                return true;

            case "LIKE":
                // like(pattern, text [, escape]): the same test as text LIKE pattern.
                ScalarFunctions.Arity(name, args, 2, 3);
                result = args.Any(a => a is null) ? null : ScalarFunctions.Bool(Evaluator.LikeRegex(Evaluator.TextOf(args[0]!), args.Length > 2 ? Evaluator.TextOf(args[2]!) : null, true).IsMatch(Evaluator.TextOf(args[1]!)));
                return true;

            case "GLOB":
                ScalarFunctions.Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : ScalarFunctions.Bool(Evaluator.GlobRegex(Evaluator.TextOf(args[0]!)).IsMatch(Evaluator.TextOf(args[1]!)));
                return true;

            case "JSON_VALID":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = args[0] is null ? null : ScalarFunctions.Bool(IsValidJson(args[0]!));
                return true;

            case "JSON":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = args[0] is null ? null : Json(ScalarFunctions.JsonRoot(args[0]!));
                return true;

            case "JSON_ARRAY":
            {
                var items = new JsonArray();
                for (var i = 0; i < args.Length; i++)
                {
                    items.Add(JsonItem(args[i], IsJsonText(argExprs, i)));
                }

                result = items.ToJsonString(SqliteJson);
                return true;
            }

            case "JSON_OBJECT":
            {
                ScalarFunctions.Arity(name, args, 0, int.MaxValue);
                if (args.Length % 2 != 0)
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "json_object() requires an even number of arguments.");
                }

                var members = new JsonObject();
                for (var i = 0; i + 1 < args.Length; i += 2)
                {
                    members[Evaluator.TextOf(args[i] ?? string.Empty)] = JsonItem(args[i + 1], IsJsonText(argExprs, i + 1));
                }

                result = members.ToJsonString(SqliteJson);
                return true;
            }

            case "JSON_EXTRACT":
                ScalarFunctions.Arity(name, args, 2, int.MaxValue);
                result = args[0] is null || args.Skip(1).Any(p => p is null) ? null : JsonExtract(args);
                return true;

            case "JSON_TYPE":
                ScalarFunctions.Arity(name, args, 1, 2);
                result = args[0] is null ? null : JsonTypeOf(args);
                return true;

            case "JSON_ARRAY_LENGTH":
                ScalarFunctions.Arity(name, args, 1, 2);
                result = args[0] is null ? null : JsonArrayLength(args);
                return true;

            case "JSON_QUOTE":
                ScalarFunctions.Arity(name, args, 1, 1);
                result = JsonQuote(args[0]);
                return true;

            case "DATE":
            case "TIME":
            case "DATETIME":
            case "JULIANDAY":
            case "UNIXEPOCH":
            {
                var moment = Moment.From(args);
                result = moment is null ? null : name.ToUpperInvariant() switch
                {
                    "DATE" => (object)moment.Value.Format("yyyy-MM-dd"),
                    "TIME" => moment.Value.Format(moment.Value.Subseconds ? "HH:mm:ss.fff" : "HH:mm:ss"),
                    "DATETIME" => moment.Value.Format(moment.Value.Subseconds ? "yyyy-MM-dd HH:mm:ss.fff" : "yyyy-MM-dd HH:mm:ss"),
                    "JULIANDAY" => moment.Value.JulianDay,
                    _ => (long)Math.Floor((moment.Value.Time - UnixEpoch).TotalSeconds),
                };
                return true;
            }

            case "STRFTIME":
            {
                ScalarFunctions.Arity(name, args, 1, int.MaxValue);
                var moment = Moment.From(args.Skip(1).ToArray());
                result = args[0] is null || moment is null ? null : StrFTime(Evaluator.TextOf(args[0]!), moment.Value);
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>The storage class SQLite reports for a value.</summary>
    internal static string TypeName(object? value) => value switch
    {
        null => "null",
        long or bool or int => "integer",
        double => "real",
        byte[] => "blob",
        _ => "text",
    };

    private static long ToLong(object value) => Evaluator.ToNumber(value) is long l ? l : (long)SqlValue.ToDouble(Evaluator.ToNumber(value));

    /// <summary>The bytes of a value: a blob is its bytes, and any other value is its text in UTF-8.</summary>
    internal static byte[] BytesOf(object value) => value is byte[] bytes ? bytes : Encoding.UTF8.GetBytes(Evaluator.TextOf(value));

    /// <summary>UNHEX: the blob of hex digits, skipping the characters in the second argument; NULL when a digit is invalid.</summary>
    private static object? UnHexBytes(string text, string ignored)
    {
        var digits = new StringBuilder();
        foreach (var c in text)
        {
            if (ignored.Contains(c))
            {
                continue;
            }

            if (!Uri.IsHexDigit(c))
            {
                return null;
            }

            digits.Append(c);
        }

        return digits.Length % 2 != 0 ? null : Convert.FromHexString(digits.ToString());
    }

    private static string Quote(object? value) => value switch
    {
        null => "NULL",
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
        double d => Evaluator.SqliteRealText(d),
        _ => Evaluator.TextOf(value),
    };

    // ---- printf ----

    /// <summary>printf and format: the C conversions SQLite supports, with flags, width and precision.</summary>
    internal static string Printf(string format, object?[] args)
    {
        var sb = new StringBuilder();
        var argIndex = 0;
        object? NextArg() => argIndex < args.Length ? args[argIndex++] : null;

        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%')
            {
                sb.Append(format[i]);
                continue;
            }

            if (i + 1 < format.Length && format[i + 1] == '%')
            {
                sb.Append('%');
                i++;
                continue;
            }

            var j = i + 1;
            var flags = string.Empty;
            while (j < format.Length && "-+ 0#!,".Contains(format[j]))
            {
                flags += format[j++];
            }

            int? width = null;
            if (j < format.Length && format[j] == '*')
            {
                width = (int)ToLong(NextArg() ?? 0L);
                j++;
            }
            else
            {
                var start = j;
                while (j < format.Length && char.IsDigit(format[j])) j++;
                if (j > start) width = int.Parse(format.AsSpan(start, j - start), CultureInfo.InvariantCulture);
            }

            int? precision = null;
            if (j < format.Length && format[j] == '.')
            {
                j++;
                if (j < format.Length && format[j] == '*')
                {
                    precision = (int)ToLong(NextArg() ?? 0L);
                    j++;
                }
                else
                {
                    var start = j;
                    while (j < format.Length && char.IsDigit(format[j])) j++;
                    precision = j > start ? int.Parse(format.AsSpan(start, j - start), CultureInfo.InvariantCulture) : 0;
                }
            }

            while (j < format.Length && "lhL".Contains(format[j])) j++;
            if (j >= format.Length)
            {
                sb.Append(format[(i)..]);
                break;
            }

            var conversion = format[j];
            var arg = conversion == '%' ? null : NextArg();
            string body;
            var numeric = false;
            switch (conversion)
            {
                case 'd':
                case 'i':
                {
                    var value = arg is null ? 0L : ToLong(arg);
                    body = Math.Abs((decimal)value).ToString(CultureInfo.InvariantCulture);
                    body = Digits(body, precision);
                    body = Sign(value < 0, flags) + body;
                    numeric = true;
                    break;
                }

                case 'u':
                {
                    var value = arg is null ? 0L : ToLong(arg);
                    body = Digits(((ulong)value).ToString(CultureInfo.InvariantCulture), precision);
                    numeric = true;
                    break;
                }

                case 'x':
                case 'X':
                case 'o':
                {
                    var value = arg is null ? 0UL : (ulong)(arg is null ? 0L : ToLong(arg));
                    body = conversion == 'o' ? Convert.ToString((long)value, 8) : value.ToString(conversion == 'x' ? "x" : "X", CultureInfo.InvariantCulture);
                    body = Digits(body, precision);
                    if (flags.Contains('#') && value != 0) body = (conversion == 'o' ? "0" : conversion == 'x' ? "0x" : "0X") + body;
                    numeric = true;
                    break;
                }

                case 'f':
                case 'e':
                case 'E':
                case 'g':
                case 'G':
                {
                    var value = arg is null ? 0.0 : SqlValue.ToDouble(Evaluator.ToNumber(arg));
                    // SQLite rounds a tie away from zero, where .NET rounds it to the even digit.
                    // Only %f rounds to a fixed number of decimals here; %e and %g round on the significant digits.
                    var magnitude = conversion == 'f' ? Math.Round(Math.Abs(value), Math.Min(precision ?? 6, 15), MidpointRounding.AwayFromZero) : Math.Abs(value);
                    body = Floating(magnitude, conversion, precision ?? 6);
                    body = Sign(value < 0, flags) + body;
                    numeric = true;
                    break;
                }

                case 's':
                case 'q':
                case 'Q':
                case 'w':
                {
                    // %s is the text; %q escapes quotes; %Q is the escaped text in quotes, or NULL; %w quotes an identifier.
                    var escaped = arg is null ? string.Empty : Evaluator.TextOf(arg).Replace("'", "''", StringComparison.Ordinal);
                    var text = conversion switch
                    {
                        's' => arg is null ? string.Empty : Evaluator.TextOf(arg),
                        'q' => arg is null ? "(NULL)" : escaped,
                        'Q' => arg is null ? "NULL" : "'" + escaped + "'",
                        _ => "\"" + (arg is null ? string.Empty : Evaluator.TextOf(arg).Replace("\"", "\"\"", StringComparison.Ordinal)) + "\"",
                    };
                    body = precision is int p && p < text.Length ? text[..p] : text;
                    break;
                }

                case 'c':
                    body = arg is null ? string.Empty : new string(Evaluator.TextOf(arg).Take(1).ToArray());
                    break;

                default:
                    body = format[i..(j + 1)];
                    break;
            }

            if (width is int w && body.Length < w)
            {
                if (flags.Contains('-'))
                {
                    body = body.PadRight(w);
                }
                else if (flags.Contains('0') && numeric)
                {
                    var signLength = body.Length > 0 && body[0] is '-' or '+' or ' ' ? 1 : 0;
                    body = body[..signLength] + new string('0', w - body.Length) + body[signLength..];
                }
                else
                {
                    body = body.PadLeft(w);
                }
            }

            sb.Append(body);
            i = j;
        }

        return sb.ToString();
    }

    private static string Digits(string digits, int? precision) =>
        precision is int p && digits.Length < p ? new string('0', p - digits.Length) + digits : digits;

    private static string Sign(bool negative, string flags) =>
        negative ? "-" : flags.Contains('+') ? "+" : flags.Contains(' ') ? " " : string.Empty;

    private static string Floating(double value, char conversion, int precision)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsInfinity(value)) return "Inf";
        switch (conversion)
        {
            case 'f':
                return value.ToString("F" + precision.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            case 'e':
            case 'E':
            {
                var text = value.ToString((precision == 0 ? "0" : "0." + new string('0', precision)) + "e+00", CultureInfo.InvariantCulture);
                return conversion == 'E' ? text.ToUpperInvariant() : text;
            }
            default:
            {
                // %g: the shorter of %e and %f with the given significant digits, without trailing zeros.
                var p = precision == 0 ? 1 : precision;
                var exponent = value == 0 ? 0 : (int)Math.Floor(Math.Log10(value));
                string text;
                if (exponent < -4 || exponent >= p)
                {
                    text = Floating(value, 'e', p - 1);
                    var e = text.IndexOf('e');
                    var mantissa = text[..e];
                    if (mantissa.Contains('.')) mantissa = mantissa.TrimEnd('0').TrimEnd('.');
                    text = mantissa + text[e..];
                }
                else
                {
                    text = value.ToString("F" + Math.Max(0, p - 1 - exponent).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                    if (text.Contains('.')) text = text.TrimEnd('0').TrimEnd('.');
                }

                return conversion == 'G' ? text.ToUpperInvariant() : text;
            }
        }
    }

    // ---- JSON ----

    private static object? JsonExtract(object?[] args)
    {
        var root = ScalarFunctions.JsonRoot(args[0]!);
        var found = args.Skip(1)
            .Select(p => ScalarFunctions.JsonNavigate(root, ScalarFunctions.JsonPath(Evaluator.TextOf(p!))))
            .ToList();
        if (args.Length == 2)
        {
            return found[0] is null ? null : SqlScalarOf(found[0]!);
        }

        // Several paths give a JSON array of the values found, with NULL for a missing path.
        var array = new JsonArray(found.Select(n => n is null ? null : JsonNode.Parse(Json(n))).ToArray());
        return Json(array);
    }

    /// <summary>json_extract's value: a JSON scalar as its SQL value, and an object or array as its JSON text.</summary>
    private static object? SqlScalarOf(JsonNode node)
    {
        if (node is JsonObject or JsonArray)
        {
            return Json(node);
        }

        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag ? 1L : 0L;
        }

        if (value.TryGetValue<string>(out var text))
        {
            return text;
        }

        var raw = Json(node);
        if (raw == "null")
        {
            return null;
        }

        if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static string? JsonTypeOf(object?[] args)
    {
        var node = JsonTarget(args, out var found);
        if (!found)
        {
            return null;
        }

        return node switch
        {
            JsonObject => "object",
            JsonArray => "array",
            null => "null",
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag ? "true" : "false",
            JsonValue value when value.TryGetValue<string>(out _) => "text",
            _ => node.ToJsonString().Contains('.') || node.ToJsonString().Contains('e') || node.ToJsonString().Contains('E') ? "real" : "integer",
        };
    }

    private static long? JsonArrayLength(object?[] args)
    {
        var node = JsonTarget(args, out var found);
        if (!found)
        {
            return null;
        }

        return node is JsonArray array ? array.Count : 0L;
    }

    private static string JsonQuote(object? value) => value switch
    {
        null => "null",
        long or double => Evaluator.TextOf(value),
        _ => JsonValue.Create(Evaluator.TextOf(value))!.ToJsonString(SqliteJson),
    };

    /// <summary>SQLite writes JSON text without escaping non-ASCII characters or the characters HTML treats specially.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions SqliteJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static System.Text.Json.JsonSerializerOptions SqliteJson => SqliteJsonOptions;

    private static string Json(JsonNode? node) => node?.ToJsonString(SqliteJson) ?? "null";

    private static bool IsValidJson(object value)
    {
        try
        {
            JsonNode.Parse(Evaluator.TextOf(value));
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// SQLite's JSON subtype, which an expression carries when it is a JSON function's result: such an argument is embedded
    /// as JSON, not quoted as text.
    /// </summary>
    private static bool IsJsonText(IReadOnlyList<Expr> argExprs, int index) =>
        index < argExprs.Count && argExprs[index] is Call { Name: var name }
        && name.ToUpperInvariant() is "JSON" or "JSON_ARRAY" or "JSON_OBJECT" or "JSON_QUOTE" or "JSON_PATCH" or "JSON_SET" or "JSON_INSERT" or "JSON_REPLACE" or "JSON_REMOVE";

    /// <summary>A JSON array or object member: a number keeps its SQLite text, a string is a JSON string, and NULL is null.</summary>
    private static JsonNode? JsonItem(object? value, bool embedded)
    {
        if (embedded && value is string text)
        {
            return JsonNode.Parse(text);
        }

        return value switch
        {
            null => null,
            long l => JsonValue.Create(l),
            double d => JsonNode.Parse(Evaluator.SqliteRealText(d)),
            _ => JsonValue.Create(Evaluator.TextOf(value)),
        };
    }

    /// <summary>The node that a JSON function reads: the document, or the node at its path. Found is false when the path misses.</summary>
    private static JsonNode? JsonTarget(object?[] args, out bool found)
    {
        var root = ScalarFunctions.JsonRoot(args[0]!);
        if (args.Length < 2)
        {
            found = true;
            return root;
        }

        var node = ScalarFunctions.JsonNavigate(root, ScalarFunctions.JsonPath(Evaluator.TextOf(args[1]!)));
        found = node is not null;
        return node;
    }

    // ---- date and time ----

    /// <summary>A moment in time, held as a UTC instant with millisecond precision, and whether its time is printed with fractions.</summary>
    private readonly record struct Moment(DateTime Time, bool Subseconds)
    {
        public double JulianDay => 2440587.5 + (Time - UnixEpoch).TotalMilliseconds / 86400000.0;

        public string Format(string pattern) => Time.ToString(pattern, CultureInfo.InvariantCulture);

        /// <summary>The first argument is the time value and the rest are modifiers. Null when the value or a modifier is invalid.</summary>
        public static Moment? From(object?[] args)
        {
            if (args.Length == 0)
            {
                return null;
            }

            var first = args[0];
            var subseconds = false;
            var unixEpoch = false;
            Moment? value = null;

            // A bare number is a Julian day number, unless the unixepoch modifier says it is a Unix time.
            var modifiers = args.Skip(1).Where(a => a is not null).Select(a => Evaluator.TextOf(a!).Trim().ToLowerInvariant()).ToList();
            if (modifiers.Contains("unixepoch"))
            {
                unixEpoch = true;
            }

            if (first is null)
            {
                return null;
            }

            if (first is long or double)
            {
                var number = SqlValue.ToDouble(first);
                value = unixEpoch
                    ? new Moment(UnixEpoch.AddMilliseconds(Math.Round(number * 1000)), false)
                    : FromJulian(number);
            }
            else
            {
                value = Parse(Evaluator.TextOf(first).Trim());
            }

            if (value is null)
            {
                return null;
            }

            var current = value.Value;
            foreach (var modifier in modifiers)
            {
                if (modifier is "unixepoch" or "julianday" or "utc" or "localtime")
                {
                    continue;
                }

                if (modifier is "subsec" or "subsecond")
                {
                    subseconds = true;
                    continue;
                }

                var next = Apply(current, modifier);
                if (next is null)
                {
                    return null;
                }

                current = next.Value;
            }

            return current with { Subseconds = subseconds || current.Subseconds };
        }

        private static Moment FromJulian(double jd) => new(UnixEpoch.AddMilliseconds(Math.Round((jd - 2440587.5) * 86400000.0)), false);

        private static readonly Regex DatePattern = new(
            @"^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{1,2}):(\d{2})(?::(\d{2})(?:\.(\d+))?)?)?\s*(Z|[+-]\d{2}:\d{2})?$",
            RegexOptions.CultureInvariant);

        private static readonly Regex TimePattern = new(
            @"^(\d{1,2}):(\d{2})(?::(\d{2})(?:\.(\d+))?)?\s*(Z|[+-]\d{2}:\d{2})?$",
            RegexOptions.CultureInvariant);

        private static Moment? Parse(string text)
        {
            if (text.Equals("now", StringComparison.OrdinalIgnoreCase))
            {
                return new Moment(DateTime.UtcNow, false);
            }

            var match = DatePattern.Match(text);
            if (match.Success)
            {
                var time = Build(
                    int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                    match.Groups[4].Success ? int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture) : 0,
                    match.Groups[5].Success ? int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture) : 0,
                    match.Groups[6].Success ? int.Parse(match.Groups[6].Value, CultureInfo.InvariantCulture) : 0,
                    Fraction(match.Groups[7]));
                return time is null ? null : new Moment(ApplyZone(time.Value, match.Groups[8]), false);
            }

            match = TimePattern.Match(text);
            if (match.Success)
            {
                var time = Build(2000, 1, 1,
                    int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                    match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : 0,
                    Fraction(match.Groups[4]));
                return time is null ? null : new Moment(ApplyZone(time.Value, match.Groups[5]), false);
            }

            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var julian))
            {
                return FromJulian(julian);
            }

            return null;
        }

        private static int Fraction(Group group)
        {
            if (!group.Success)
            {
                return 0;
            }

            var digits = group.Value.PadRight(3, '0')[..3];
            return int.Parse(digits, CultureInfo.InvariantCulture);
        }

        private static DateTime? Build(int year, int month, int day, int hour, int minute, int second, int millisecond)
        {
            if (year < 1 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
                || hour > 24 || minute > 59 || second > 59)
            {
                return null;
            }

            return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified).AddHours(hour).AddMinutes(minute).AddSeconds(second).AddMilliseconds(millisecond);
        }

        private static DateTime ApplyZone(DateTime time, Group zone)
        {
            if (!zone.Success || zone.Value == "Z")
            {
                return time;
            }

            var sign = zone.Value[0] == '-' ? -1 : 1;
            var offset = TimeSpan.Parse(zone.Value[1..], CultureInfo.InvariantCulture);
            return time.AddTicks(-sign * offset.Ticks);
        }

        /// <summary>One modifier: NNN unit, start of, weekday N. Null when the modifier is not understood.</summary>
        private static Moment? Apply(Moment moment, string modifier)
        {
            var time = moment.Time;
            var amount = Regex.Match(modifier, @"^([+-]?\d+(?:\.\d+)?)\s*(years?|months?|days?|hours?|minutes?|seconds?|msec|ms)$");
            if (amount.Success)
            {
                var n = double.Parse(amount.Groups[1].Value, CultureInfo.InvariantCulture);
                var unit = amount.Groups[2].Value;
                if (unit.StartsWith("year", StringComparison.Ordinal) || unit.StartsWith("month", StringComparison.Ordinal))
                {
                    var months = (int)n * (unit.StartsWith("year", StringComparison.Ordinal) ? 12 : 1);
                    return new Moment(AddMonthsSqlite(time, months), moment.Subseconds);
                }

                var milliseconds = unit switch
                {
                    "msec" or "ms" => n,
                    _ when unit.StartsWith("second", StringComparison.Ordinal) => n * 1000,
                    _ when unit.StartsWith("minute", StringComparison.Ordinal) => n * 60000,
                    _ when unit.StartsWith("hour", StringComparison.Ordinal) => n * 3600000,
                    _ => n * 86400000,
                };
                return new Moment(time.AddMilliseconds(Math.Round(milliseconds)), moment.Subseconds);
            }

            switch (modifier)
            {
                case "start of day":
                    return new Moment(time.Date, moment.Subseconds);
                case "start of month":
                    return new Moment(new DateTime(time.Year, time.Month, 1), moment.Subseconds);
                case "start of year":
                    return new Moment(new DateTime(time.Year, 1, 1), moment.Subseconds);
            }

            var weekday = Regex.Match(modifier, @"^weekday\s+([0-6])$");
            if (weekday.Success)
            {
                var target = int.Parse(weekday.Groups[1].Value, CultureInfo.InvariantCulture);
                var delta = (target - (int)time.DayOfWeek + 7) % 7;
                return new Moment(time.AddDays(delta), moment.Subseconds);
            }

            return null;
        }

        /// <summary>Adds months the way SQLite does: the day is kept, and a day past the end of the month overflows into the next.</summary>
        private static DateTime AddMonthsSqlite(DateTime time, int months)
        {
            var first = new DateTime(time.Year, time.Month, 1).AddMonths(months);
            return first.AddDays(time.Day - 1).Add(time.TimeOfDay);
        }
    }

    // ---- strftime ----

    private static string? StrFTime(string format, Moment moment)
    {
        var t = moment.Time;
        var sb = new StringBuilder();
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%' || i + 1 >= format.Length)
            {
                sb.Append(format[i]);
                continue;
            }

            var c = format[++i];
            sb.Append(c switch
            {
                'd' => t.Day.ToString("00", CultureInfo.InvariantCulture),
                'e' => t.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2),
                'f' => t.ToString("ss.fff", CultureInfo.InvariantCulture),
                'F' => t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                'H' => t.Hour.ToString("00", CultureInfo.InvariantCulture),
                'k' => t.Hour.ToString(CultureInfo.InvariantCulture).PadLeft(2),
                'I' => ((t.Hour + 11) % 12 + 1).ToString("00", CultureInfo.InvariantCulture),
                'l' => ((t.Hour + 11) % 12 + 1).ToString(CultureInfo.InvariantCulture).PadLeft(2),
                'j' => t.DayOfYear.ToString("000", CultureInfo.InvariantCulture),
                'J' => moment.JulianDay.ToString("0.0########", CultureInfo.InvariantCulture),
                'm' => t.Month.ToString("00", CultureInfo.InvariantCulture),
                'M' => t.Minute.ToString("00", CultureInfo.InvariantCulture),
                'p' => t.Hour < 12 ? "AM" : "PM",
                'P' => t.Hour < 12 ? "am" : "pm",
                'R' => t.ToString("HH:mm", CultureInfo.InvariantCulture),
                's' => ((long)Math.Floor((t - UnixEpoch).TotalSeconds)).ToString(CultureInfo.InvariantCulture),
                'S' => t.Second.ToString("00", CultureInfo.InvariantCulture),
                'T' => t.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                'u' => (t.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)t.DayOfWeek).ToString(CultureInfo.InvariantCulture),
                'w' => ((int)t.DayOfWeek).ToString(CultureInfo.InvariantCulture),
                'U' => ((t.DayOfYear + 6 - (int)t.DayOfWeek) / 7).ToString("00", CultureInfo.InvariantCulture),
                'W' => ((t.DayOfYear + 6 - ((int)t.DayOfWeek + 6) % 7) / 7).ToString("00", CultureInfo.InvariantCulture),
                'V' => ISOWeek.GetWeekOfYear(t).ToString("00", CultureInfo.InvariantCulture),
                'G' => ISOWeek.GetYear(t).ToString("0000", CultureInfo.InvariantCulture),
                'g' => (ISOWeek.GetYear(t) % 100).ToString("00", CultureInfo.InvariantCulture),
                'Y' => t.Year.ToString("0000", CultureInfo.InvariantCulture),
                'C' => (t.Year / 100).ToString("00", CultureInfo.InvariantCulture),
                '%' => "%",
                _ => "%" + c,
            });
        }

        return sb.ToString();
    }
}
