using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Manages the lifetime of named, process-wide in-memory relational databases.
/// </summary>
/// <remarks>
/// A named database lives as long as at least one connection to it is open. The provider keeps one
/// connection per database open (the "keep-alive" connection) so the schema and data survive between
/// DbContext instances, the same way the EF Core InMemory provider behaves. Call <see cref="Drop"/> to
/// release the keep-alive connection and discard the database.
/// </remarks>
public static class RelationalInMemoryDatabase
{
    private static readonly ConcurrentDictionary<string, SqliteConnection> KeepAliveConnections = new(StringComparer.Ordinal);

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
    /// Contexts that are still open against the database keep working until they close their connections.
    /// </summary>
    public static bool Drop(string databaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        if (!KeepAliveConnections.TryRemove(databaseName, out var connection))
        {
            return false;
        }

        connection.Dispose();
        return true;
    }

    internal static void EnsureAlive(string databaseName)
    {
        KeepAliveConnections.GetOrAdd(databaseName, static name =>
        {
            var connection = new SqliteConnection(GetConnectionString(name));
            connection.Open();
            return connection;
        });
    }
}
