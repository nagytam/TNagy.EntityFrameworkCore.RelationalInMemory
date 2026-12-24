namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>What the server functions read about a connection: @@SPID, @@ERROR, @@TRANCOUNT, ROW_COUNT and the named locks.</summary>
internal sealed partial class SqliteConnectionState
{
    private static long _lastSessionId;

    public long SessionId { get; } = 50 + Interlocked.Increment(ref _lastSessionId);

    public InMemoryDatabase? Database { get; set; }

    public Func<bool>? InTransaction { get; set; }

    /// <summary>The error number of the last statement, or 0.</summary>
    public int LastError { get; set; }

    /// <summary>MySQL's ROW_COUNT: the rows the last write changed, and -1 after a query.</summary>
    public long LastRowCount { get; private set; }

    public void StatementEnded(QueryResult result)
    {
        LastError = 0;
        LastRowCount = result.Columns.Length > 0 ? -1 : result.RowsAffected;
    }

    public void ReleaseNamedLocks()
    {
        if (Database is not { } database)
        {
            return;
        }

        lock (database.NamedLocks)
        {
            foreach (var name in database.NamedLocks.Where(l => l.Value.Owner == this).Select(l => l.Key).ToList())
            {
                database.NamedLocks.Remove(name);
            }

            Monitor.PulseAll(database.NamedLocks);
        }
    }
}
