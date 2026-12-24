namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Adds artificial latency to every statement and commit of a RelationalInMemory context, to simulate a busy
/// database in automated tests: slow reads, slow writes and slow commits, with optional random jitter.
/// </summary>
/// <remarks>
/// <para>
/// The delays are applied by the connection, so they affect everything that reaches the database through EF Core,
/// including <c>EnsureCreated</c>, which runs DDL and therefore counts as a write.
/// Statements are classified by their first keyword: <c>SELECT</c>, <c>VALUES</c>, <c>PRAGMA</c>, <c>EXPLAIN</c> and
/// <c>SHOW</c> are reads; a <c>WITH</c> statement is a read unless its text contains <c>INSERT</c>, <c>UPDATE</c> or
/// <c>DELETE</c>; everything else is a write.
/// </para>
/// <para>
/// A delay of zero adds nothing. Synchronous calls block the thread with <see cref="Thread.Sleep(TimeSpan)"/>;
/// asynchronous calls await <see cref="Task.Delay(TimeSpan, CancellationToken)"/> and honour cancellation.
/// </para>
/// <para>
/// Instances are thread-safe and can be shared by several contexts. Jitter draws from a random source that is
/// seeded when <c>seed</c> is given, which makes the sequence of delays repeatable within one instance.
/// </para>
/// </remarks>
public sealed class BusyDatabaseSimulation
{
    private readonly Random _random;
    private readonly object _gate = new();

    /// <summary>
    /// Creates a simulation.
    /// </summary>
    /// <param name="queryDelay">The delay added to each read statement. Defaults to no delay.</param>
    /// <param name="writeDelay">The delay added to each write statement. Defaults to no delay.</param>
    /// <param name="commitDelay">The delay added to each transaction commit. Defaults to no delay.</param>
    /// <param name="jitter">
    /// The relative random variation of each delay, from 0 (none, the default) to 1. A delay of 100 ms with a jitter of
    /// 0.5 lasts between 50 and 150 ms.
    /// </param>
    /// <param name="seed">The seed of the jitter. When omitted, the jitter is not repeatable.</param>
    /// <exception cref="ArgumentOutOfRangeException">A delay is negative, or the jitter is outside 0 to 1.</exception>
    public BusyDatabaseSimulation(
        TimeSpan queryDelay = default,
        TimeSpan writeDelay = default,
        TimeSpan commitDelay = default,
        double jitter = 0,
        int? seed = null)
    {
        QueryDelay = RequireNonNegative(queryDelay, nameof(queryDelay));
        WriteDelay = RequireNonNegative(writeDelay, nameof(writeDelay));
        CommitDelay = RequireNonNegative(commitDelay, nameof(commitDelay));

        if (double.IsNaN(jitter) || jitter < 0 || jitter > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(jitter), "The jitter must be between 0 and 1.");
        }

        Jitter = jitter;
        Seed = seed;
        _random = seed is { } value ? new Random(value) : new Random();
    }

    /// <summary>The delay added to each read statement.</summary>
    public TimeSpan QueryDelay { get; }

    /// <summary>The delay added to each write statement, including DDL.</summary>
    public TimeSpan WriteDelay { get; }

    /// <summary>The delay added to each transaction commit.</summary>
    public TimeSpan CommitDelay { get; }

    /// <summary>The relative random variation applied to every delay, from 0 to 1.</summary>
    public double Jitter { get; }

    /// <summary>The seed of the jitter, or null when it is not repeatable.</summary>
    public int? Seed { get; }

    /// <summary>The delay for one statement, with jitter applied.</summary>
    internal TimeSpan DelayFor(string commandText) =>
        Jittered(IsReadStatement(commandText) ? QueryDelay : WriteDelay);

    /// <summary>The delay for one commit, with jitter applied.</summary>
    internal TimeSpan CommitDelayWithJitter() => Jittered(CommitDelay);

    /// <summary>Statements on cursors, prepared statements and other connection state, which write no data.</summary>
    private static readonly HashSet<string> ConnectionCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "FETCH", "CLOSE", "PREPARE", "DEALLOCATE", "DESCRIBE", "LISTEN", "UNLISTEN", "PRINT", "WAITFOR", "HANDLER",
    };

    /// <summary>Whether the statement only reads data.</summary>
    internal static bool IsReadStatement(string commandText)
    {
        var text = commandText.AsSpan().TrimStart();
        var word = FirstWord(text);

        if (word.Equals("WITH", StringComparison.OrdinalIgnoreCase))
        {
            return !(text.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                || text.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                || text.Contains("DELETE", StringComparison.OrdinalIgnoreCase));
        }

        return word.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
            || word.Equals("VALUES", StringComparison.OrdinalIgnoreCase)
            || word.Equals("PRAGMA", StringComparison.OrdinalIgnoreCase)
            || word.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase)
            || word.Equals("SHOW", StringComparison.OrdinalIgnoreCase)
            // A backup only reads, and so does checking one.
            || word.Equals("BACKUP", StringComparison.OrdinalIgnoreCase)
            || (word.Equals("RESTORE", StringComparison.OrdinalIgnoreCase) && text.Contains("VERIFYONLY", StringComparison.OrdinalIgnoreCase))
            || ConnectionCommands.Contains(word.ToString());
    }

    /// <summary>Blocks the calling thread for the delay.</summary>
    internal static void Pause(TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
        {
            Thread.Sleep(delay);
        }
    }

    /// <summary>Waits for the delay without blocking a thread.</summary>
    internal static Task PauseAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return delay > TimeSpan.Zero ? Task.Delay(delay, cancellationToken) : Task.CompletedTask;
    }

    private TimeSpan Jittered(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero || Jitter == 0)
        {
            return delay;
        }

        double factor;
        lock (_gate)
        {
            factor = 1 + Jitter * (2 * _random.NextDouble() - 1);
        }

        return TimeSpan.FromTicks((long)(delay.Ticks * factor));
    }

    private static ReadOnlySpan<char> FirstWord(ReadOnlySpan<char> text)
    {
        var end = 0;
        while (end < text.Length && char.IsLetter(text[end]))
        {
            end++;
        }

        return text[..end];
    }

    private static TimeSpan RequireNonNegative(TimeSpan value, string name)
    {
        if (value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(name, "A delay cannot be negative.");
        }

        return value;
    }
}
