using System.Collections.Concurrent;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Manages the lifetime of named, process-wide in-memory databases.
/// </summary>
/// <remarks>
/// A named database lives in process memory until <see cref="Drop"/> discards it. Contexts that use the same name
/// share it. A database created by <c>UseRelationalInMemory()</c> without a name is owned by its options and is
/// released when they are garbage collected, or when <c>EnsureDeleted</c> empties it.
/// </remarks>
public static class RelationalInMemoryDatabase
{
    private static readonly ConcurrentDictionary<string, InMemoryDatabase> Databases = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns <see langword="true"/> when the named database is currently alive.
    /// </summary>
    public static bool Exists(string databaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        return Databases.ContainsKey(databaseName);
    }

    /// <summary>
    /// Discards the named database and all of its data. Returns <see langword="false"/> when no such database is alive.
    /// Contexts that still hold a connection keep their state until the connection closes.
    /// </summary>
    public static bool Drop(string databaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        return Databases.TryRemove(databaseName, out _);
    }

    /// <summary>
    /// Sets how long a writer waits for another writer's lock before it fails with a lock-timeout error.
    /// The default is 30 seconds. The setting applies to the named database for as long as it is alive.
    /// </summary>
    public static void SetLockTimeout(string databaseName, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout cannot be negative.");
        }

        Acquire(databaseName).LockTimeout = timeout;
    }

    /// <summary>
    /// Reads the lock state of the named database: whether its writer lock is taken, by which transaction, and every open
    /// transaction with its isolation level, start time, savepoints and lock wait. Returns <see langword="null"/> when no
    /// such database is alive.
    /// </summary>
    /// <remarks>
    /// Use it to see why a write is blocked: a transaction that holds the lock and was never committed, or a second writer
    /// that is waiting for it. Only named databases can be inspected; a database created without a name is owned by its
    /// options and is not in the process-wide registry.
    /// </remarks>
    public static DatabaseLockState? InspectLocks(string databaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        return Databases.TryGetValue(databaseName, out var database) ? database.InspectLocks() : null;
    }

    internal static InMemoryDatabase Acquire(string databaseName) =>
        Databases.GetOrAdd(databaseName, static name => new InMemoryDatabase(name));
}
