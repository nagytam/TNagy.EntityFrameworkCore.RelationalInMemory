using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Applies the provider's integrity settings to every connection as soon as it opens.
/// </summary>
/// <remarks>
/// SQLite keeps <c>PRAGMA foreign_keys</c> off per connection, so it has to be set each time a
/// connection is opened. Doing it here guarantees that foreign keys are enforced for every
/// DbContext, including ones that reopen their connection after a transaction.
/// </remarks>
internal sealed class RelationalInMemoryConnectionInterceptor : DbConnectionInterceptor
{
    private readonly string _foreignKeysPragma;

    public RelationalInMemoryConnectionInterceptor(bool enforceForeignKeys)
    {
        _foreignKeysPragma = enforceForeignKeys
            ? "PRAGMA foreign_keys = ON;"
            : "PRAGMA foreign_keys = OFF;";
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        => ApplyPragmas(connection);

    public override Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ApplyPragmas(connection);
        return Task.CompletedTask;
    }

    private void ApplyPragmas(DbConnection connection)
    {
        if (connection is not SqliteConnection)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.CommandText = _foreignKeysPragma;
        command.ExecuteNonQuery();
    }
}
