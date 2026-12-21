using System.Data.Common;
using System.Diagnostics;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>What an excessive-statement check reports.</summary>
public enum StatementViolationKind
{
    /// <summary>More statements ran in the time window than allowed.</summary>
    TooManyStatements = 1,

    /// <summary>The same SQL text ran more times in the window than allowed. This is the usual signature of an N+1 query.</summary>
    RepeatedStatement = 2,

    /// <summary>One statement returned or affected more rows than allowed.</summary>
    TooManyRows = 3,

    /// <summary>One statement took longer than allowed. The time includes any simulated busy-database delay.</summary>
    TooSlow = 4,
}

/// <summary>What the check does when a limit is exceeded.</summary>
public enum StatementCheckMode
{
    /// <summary>Throws an <see cref="ExcessiveStatementException"/>. The default.</summary>
    Throw = 1,

    /// <summary>Records the violation in <see cref="ExcessiveStatementCheck.Violations"/> and lets the statement proceed.</summary>
    Record = 2,
}

/// <summary>One limit that was exceeded.</summary>
/// <param name="Kind">The kind of limit.</param>
/// <param name="Message">A description of the violation.</param>
/// <param name="CommandText">The SQL of the statement that exceeded the limit.</param>
/// <param name="Observed">The measured value: a statement count, a repeat count, a row count or milliseconds.</param>
/// <param name="Limit">The configured limit, in the same unit as <paramref name="Observed"/>.</param>
/// <param name="At">When the violation was detected.</param>
public sealed record StatementViolation(
    StatementViolationKind Kind,
    string Message,
    string CommandText,
    long Observed,
    long Limit,
    DateTimeOffset At);

/// <summary>Thrown when an excessive-statement limit is exceeded in <see cref="StatementCheckMode.Throw"/> mode.</summary>
/// <remarks>
/// Derives from <see cref="DbException"/>, so EF Core reports it through the same path as the engine's own errors.
/// </remarks>
public sealed class ExcessiveStatementException : DbException
{
    /// <summary>Creates the exception for a violation.</summary>
    public ExcessiveStatementException(StatementViolation violation)
        : base(violation.Message)
    {
        Violation = violation;
    }

    /// <summary>The violation that caused the exception.</summary>
    public StatementViolation Violation { get; }
}

/// <summary>
/// Detects excessive database activity in a test: too many statements in a time window, the same statement repeated
/// (an N+1 query), statements that return too many rows, and statements that take too long.
/// </summary>
/// <remarks>
/// <para>
/// Each limit is optional; a check with no limits records nothing. The window is sliding: the check counts the statements
/// that ran in the last <see cref="Window"/> before each new statement. A statement that exceeds a count limit is counted
/// too, so the next statement sees it.
/// </para>
/// <para>
/// The row and duration limits are checked after the statement runs, so in <see cref="StatementCheckMode.Throw"/> mode its
/// effects remain. The count limits are checked before the statement runs, so a refused statement does not execute.
/// The duration is wall-clock time from the start of the call to the result, including any simulated busy-database delay.
/// </para>
/// <para>
/// The check belongs to the options instance that carries it, so every context created from the same options shares its
/// counts and violations. Methods are thread-safe.
/// </para>
/// </remarks>
public sealed class ExcessiveStatementCheck
{
    private readonly object _gate = new();
    private readonly Queue<(DateTimeOffset At, string Sql)> _window = new();
    private readonly List<StatementViolation> _violations = new();
    private readonly TimeSpan _span;

    /// <summary>
    /// Creates a check.
    /// </summary>
    /// <param name="maxStatements">The most statements allowed in the window. Null means no limit.</param>
    /// <param name="window">The length of the sliding window. Defaults to one minute.</param>
    /// <param name="maxRepeatedStatements">The most times one SQL text may run in the window. Null means no limit.</param>
    /// <param name="maxRowsPerStatement">The most rows one statement may return or affect. Null means no limit.</param>
    /// <param name="maxStatementDuration">The longest one statement may take. Null means no limit.</param>
    /// <param name="mode">Whether a violation throws or is only recorded.</param>
    /// <param name="timeProvider">The clock for the window. Defaults to <see cref="TimeProvider.System"/>; tests can supply their own.</param>
    /// <exception cref="ArgumentOutOfRangeException">A limit is zero or negative where a positive value is required, or the window is not positive.</exception>
    public ExcessiveStatementCheck(
        int? maxStatements = null,
        TimeSpan? window = null,
        int? maxRepeatedStatements = null,
        int? maxRowsPerStatement = null,
        TimeSpan? maxStatementDuration = null,
        StatementCheckMode mode = StatementCheckMode.Throw,
        TimeProvider? timeProvider = null)
    {
        if (maxStatements is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStatements), "The statement limit must be at least 1.");
        }

        if (maxRepeatedStatements is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRepeatedStatements), "The repeat limit must be at least 1.");
        }

        if (maxRowsPerStatement is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRowsPerStatement), "The row limit cannot be negative.");
        }

        if (maxStatementDuration is { } duration && duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStatementDuration), "The duration limit must be positive.");
        }

        if (window is { } span && span <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "The window must be positive.");
        }

        MaxStatements = maxStatements;
        MaxRepeatedStatements = maxRepeatedStatements;
        MaxRowsPerStatement = maxRowsPerStatement;
        MaxStatementDuration = maxStatementDuration;
        _span = window ?? TimeSpan.FromMinutes(1);
        Mode = mode;
        Clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The most statements allowed in one window, or null.</summary>
    public int? MaxStatements { get; }

    /// <summary>The most times one SQL text may run in one window, or null.</summary>
    public int? MaxRepeatedStatements { get; }

    /// <summary>The most rows one statement may return or affect, or null.</summary>
    public int? MaxRowsPerStatement { get; }

    /// <summary>The longest one statement may take, or null.</summary>
    public TimeSpan? MaxStatementDuration { get; }

    /// <summary>The length of the sliding window.</summary>
    public TimeSpan Window => _span;

    /// <summary>Whether a violation throws or is only recorded.</summary>
    public StatementCheckMode Mode { get; }

    /// <summary>The clock the window uses.</summary>
    public TimeProvider Clock { get; }

    /// <summary>The number of statements in the current window.</summary>
    public int StatementsInWindow
    {
        get
        {
            lock (_gate)
            {
                Prune(Clock.GetUtcNow());
                return _window.Count;
            }
        }
    }

    /// <summary>Every violation recorded so far, in the order they occurred.</summary>
    public IReadOnlyList<StatementViolation> Violations
    {
        get
        {
            lock (_gate)
            {
                return _violations.ToArray();
            }
        }
    }

    /// <summary>Discards the recorded violations. The window is not affected.</summary>
    public void ClearViolations()
    {
        lock (_gate)
        {
            _violations.Clear();
        }
    }

    /// <summary>Counts a statement before it runs. Returns the start timestamp used to measure its duration.</summary>
    internal long Admit(string commandText)
    {
        var now = Clock.GetUtcNow();
        StatementViolation? violation = null;

        lock (_gate)
        {
            Prune(now);
            var count = _window.Count + 1;
            if (MaxStatements is { } max && count > max)
            {
                violation = Create(
                    StatementViolationKind.TooManyStatements,
                    $"{count} statements ran within {Describe(_span)} (limit {max}).",
                    commandText, count, max, now);
            }
            else if (MaxRepeatedStatements is { } maxRepeats)
            {
                var repeats = _window.Count(entry => entry.Sql == commandText) + 1;
                if (repeats > maxRepeats)
                {
                    violation = Create(
                        StatementViolationKind.RepeatedStatement,
                        $"The same statement ran {repeats} times within {Describe(_span)} (limit {maxRepeats}); this looks like an N+1 query.",
                        commandText, repeats, maxRepeats, now);
                }
            }

            _window.Enqueue((now, commandText));
            Record(violation);
        }

        return Stopwatch.GetTimestamp();
    }

    /// <summary>Checks a statement after it ran, against the row and duration limits.</summary>
    internal void Complete(string commandText, long rows, long startTimestamp)
    {
        var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        var now = Clock.GetUtcNow();
        StatementViolation? violation = null;

        if (MaxRowsPerStatement is { } maxRows && rows > maxRows)
        {
            violation = Create(
                StatementViolationKind.TooManyRows,
                $"A statement returned or affected {rows} rows (limit {maxRows}).",
                commandText, rows, maxRows, now);
        }
        else if (MaxStatementDuration is { } maxDuration && elapsed > maxDuration)
        {
            violation = Create(
                StatementViolationKind.TooSlow,
                $"A statement took {elapsed.TotalMilliseconds:0} ms (limit {maxDuration.TotalMilliseconds:0} ms).",
                commandText, (long)elapsed.TotalMilliseconds, (long)maxDuration.TotalMilliseconds, now);
        }

        lock (_gate)
        {
            Record(violation);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        while (_window.Count > 0 && now - _window.Peek().At >= _span)
        {
            _window.Dequeue();
        }
    }

    private static StatementViolation Create(
        StatementViolationKind kind,
        string message,
        string commandText,
        long observed,
        long limit,
        DateTimeOffset at) =>
        new(kind, message, commandText, observed, limit, at);

    /// <summary>Stores a violation and throws it in throw mode. The caller must hold <see cref="_gate"/>.</summary>
    private void Record(StatementViolation? violation)
    {
        if (violation is null)
        {
            return;
        }

        _violations.Add(violation);

        if (Mode == StatementCheckMode.Throw)
        {
            throw new ExcessiveStatementException(violation);
        }
    }

    private static string Describe(TimeSpan span) =>
        span.TotalMinutes >= 1 && span.TotalMinutes == Math.Floor(span.TotalMinutes)
            ? $"{span.TotalMinutes:0} minute(s)"
            : span.TotalSeconds >= 1 && span.TotalSeconds == Math.Floor(span.TotalSeconds)
                ? $"{span.TotalSeconds:0} second(s)"
                : $"{span.TotalMilliseconds:0} ms";
}
