using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Manages the lifetime of named, process-wide in-memory relational databases.
/// </summary>
/// <remarks>
/// A named database lives as long as at least one connection to it is open. The provider keeps one
/// connection per named database open (the "keep-alive" connection) so the schema and data survive
/// between DbContext instances, the same way the EF Core InMemory provider behaves. Call
/// <see cref="Drop"/> to release the keep-alive connection and discard the database.
/// <para>
/// A database created by <c>UseRelationalInMemory()</c> without a name is not registered here. It is
/// released when the options that own it are garbage collected, or when <c>EnsureDeleted</c> runs.
/// </para>
/// </remarks>
public static class RelationalInMemoryDatabase
{
    // Lazy values guarantee that only one keep-alive connection is ever opened per name, even when
    // several threads race to create it: losing Lazy instances are never evaluated.
    private static readonly ConcurrentDictionary<string, Lazy<SqliteConnection>> KeepAliveConnections =
        new(StringComparer.Ordinal);

    // Serializes schema creation per database, so concurrent EnsureCreated calls cannot race.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SchemaGates = new(StringComparer.Ordinal);

    /// <summary>
    /// Builds the connection string used for the named in-memory database.
    /// </summary>
    /// <param name="databaseName">The database name.</param>
    /// <returns>A shared-cache, in-memory connection string.</returns>
    public static string GetConnectionString(string databaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        return new SqliteConnectionStringBuilder
        {
            DataSource = databaseName,
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
    }

    /// <summary>
    /// Returns <see langword="true"/> when the named database is currently alive.
    /// </summary>
    public static bool Exists(string databaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        return KeepAliveConnections.ContainsKey(databaseName);
    }

    /// <summary>
    /// Discards the named database and all of its data. Returns <see langword="false"/> when no such database is alive.
    /// Contexts that still have an open connection keep working until they close it.
    /// </summary>
    public static bool Drop(string databaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        if (!KeepAliveConnections.TryRemove(databaseName, out var keepAlive))
        {
            return false;
        }

        SchemaGates.TryRemove(databaseName, out _);
        keepAlive.Value.Dispose();
        return true;
    }

    internal static void EnsureAlive(string databaseName)
    {
        var keepAlive = KeepAliveConnections.GetOrAdd(
            databaseName,
            static name => new Lazy<SqliteConnection>(() => OpenKeepAlive(name)));

        _ = keepAlive.Value;
    }

    internal static SemaphoreSlim SchemaGate(string databaseName)
        => SchemaGates.GetOrAdd(databaseName, static _ => new SemaphoreSlim(1, 1));

    internal static void ForgetSchemaGate(string databaseName)
        => SchemaGates.TryRemove(databaseName, out _);

    internal static SqliteConnection OpenKeepAlive(string databaseName)
    {
        var connection = new SqliteConnection(GetConnectionString(databaseName));
        connection.Open();
        return connection;
    }
}
