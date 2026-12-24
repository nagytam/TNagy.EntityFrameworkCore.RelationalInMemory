using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>MySQL's functions.</summary>
internal static partial class BuiltinFunctions
{
    private static void RegisterMySql(Dictionary<string, List<Entry>> f)
    {
        // ---- choosing and searching; string comparison ignores case, as MySQL's default collation does ----
        Add(f, "IF", In.My, 3, 3, a => SqlValue.Truth(a[0]) == true ? a[1] : a[2], strict: false);
        Add(f, "ELT", In.My, 2, int.MaxValue, a => a[0] is not null && L(a[0]) is var n && n >= 1 && n < a.Length ? a[n] : null, strict: false);
        Add(f, "FIELD", In.My, 2, int.MaxValue, a =>
        {
            for (var i = 1; i < a.Length; i++)
            {
                if (a[0] is not null && a[i] is not null && (a[0] is string || a[i] is string
                    ? string.Equals(S(a[0]), S(a[i]), StringComparison.OrdinalIgnoreCase)
                    : SqlValue.Compare(a[0]!, a[i]!) == 0))
                {
                    return (long)i;
                }
            }

            return 0L;
        }, strict: false);
        Add(f, "FIND_IN_SET", In.My, 2, 2, a => S(a[1]).Length == 0 ? 0L
            : (long)Array.FindIndex(S(a[1]).Split(','), x => x.Equals(S(a[0]), StringComparison.OrdinalIgnoreCase)) + 1);
        Add(f, "SUBSTRING_INDEX", In.My, 3, 3, a => SubstringIndex(S(a[0]), S(a[1]), L(a[2])));
        Add(f, "STRCMP", In.My, 2, 2, a => (long)Math.Sign(string.Compare(S(a[0]), S(a[1]), StringComparison.OrdinalIgnoreCase)));
        Add(f, "LCASE", In.My, 1, 1, a => S(a[0]).ToLowerInvariant());
        Add(f, "UCASE", In.My, 1, 1, a => S(a[0]).ToUpperInvariant());
        Add(f, "MID", In.My, 3, 3, a =>
        {
            var (text, start, count) = (S(a[0]), L(a[1]), L(a[2]));
            var from = start > 0 ? start - 1 : text.Length + start;
            return start == 0 || from < 0 || from >= text.Length || count <= 0 ? string.Empty : text.Substring((int)from, (int)Math.Min(count, text.Length - from));
        });
        Add(f, "ORD", In.My, 1, 1, a => S(a[0]) is { Length: > 0 } text
            ? Encoding.UTF8.GetBytes(char.ConvertFromUtf32(char.ConvertToUtf32(text, 0))).Aggregate(0L, (n, b) => n * 256 + b)
            : 0L);
        Add(f, "SOUNDEX", In.My, 1, 1, a => MySqlSoundex(S(a[0])));

        // ---- numbers, bases and hashes ----
        Add(f, "HEX", In.My, 1, 1, a => a[0] is long or double
            ? unchecked((ulong)(long)Math.Round(D(a[0]), MidpointRounding.AwayFromZero)).ToString("X", CultureInfo.InvariantCulture)
            : Convert.ToHexString(Bytes(a[0])));
        Add(f, "UNHEX", In.My, 1, 1, a => S(a[0]) is var text && text.All(char.IsAsciiHexDigit)
            ? Convert.FromHexString(text.Length % 2 == 0 ? text : "0" + text)
            : null);
        Add(f, "BIN", In.My, 1, 1, a => Convert.ToString(L(a[0]), 2));
        Add(f, "OCT", In.My, 1, 1, a => Convert.ToString(L(a[0]), 8));
        Add(f, "CONV", In.My, 3, 3, a => Conv(S(a[0]), L(a[1]), L(a[2])));
        Add(f, "BIT_COUNT", In.My, 1, 1, a => (long)ulong.PopCount(unchecked((ulong)L(a[0]))));
        Add(f, "SHA1 SHA", In.My, 1, 1, a => Convert.ToHexStringLower(SHA1.HashData(Bytes(a[0]))));
        Add(f, "SHA2", In.My, 2, 2, a => L(a[1]) switch
        {
            0 or 256 => Convert.ToHexStringLower(SHA256.HashData(Bytes(a[0]))),
            384 => Convert.ToHexStringLower(SHA384.HashData(Bytes(a[0]))),
            512 => Convert.ToHexStringLower(SHA512.HashData(Bytes(a[0]))),
            _ => null,
        });
        Add(f, "CRC32", In.My, 1, 1, a => (long)Crc32(Bytes(a[0])));
        Add(f, "INET_ATON", In.My, 1, 1, a => InetAton(S(a[0])));
        Add(f, "INET_NTOA", In.My, 1, 1, a => L(a[0]) is >= 0 and <= uint.MaxValue and var n
            ? $"{n >> 24}.{n >> 16 & 255}.{n >> 8 & 255}.{n & 255}"
            : null);

        // ---- dates and times, in UTC ----
        Add(f, "DATE_FORMAT", In.My, 2, 2, a => DateFormatted(Time(a[0]), S(a[1])));
        Add(f, "STR_TO_DATE", In.My, 2, 2, a => StrToDate(S(a[0]), S(a[1])));
        Add(f, "UNIX_TIMESTAMP", In.My, 0, 1, a => (long)Math.Max(0, ((a.Length == 0 ? Now : Time(a[0])) - DateTime.UnixEpoch).TotalSeconds));
        Add(f, "FROM_UNIXTIME", In.My, 1, 2, a => D(a[0]) < 0 ? null
            : a.Length > 1 ? DateFormatted(DateTime.UnixEpoch.AddSeconds(D(a[0])), S(a[1]))
            : DateTime.UnixEpoch.AddSeconds(D(a[0])).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        Add(f, "WEEK", In.My, 1, 2, a => (long)Week(Time(a[0]), a.Length > 1 ? I(a[1]) : 0).Week);
        Add(f, "WEEKOFYEAR", In.My, 1, 1, a => (long)ISOWeek.GetWeekOfYear(Time(a[0])));
        Add(f, "YEARWEEK", In.My, 1, 2, a => Week(Time(a[0]), (a.Length > 1 ? I(a[1]) : 0) | 2) is var (year, week) ? year * 100L + week : 0);
        Add(f, "DAYNAME", In.My, 1, 1, a => Time(a[0]).DayOfWeek.ToString());
        Add(f, "MONTHNAME", In.My, 1, 1, a => Time(a[0]).ToString("MMMM", CultureInfo.InvariantCulture));
        Add(f, "DAYOFWEEK", In.My, 1, 1, a => (long)Time(a[0]).DayOfWeek + 1);
        Add(f, "WEEKDAY", In.My, 1, 1, a => (long)(((int)Time(a[0]).DayOfWeek + 6) % 7));
        Add(f, "DAYOFMONTH", In.My, 1, 1, a => (long)Time(a[0]).Day);
        Add(f, "DAYOFYEAR", In.My, 1, 1, a => (long)Time(a[0]).DayOfYear);
        Add(f, "QUARTER", In.My, 1, 1, a => (long)(Time(a[0]).Month - 1) / 3 + 1);
        Add(f, "HOUR", In.My, 1, 1, a => (long)TimeOfDay(a[0]).Hour);
        Add(f, "MINUTE", In.My, 1, 1, a => (long)TimeOfDay(a[0]).Minute);
        Add(f, "SECOND", In.My, 1, 1, a => (long)TimeOfDay(a[0]).Second);
        Add(f, "LAST_DAY", In.My, 1, 1, a => Date(LastDay(Time(a[0]))));
        Add(f, "MAKEDATE", In.My, 2, 2, a => L(a[1]) <= 0 ? null : Date(new DateTime(I(a[0]), 1, 1).AddDays(L(a[1]) - 1)));
        // Day 0 is in year 0, so 0001-01-01 is day 366.
        Add(f, "TO_DAYS", In.My, 1, 1, a => (long)(Time(a[0]).Date - DateTime.MinValue).TotalDays + 366);
        Add(f, "FROM_DAYS", In.My, 1, 1, a => L(a[0]) >= 366 ? Date(DateTime.MinValue.AddDays(L(a[0]) - 366)) : "0000-00-00");

        // ---- the server ----
        Add(f, "VERSION", In.My, 0, 0, _ => "8.4.0");
        Add(f, "SLEEP", In.My, 1, 1, a =>
        {
            var seconds = D(a[0]);
            if (seconds is < 0 or > 300)
            {
                throw Invalid("SLEEP takes 0 to 300 seconds here.");
            }

            Thread.Sleep(TimeSpan.FromSeconds(seconds));
            return 0L;
        });
    }

    private static DateTime TimeOfDay(object? value) =>
        TimeSpan.TryParse(S(value), CultureInfo.InvariantCulture, out var span) && S(value).Contains(':')
            ? DateTime.UnixEpoch + span
            : Time(value);

    private static DateTime LastDay(DateTime value) => new(value.Year, value.Month, DateTime.DaysInMonth(value.Year, value.Month));

    private static string SubstringIndex(string text, string delimiter, long count)
    {
        if (delimiter.Length == 0 || count == 0)
        {
            return string.Empty;
        }

        var parts = text.Split(delimiter);
        if (Math.Abs(count) >= parts.Length)
        {
            return text;
        }

        return string.Join(delimiter, count > 0 ? parts.Take((int)count) : parts.TakeLast((int)-count));
    }

    /// <summary>MySQL's SOUNDEX: not cut to four characters, and vowels, H and W are dropped before equal codes are merged.</summary>
    private static string MySqlSoundex(string text)
    {
        var letters = text.ToUpperInvariant().Where(char.IsLetter).ToArray();
        if (letters.Length == 0)
        {
            return string.Empty;
        }

        var result = new StringBuilder().Append(letters[0]);
        var previous = SoundexCode(letters[0]);
        foreach (var c in letters.Skip(1))
        {
            var code = SoundexCode(c);
            if (code != '0' && code != previous)
            {
                result.Append(code);
                previous = code;
            }
        }

        return result.ToString().PadRight(4, '0');
    }

    private static string? Conv(string text, long fromBase, long toBase)
    {
        const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var (from, to) = (Math.Abs(fromBase), Math.Abs(toBase));
        if (from is < 2 or > 36 || to is < 2 or > 36)
        {
            return null;
        }

        var s = text.Trim().ToUpperInvariant();
        var negative = s.StartsWith('-');
        ulong value = 0;
        foreach (var c in s.TrimStart('-', '+'))
        {
            var digit = digits.IndexOf(c);
            if (digit < 0 || digit >= from)
            {
                break;
            }

            value = checked(value * (ulong)from + (ulong)digit);
        }

        if (negative)
        {
            value = unchecked(0 - value);
        }

        var signed = toBase < 0 && unchecked((long)value) < 0;
        if (signed)
        {
            value = unchecked(0 - value);
        }

        var result = new StringBuilder();
        do
        {
            result.Insert(0, digits[(int)(value % (ulong)to)]);
            value /= (ulong)to;
        }
        while (value > 0);
        return (signed ? "-" : string.Empty) + result;
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc >> 1) ^ (0xEDB88320 & (0u - (crc & 1)));
            }
        }

        return ~crc;
    }

    /// <summary>The number of an IPv4 address. A short form gives its last part to the lowest byte: 127.1 is 127.0.0.1.</summary>
    private static object? InetAton(string address)
    {
        var parts = address.Split('.');
        if (parts.Length > 4 || !parts.All(p => byte.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            return null;
        }

        var bytes = parts.Select(p => (long)byte.Parse(p, CultureInfo.InvariantCulture)).ToList();
        var high = bytes.Take(bytes.Count - 1).Select((b, i) => b << (24 - 8 * i)).Sum();
        return high + bytes[^1];
    }

    /// <summary>MySQL's calc_week: the year and number of the week, by the mode 0 to 7. Bit 2 makes January's first days count to the year before.</summary>
    private static (int Year, int Week) Week(DateTime date, int mode)
    {
        mode &= 7;
        var mondayFirst = (mode & 1) != 0;
        var weekYear = (mode & 2) != 0;
        var firstWeekday = mondayFirst ? (mode & 4) != 0 : (mode & 4) == 0;
        var year = date.Year;
        var first = new DateTime(year, 1, 1);
        int Weekday(DateTime d) => mondayFirst ? ((int)d.DayOfWeek + 6) % 7 : (int)d.DayOfWeek;
        var weekday = Weekday(first);
        var dayOfYear = date.DayOfYear - 1;
        if (date.Month == 1 && date.Day <= 7 - weekday)
        {
            if (!weekYear && (firstWeekday ? weekday != 0 : weekday >= 4))
            {
                return (year, 0);
            }

            weekYear = true;
            year--;
            var length = DateTime.IsLeapYear(year) ? 366 : 365;
            dayOfYear += length;
            weekday = (weekday + 53 * 7 - length) % 7;
        }

        var days = (firstWeekday ? weekday != 0 : weekday >= 4) ? dayOfYear - (7 - weekday) : dayOfYear + weekday;
        if (weekYear && days >= 52 * 7)
        {
            weekday = (weekday + (DateTime.IsLeapYear(year) ? 366 : 365)) % 7;
            if (firstWeekday ? weekday == 0 : weekday < 4)
            {
                return (year + 1, 1);
            }
        }

        return (year, days / 7 + 1);
    }

    private static string DateFormatted(DateTime d, string format)
    {
        var culture = CultureInfo.InvariantCulture;
        var result = new StringBuilder();
        var hour12 = (d.Hour + 11) % 12 + 1;
        var half = d.Hour < 12 ? "AM" : "PM";
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%' || i + 1 == format.Length)
            {
                result.Append(format[i]);
                continue;
            }

            var c = format[++i];
            result.Append(c switch
            {
                'a' => d.ToString("ddd", culture),
                'b' => d.ToString("MMM", culture),
                'c' => d.Month.ToString(culture),
                'D' => d.Day + ((d.Day % 100) is 11 or 12 or 13 ? "th" : (d.Day % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" }),
                'd' => d.ToString("dd", culture),
                'e' => d.Day.ToString(culture),
                'f' => (d.Ticks % TimeSpan.TicksPerSecond / 10).ToString("000000", culture),
                'H' => d.ToString("HH", culture),
                'h' or 'I' => hour12.ToString("00", culture),
                'i' => d.ToString("mm", culture),
                'j' => d.DayOfYear.ToString("000", culture),
                'k' => d.Hour.ToString(culture),
                'l' => hour12.ToString(culture),
                'M' => d.ToString("MMMM", culture),
                'm' => d.ToString("MM", culture),
                'p' => half,
                'r' => hour12.ToString("00", culture) + d.ToString(":mm:ss ", culture) + half,
                'S' or 's' => d.ToString("ss", culture),
                'T' => d.ToString("HH:mm:ss", culture),
                'U' => Week(d, 0).Week.ToString("00", culture),
                'u' => Week(d, 1).Week.ToString("00", culture),
                'V' => Week(d, 2).Week.ToString("00", culture),
                'v' => Week(d, 3).Week.ToString("00", culture),
                'W' => d.DayOfWeek.ToString(),
                'w' => ((int)d.DayOfWeek).ToString(culture),
                'X' => Week(d, 2).Year.ToString("0000", culture),
                'x' => Week(d, 3).Year.ToString("0000", culture),
                'Y' => d.ToString("yyyy", culture),
                'y' => d.ToString("yy", culture),
                _ => c.ToString(),
            });
        }

        return result.ToString();
    }

    /// <summary>STR_TO_DATE: NULL when the text does not match the format.</summary>
    private static string? StrToDate(string text, string format)
    {
        var pattern = new StringBuilder();
        var (hasDate, hasTime, hasFraction) = (false, false, false);
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%' || i + 1 == format.Length)
            {
                pattern.Append('\\').Append(format[i]);
                continue;
            }

            var c = format[++i];
            var part = c switch
            {
                'Y' => "yyyy", 'y' => "yy", 'm' or 'c' => "M", 'd' or 'e' => "d", 'M' => "MMMM", 'b' => "MMM", 'W' => "dddd", 'a' => "ddd",
                'H' or 'k' => "H", 'h' or 'I' or 'l' => "h", 'i' => "m", 's' or 'S' => "s", 'p' => "tt", 'f' => "FFFFFF", 'T' => "H:m:s",
                '%' => "\\%",
                _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"STR_TO_DATE format %{c} is not supported."),
            };
            hasDate |= c is 'Y' or 'y' or 'm' or 'c' or 'd' or 'e' or 'M' or 'b';
            hasTime |= c is 'H' or 'k' or 'h' or 'I' or 'l' or 'i' or 's' or 'S' or 'T' or 'f';
            hasFraction |= c == 'f';
            pattern.Append(part);
        }

        var exact = pattern.Length == 1 ? "%" + pattern : pattern.ToString();
        if (!DateTime.TryParseExact(text, exact, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var value))
        {
            return null;
        }

        var time = hasFraction ? "HH:mm:ss.ffffff" : "HH:mm:ss";
        return value.ToString(hasDate && hasTime ? "yyyy-MM-dd " + time : hasTime ? time : "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
