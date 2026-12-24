using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Oracle's and SQLite's functions.</summary>
internal static partial class BuiltinFunctions
{
    private static void RegisterOracle(Dictionary<string, List<Entry>> f)
    {
        Add(f, "MONTHS_BETWEEN", In.Ora, 2, 2, a => MonthsBetween(Time(a[0]), Time(a[1])));
        Add(f, "NEXT_DAY", In.Ora, 2, 2, a =>
        {
            var (date, name) = (Time(a[0]), S(a[1]).Trim());
            var day = Enum.GetValues<DayOfWeek>().Where(d => name.Length >= 3 && d.ToString().StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (day.Count != 1)
            {
                throw Invalid($"'{name}' is not a day of the week.");
            }

            var ahead = ((int)day[0] - (int)date.DayOfWeek + 6) % 7 + 1;
            return Like(a[0], date.AddDays(ahead));
        });
        Add(f, "LAST_DAY", In.Ora, 1, 1, a => Like(a[0], LastDay(Time(a[0])).Add(Time(a[0]).TimeOfDay)));
        Add(f, "RAWTOHEX", In.Ora, 1, 1, a => Convert.ToHexString(Bytes(a[0])));
        Add(f, "HEXTORAW", In.Ora, 1, 1, a => S(a[0]) is var hex && hex.All(char.IsAsciiHexDigit)
            ? Convert.FromHexString(hex.Length % 2 == 0 ? hex : "0" + hex)
            : throw Invalid($"'{hex}' is not a hexadecimal number."));
        // A stable hash from 0 to max_bucket; the values are not Oracle's.
        Add(f, "ORA_HASH", In.Ora, 1, 3, a =>
        {
            var max = a.Length > 1 ? L(a[1]) : uint.MaxValue;
            var seed = a.Length > 2 ? L(a[2]) : 0;
            var hash = SHA256.HashData(Bytes(seed.ToString(CultureInfo.InvariantCulture) + "\0" + S(a[0])));
            return max is >= 0 and <= uint.MaxValue
                ? (long)(BinaryPrimitives.ReadUInt64LittleEndian(hash) % (ulong)(max + 1))
                : throw Invalid("max_bucket is out of range.");
        });
        Add(f, "SYS_GUID", In.Ora, 0, 0, _ => Guid.NewGuid().ToByteArray());
        Add(f, "BITAND", In.Ora | In.Lite, 2, 2, a => L(a[0]) & L(a[1]));
        Add(f, "REMAINDER", In.Ora, 2, 2, a => D(a[1]) == 0 ? throw Invalid("division by zero")
            : Evaluator.ToNumber(a[0]!) is long x && Evaluator.ToNumber(a[1]!) is long y
                ? x - y * (long)Math.Round((double)x / y, MidpointRounding.ToEven)
                : (object)Math.IEEERemainder(D(a[0]), D(a[1])));
        Add(f, "NANVL", In.Ora, 2, 2, a => double.IsNaN(D(a[0])) ? a[1] : a[0]);
        // LNNVL(condition) is true when the condition is false or unknown.
        Add(f, "LNNVL", In.Ora, 1, 1, a => Bool(SqlValue.Truth(a[0]) != true), strict: false);
    }

    private static void RegisterSqlite(Dictionary<string, List<Entry>> f)
    {
        Add(f, "SQLITE_VERSION", In.Lite, 0, 0, _ => "3.46.0");
        // SQLite's soundex gives ?000 for NULL or a text without letters.
        Add(f, "SOUNDEX", In.Lite, 1, 1, a => SqliteSoundex(S(a[0])), strict: false);
        Add(f, "TIMEDIFF", In.Lite, 2, 2, a =>
        {
            var now = DateTime.UtcNow;
            DateTime Moment(object? value) => S(value).Equals("now", StringComparison.OrdinalIgnoreCase) ? now : Time(value);
            return TimeDiff(Moment(a[0]), Moment(a[1]));
        });
    }

    private static string SqliteSoundex(string text)
    {
        var letters = text.ToUpperInvariant().SkipWhile(c => !char.IsAsciiLetter(c)).ToArray();
        if (letters.Length == 0)
        {
            return "?000";
        }

        var result = letters[0].ToString();
        var previous = SoundexCode(letters[0]);
        foreach (var c in letters.Skip(1))
        {
            var code = SoundexCode(c);
            if (code != '0' && code != previous && result.Length < 4)
            {
                result += code;
            }

            previous = code;
        }

        return result.PadRight(4, '0');
    }

    /// <summary>What must be added to the second time to reach the first: +YYYY-MM-DD HH:MM:SS.SSS.</summary>
    private static string TimeDiff(DateTime a, DateTime b)
    {
        var sign = a >= b ? 1 : -1;
        var months = (a.Year - b.Year) * 12 + a.Month - b.Month;
        if (sign * (b.AddMonths(months) - a).Ticks > 0)
        {
            months -= sign;
        }

        var rest = (a - b.AddMonths(months)).Duration();
        months = Math.Abs(months);
        return string.Create(CultureInfo.InvariantCulture,
            $"{(sign > 0 ? '+' : '-')}{months / 12:0000}-{months % 12:00}-{rest.Days:00} {rest.Hours:00}:{rest.Minutes:00}:{rest.Seconds:00}.{rest.Milliseconds:000}");
    }

    private static object MonthsBetween(DateTime a, DateTime b)
    {
        var months = (a.Year - b.Year) * 12 + a.Month - b.Month;
        if (a.Day == b.Day || (a.Day == DateTime.DaysInMonth(a.Year, a.Month) && b.Day == DateTime.DaysInMonth(b.Year, b.Month)))
        {
            return (double)months;
        }

        // The rest is counted in months of 31 days.
        return months + ((a.Day - b.Day) + (a.TimeOfDay - b.TimeOfDay).TotalDays) / 31.0;
    }

    private static string TruncatedDate(string text, string format)
    {
        var value = Time(text);
        var day = value.Date;
        var result = format.Trim().ToUpperInvariant() switch
        {
            "SYYYY" or "YYYY" or "YEAR" or "SYEAR" or "YYY" or "YY" or "Y" => new DateTime(value.Year, 1, 1),
            "Q" => new DateTime(value.Year, (value.Month - 1) / 3 * 3 + 1, 1),
            "MONTH" or "MON" or "MM" or "RM" => new DateTime(value.Year, value.Month, 1),
            "WW" => day.AddDays(-((value.DayOfYear - 1) % 7)),
            "IW" => day.AddDays(-(((int)value.DayOfWeek + 6) % 7)),
            "W" => day.AddDays(-((value.Day - 1) % 7)),
            "DDD" or "DD" or "J" => day,
            "DAY" or "DY" or "D" => day.AddDays(-(int)value.DayOfWeek),
            "HH" or "HH12" or "HH24" => day.AddHours(value.Hour),
            "MI" => day.AddHours(value.Hour).AddMinutes(value.Minute),
            _ => throw Invalid($"Unknown TRUNC format '{format}'."),
        };
        return result.TimeOfDay == TimeSpan.Zero && format.Trim().ToUpperInvariant() is not ("HH" or "HH12" or "HH24" or "MI") ? Date(result) : Stamp(result);
    }
}
