using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using TNagy.EntityFrameworkCore.RelationalInMemory.Data;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Reads and writes the __EFMigrationsHistory table of the emulated database. The engine has no catalog views, so
/// existence is answered by the connection's catalog rather than by a query.
/// </summary>
public sealed class RelationalInMemoryHistoryRepository : HistoryRepository
{
    /// <summary>Creates the repository.</summary>
    public RelationalInMemoryHistoryRepository(HistoryRepositoryDependencies dependencies)
        : base(dependencies)
    {
    }

    /// <summary>Not run: <see cref="Exists()"/> asks the catalog directly. Kept so the base class has a query for the table.</summary>
    protected override string ExistsSql => $"SELECT COUNT(*) FROM \"{TableName}\"";

    /// <inheritdoc />
    protected override bool InterpretExistsResult(object? value) => value is not null && Convert.ToInt64(value) != 0L;

    /// <inheritdoc />
    public override bool Exists()
    {
        var opened = Dependencies.Connection.Open();
        try
        {
            return ((RelationalInMemoryConnection)Connection.DbConnection).HasTable(TableName);
        }
        finally
        {
            if (opened)
            {
                Dependencies.Connection.Close();
            }
        }
    }

    /// <inheritdoc />
    public override async Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Exists();
    }

    /// <inheritdoc />
    public override string GetCreateIfNotExistsScript() =>
        GetCreateScript().Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ", StringComparison.Ordinal);

    /// <inheritdoc />
    public override string GetBeginIfNotExistsScript(string migrationId) => string.Empty;

    /// <inheritdoc />
    public override string GetBeginIfExistsScript(string migrationId) => string.Empty;

    /// <inheritdoc />
    public override string GetEndIfScript() => string.Empty;

    /// <summary>The history is updated in the same transaction as the migration it records.</summary>
    public override LockReleaseBehavior LockReleaseBehavior => LockReleaseBehavior.Transaction;

    /// <summary>The engine serialises writers, so no separate migration lock is taken.</summary>
    public override IMigrationsDatabaseLock AcquireDatabaseLock() => new NoLock(this);

    /// <inheritdoc />
    public override Task<IMigrationsDatabaseLock> AcquireDatabaseLockAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IMigrationsDatabaseLock>(new NoLock(this));

    private IRelationalConnection Connection => Dependencies.Connection;

    private sealed class NoLock(IHistoryRepository historyRepository) : IMigrationsDatabaseLock
    {
        public IHistoryRepository HistoryRepository { get; } = historyRepository;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
