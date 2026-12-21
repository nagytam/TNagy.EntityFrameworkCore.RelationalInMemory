using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Applies the provider's integrity settings to every connection as soon as it opens, and keeps the
/// database alive while connections use it.
/// </summary>
/// <remarks>
/// SQLite keeps <c>PRAGMA foreign_keys</c> off per connection, so it has to be set each time a
/// connection is opened. The setting is read from the owning context's options, so the last
/// <c>UseRelationalInMemory</c> call wins. One shared instance is used, so repeated calls do not
/// stack interceptors.
/// </remarks>
internal sealed class RelationalInMemoryConnectionInterceptor : DbConnectionInterceptor
{
    public static readonly RelationalInMemoryConnectionInterceptor Instance = new();

    private RelationalInMemoryConnectionInterceptor()
    {
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (connection is not SqliteConnection)
        {
            return;
        }

        var extension = ExtensionFor(eventData);
        extension?.EnsureStorage();

        using var command = connection.CreateCommand();
        command.CommandText = PragmaFor(extension);
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (connection is not SqliteConnection)
        {
            return;
        }

        var extension = ExtensionFor(eventData);
        extension?.EnsureStorage();

        await using var command = connection.CreateCommand();
        command.CommandText = PragmaFor(extension);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static RelationalInMemoryOptionsExtension? ExtensionFor(ConnectionEndEventData eventData)
    {
        if (eventData.Context is not { } context)
        {
            return null;
        }

        var options = ((IInfrastructure<IServiceProvider>)context).Instance.GetService(typeof(IDbContextOptions)) as IDbContextOptions;
        return options?.FindExtension<RelationalInMemoryOptionsExtension>();
    }

    private static string PragmaFor(RelationalInMemoryOptionsExtension? extension)
        => (extension?.EnforceForeignKeys ?? true) ? "PRAGMA foreign_keys = ON;" : "PRAGMA foreign_keys = OFF;";
}
