using System.Data;
using System.Data.Common;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Data;

/// <summary>The optional simulations and recorders that a context's connections share.</summary>
/// <param name="BusyDatabase">Latency added to statements and commits, or null.</param>
/// <param name="DiskFull">The full-disk simulation, or null.</param>
/// <param name="StatementCheck">The excessive-statement check, or null.</param>
/// <param name="Clock">The clock the SQL time functions read, or null for the system clock.</param>
/// <param name="Faults">The fault injector, or null.</param>
/// <param name="Recorder">The statement recorder, or null.</param>
/// <param name="ReadOnly">The read-only simulation, or null.</param>
/// <param name="ConnectionLimit">The limit on open connections, or null.</param>
/// <param name="Meter">The transfer meter that counts the bytes sent and received, or null.</param>
internal sealed record ConnectionSettings(
    BusyDatabaseSimulation? BusyDatabase = null,
    DiskFullSimulation? DiskFull = null,
    ExcessiveStatementCheck? StatementCheck = null,
    TimeProvider? Clock = null,
    FaultInjector? Faults = null,
    StatementRecorder? Recorder = null,
    ReadOnlySimulation? ReadOnly = null,
    ConnectionLimit? ConnectionLimit = null,
    TransferMeter? Meter = null);

/// <summary>An ADO.NET connection to a named or unnamed in-memory database.</summary>
public sealed class RelationalInMemoryConnection : DbConnection
{
    private readonly InMemoryDatabase _database;
    private readonly bool _foreignKeys;
    private readonly RelationalInMemoryCompatibility _compatibility;
    private readonly ConnectionSettings _settings;
    private InMemorySession? _session;
    private ConnectionState _state = ConnectionState.Closed;
    private bool _holdsConnectionPlace;

    internal RelationalInMemoryConnection(
        InMemoryDatabase database,
        bool foreignKeys,
        RelationalInMemoryCompatibility compatibility,
        ConnectionSettings? settings = null)
    {
        _database = database;
        _foreignKeys = foreignKeys;
        _compatibility = compatibility;
        _settings = settings ?? new ConnectionSettings();
    }

    /// <summary>The check that limits statements, repetitions, rows and duration, or null.</summary>
    internal ExcessiveStatementCheck? StatementCheck => _settings.StatementCheck;

    /// <summary>The busy-database simulation applied to this connection's statements and commits, or null.</summary>
    internal BusyDatabaseSimulation? BusyDatabase => _settings.BusyDatabase;

    /// <summary>The full-disk simulation that decides whether writes and commits fail, or null.</summary>
    internal DiskFullSimulation? DiskFull => _settings.DiskFull;

    /// <summary>The read-only simulation that decides whether writes fail, or null.</summary>
    internal ReadOnlySimulation? ReadOnly => _settings.ReadOnly;

    /// <summary>Whether a table exists in the database as this connection sees it. The connection must be open.</summary>
    internal bool HasTable(string name) => Session.HasTable(name);

    /// <summary>The recorder that keeps each statement this connection runs, or null.</summary>
    internal StatementRecorder? Recorder => _settings.Recorder;

    /// <summary>The meter that counts the bytes this connection sends and receives, or null.</summary>
    internal TransferMeter? Meter => _settings.Meter;

    /// <summary>The clock that the SQL time functions read.</summary>
    internal TimeProvider Clock => _settings.Clock ?? TimeProvider.System;

    /// <summary>
    /// Decides whether a statement, or a commit when <paramref name="sql"/> is null, is refused by an injected fault. A
    /// connection-lost fault also closes the connection.
    /// </summary>
    internal RelationalInMemoryException? Fault(string? sql)
    {
        var error = _settings.Faults?.Check(sql, _compatibility);
        if (error?.Code == RelationalInMemoryErrorCode.ConnectionLost)
        {
            Close();
        }

        return error;
    }

    /// <summary>Raised for each SQL Server PRINT message of a command on this connection.</summary>
    public event EventHandler<RelationalInMemoryInfoMessageEventArgs>? InfoMessage;

    /// <summary>
    /// Raised for each PostgreSQL notification on a channel this connection listens to with LISTEN. It is raised when the
    /// notifying transaction commits, on the thread that commits it.
    /// </summary>
    public event EventHandler<RelationalInMemoryNotificationEventArgs>? Notification;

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

    /// <summary>The current engine session, or null when the connection is closed. Changes each time the connection is opened.</summary>
    internal InMemorySession? CurrentSession => _session;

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

        // A connection takes its place with the server before it has a session, so a refused open leaves nothing behind.
        if (_settings.ConnectionLimit is { } limit)
        {
            if (!limit.TryAcquire())
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.TooManyConnections,
                    $"The server has no free connection: the limit of {limit.MaxConnections} connections is reached (simulated).")
                    .InDialect(_compatibility);
            }

            _holdsConnectionPlace = true;
        }

        // The session enforces foreign keys only when the option is on and the dialect enforces them (Redshift and Snowflake do not).
        _session = new InMemorySession(_database, _foreignKeys && Dialect.EnforcesForeignKeys(_compatibility), _compatibility, _settings.Clock);
        _session.Message = message => InfoMessage?.Invoke(this, new RelationalInMemoryInfoMessageEventArgs(message));
        _session.Notification = (channel, payload, sender) =>
            Notification?.Invoke(this, new RelationalInMemoryNotificationEventArgs(channel, payload, sender));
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

        if (_holdsConnectionPlace)
        {
            _holdsConnectionPlace = false;
            _settings.ConnectionLimit?.Release();
        }
    }

    /// <inheritdoc />
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        Session.Begin(isolationLevel);
        return new RelationalInMemoryTransaction(this, Session, isolationLevel);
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
/// <remarks>
/// The transaction stays bound to the engine session it began on. Once the connection closes (which ends that session's
/// transaction) or reopens (which creates a new session), this object is stale: committing or rolling it back fails
/// rather than affecting whatever transaction the connection has since started.
/// </remarks>
public sealed class RelationalInMemoryTransaction : DbTransaction
{
    private readonly RelationalInMemoryConnection _connection;
    private readonly InMemorySession _session;
    private bool _completed;

    internal RelationalInMemoryTransaction(RelationalInMemoryConnection connection, InMemorySession session, IsolationLevel isolationLevel)
    {
        _connection = connection;
        _session = session;
        IsolationLevel = isolationLevel;
    }

    /// <summary>True while this transaction's session is still the connection's current session.</summary>
    private bool IsCurrent => ReferenceEquals(_connection.CurrentSession, _session);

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
        var error = _connection.Fault(null) ?? _connection.DiskFull?.CheckCommit(_connection.Compatibility);
        if (error is not null)
        {
            // As a real database does, a commit that cannot reach the disk, or that loses its connection, rolls the transaction back.
            try
            {
                if (IsCurrent)
                {
                    _session.Rollback();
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
            _session.Commit();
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
        _session.Rollback();
        _completed = true;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_completed && IsCurrent)
        {
            _session.Rollback();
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

        if (!IsCurrent)
        {
            throw new InvalidOperationException("The transaction is no longer active: its connection was closed or reopened after it began.");
        }
    }
}

/// <summary>A message of SQL Server's PRINT.</summary>
public sealed class RelationalInMemoryInfoMessageEventArgs(string message) : EventArgs
{
    /// <summary>The printed text.</summary>
    public string Message { get; } = message;
}

/// <summary>A notification sent with PostgreSQL's NOTIFY or pg_notify.</summary>
public sealed class RelationalInMemoryNotificationEventArgs(string channel, string payload, int processId) : EventArgs
{
    /// <summary>The channel notified.</summary>
    public string Channel { get; } = channel;

    /// <summary>The payload, empty when the notification has none.</summary>
    public string Payload { get; } = payload;

    /// <summary>The number of the connection that sent the notification.</summary>
    public int ProcessId { get; } = processId;
}
