using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>SQL Server's functions.</summary>
internal static partial class BuiltinFunctions
{
    private static long _sequentialGuid;

    private static void RegisterSqlServer(Dictionary<string, List<Entry>> f)
    {
        // ---- dates and times ----
        // The storage size in bytes. The engine does not track varchar against nvarchar, so a text counts its UTF-8 bytes.
        Add(f, "DATALENGTH", In.Ms, 1, 1, a => a[0] is byte[] bytes ? (long)bytes.Length : (long)System.Text.Encoding.UTF8.GetByteCount(S(a[0])));
        Add(f, "DATENAME", In.Ms, 2, 2, a => DateName(S(a[0]), a[1]!));
        Add(f, "DATETRUNC", In.Ms, 2, 2, a => Like(a[1], TruncateTo(S(a[0]), Time(a[1]))));
        Add(f, "DATE_BUCKET", In.Ms, 3, 4, a => Like(a[2], Bucket(S(a[0]), L(a[1]), Time(a[2]), a.Length > 3 ? Time(a[3]) : new DateTime(1900, 1, 1))));
        Add(f, "PARSE", In.Ms, 2, 3, a => Parse(S(a[0]), S(a[1]), a.Length > 2 ? S(a[2]) : "en-US") ?? throw Invalid($"Error converting '{S(a[0])}' to {S(a[1])}."));
        Add(f, "TRY_PARSE", In.Ms, 2, 3, a => Parse(S(a[0]), S(a[1]), a.Length > 2 ? S(a[2]) : "en-US"));
        Add(f, "DATETIMEFROMPARTS", In.Ms, 7, 7, a => Stamp(new DateTime(I(a[0]), I(a[1]), I(a[2]), I(a[3]), I(a[4]), I(a[5]), I(a[6]))));
        Add(f, "SMALLDATETIMEFROMPARTS", In.Ms, 5, 5, a => Stamp(new DateTime(I(a[0]), I(a[1]), I(a[2]), I(a[3]), I(a[4]), 0)));
        Add(f, "DATETIME2FROMPARTS", In.Ms, 8, 8, a => Stamp(new DateTime(I(a[0]), I(a[1]), I(a[2]), I(a[3]), I(a[4]), I(a[5])).AddTicks(FractionTicks(L(a[6]), L(a[7])))));
        Add(f, "TIMEFROMPARTS", In.Ms, 5, 5, a => new TimeSpan(Ticks(I(a[0]), I(a[1]), I(a[2])) + FractionTicks(L(a[3]), L(a[4]))).ToString(@"hh\:mm\:ss\.fffffff", CultureInfo.InvariantCulture));
        Add(f, "DATETIMEOFFSETFROMPARTS", In.Ms, 10, 10, a => Offset(new DateTimeOffset(
            new DateTime(I(a[0]), I(a[1]), I(a[2]), I(a[3]), I(a[4]), I(a[5])).AddTicks(FractionTicks(L(a[6]), L(a[9]))),
            new TimeSpan(I(a[7]), I(a[8]), 0))));
        Add(f, "SYSDATETIMEOFFSET", In.Ms, 0, 0, _ => Offset(DialectScope.Clock.GetUtcNow()));
        Add(f, "SWITCHOFFSET", In.Ms, 2, 2, a => Offset(DateTimeOffsetOf(a[0]).ToOffset(OffsetOf(a[1]))));
        Add(f, "TODATETIMEOFFSET", In.Ms, 2, 2, a => Offset(new DateTimeOffset(Time(a[0]), OffsetOf(a[1]))));
        Add(f, "ISDATE", In.Ms, 1, 1, a => Bool(a[0] is string text && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year >= 1753), strict: false);
        Add(f, "YEAR", In.Ms | In.My, 1, 1, a => (long)Time(a[0]).Year);
        Add(f, "MONTH", In.Ms | In.My, 1, 1, a => (long)Time(a[0]).Month);
        Add(f, "DAY", In.Ms | In.My, 1, 1, a => (long)Time(a[0]).Day);

        // ---- strings ----
        Add(f, "QUOTENAME", In.Ms, 1, 2, a => QuoteName(S(a[0]), a.Length > 1 ? S(a[1]) : "["));
        Add(f, "REPLICATE", In.Ms, 2, 2, a => L(a[1]) is var n && n < 0 ? null
            : n * S(a[0]).Length > 1_000_000 ? throw Invalid("REPLICATE result is too long.") : string.Concat(Enumerable.Repeat(S(a[0]), (int)n)));
        Add(f, "STR", In.Ms, 1, 3, a => Str(D(a[0]), a.Length > 1 ? I(a[1]) : 10, a.Length > 2 ? I(a[2]) : 0));
        Add(f, "SOUNDEX", In.Ms | In.Ora, 1, 1, a => Soundex(S(a[0])));
        Add(f, "DIFFERENCE", In.Ms, 2, 2, a => (long)Soundex(S(a[0])).Zip(Soundex(S(a[1]))).Count(p => p.First == p.Second));
        Add(f, "UNICODE", In.Ms, 1, 1, a => S(a[0]) is { Length: > 0 } text ? (long)char.ConvertToUtf32(text, 0) : null);
        Add(f, "NCHAR", In.Ms, 1, 1, a => L(a[0]) is >= 0 and <= 0xFFFF and var code && (code < 0xD800 || code > 0xDFFF) ? ((char)code).ToString() : null);
        Add(f, "ASCII", In.Ms, 1, 1, a => S(a[0]) is { Length: > 0 } text ? (long)Encoding.UTF8.GetBytes(text)[0] : null);
        Add(f, "CHAR", In.Ms | In.My, 1, 1, a => L(a[0]) is >= 0 and <= 127 and var code ? ((char)code).ToString() : null);
        Add(f, "TRANSLATE", In.Ms, 3, 3, a => S(a[1]).Length == S(a[2]).Length
            ? Translate(S(a[0]), S(a[1]), S(a[2]))
            : throw Invalid("The second and third arguments of TRANSLATE must have the same length."));
        Add(f, "STRING_ESCAPE", In.Ms, 2, 2, a => S(a[1]).Equals("json", StringComparison.OrdinalIgnoreCase)
            ? JsonEscape(S(a[0]))
            : throw Invalid("STRING_ESCAPE supports the type 'json' only."));
        Add(f, "JSON_PATH_EXISTS", In.Ms, 2, 2, a => Bool(JsonPathAll(a[0], S(a[1])).Count > 0));
        Add(f, "ISNUMERIC", In.Ms, 1, 1, a => Bool(a[0] is long or double
            || a[0] is string text && decimal.TryParse(text.Trim().TrimStart('$', '\u00a3', '\u20ac', '\u00a5'),
                NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out _)), strict: false);

        // ---- identifiers, hashes and compression ----
        // Increasing, as the sequential GUIDs of a column default are.
        Add(f, "NEWSEQUENTIALID", In.Ms, 0, 0, _ => SequentialGuid());
        // A string is hashed and compressed as its UTF-8 bytes, as a varchar is; an nvarchar in SQL Server is UTF-16.
        Add(f, "HASHBYTES", In.Ms, 2, 2, a => S(a[0]).ToUpperInvariant() switch
        {
            "MD5" => MD5.HashData(Bytes(a[1])),
            "SHA" or "SHA1" => SHA1.HashData(Bytes(a[1])),
            "SHA2_256" => SHA256.HashData(Bytes(a[1])),
            "SHA2_512" => SHA512.HashData(Bytes(a[1])),
            _ => null,
        });
        // The values are stable within this engine but are not SQL Server's, except that one integer is its own checksum.
        Add(f, "BINARY_CHECKSUM", In.Ms, 1, int.MaxValue, a => Checksum(a, ignoreCase: false), strict: false);
        Add(f, "CHECKSUM", In.Ms, 1, int.MaxValue, a => Checksum(a, ignoreCase: true), strict: false);
        Add(f, "COMPRESS", In.Ms, 1, 1, a =>
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(Bytes(a[0]));
            }

            return output.ToArray();
        });
        Add(f, "DECOMPRESS", In.Ms, 1, 1, a =>
        {
            using var gzip = new GZipStream(new MemoryStream(a[0] as byte[] ?? throw Invalid("DECOMPRESS takes a varbinary value.")), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            for (int read; (read = gzip.Read(buffer)) > 0;)
            {
                if (output.Length + read > 100_000_000)
                {
                    throw Invalid("The decompressed value is too large.");
                }

                output.Write(buffer, 0, read);
            }

            return output.ToArray();
        });

        // ---- the server ----
        Add(f, "HOST_NAME", In.Ms, 0, 0, _ => Environment.MachineName);
        Add(f, "APP_NAME", In.Ms, 0, 0, _ => "TNagy.EntityFrameworkCore.RelationalInMemory");
        Add(f, "SERVERPROPERTY", In.Ms, 1, 1, a => S(a[0]).ToUpperInvariant() switch
        {
            "PRODUCTVERSION" => "16.0.1000.6",
            "PRODUCTMAJORVERSION" => "16",
            "PRODUCTLEVEL" => "RTM",
            "EDITION" => "Developer Edition (64-bit)",
            "ENGINEEDITION" => 3L,
            "SERVERNAME" or "MACHINENAME" => Environment.MachineName,
            "COLLATION" => "SQL_Latin1_General_CP1_CI_AS",
            _ => (object?)null,
        });
    }

    private static DateTime TruncateTo(string part, DateTime value)
    {
        if (part.Trim().ToLowerInvariant() is "iso_week" or "isowk" or "isoww")
        {
            return value.Date.AddDays(-(((int)value.DayOfWeek + 6) % 7));
        }

        return ScalarFunctions.DatePart(part) switch
        {
            "year" => new DateTime(value.Year, 1, 1),
            "quarter" => new DateTime(value.Year, (value.Month - 1) / 3 * 3 + 1, 1),
            "month" => new DateTime(value.Year, value.Month, 1),
            "dayofyear" or "day" => value.Date,
            // SQL Server's default DATEFIRST is Sunday.
            "week" => value.Date.AddDays(-(int)value.DayOfWeek),
            "hour" => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerHour),
            "minute" => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMinute),
            "second" => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond),
            "millisecond" => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond),
            "microsecond" => new DateTime(value.Ticks - value.Ticks % 10),
            var other => throw Invalid($"Date part '{other}' cannot be truncated."),
        };
    }

    private static DateTime Bucket(string part, long width, DateTime value, DateTime origin)
    {
        if (width <= 0)
        {
            throw Invalid("The bucket width must be a positive number.");
        }

        var unit = ScalarFunctions.DatePart(part);
        var months = unit switch { "year" => 12, "quarter" => 3, "month" => 1, _ => 0 };
        if (months > 0)
        {
            var step = checked((int)(months * width));
            var count = (value.Year - origin.Year) * 12 + value.Month - origin.Month;
            var buckets = (int)Math.Floor(count / (double)step);
            var start = origin.AddMonths(buckets * step);
            return start > value ? origin.AddMonths((buckets - 1) * step) : start;
        }

        var ticks = checked(width * unit switch
        {
            "week" => 7 * TimeSpan.TicksPerDay,
            "day" => TimeSpan.TicksPerDay,
            "hour" => TimeSpan.TicksPerHour,
            "minute" => TimeSpan.TicksPerMinute,
            "second" => TimeSpan.TicksPerSecond,
            "millisecond" => TimeSpan.TicksPerMillisecond,
            _ => throw Invalid($"Date part '{part}' cannot be bucketed."),
        });
        var offset = (value - origin).Ticks % ticks;
        return value.AddTicks(-(offset < 0 ? offset + ticks : offset));
    }

    private static string DateName(string part, object value)
    {
        var date = Time(value);
        var name = part.Trim().ToLowerInvariant();
        if (name is "iso_week" or "isowk" or "isoww")
        {
            return ISOWeek.GetWeekOfYear(date).ToString(CultureInfo.InvariantCulture);
        }

        var canonical = ScalarFunctions.DatePart(name);
        return canonical switch
        {
            "month" => date.ToString("MMMM", CultureInfo.InvariantCulture),
            "weekday" or "dow" => date.DayOfWeek.ToString(),
            // Weeks start on Sunday and week 1 holds January 1.
            "week" => CultureInfo.InvariantCulture.Calendar.GetWeekOfYear(date, CalendarWeekRule.FirstDay, DayOfWeek.Sunday).ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(ScalarFunctions.DatePartOf(canonical, date), CultureInfo.InvariantCulture)!,
        };
    }

    private static object? Parse(string text, string type, string cultureName)
    {
        CultureInfo culture;
        try
        {
            culture = CultureInfo.GetCultureInfo(cultureName);
        }
        catch (CultureNotFoundException)
        {
            throw Invalid($"Unknown culture '{cultureName}'.");
        }

        var name = type.ToUpperInvariant().Split('(')[0].Trim();
        if (name.EndsWith("INT", StringComparison.Ordinal))
        {
            var (low, high) = name switch
            {
                "TINYINT" => (0L, 255L),
                "SMALLINT" => (short.MinValue, short.MaxValue),
                "INT" => (int.MinValue, int.MaxValue),
                _ => (long.MinValue, long.MaxValue),
            };
            return long.TryParse(text, NumberStyles.Integer | NumberStyles.AllowThousands, culture, out var whole) && whole >= low && whole <= high ? whole : null;
        }

        if (name is "DECIMAL" or "NUMERIC" or "FLOAT" or "REAL" or "MONEY" or "SMALLMONEY")
        {
            var styles = name is "MONEY" or "SMALLMONEY" ? NumberStyles.Currency : NumberStyles.Number | NumberStyles.AllowExponent;
            return double.TryParse(text, styles, culture, out var number) ? number : null;
        }

        if (name is "DATE" or "TIME" or "DATETIME" or "DATETIME2" or "SMALLDATETIME" or "DATETIMEOFFSET")
        {
            if (name == "DATETIMEOFFSET")
            {
                return DateTimeOffset.TryParse(text, culture, DateTimeStyles.AssumeUniversal, out var offset) ? Offset(offset) : null;
            }

            if (!DateTime.TryParse(text, culture, DateTimeStyles.AllowWhiteSpaces, out var date))
            {
                return null;
            }

            return name == "DATE" ? Date(date) : name == "TIME" ? date.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture) : Stamp(date);
        }

        throw Invalid($"PARSE cannot convert to {type}; it reads numbers, dates and times.");
    }

    private static long FractionTicks(long fraction, long precision)
    {
        if (precision is < 0 or > 7 || fraction < 0 || fraction >= (long)Math.Pow(10, precision))
        {
            throw Invalid("The fraction does not fit the precision.");
        }

        return fraction * (long)Math.Pow(10, 7 - precision);
    }

    private static string Offset(DateTimeOffset value) => value.ToString("yyyy-MM-dd HH:mm:ss.fffffff zzz", CultureInfo.InvariantCulture);

    private static DateTimeOffset DateTimeOffsetOf(object? value) =>
        DateTimeOffset.TryParse(S(value), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result)
            ? result
            : throw Invalid($"'{S(value)}' is not a datetimeoffset.");

    private static TimeSpan OffsetOf(object? value)
    {
        if (value is long or double)
        {
            return TimeSpan.FromMinutes(L(value));
        }

        var text = S(value).Trim();
        return TimeSpan.TryParseExact(text.TrimStart('+', '-'), @"hh\:mm", CultureInfo.InvariantCulture, out var span) && span <= TimeSpan.FromHours(14)
            ? text.StartsWith('-') ? -span : span
            : throw Invalid($"'{text}' is not a time zone offset.");
    }

    private static string? QuoteName(string name, string quote)
    {
        var (open, close) = quote switch
        {
            "[" or "]" => ('[', ']'),
            "'" => ('\'', '\''),
            "\"" => ('"', '"'),
            "(" or ")" => ('(', ')'),
            "<" or ">" => ('<', '>'),
            "{" or "}" => ('{', '}'),
            "`" => ('`', '`'),
            _ => ('\0', '\0'),
        };
        return open == '\0' || name.Length > 128 ? null : open + name.Replace(close.ToString(), new string(close, 2), StringComparison.Ordinal) + close;
    }

    private static string? Str(double value, int length, int decimals)
    {
        if (length is <= 0 or > 8000 || decimals < 0)
        {
            return null;
        }

        for (var digits = Math.Min(decimals, 16); digits >= 0; digits--)
        {
            var text = Math.Round((decimal)value, digits, MidpointRounding.AwayFromZero).ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            if (text.Length <= length)
            {
                return text.PadLeft(length);
            }
        }

        return new string('*', length);
    }

    /// <summary>American Soundex, as SQL Server and Oracle compute it: H and W do not separate two letters of the same code.</summary>
    private static string Soundex(string text)
    {
        var letters = text.ToUpperInvariant().SkipWhile(c => !char.IsAsciiLetter(c)).TakeWhile(char.IsAsciiLetter).ToArray();
        if (letters.Length == 0)
        {
            return "0000";
        }

        var result = new StringBuilder().Append(letters[0]);
        var previous = SoundexCode(letters[0]);
        foreach (var c in letters.Skip(1))
        {
            var code = SoundexCode(c);
            if (code != '0' && code != previous)
            {
                result.Append(code);
            }

            if (c is not ('H' or 'W'))
            {
                previous = code;
            }
        }

        return result.ToString().PadRight(4, '0')[..4];
    }

    private static char SoundexCode(char c) => c switch
    {
        'B' or 'F' or 'P' or 'V' => '1',
        'C' or 'G' or 'J' or 'K' or 'Q' or 'S' or 'X' or 'Z' => '2',
        'D' or 'T' => '3',
        'L' => '4',
        'M' or 'N' => '5',
        'R' => '6',
        _ => '0',
    };

    private static string JsonEscape(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            result.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '/' => "\\/",
                '\b' => "\\b",
                '\f' => "\\f",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                < ' ' => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
                _ => c.ToString(),
            });
        }

        return result.ToString();
    }

    private static string SequentialGuid()
    {
        var floor = DialectScope.Clock.GetUtcNow().UtcTicks;
        long previous, next;
        do
        {
            previous = Interlocked.Read(ref _sequentialGuid);
            next = Math.Max(previous + 1, floor);
        }
        while (Interlocked.CompareExchange(ref _sequentialGuid, next, previous) != previous);

        var hex = next.ToString("x16", CultureInfo.InvariantCulture) + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private static long Checksum(object?[] args, bool ignoreCase)
    {
        if (args is [long single] && single is >= int.MinValue and <= int.MaxValue)
        {
            return single;
        }

        var hash = 0u;
        foreach (var arg in args)
        {
            var text = arg is string s && ignoreCase ? s.TrimEnd(' ').ToUpperInvariant() : S(arg);
            foreach (var b in arg is byte[] raw ? raw : Encoding.UTF8.GetBytes(arg is null ? "\0" : text))
            {
                hash = uint.RotateLeft(hash, 4) ^ b;
            }

            hash = uint.RotateLeft(hash, 4);
        }

        return unchecked((int)hash);
    }
}
