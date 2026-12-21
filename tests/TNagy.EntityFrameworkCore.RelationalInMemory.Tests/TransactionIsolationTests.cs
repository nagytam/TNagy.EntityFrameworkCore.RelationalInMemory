using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class TransactionIsolationTests : RelationalInMemoryTestBase
{
    // SQLITE_LOCKED_SHAREDCACHE: another connection of the same shared cache holds a write lock on the table.
    private const int SqliteLockedSharedCache = 262;

    [TestMethod]
    public void ReadUncommitted_SeesRowsOfAnotherOpenTransaction()
    {
        using var writer = CreateContext();
        using var writerTransaction = writer.Database.BeginTransaction();
        writer.Customers.Add(new Customer { Name = "Dirty" });
        writer.SaveChanges();

        using var reader = CreateContext();
        using var readerTransaction = reader.Database.BeginTransaction(IsolationLevel.ReadUncommitted);

        Assert.AreEqual(1, reader.Customers.Count());

        readerTransaction.Rollback();
        writerTransaction.Rollback();
    }

    [TestMethod]
    public void ConcurrentWriter_WhileAnotherTransactionWritesTheSameTable_IsRejected()
    {
        // Shared-cache mode locks whole tables. The second writer waits for the driver's busy timeout (about 30 seconds)
        // and then fails, so writers that share a database should be serialised rather than run in parallel.
        using var first = CreateContext();
        using var firstTransaction = first.Database.BeginTransaction();
        first.Customers.Add(new Customer { Name = "Holder" });
        first.SaveChanges();

        using var second = CreateContext();
        second.Customers.Add(new Customer { Name = "Waiter" });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => second.SaveChanges());

        Assert.AreEqual(SqliteLockedSharedCache, SqliteExtendedErrorCode(exception));

        firstTransaction.Rollback();
    }

    [TestMethod]
    public void SnapshotIsolation_IsNotSupported()
    {
        using var context = CreateContext();

        Assert.ThrowsExactly<ArgumentException>(() => context.Database.BeginTransaction(IsolationLevel.Snapshot));
    }

    [TestMethod]
    public void Transaction_ReportsItsIsolationLevel()
    {
        using var context = CreateContext();
        using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);

        Assert.AreEqual(IsolationLevel.Serializable, transaction.GetDbTransaction().IsolationLevel);
    }
}
