namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>One parameter of a recorded statement, with the CLR value the command carried.</summary>
/// <param name="Name">The parameter name as the command declared it, prefix included.</param>
/// <param name="Value">The value. Null for a SQL NULL.</param>
public sealed record RecordedParameter(string Name, object? Value);

/// <summary>One statement that reached a RelationalInMemory connection.</summary>
/// <param name="Sql">The SQL text as the command sent it.</param>
/// <param name="Parameters">The parameters, in the order the command declared them.</param>
/// <param name="At">When the statement ran, read from the context's clock.</param>
/// <param name="RowCount">The rows the statement returned or affected. Zero when it failed.</param>
/// <param name="Error">The error the statement raised, or null when it succeeded.</param>
/// <param name="Duration">
/// How long the statement took on the system's high-resolution timer, from the start of the command to its result.
/// It includes any simulated busy-database delay and any wait for the writer lock. A statement refused at once, such as by
/// a fault injection, takes almost no time.
/// </param>
public sealed record RecordedStatement(
    string Sql,
    IReadOnlyList<RecordedParameter> Parameters,
    DateTimeOffset At,
    long RowCount,
    RelationalInMemoryErrorCode? Error,
    TimeSpan Duration = default);

/// <summary>
/// Records every statement a context sends, with its parameters, result size and error, so a test can assert on the SQL
/// that was run: which statements ran, in what order, and with which values.
/// </summary>
/// <remarks>
/// <para>
/// Statements are recorded when they finish, whether they succeed or fail. A statement refused before it runs, by a fault
/// injection or a command timeout, is recorded with its error. Statements run inside the engine by a trigger or a
/// procedure are not recorded separately; only the statement the command sent is.
/// </para>
/// <para>
/// The recorder belongs to the options instance that carries it, so every context created from the same options adds to
/// the same list. Methods are thread-safe.
/// </para>
/// </remarks>
public sealed class StatementRecorder
{
    private readonly object _gate = new();
    private readonly List<RecordedStatement> _statements = [];

    /// <summary>The recorded statements, oldest first. The list is a snapshot and does not change afterwards.</summary>
    public IReadOnlyList<RecordedStatement> Statements
    {
        get
        {
            lock (_gate)
            {
                return _statements.ToArray();
            }
        }
    }

    /// <summary>The number of recorded statements.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _statements.Count;
            }
        }
    }

    /// <summary>Forgets every recorded statement.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _statements.Clear();
        }
    }

    /// <summary>The recorded statements whose SQL contains the text, compared without regard to case.</summary>
    public IReadOnlyList<RecordedStatement> Where(string sqlContains) =>
        Statements.Where(s => s.Sql.Contains(sqlContains, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary>Adds one statement. Called by the command when a statement finishes.</summary>
    internal void Add(RecordedStatement statement)
    {
        lock (_gate)
        {
            _statements.Add(statement);
        }
    }
}
