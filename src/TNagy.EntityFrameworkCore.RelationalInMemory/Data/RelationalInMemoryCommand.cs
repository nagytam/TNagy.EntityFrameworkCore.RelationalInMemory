using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Data;

/// <summary>A command that runs SQL on a RelationalInMemory connection.</summary>
public sealed partial class RelationalInMemoryCommand : DbCommand
{
    private readonly RelationalInMemoryParameterCollection _parameters = new();
    private RelationalInMemoryConnection? _connection;
    private DbTransaction? _transaction;
    private int _commandTimeout = 30;

    internal RelationalInMemoryCommand(RelationalInMemoryConnection connection)
    {
        _connection = connection;
    }

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string CommandText { get; set; } = string.Empty;

    /// <inheritdoc />
    /// <remarks>The timeout in seconds; zero waits indefinitely. It applies to the simulated latency of a busy database.</remarks>
    public override int CommandTimeout
    {
        get => _commandTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _commandTimeout = value;
        }
    }

    /// <inheritdoc />
    public override CommandType CommandType
    {
        get => CommandType.Text;
        set
        {
            if (value != CommandType.Text)
            {
                throw new NotSupportedException("Only text commands are supported.");
            }
        }
    }

    /// <inheritdoc />
    public override bool DesignTimeVisible { get; set; }

    /// <inheritdoc />
    public override UpdateRowSource UpdatedRowSource { get; set; }

    /// <inheritdoc />
    protected override DbConnection? DbConnection
    {
        get => _connection;
        set => _connection = value is null ? null : (RelationalInMemoryConnection)value;
    }

    /// <inheritdoc />
    protected override DbParameterCollection DbParameterCollection => _parameters;

    /// <inheritdoc />
    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set => _transaction = value;
    }

    /// <inheritdoc />
    public override void Cancel()
    {
    }

    /// <inheritdoc />
    public override void Prepare()
    {
    }

    /// <inheritdoc />
    public override int ExecuteNonQuery()
    {
        var start = Begin();
        return RowsAffected(Complete(Run(() => { Pause(); return Execute(); }), start));
    }

    /// <inheritdoc />
    public override object? ExecuteScalar()
    {
        var start = Begin();
        return Scalar(Complete(Run(() => { Pause(); return Execute(); }), start));
    }

    /// <inheritdoc />
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        var start = Begin();
        return new RelationalInMemoryDataReader(Complete(Run(() => { Pause(); return Execute(); }), start));
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        var start = Begin();
        var result = await RunAsync(async () =>
        {
            await PauseAsync(cancellationToken).ConfigureAwait(false);
            return Execute();
        }).ConfigureAwait(false);
        return RowsAffected(Complete(result, start));
    }

    /// <inheritdoc />
    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        var start = Begin();
        var result = await RunAsync(async () =>
        {
            await PauseAsync(cancellationToken).ConfigureAwait(false);
            return Execute();
        }).ConfigureAwait(false);
        return Scalar(Complete(result, start));
    }

    /// <inheritdoc />
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        var start = Begin();
        var result = await RunAsync(async () =>
        {
            await PauseAsync(cancellationToken).ConfigureAwait(false);
            return Execute();
        }).ConfigureAwait(false);
        return new RelationalInMemoryDataReader(Complete(result, start));
    }

    /// <inheritdoc />
    protected override DbParameter CreateDbParameter() => new RelationalInMemoryParameter();

    private static int RowsAffected(QueryResult result)
    {
        var affected = result.RowsAffected;
        return affected > int.MaxValue ? int.MaxValue : (int)affected;
    }

    private static object? Scalar(QueryResult result)
    {
        // As in ADO.NET: no rows gives null, and a SQL NULL gives DBNull.Value.
        return result.Rows.Count == 0 || result.Columns.Length == 0 ? null : result.Rows[0][0] ?? DBNull.Value;
    }

    /// <summary>Counts the statement against the excessive-statement check, if there is one. Returns the start timestamp.</summary>
    private long? Begin()
    {
        return _connection?.StatementCheck is { } check ? check.Admit(CommandText) : null;
    }

    /// <summary>Checks the result against the row and duration limits, and returns it unchanged.</summary>
    private QueryResult Complete(QueryResult result, long? start)
    {
        if (start is { } timestamp && _connection?.StatementCheck is { } check)
        {
            check.Complete(CommandText, Math.Max(result.TotalRows, result.RowsAffected), timestamp);
        }

        return result;
    }

    /// <summary>Runs one statement and records it: its result on success, or its error on failure.</summary>
    private QueryResult Run(Func<QueryResult> statement)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = statement();
            Record(result, null, Stopwatch.GetElapsedTime(started));
            return result;
        }
        catch (RelationalInMemoryException exception)
        {
            Record(null, exception.Code, Stopwatch.GetElapsedTime(started));
            throw;
        }
    }

    /// <summary>The asynchronous form of <see cref="Run"/>.</summary>
    private async Task<QueryResult> RunAsync(Func<Task<QueryResult>> statement)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await statement().ConfigureAwait(false);
            Record(result, null, Stopwatch.GetElapsedTime(started));
            return result;
        }
        catch (RelationalInMemoryException exception)
        {
            Record(null, exception.Code, Stopwatch.GetElapsedTime(started));
            throw;
        }
    }

    private void Record(QueryResult? result, RelationalInMemoryErrorCode? error, TimeSpan duration)
    {
        if (_connection?.Meter is { } meter)
        {
            var sent = Encoding.UTF8.GetByteCount(CommandText) + _parameters.Cast<DbParameter>().Sum(p => TransferMeter.SizeOf(p.Value));
            var received = result is null ? 0 : TransferMeter.SizeOfRows(result.Rows) + (result.Following?.Sum(r => TransferMeter.SizeOfRows(r.Rows)) ?? 0);
            meter.Add(sent, received);
        }

        if (_connection?.Recorder is not { } recorder)
        {
            return;
        }

        var parameters = _parameters.Cast<DbParameter>().Select(p => new RecordedParameter(p.ParameterName, p.Value)).ToArray();
        var rows = result is null ? 0 : Math.Max(result.TotalRows, result.RowsAffected);
        recorder.Add(new RecordedStatement(CommandText, parameters, _connection.Clock.GetUtcNow(), rows, error, duration));
    }

    /// <summary>
    /// Applies the busy-database delay of this statement, if the connection simulates one. A delay longer than the
    /// command timeout ends the statement at the timeout, which then fails with <see cref="RelationalInMemoryErrorCode.CommandTimeout"/>
    /// and has no effect. The timeout applies to the simulated latency only; the engine's own time is not counted.
    /// </summary>
    private void Pause()
    {
        if (_connection?.BusyDatabase is not { } simulation)
        {
            return;
        }

        var delay = simulation.DelayFor(ClassificationText());
        if (CommandTimeout > 0 && delay > TimeSpan.FromSeconds(CommandTimeout))
        {
            BusyDatabaseSimulation.Pause(TimeSpan.FromSeconds(CommandTimeout));
            throw TimedOut();
        }

        BusyDatabaseSimulation.Pause(delay);
    }

    private Task PauseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_connection?.BusyDatabase is not { } simulation)
        {
            return Task.CompletedTask;
        }

        var delay = simulation.DelayFor(ClassificationText());
        if (CommandTimeout > 0 && delay > TimeSpan.FromSeconds(CommandTimeout))
        {
            return TimeOutAsync(TimeSpan.FromSeconds(CommandTimeout), cancellationToken);
        }

        return BusyDatabaseSimulation.PauseAsync(delay, cancellationToken);
    }

    private async Task TimeOutAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await BusyDatabaseSimulation.PauseAsync(timeout, cancellationToken).ConfigureAwait(false);
        throw TimedOut();
    }

    private RelationalInMemoryException TimedOut() =>
        new RelationalInMemoryException(
            RelationalInMemoryErrorCode.CommandTimeout,
            $"Timeout expired. The timeout period elapsed before the statement completed: {CommandTimeout} seconds.")
            .InDialect(_connection!.Compatibility);

    private QueryResult Execute()
    {
        var connection = _connection ?? throw new InvalidOperationException("The command has no connection.");
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("The connection is not open.");
        }

        if (connection.Fault(CommandText) is { } fault)
        {
            throw fault;
        }

        // A write outside a transaction commits by itself. A commit that fails leaves the statement without effect, so the
        // commit fault is raised before the statement runs.
        if (!connection.Session.InTransaction && !BusyDatabaseSimulation.IsReadStatement(ClassificationText())
            && connection.Fault(null) is { } commitFault)
        {
            throw commitFault;
        }

        if (connection.ReadOnly?.CheckWrite(ClassificationText(), connection.Compatibility) is { } readOnlyError)
        {
            throw readOnlyError;
        }

        if (connection.DiskFull?.CheckWrite(ClassificationText(), connection.Compatibility) is { } diskError)
        {
            throw diskError;
        }

        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        foreach (RelationalInMemoryParameter parameter in _parameters)
        {
            // An unnamed parameter is bound by its position, as SQLite binds its ? placeholders.
            position++;
            var key = parameter.ParameterName.Length == 0
                ? position.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : ParameterKey(parameter.ParameterName);
            parameters[key] = ToEngineValue(parameter.Value);
        }

        connection.Session.CommandTimeout = CommandTimeout;
        var result = connection.Session.Execute(CommandText, parameters);
        if (result.Outputs is { } outputs)
        {
            foreach (RelationalInMemoryParameter parameter in _parameters)
            {
                if (parameter.Direction != ParameterDirection.Input && outputs.TryGetValue(ParameterKey(parameter.ParameterName), out var value))
                {
                    // EF reads an Int32 output, such as a rows-affected count, and rejects any other type.
                    parameter.Value = value switch
                    {
                        null => DBNull.Value,
                        long number when parameter.DbType == DbType.Int32 => checked((int)number),
                        _ => value,
                    };
                }
            }
        }

        return result;
    }

    /// <summary>Parameter names may be written with a prefix (@name, :name); the engine uses the bare name.</summary>
    internal static string ParameterKey(string name) =>
        name.Length > 0 && name[0] is '@' or ':' or '$' ? name[1..] : name;

    /// <summary>Maps CLR values to the types the engine stores.</summary>
    internal static object? ToEngineValue(object? value) => value switch
    {
        null or DBNull => null,
        bool b => b ? 1L : 0L,
        int i => (long)i,
        short s => (long)s,
        sbyte sb => (long)sb,
        byte by => (long)by,
        ushort us => (long)us,
        uint ui => (long)ui,
        float f => (double)f,
        decimal m => m.ToString(System.Globalization.CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        Guid g => g.ToString(),
        TimeSpan ts => ts.ToString("c", System.Globalization.CultureInfo.InvariantCulture),
        Enum e => Convert.ToInt64(e),
        _ => value,
    };
}

/// <summary>A parameter of a RelationalInMemory command.</summary>
public sealed class RelationalInMemoryParameter : DbParameter
{
    private object? _value;

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string ParameterName { get; set; } = string.Empty;

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string SourceColumn { get; set; } = string.Empty;

    /// <inheritdoc />
    public override DataRowVersion SourceVersion { get; set; } = DataRowVersion.Current;

    /// <inheritdoc />
    public override object? Value
    {
        get => _value;
        set => _value = value;
    }

    /// <inheritdoc />
    public override bool SourceColumnNullMapping { get; set; }

    /// <inheritdoc />
    public override DbType DbType { get; set; } = DbType.Object;

    /// <inheritdoc />
    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    /// <inheritdoc />
    public override bool IsNullable { get; set; }

    /// <inheritdoc />
    public override int Size { get; set; }

    /// <inheritdoc />
    public override void ResetDbType() => DbType = DbType.Object;
}

/// <summary>The parameters of a command.</summary>
public sealed class RelationalInMemoryParameterCollection : DbParameterCollection
{
    private readonly List<DbParameter> _items = [];

    /// <inheritdoc />
    public override int Count => _items.Count;

    /// <inheritdoc />
    public override object SyncRoot => ((ICollection)_items).SyncRoot;

    /// <inheritdoc />
    public override int Add(object? value)
    {
        _items.Add((DbParameter)value!);
        return _items.Count - 1;
    }

    /// <inheritdoc />
    public override void AddRange(Array values)
    {
        foreach (var value in values)
        {
            Add(value!);
        }
    }

    /// <inheritdoc />
    public override void Clear() => _items.Clear();

    /// <inheritdoc />
    public override bool Contains(object? value) => _items.Contains((DbParameter)value!);

    /// <inheritdoc />
    public override bool Contains(string value) => IndexOf(value) >= 0;

    /// <inheritdoc />
    public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

    /// <inheritdoc />
    public override IEnumerator GetEnumerator() => _items.GetEnumerator();

    /// <inheritdoc />
    protected override DbParameter GetParameter(int index) => _items[index];

    /// <inheritdoc />
    protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];

    /// <inheritdoc />
    public override int IndexOf(object? value) => _items.IndexOf((DbParameter)value!);

    /// <inheritdoc />
    public override int IndexOf(string parameterName) =>
        _items.FindIndex(p => string.Equals(RelationalInMemoryCommand.ParameterKey(p.ParameterName), RelationalInMemoryCommand.ParameterKey(parameterName), StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public override void Insert(int index, object? value) => _items.Insert(index, (DbParameter)value!);

    /// <inheritdoc />
    public override void Remove(object? value) => _items.Remove((DbParameter)value!);

    /// <inheritdoc />
    public override void RemoveAt(int index) => _items.RemoveAt(index);

    /// <inheritdoc />
    public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));

    /// <inheritdoc />
    protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

    /// <inheritdoc />
    protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
}
