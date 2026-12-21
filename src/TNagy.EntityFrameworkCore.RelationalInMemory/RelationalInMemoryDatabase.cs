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

    internal static InMemoryDatabase Acquire(string databaseName) =>
        Databases.GetOrAdd(databaseName, static name => new InMemoryDatabase(name));
}
