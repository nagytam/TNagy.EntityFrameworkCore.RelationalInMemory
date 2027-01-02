namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// One in-memory database: its committed catalog, the single-writer lock, and the commit step.
/// </summary>
/// <remarks>
/// Readers never block: they read a published catalog. Writers serialise on <see cref="WriterLock"/>, which a
/// transaction holds from its first write until it commits or rolls back. A commit publishes the changed tables
/// under <c>_publishGate</c> and fails when a snapshot transaction's table was changed by another commit after
/// the snapshot began (first committer wins).
/// </remarks>
internal sealed class InMemoryDatabase
{
    private readonly object _publishGate = new();

    public InMemoryDatabase(string name)
    {
        Name = name;
        Committed = new Catalog();
    }

    public string Name { get; }

    /// <summary>MySQL's named locks (GET_LOCK): the session that holds each, and how many times it took it.</summary>
    public Dictionary<string, (SqliteConnectionState Owner, int Count)> NamedLocks { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The latest committed state. Replaced, never changed, on each commit.</summary>
    public volatile Catalog Committed;

    /// <summary>The working state of the transaction that currently holds the writer lock, for read uncommitted readers.</summary>
    public volatile Catalog? ActiveWorking;

    public SemaphoreSlim WriterLock { get; } = new(1, 1);

    private readonly object _registry = new();
    private readonly List<InMemorySession.Transaction> _openTransactions = [];
    private long _lastTransactionId;

    private readonly List<InMemorySession> _listeners = [];

    /// <summary>Adds a session that has run LISTEN, once.</summary>
    public void AddListener(InMemorySession session)
    {
        lock (_listeners)
        {
            if (!_listeners.Contains(session))
            {
                _listeners.Add(session);
            }
        }
    }

    public void RemoveListener(InMemorySession session)
    {
        lock (_listeners)
        {
            _listeners.Remove(session);
        }
    }

    /// <summary>Sends a notification to every session that listens to the channel, on the caller's thread.</summary>
    public void Notify(string channel, string payload, int sender)
    {
        InMemorySession[] listeners;
        lock (_listeners)
        {
            listeners = [.. _listeners];
        }

        foreach (var listener in listeners)
        {
            listener.Deliver(channel, payload, sender);
        }
    }

    /// <summary>Returns the next transaction number of this database. Numbers are not reused.</summary>
    public long NextTransactionId() => Interlocked.Increment(ref _lastTransactionId);

    /// <summary>Adds a transaction to the list of open transactions that the lock inspector reads.</summary>
    public void Register(InMemorySession.Transaction transaction)
    {
        lock (_registry)
        {
            _openTransactions.Add(transaction);
        }
    }

    /// <summary>Removes a transaction that has committed or rolled back.</summary>
    public void Unregister(InMemorySession.Transaction transaction)
    {
        lock (_registry)
        {
            _openTransactions.Remove(transaction);
        }
    }

    /// <summary>Reads the lock state: the writer lock, its holder, and every open transaction.</summary>
    public DatabaseLockState InspectLocks()
    {
        lock (_registry)
        {
            var transactions = _openTransactions
                .Select(t => new OpenTransaction(
                    t.Id,
                    t.Isolation,
                    t.StartedAt,
                    t.HoldsLock,
                    t.WaitingForLock,
                    t.SavepointCount))
                .ToList();

            return new DatabaseLockState(
                Name,
                WriterLock.CurrentCount == 0,
                transactions.FirstOrDefault(t => t.HoldsWriterLock),
                transactions);
        }
    }

    /// <summary>How long a writer waits for the lock before it fails with <see cref="RelationalInMemoryErrorCode.LockTimeout"/>.</summary>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>True when the committed state has at least one table.</summary>
    public bool HasTables() => Committed.Tables.Any();

    /// <summary>Puts a restored database in this one's place, once no transaction is writing.</summary>
    public void Replace(Catalog restored)
    {
        AcquireWriter();
        try
        {
            lock (_publishGate)
            {
                Committed = restored;
            }
        }
        finally
        {
            WriterLock.Release();
        }
    }

    /// <summary>Removes every table and row. Used by <c>EnsureDeleted</c> on an unnamed database.</summary>
    public void Reset()
    {
        lock (_publishGate)
        {
            Committed = new Catalog();
            ActiveWorking = null;
        }
    }

    /// <summary>
    /// Publishes the tables a transaction changed. <paramref name="base"/> is the state the transaction worked from.
    /// </summary>
    /// <exception cref="RelationalInMemoryException">A changed table was also changed by another commit since <paramref name="base"/>.</exception>
    public void Publish(Catalog @base, Catalog working)
    {
        lock (_publishGate)
        {
            var committed = Committed;
            var changed = ChangedTables(@base, working);

            foreach (var name in changed)
            {
                if (!ReferenceEquals(committed.Find(name), @base.Find(name)))
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.WriteConflict,
                        $"Table '{name}' was changed by another transaction after this snapshot began.");
                }
            }

            var merged = committed.Clone();
            if (@base.UserVersion != working.UserVersion)
            {
                merged.UserVersion = working.UserVersion;
            }

            if (@base.Encoding != working.Encoding)
            {
                merged.Encoding = working.Encoding;
            }

            foreach (var name in changed)
            {
                var table = working.Find(name);
                if (table is null)
                {
                    merged.Remove(name);
                }
                else
                {
                    merged.Replace(table);
                }
            }

            // Views, procedures and triggers are published the same way: a changed object replaces the committed one.
            foreach (var key in ChangedObjectKeys(@base, working))
            {
                if (!ReferenceEquals(committed.FindObject(key), @base.FindObject(key)))
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.WriteConflict,
                        $"'{key}' was changed by another transaction after this snapshot began.");
                }

                merged.SetObject(key, working.FindObject(key));
            }

            Committed = merged;
        }
    }

    private static List<string> ChangedObjectKeys(Catalog @base, Catalog working)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        keys.UnionWith(@base.ObjectKeys);
        keys.UnionWith(working.ObjectKeys);
        return keys.Where(k => !ReferenceEquals(@base.FindObject(k), working.FindObject(k))).ToList();
    }

    /// <summary>
    /// Creates the tables that do not exist yet, in one commit. Existing tables are left as they are.
    /// Returns true when this call created at least one table.
    /// </summary>
    public bool CreateTables(IEnumerable<TableDef> definitions)
    {
        var list = definitions.ToList();

        // Fast path: when every table exists, nothing is written, so the writer lock is not needed.
        if (list.All(d => Committed.Contains(d.Name)))
        {
            return false;
        }

        AcquireWriter();
        try
        {
            var baseCatalog = Committed;
            var working = baseCatalog.Clone();
            var created = false;
            foreach (var definition in list)
            {
                if (!working.Contains(definition.Name))
                {
                    working.Add(new TableData(definition));
                    created = true;
                }
            }

            if (created)
            {
                Publish(baseCatalog, working);
            }

            return created;
        }
        finally
        {
            WriterLock.Release();
        }
    }

    /// <summary>Waits for the writer lock; the caller must release it.</summary>
    internal void AcquireWriter()
    {
        if (!WriterLock.Wait(LockTimeout))
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.LockTimeout,
                $"Database '{Name}' is locked by another writer; the lock timeout of {LockTimeout.TotalSeconds:0} seconds expired.");
        }
    }

    /// <summary>True when a commit has changed any table since <paramref name="snapshot"/> was the committed state.</summary>
    public bool ChangedSince(Catalog snapshot) => ChangedTables(snapshot, Committed).Count > 0;

    private static List<string> ChangedTables(Catalog @base, Catalog working)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in @base.Tables)
        {
            names.Add(table.Def.Name);
        }

        foreach (var table in working.Tables)
        {
            names.Add(table.Def.Name);
        }

        return names.Where(n => !ReferenceEquals(@base.Find(n), working.Find(n))).ToList();
    }
}
