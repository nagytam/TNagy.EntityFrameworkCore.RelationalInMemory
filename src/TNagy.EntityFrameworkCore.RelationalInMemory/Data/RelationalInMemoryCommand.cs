using System.Collections;
using System.Data;
using System.Data.Common;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Data;

/// <summary>A command that runs SQL on a RelationalInMemory connection.</summary>
public sealed class RelationalInMemoryCommand : DbCommand
{
    private readonly RelationalInMemoryParameterCollection _parameters = new();
    private RelationalInMemoryConnection? _connection;
    private DbTransaction? _transaction;

    internal RelationalInMemoryCommand(RelationalInMemoryConnection connection)
    {
        _connection = connection;
    }

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string CommandText { get; set; } = string.Empty;

    /// <inheritdoc />
    public override int CommandTimeout { get; set; } = 30;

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
        Pause();
        return RowsAffected(Complete(Execute(), start));
    }

    /// <inheritdoc />
    public override object? ExecuteScalar()
    {
        var start = Begin();
        Pause();
        return Scalar(Complete(Execute(), start));
    }

    /// <inheritdoc />
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        var start = Begin();
        Pause();
        return new RelationalInMemoryDataReader(Complete(Execute(), start));
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        var start = Begin();
        await PauseAsync(cancellationToken).ConfigureAwait(false);
        return RowsAffected(Complete(Execute(), start));
    }

    /// <inheritdoc />
    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        var start = Begin();
        await PauseAsync(cancellationToken).ConfigureAwait(false);
        return Scalar(Complete(Execute(), start));
    }

    /// <inheritdoc />
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        var start = Begin();
        await PauseAsync(cancellationToken).ConfigureAwait(false);
        return new RelationalInMemoryDataReader(Complete(Execute(), start));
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
            check.Complete(CommandText, Math.Max((long)result.Rows.Count, result.RowsAffected), timestamp);
        }

        return result;
    }

    /// <summary>Applies the busy-database delay of this statement, if the connection simulates one.</summary>
    private void Pause()
    {
        if (_connection?.BusyDatabase is { } simulation)
        {
            BusyDatabaseSimulation.Pause(simulation.DelayFor(CommandText));
        }
    }

    private Task PauseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _connection?.BusyDatabase is { } simulation
            ? BusyDatabaseSimulation.PauseAsync(simulation.DelayFor(CommandText), cancellationToken)
            : Task.CompletedTask;
    }

    private QueryResult Execute()
    {
        var connection = _connection ?? throw new InvalidOperationException("The command has no connection.");
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("The connection is not open.");
        }

        if (connection.DiskFull?.CheckWrite(CommandText, connection.Compatibility) is { } diskError)
        {
            throw diskError;
        }

        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (RelationalInMemoryParameter parameter in _parameters)
        {
            parameters[ParameterKey(parameter.ParameterName)] = ToEngineValue(parameter.Value);
        }

        return connection.Session.Execute(CommandText, parameters);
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
    public override ParameterDirection Direction
    {
        get => ParameterDirection.Input;
        set
        {
            if (value != ParameterDirection.Input)
            {
                throw new NotSupportedException("Only input parameters are supported.");
            }
        }
    }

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
