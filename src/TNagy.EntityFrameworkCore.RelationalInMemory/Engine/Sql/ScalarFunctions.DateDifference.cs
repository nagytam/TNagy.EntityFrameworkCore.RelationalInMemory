namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>MySQL's DATEDIFF and TIMESTAMPDIFF.</summary>
internal static partial class ScalarFunctions
{
    internal static bool HasMySqlDateFunctions(RelationalInMemoryCompatibility dialect) => dialect is RelationalInMemoryCompatibility.MySql
        or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris
        or RelationalInMemoryCompatibility.Databricks;

    /// <summary>The days from the date of <paramref name="start"/> to the date of <paramref name="end"/>; the times are ignored.</summary>
    private static object? DaysBetween(object? start, object? end) =>
        start is null || end is null ? null : (long)(ParseTimestamp(end, out _).Date - ParseTimestamp(start, out _).Date).TotalDays;

    /// <summary>TIMESTAMPDIFF(unit, start, end): the whole units that have passed, so a part of a unit is dropped.</summary>
    private static object? TimestampDiff(object?[] args)
    {
        if (args.Any(a => a is null))
        {
            return null;
        }

        var part = DatePart(args[0]!);
        var start = ParseTimestamp(args[1]!, out _);
        var end = ParseTimestamp(args[2]!, out _);
        var elapsed = end - start;
        return part switch
        {
            "year" => WholeMonths(start, end) / 12,
            "quarter" => WholeMonths(start, end) / 3,
            "month" => WholeMonths(start, end),
            "week" => elapsed.Ticks / (7 * TimeSpan.TicksPerDay),
            "day" => elapsed.Ticks / TimeSpan.TicksPerDay,
            "hour" => elapsed.Ticks / TimeSpan.TicksPerHour,
            "minute" => elapsed.Ticks / TimeSpan.TicksPerMinute,
            "second" => elapsed.Ticks / TimeSpan.TicksPerSecond,
            "millisecond" => elapsed.Ticks / TimeSpan.TicksPerMillisecond,
            "microsecond" => elapsed.Ticks / TimeSpan.TicksPerMicrosecond,
            _ => throw Invalid($"Date part '{part}' has no difference."),
        };
    }

    private static long WholeMonths(DateTime start, DateTime end)
    {
        var (earlier, later, sign) = start <= end ? (start, end, 1) : (end, start, -1);
        var months = (later.Year - earlier.Year) * 12 + later.Month - earlier.Month;
        if ((later.Day, later.TimeOfDay).CompareTo((earlier.Day, earlier.TimeOfDay)) < 0)
        {
            months--;
        }

        return sign * months;
    }
}
