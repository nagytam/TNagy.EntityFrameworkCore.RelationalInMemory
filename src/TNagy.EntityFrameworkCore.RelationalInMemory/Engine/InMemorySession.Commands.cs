using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>What a statement leaves for the connection: PRINT output, notifications and cursors.</summary>
internal sealed partial class InMemorySession
{
    private static int _lastProcessId;

    private readonly int _processId = Interlocked.Increment(ref _lastProcessId);

    /// <summary>Signals of the open transaction, which its commit sends, and their number at each savepoint.</summary>
    private readonly List<Signal> _pendingSignals = [];

    private readonly List<int> _signalSavepoints = [];

    /// <summary>Called for each PRINT message.</summary>
    public Action<string>? Message { get; set; }

    /// <summary>Called for each notification on a channel this session listens to: channel, payload, sender.</summary>
    public Action<string, string, int>? Notification { get; set; }

    public int CommandTimeout
    {
        set => _sqliteState.CommandTimeout = value;
    }

    private (Statement Statement, IReadOnlyDictionary<string, object?> Parameters) Unprepare(
        ExecutePreparedStmt execute, IReadOnlyDictionary<string, object?> parameters)
    {
        var (statement, bound) = new Executor(WithTemps(ReadCatalog()), parameters, ForeignKeys) { ConnectionState = _sqliteState }.Bind(execute);
        return (statement, bound);
    }

    private void SendMessages()
    {
        if (_sqliteState.Messages.Count == 0)
        {
            return;
        }

        var messages = _sqliteState.Messages.ToList();
        _sqliteState.Messages.Clear();
        messages.ForEach(m => Message?.Invoke(m));
    }

    /// <summary>After a statement: keeps its signals for the commit, or sends them when there is no transaction.</summary>
    private void SendSignals()
    {
        if (_sqliteState.Signals.Count == 0)
        {
            return;
        }

        var signals = _sqliteState.Signals.ToList();
        _sqliteState.Signals.Clear();
        if (_transaction is not null)
        {
            _pendingSignals.AddRange(signals);
        }
        else
        {
            Apply(signals);
        }
    }

    private void Apply(IReadOnlyList<Signal> signals)
    {
        var sent = new HashSet<Signal>();
        foreach (var signal in signals)
        {
            switch (signal.Kind)
            {
                case "LISTEN":
                    _sqliteState.Channels = _sqliteState.Channels.Add(signal.Channel!);
                    _database.AddListener(this);
                    break;
                case "UNLISTEN":
                    _sqliteState.Channels = signal.Channel is null ? _sqliteState.Channels.Clear() : _sqliteState.Channels.Remove(signal.Channel);
                    break;
                // One transaction sends the same channel and payload once.
                case "NOTIFY" when sent.Add(signal):
                    _database.Notify(signal.Channel!, signal.Payload, _processId);
                    break;
            }
        }
    }

    internal void Deliver(string channel, string payload, int sender)
    {
        if (_sqliteState.Channels.Contains(channel))
        {
            Notification?.Invoke(channel, payload, sender);
        }
    }

    private void SaveSignals(int savepoints)
    {
        _signalSavepoints.RemoveRange(savepoints - 1, _signalSavepoints.Count - (savepoints - 1));
        _signalSavepoints.Add(_pendingSignals.Count);
    }

    private void RestoreSignals(int savepoint)
    {
        var count = _signalSavepoints[savepoint];
        _pendingSignals.RemoveRange(count, _pendingSignals.Count - count);
    }

    /// <summary>Closes what ends with a transaction, and on a rollback removes what the transaction declared.</summary>
    private void EndCursors()
    {
        foreach (var (name, cursor) in _sqliteState.Cursors.ToList())
        {
            if (cursor.EndsWithTransaction || cursor.Uncommitted)
            {
                _sqliteState.Cursors.Remove(name);
            }
        }
    }

    private void KeepCursors()
    {
        foreach (var cursor in _sqliteState.Cursors.Values)
        {
            cursor.Uncommitted = false;
        }
    }
}
