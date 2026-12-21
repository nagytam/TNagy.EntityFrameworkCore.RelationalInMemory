namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Makes chosen statements or commits fail with a chosen error, to test how the application handles transient failures:
/// deadlocks, lost connections, write conflicts, or any other error the engine can raise.
/// </summary>
/// <remarks>
/// <para>
/// A rule counts the statements that match it. It fires for the statements after its first <c>skip</c> matches, and at most
/// <c>times</c> times. A statement that matches several rules fires the first one that still has faults to give. The
/// failing statement has no effect, as a statement refused by a real database has none. A failing commit rolls the
/// transaction back.
/// </para>
/// <para>
/// A <see cref="RelationalInMemoryErrorCode.ConnectionLost"/> fault also closes the connection, as a lost connection
/// does: the open transaction is rolled back, and the connection must be opened again before it can run another statement.
/// </para>
/// <para>
/// The injector belongs to the options instance that carries it, so every context created from the same options shares its
/// rules. Methods are thread-safe.
/// </para>
/// </remarks>
public sealed class FaultInjector
{
    private readonly object _gate = new();
    private readonly List<FaultRule> _rules = [];

    /// <summary>The number of faults injected so far.</summary>
    public int Injected
    {
        get
        {
            lock (_gate)
            {
                return _rules.Sum(r => r.Fired);
            }
        }
    }

    /// <summary>Makes the next <paramref name="times"/> statements fail with <paramref name="code"/>.</summary>
    /// <param name="code">The error to raise.</param>
    /// <param name="times">How many statements fail.</param>
    /// <param name="sqlContains">When given, only statements whose SQL contains this text, compared without regard to case, match.</param>
    public FaultInjector FailNext(RelationalInMemoryErrorCode code, int times = 1, string? sqlContains = null) =>
        FailAfter(0, code, times, sqlContains);

    /// <summary>Lets the first <paramref name="successes"/> matching statements run, then makes the next <paramref name="times"/> fail.</summary>
    /// <param name="successes">How many matching statements run before the faults start.</param>
    /// <param name="code">The error to raise.</param>
    /// <param name="times">How many statements fail.</param>
    /// <param name="sqlContains">When given, only statements whose SQL contains this text, compared without regard to case, match.</param>
    public FaultInjector FailAfter(int successes, RelationalInMemoryErrorCode code, int times = 1, string? sqlContains = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(successes);
        ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
        lock (_gate)
        {
            _rules.Add(new FaultRule(code, successes, times, sqlContains, OnCommit: false));
        }

        return this;
    }

    /// <summary>Makes the next <paramref name="times"/> commits fail with <paramref name="code"/>, after the first <paramref name="successes"/> commits succeed.</summary>
    /// <param name="code">The error to raise.</param>
    /// <param name="times">How many commits fail.</param>
    /// <param name="successes">How many commits succeed before the faults start.</param>
    public FaultInjector FailCommit(RelationalInMemoryErrorCode code, int times = 1, int successes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(successes);
        ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
        lock (_gate)
        {
            _rules.Add(new FaultRule(code, successes, times, null, OnCommit: true));
        }

        return this;
    }

    /// <summary>Removes every rule. Faults already injected are still counted.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _rules.Clear();
        }
    }

    /// <summary>
    /// Decides whether a statement, or a commit when <paramref name="sql"/> is null, fails. Returns the error to raise, or null.
    /// </summary>
    internal RelationalInMemoryException? Check(string? sql, RelationalInMemoryCompatibility compatibility)
    {
        lock (_gate)
        {
            foreach (var rule in _rules)
            {
                if (!rule.Matches(sql))
                {
                    continue;
                }

                rule.Seen++;
                if (rule.Seen > rule.Skip && rule.Fired < rule.Times)
                {
                    rule.Fired++;
                    return new RelationalInMemoryException(rule.Code, $"Injected fault: {rule.Code}.").InDialect(compatibility);
                }
            }

            return null;
        }
    }

    private sealed class FaultRule(RelationalInMemoryErrorCode code, int skip, int times, string? sqlContains, bool OnCommit)
    {
        public RelationalInMemoryErrorCode Code { get; } = code;
        public int Skip { get; } = skip;
        public int Times { get; } = times;
        public int Seen { get; set; }
        public int Fired { get; set; }

        public bool Matches(string? sql) => sql is null
            ? OnCommit
            : !OnCommit && (sqlContains is null || sql.Contains(sqlContains, StringComparison.OrdinalIgnoreCase));
    }
}
