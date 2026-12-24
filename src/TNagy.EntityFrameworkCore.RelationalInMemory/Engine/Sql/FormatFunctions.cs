using System.Globalization;
using System.Text;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Formatting and parsing functions: TO_CHAR, TO_DATE, TO_NUMBER, FORMAT, CONVERT styles, CHOOSE and AT TIME ZONE.</summary>
internal static partial class FormatFunctions
{
    /// <summary>PostgreSQL's age: the calendar difference in years, months, days and time, written as it prints it.</summary>
    private static string Age(object?[] args)
    {
        static DateTime Moment(object value) => value as DateTime? ?? DateTime.Parse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!, System.Globalization.CultureInfo.InvariantCulture);
        var (later, earlier) = args.Length == 2 ? (Moment(args[0]!), Moment(args[1]!)) : (DateTime.UtcNow.Date, Moment(args[0]!));
        var sign = later < earlier ? -1 : 1;
        if (sign < 0)
        {
            (later, earlier) = (earlier, later);
        }

        var months = (later.Year - earlier.Year) * 12 + later.Month - earlier.Month;
        if (earlier.AddMonths(months) > later)
        {
            months--;
        }

        var rest = later - earlier.AddMonths(months);
        var parts = new List<string>();
        void Add(int count, string unit)
        {
            if (count != 0)
            {
                parts.Add($"{sign * count} {unit}{(sign * count == 1 ? "" : "s")}");
            }
        }

        Add(months / 12, "year");
        Add(months % 12, "mon");
        Add(rest.Days, "day");
        var time = new TimeSpan(0, rest.Hours, rest.Minutes, rest.Seconds);
        if (time != TimeSpan.Zero || parts.Count == 0)
        {
            parts.Add((sign < 0 && time != TimeSpan.Zero ? "-" : "") + time.ToString("hh\\:mm\\:ss"));
        }

        return string.Join(' ', parts);
    }

    public static bool TryInvoke(string name, object?[] args, RelationalInMemoryCompatibility dialect, out object? result)
    {
        result = null;
        switch (name.ToUpperInvariant())
        {
            case "TO_CHAR":
                Arity(name, args, 1, 2);
                result = args[0] is null ? null : args.Length == 1 ? ScalarFunctions.S(args[0]) : args[1] is null ? null : ToChar(args[0]!, ScalarFunctions.S(args[1]));
                return true;

            case "TO_DATE" or "TO_TIMESTAMP":
                Arity(name, args, 1, 2);
                if (args[0] is null || args.Length > 1 && args[1] is null)
                {
                    return true;
                }

                result = ParseWithPattern(ScalarFunctions.S(args[0]), args.Length > 1 ? ScalarFunctions.S(args[1]) : null,
                    name.Equals("TO_TIMESTAMP", StringComparison.OrdinalIgnoreCase));
                return true;

            case "TO_NUMBER":
                Arity(name, args, 1, 2);
                if (args[0] is null)
                {
                    return true;
                }

                var text = ScalarFunctions.S(args[0]).Replace(",", "", StringComparison.Ordinal).Replace("$", "", StringComparison.Ordinal).Trim();
                if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    var error = ScalarFunctions.Invalid($"'{ScalarFunctions.S(args[0])}' is not a number.");
                    error.Condition = "conversion";
                    throw error;
                }

                result = number == Math.Floor(number) && number is >= long.MinValue and <= long.MaxValue ? (long)number : (object)(double)number;
                return true;

            // PostgreSQL's format() is printf-like; the .NET-style FORMAT below is SQL Server's.
            case "FORMAT" when dialect is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb:
                Arity(name, args, 1, int.MaxValue);
                result = args[0] is null ? null : PostgreSqlFormat(ScalarFunctions.S(args[0]), args);
                return true;

            case "FORMAT":
                Arity(name, args, 2, 3);
                if (dialect is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb)
                {
                    result = args[0] is null || args[1] is null ? null
                        : Convert.ToDecimal(Evaluator.ToNumber(args[0]!), CultureInfo.InvariantCulture)
                            .ToString("N" + Math.Clamp(Convert.ToInt32(Evaluator.ToNumber(args[1]!), CultureInfo.InvariantCulture), 0, 30), CultureInfo.InvariantCulture);
                }
                else
                {
                    result = args[0] is null || args[1] is null ? null : DotNetFormat(args[0]!, ScalarFunctions.S(args[1]),
                        args.Length > 2 && args[2] is not null ? Culture(ScalarFunctions.S(args[2])) : CultureInfo.GetCultureInfo("en-US"));
                }

                return true;

            case "CONVERT_STYLE":
                Arity(name, args, 3, 3);
                result = args[1] is null ? null : ConvertStyle(ScalarFunctions.S(args[0]), args[1]!, Convert.ToInt32(Evaluator.ToNumber(args[2]!), CultureInfo.InvariantCulture));
                return true;

            case "STUFF":
            {
                if (args.Length != 4 || args[0] is null || args[1] is null || args[2] is null)
                {
                    result = null;
                    return true;
                }

                var stuffed = Convert.ToString(args[0], System.Globalization.CultureInfo.InvariantCulture)!;
                var from = Convert.ToInt32(args[1], System.Globalization.CultureInfo.InvariantCulture);
                var length = Convert.ToInt32(args[2], System.Globalization.CultureInfo.InvariantCulture);
                result = from < 1 || from > stuffed.Length || length < 0
                    ? null
                    : stuffed[..(from - 1)] + Convert.ToString(args[3], System.Globalization.CultureInfo.InvariantCulture)
                        + stuffed[Math.Min(stuffed.Length, from - 1 + length)..];
                return true;
            }

            case "MD5":
                result = args.Length == 1 && args[0] is string source
                    ? Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(source)))
                    : null;
                return true;

            case "ARRAY_LENGTH":
            case "CARDINALITY":
                if (args.Length > 0 && args[0] is string array && ArrayValues.Parse(array) is { } elements)
                {
                    // As in PostgreSQL, the length of an empty array is NULL, and its cardinality is 0.
                    result = elements.Count == 0 && name.Equals("ARRAY_LENGTH", StringComparison.OrdinalIgnoreCase) ? null : (long)elements.Count;
                    return true;
                }

                result = null;
                return args.Length > 0 && args[0] is null;

            case "ENCODE":
                result = args.Length == 2 && args[0] is byte[] bytes
                    ? Convert.ToString(args[1], System.Globalization.CultureInfo.InvariantCulture)!.ToLowerInvariant() switch
                    {
                        "hex" => Convert.ToHexStringLower(bytes),
                        "base64" => Convert.ToBase64String(bytes),
                        var other => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Encoding '{other}' is not supported."),
                    }
                    : null;
                return true;

            case "PATINDEX":
            {
                if (args.Length != 2 || args[0] is null || args[1] is null)
                {
                    result = null;
                    return args.Length == 2;
                }

                var pattern = Convert.ToString(args[0], System.Globalization.CultureInfo.InvariantCulture)!;
                var searched = Convert.ToString(args[1], System.Globalization.CultureInfo.InvariantCulture)!;
                var expression = System.Text.RegularExpressions.Regex.Escape(pattern.Trim('%')).Replace("_", ".", StringComparison.Ordinal).Replace("%", ".*", StringComparison.Ordinal);
                expression = (pattern.StartsWith('%') ? string.Empty : "^") + expression + (pattern.EndsWith('%') ? string.Empty : "$");
                var match = System.Text.RegularExpressions.Regex.Match(searched, expression, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                result = match.Success ? (long)match.Index + 1 : 0L;
                return true;
            }

            case "ADD_MONTHS":
                result = args.Length == 2 && args[0] is string start && args[1] is not null
                    ? ScalarFunctions.ParseTimestamp(start, out _)
                        .AddMonths(Convert.ToInt32(args[1], System.Globalization.CultureInfo.InvariantCulture))
                        .ToString(start.Length <= 10 ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                    : null;
                return args.Length == 2;

            case "TO_TSVECTOR" or "TO_TSQUERY" or "PLAINTO_TSQUERY" or "PHRASETO_TSQUERY" or "WEBSEARCH_TO_TSQUERY" or "TS_MATCH" or "TS_RANK"
                or "CONTAINS" or "FREETEXT" or "MATCH_NATURAL" or "MATCH_BOOLEAN":
                return TextSearch.TryInvoke(name.ToUpperInvariant(), args, out result);

            case "AGE" when args.Length is 1 or 2:
                result = args.Any(a => a is null) ? null : Age(args);
                return true;

            case "CHOOSE":
                if (args.Length < 2)
                {
                    throw ScalarFunctions.Invalid("CHOOSE needs an index and at least one value.");
                }

                var index = args[0] is null ? 0 : Convert.ToInt32(Evaluator.ToNumber(args[0]!), CultureInfo.InvariantCulture);
                result = index >= 1 && index < args.Length ? args[index] : null;
                return true;

            case "AT_TIME_ZONE":
                Arity(name, args, 2, 2);
                result = args[0] is null || args[1] is null ? null : AtTimeZone(args[0]!, ScalarFunctions.S(args[1]));
                return true;

            default:
                return SpatialFunctions.TryInvoke(name, args, out result);
        }
    }

    private static void Arity(string name, object?[] args, int min, int max)
    {
        if (args.Length < min || args.Length > max)
        {
            throw ScalarFunctions.Invalid($"Wrong number of arguments to {name}.");
        }
    }

    private static CultureInfo Culture(string name)
    {
        try
        {
            return CultureInfo.GetCultureInfo(name);
        }
        catch (CultureNotFoundException)
        {
            throw ScalarFunctions.Invalid($"Unknown culture '{name}'.");
        }
    }

    private static string DotNetFormat(object value, string format, CultureInfo culture)
    {
        try
        {
            if (value is long integer)
            {
                return integer.ToString(format, culture);
            }

            if (value is double real)
            {
                return ((decimal)real).ToString(format, culture);
            }

            var text = ScalarFunctions.S(value);
            return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number.ToString(format, culture)
                : ScalarFunctions.ParseTimestamp(value, out _).ToString(format, culture);
        }
        catch (FormatException)
        {
            throw ScalarFunctions.Invalid($"Invalid format '{format}'.");
        }
    }

    /// <summary>The CONVERT styles of SQL Server that change the written date: the common ones; others give the ISO form.</summary>
    private static object ConvertStyle(string type, object value, int style)
    {
        var baseName = StoreTypes.BaseName(type).ToUpperInvariant();
        if (baseName is not ("CHAR" or "VARCHAR" or "NCHAR" or "NVARCHAR"))
        {
            return value;
        }

        var date = ScalarFunctions.ParseTimestamp(value, out var dateOnly);
        var format = style switch
        {
            101 => "MM/dd/yyyy",
            103 => "dd/MM/yyyy",
            104 => "dd.MM.yyyy",
            105 => "dd-MM-yyyy",
            108 => "HH:mm:ss",
            112 => "yyyyMMdd",
            120 => "yyyy-MM-dd HH:mm:ss",
            121 => "yyyy-MM-dd HH:mm:ss.fff",
            126 => "yyyy-MM-ddTHH:mm:ss.fff",
            23 => "yyyy-MM-dd",
            _ => dateOnly ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss",
        };
        var written = date.ToString(format, CultureInfo.InvariantCulture);
        var args = StoreTypes.Arguments(type);
        return args.Count > 0 && written.Length > args[0] ? written[..args[0]] : written;
    }

    /// <summary>PostgreSQL/Oracle TO_CHAR for dates (YYYY, MM, DD, HH24, MI, SS, MONTH, MON, DAY, DY) and numbers (9, 0, ',', '.', FM).</summary>
    private static string ToChar(object value, string pattern)
    {
        var isNumber = value is long or double || (value is string s && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
        if (isNumber)
        {
            var number = Convert.ToDecimal(Evaluator.ToNumber(value), CultureInfo.InvariantCulture);
            var fill = pattern.StartsWith("FM", StringComparison.OrdinalIgnoreCase);
            var body = (fill ? pattern[2..] : pattern).Replace('9', '#').Replace('D', '.').Replace('G', ',');
            var point = body.IndexOf('.', StringComparison.Ordinal);
            var whole = point < 0 ? body : body[..point];
            var fraction = point < 0 ? string.Empty : body[(point + 1)..];
            var wholeFormat = whole.Length > 0 && whole.EndsWith('#') ? whole[..^1] + "0" : whole;
            var fractionFormat = fill ? fraction : fraction.Replace('#', '0');
            var format = wholeFormat + (point < 0 ? string.Empty : "." + fractionFormat);
            var written = number.ToString(format, CultureInfo.InvariantCulture);
            if (fill)
            {
                return point >= 0 && !written.Contains('.', StringComparison.Ordinal) ? written + "." : written;
            }

            return written.PadLeft(pattern.Length + 1);
        }

        var date = ScalarFunctions.ParseTimestamp(value, out _);
        var result = new StringBuilder();
        for (var i = 0; i < pattern.Length;)
        {
            var rest = pattern[i..];
            (string Token, Func<string> Write)[] tokens =
            [
                ("YYYY", () => date.ToString("yyyy", CultureInfo.InvariantCulture)),
                ("YY", () => date.ToString("yy", CultureInfo.InvariantCulture)),
                ("MONTH", () => date.ToString("MMMM", CultureInfo.InvariantCulture).ToUpperInvariant().PadRight(9)),
                ("Month", () => date.ToString("MMMM", CultureInfo.InvariantCulture).PadRight(9)),
                ("MON", () => date.ToString("MMM", CultureInfo.InvariantCulture).ToUpperInvariant()),
                ("Mon", () => date.ToString("MMM", CultureInfo.InvariantCulture)),
                ("MM", () => date.ToString("MM", CultureInfo.InvariantCulture)),
                ("DDD", () => date.DayOfYear.ToString("000", CultureInfo.InvariantCulture)),
                ("DAY", () => date.ToString("dddd", CultureInfo.InvariantCulture).ToUpperInvariant().PadRight(9)),
                ("Day", () => date.ToString("dddd", CultureInfo.InvariantCulture).PadRight(9)),
                ("DD", () => date.ToString("dd", CultureInfo.InvariantCulture)),
                ("DY", () => date.ToString("ddd", CultureInfo.InvariantCulture).ToUpperInvariant()),
                ("HH24", () => date.ToString("HH", CultureInfo.InvariantCulture)),
                ("HH12", () => date.ToString("hh", CultureInfo.InvariantCulture)),
                ("HH", () => date.ToString("hh", CultureInfo.InvariantCulture)),
                ("MI", () => date.ToString("mm", CultureInfo.InvariantCulture)),
                ("SS", () => date.ToString("ss", CultureInfo.InvariantCulture)),
                ("MS", () => date.ToString("fff", CultureInfo.InvariantCulture)),
                ("US", () => date.ToString("ffffff", CultureInfo.InvariantCulture)),
                ("AM", () => date.Hour < 12 ? "AM" : "PM"),
                ("PM", () => date.Hour < 12 ? "AM" : "PM"),
                ("Q", () => ((date.Month + 2) / 3).ToString(CultureInfo.InvariantCulture)),
            ];
            var match = tokens.FirstOrDefault(t => rest.StartsWith(t.Token, t.Token is "MONTH" or "Month" or "MON" or "Mon" or "DAY" or "Day" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
            if (match.Token is null)
            {
                result.Append(pattern[i]);
                i++;
            }
            else
            {
                result.Append(match.Write());
                i += match.Token.Length;
            }
        }

        return result.ToString();
    }

    private static string ParseWithPattern(string text, string? pattern, bool withTime)
    {
        DateTime parsed;
        if (pattern is null)
        {
            parsed = ScalarFunctions.ParseTimestamp(text, out _);
        }
        else
        {
            var format = pattern.Replace("YYYY", "yyyy", StringComparison.OrdinalIgnoreCase)
                .Replace("HH24", "HH", StringComparison.OrdinalIgnoreCase)
                .Replace("MI", "mm", StringComparison.OrdinalIgnoreCase)
                .Replace("MON", "MMM", StringComparison.OrdinalIgnoreCase)
                .Replace("DD", "dd", StringComparison.OrdinalIgnoreCase)
                .Replace("SS", "ss", StringComparison.OrdinalIgnoreCase);
            if (!DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                throw ScalarFunctions.Invalid($"'{text}' does not match the format '{pattern}'.");
            }
        }

        return parsed.ToString(withTime || parsed.TimeOfDay != TimeSpan.Zero ? "yyyy-MM-dd HH:mm:ss.fffffff" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>The wall-clock time in the zone of a UTC timestamp.</summary>
    private static string AtTimeZone(object value, string zone)
    {
        var utc = DateTime.SpecifyKind(ScalarFunctions.ParseTimestamp(value, out _), DateTimeKind.Utc);
        TimeZoneInfo info;
        try
        {
            info = TimeZoneInfo.FindSystemTimeZoneById(zone);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw ScalarFunctions.Invalid($"Unknown time zone '{zone}'.");
        }

        return TimeZoneInfo.ConvertTimeFromUtc(utc, info).ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
    }
}
