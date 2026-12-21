using System.Data;
using System.Data.Common;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Data;

/// <summary>An ADO.NET connection to a named or unnamed in-memory database.</summary>
public sealed class RelationalInMemoryConnection : DbConnection
{
    private readonly InMemoryDatabase _database;
    private readonly bool _foreignKeys;
    private readonly RelationalInMemoryCompatibility _compatibility;
    private readonly BusyDatabaseSimulation? _busyDatabase;
    private readonly DiskFullSimulation? _diskFull;
    private readonly ExcessiveStatementCheck? _statementCheck;
    private InMemorySession? _session;
    private ConnectionState _state = ConnectionState.Closed;

    internal RelationalInMemoryConnection(
        InMemoryDatabase database,
        bool foreignKeys,
        RelationalInMemoryCompatibility compatibility,
        BusyDatabaseSimulation? busyDatabase = null,
        DiskFullSimulation? diskFull = null,
        ExcessiveStatementCheck? statementCheck = null)
    {
        _database = database;
        _foreignKeys = foreignKeys;
        _compatibility = compatibility;
        _busyDatabase = busyDatabase;
        _diskFull = diskFull;
        _statementCheck = statementCheck;
    }

    /// <summary>The check that limits statements, repetitions, rows and duration, or null.</summary>
    internal ExcessiveStatementCheck? StatementCheck => _statementCheck;

    /// <summary>The busy-database simulation applied to this connection's statements and commits, or null.</summary>
    internal BusyDatabaseSimulation? BusyDatabase => _busyDatabase;

    /// <summary>The full-disk simulation that decides whether writes and commits fail, or null.</summary>
    internal DiskFullSimulation? DiskFull => _diskFull;

    /// <summary>The database whose SQL dialect this connection emulates.</summary>
    public RelationalInMemoryCompatibility Compatibility => _compatibility;

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string ConnectionString
    {
        get => $"Database={_database.Name};Foreign Keys={(_foreignKeys ? "True" : "False")};Compatibility={_compatibility}";
        set
        {
            if (!string.IsNullOrEmpty(value) && value != ConnectionString)
            {
                throw new NotSupportedException("The database of a RelationalInMemory connection is fixed when it is created.");
            }
        }
    }

    /// <inheritdoc />
    public override string Database => _database.Name;

    /// <inheritdoc />
    public override string DataSource => "memory";

    /// <inheritdoc />
    public override string ServerVersion => "1.0";

    /// <inheritdoc />
    public override ConnectionState State => _state;

    /// <summary>Whether the connection enforces foreign keys.</summary>
    public bool EnforceForeignKeys => _foreignKeys;

    /// <summary>The engine session of an open connection.</summary>
    internal InMemorySession Session =>
        _session ?? throw new InvalidOperationException("The connection is not open.");

    /// <inheritdoc />
    public override void ChangeDatabase(string databaseName) =>
        throw new NotSupportedException("A RelationalInMemory connection cannot change database.");

    /// <inheritdoc />
    public override void Open()
    {
        if (_state == ConnectionState.Open)
        {
            return;
        }

        _session = new InMemorySession(_database, _foreignKeys, _compatibility);
        _state = ConnectionState.Open;
    }

    /// <inheritdoc />
    public override Task OpenAsync(CancellationToken cancellationToken)
    {
        Open();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void Close()
    {
        if (_session is { } session)
        {
            session.Dispose();
        }

        _session = null;
        _state = ConnectionState.Closed;
    }

    /// <inheritdoc />
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        Session.Begin(isolationLevel);
        return new RelationalInMemoryTransaction(this, isolationLevel);
    }

    /// <inheritdoc />
    protected override DbCommand CreateDbCommand() => new RelationalInMemoryCommand(this);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }

        base.Dispose(disposing);
    }
}

/// <summary>A transaction on a RelationalInMemory connection.</summary>
public sealed class RelationalInMemoryTransaction : DbTransaction
{
    private readonly RelationalInMemoryConnection _connection;
    private bool _completed;

    internal RelationalInMemoryTransaction(RelationalInMemoryConnection connection, IsolationLevel isolationLevel)
    {
        _connection = connection;
        IsolationLevel = isolationLevel;
    }

    /// <inheritdoc />
    public override IsolationLevel IsolationLevel { get; }

    /// <inheritdoc />
    protected override DbConnection? DbConnection => _connection;

    /// <inheritdoc />
    public override void Commit()
    {
        EnsureActive();
        if (_connection.BusyDatabase is { } simulation)
        {
            BusyDatabaseSimulation.Pause(simulation.CommitDelayWithJitter());
        }

        CompleteCommit();
    }

    /// <inheritdoc />
    public override async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        EnsureActive();
        cancellationToken.ThrowIfCancellationRequested();
        if (_connection.BusyDatabase is { } simulation)
        {
            await BusyDatabaseSimulation.PauseAsync(simulation.CommitDelayWithJitter(), cancellationToken).ConfigureAwait(false);
        }

        CompleteCommit();
    }

    private void CompleteCommit()
    {
        if (_connection.DiskFull?.CheckCommit(_connection.Compatibility) is { } error)
        {
            // As a real database does, a commit that cannot reach the disk rolls the transaction back.
            try
            {
                if (_connection.Session.InTransaction)
                {
                    _connection.Session.Rollback();
                }
            }
            finally
            {
                _completed = true;
            }

            throw error;
        }

        try
        {
            _connection.Session.Commit();
        }
        finally
        {
            _completed = true;
        }
    }

    /// <inheritdoc />
    public override void Rollback()
    {
        EnsureActive();
        _connection.Session.Rollback();
        _completed = true;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_completed && _connection.State == ConnectionState.Open && _connection.Session.InTransaction)
        {
            _connection.Session.Rollback();
        }

        _completed = true;
        base.Dispose(disposing);
    }

    private void EnsureActive()
    {
        if (_completed)
        {
            throw new InvalidOperationException("The transaction has already been committed or rolled back.");
        }
    }
}
