namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>One fault that a <see cref="FaultInjector"/> injected.</summary>
/// <param name="StatementIndex">
/// The position of the statement that failed, counting from zero over every statement the injector saw, or null for a commit.
/// </param>
/// <param name="Sql">The SQL text of the failed statement, or null for a commit.</param>
/// <param name="Code">The error that was raised.</param>
public sealed record InjectedFault(long? StatementIndex, string? Sql, RelationalInMemoryErrorCode Code);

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
/// Three kinds of rule are available. <see cref="FailNext"/>, <see cref="FailAfter"/> and <see cref="FailCommit"/> count
/// the matching statements or commits. <see cref="FailAt"/> fails one statement by its position in the whole run, whatever
/// its SQL is, so a test can break the Nth statement of a scenario. <see cref="FailRandomly"/> fails each matching statement
/// with a fixed probability, drawn from a seeded generator, so a chaos run can be repeated exactly.
/// </para>
/// <para>
/// A <see cref="RelationalInMemoryErrorCode.ConnectionLost"/> fault also closes the connection, as a lost connection does: the open transaction is rolled back, and the connection must be opened again before it can run another statement.
/// </para>
/// <para>
/// Every fault injected is kept in <see cref="Log"/>. The injector belongs to the options instance that carries it, so every
/// context created from the same options shares its rules and its statement positions. Methods are thread-safe.
/// </para>
/// </remarks>
public sealed class FaultInjector
{
    private readonly object _gate = new();
    private readonly List<FaultRule> _rules = [];
    private readonly List<InjectedFault> _log = [];
    private long _statementCount;

    /// <summary>The number of faults injected so far.</summary>
    public int Injected
    {
        get
        {
            lock (_gate)
            {
                return _log.Count;
            }
        }
    }

    /// <summary>Every fault injected so far, oldest first. The list is a snapshot and does not change afterwards.</summary>
    public IReadOnlyList<InjectedFault> Log
    {
        get
        {
            lock (_gate)
            {
                return _log.ToArray();
            }
        }
    }

    /// <summary>The number of statements the injector has seen so far, including those that were not failed. Commits are not counted.</summary>
    public long StatementsSeen
    {
        get
        {
            lock (_gate)
            {
                return _statementCount;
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
        return Add(new FaultRule(code, RuleKind.Counted, onCommit:false, skip: successes, times: times, sqlContains: sqlContains));
    }

    /// <summary>Makes the next <paramref name="times"/> commits fail with <paramref name="code"/>, after the first <paramref name="successes"/> commits succeed.</summary>
    /// <param name="code">The error to raise.</param>
    /// <param name="times">How many commits fail.</param>
    /// <param name="successes">How many commits succeed before the faults start.</param>
    public FaultInjector FailCommit(RelationalInMemoryErrorCode code, int times = 1, int successes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(successes);
        ArgumentOutOfRangeException.ThrowIfLessThan(times, 1);
        return Add(new FaultRule(code, RuleKind.Counted, onCommit:true, skip: successes, times: times, sqlContains: null));
    }

    /// <summary>
    /// Makes the statement at <paramref name="statementIndex"/> fail, counting every statement the context sends from zero.
    /// The index includes statements that other rules do not match, so the numbering follows the scenario, not the SQL.
    /// Commits are not counted. Use <see cref="RelationalInMemoryDiagnostics.DumpFailure"/> to see which statement that was.
    /// </summary>
    /// <param name="statementIndex">The zero-based position of the statement to fail.</param>
    /// <param name="code">The error to raise.</param>
    public FaultInjector FailAt(long statementIndex, RelationalInMemoryErrorCode code)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(statementIndex);
        return Add(new FaultRule(code, RuleKind.Position, onCommit:false, position: statementIndex));
    }

    /// <summary>
    /// Makes each matching statement fail with <paramref name="probability"/>, drawn from a generator seeded with
    /// <paramref name="seed"/>. The same seed and the same statement sequence give the same failures, so a chaos run can be
    /// repeated. The rule has no limit on how many times it fires. Commits are not affected.
    /// </summary>
    /// <param name="code">The error to raise.</param>
    /// <param name="probability">The chance, from 0 to 1, that a matching statement fails.</param>
    /// <param name="seed">The seed of the generator.</param>
    /// <param name="sqlContains">When given, only statements whose SQL contains this text, compared without regard to case, match.</param>
    public FaultInjector FailRandomly(RelationalInMemoryErrorCode code, double probability, int seed, string? sqlContains = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(probability, 0d);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(probability, 1d);
        return Add(new FaultRule(code, RuleKind.Random, onCommit:false, sqlContains: sqlContains, probability: probability, random: new Random(seed)));
    }

    /// <summary>Removes every rule. Faults already injected are still counted and stay in <see cref="Log"/>.</summary>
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
            long? index = null;
            if (sql is not null)
            {
                index = _statementCount++;
            }

            foreach (var rule in _rules)
            {
                if (!rule.Matches(sql) || !rule.ShouldFire(index))
                {
                    continue;
                }

                _log.Add(new InjectedFault(index, sql, rule.Code));
                return new RelationalInMemoryException(rule.Code, $"Injected fault: {rule.Code}.").InDialect(compatibility);
            }

            return null;
        }
    }

    private FaultInjector Add(FaultRule rule)
    {
        lock (_gate)
        {
            _rules.Add(rule);
        }

        return this;
    }

    private enum RuleKind
    {
        Counted,
        Position,
        Random,
    }

    private sealed class FaultRule
    {
        private readonly RuleKind _kind;
        private readonly int _skip;
        private readonly int _times;
        private readonly long _position;
        private readonly double _probability;
        private readonly Random? _random;
        private int _seen;
        private int _fired;

        public FaultRule(
            RelationalInMemoryErrorCode code,
            RuleKind kind,
            bool onCommit,
            int skip = 0,
            int times = 1,
            string? sqlContains = null,
            long position = 0,
            double probability = 0,
            Random? random = null)
        {
            Code = code;
            _kind = kind;
            OnCommit = onCommit;
            _skip = skip;
            _times = times;
            SqlContains = sqlContains;
            _position = position;
            _probability = probability;
            _random = random;
        }

        public RelationalInMemoryErrorCode Code { get; }

        private bool OnCommit { get; }

        private string? SqlContains { get; }

        public bool Matches(string? sql) => sql is null
            ? OnCommit
            : !OnCommit && (SqlContains is null || sql.Contains(SqlContains, StringComparison.OrdinalIgnoreCase));

        /// <summary>Counts the statement against the rule and reports whether it fails. Called only for matching statements.</summary>
        public bool ShouldFire(long? statementIndex)
        {
            switch (_kind)
            {
                case RuleKind.Counted:
                    _seen++;
                    if (_seen > _skip && _fired < _times)
                    {
                        _fired++;
                        return true;
                    }

                    return false;

                case RuleKind.Position:
                    if (statementIndex == _position && _fired == 0)
                    {
                        _fired++;
                        return true;
                    }

                    return false;

                case RuleKind.Random:
                    if (_random!.NextDouble() < _probability)
                    {
                        _fired++;
                        return true;
                    }

                    return false;

                default:
                    return false;
            }
        }
    }
}
