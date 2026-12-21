using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class TransactionIsolationTests : RelationalInMemoryTestBase
{
    // Another connection holds the database's writer lock.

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
        // One writer at a time: the second writer waits for the lock, then fails once the lock timeout expires.
        RelationalInMemoryDatabase.SetLockTimeout(DatabaseName, TimeSpan.FromSeconds(1));
        using var first = CreateContext();
        using var firstTransaction = first.Database.BeginTransaction();
        first.Customers.Add(new Customer { Name = "Holder" });
        first.SaveChanges();

        using var second = CreateContext();
        second.Customers.Add(new Customer { Name = "Waiter" });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => second.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.LockTimeout, ErrorCodeOf(exception));

        firstTransaction.Rollback();
    }

    [TestMethod]
    public void SnapshotIsolation_ReadsTheStateItBeganWith()
    {
        using var reader = CreateContext();
        using var readerTransaction = reader.Database.BeginTransaction(IsolationLevel.Snapshot);
        Assert.AreEqual(0, reader.Customers.Count());

        using (var writer = CreateContext())
        {
            writer.Customers.Add(new Customer { Name = "Later" });
            writer.SaveChanges();
        }

        Assert.AreEqual(0, reader.Customers.Count(), "the snapshot must not see the later commit");
        readerTransaction.Commit();

        using var afterwards = CreateContext();
        Assert.AreEqual(1, afterwards.Customers.Count());
    }

    [TestMethod]
    public void SnapshotIsolation_FirstCommitterWins_WhenTheSameTableChanged()
    {
        using var first = CreateContext();
        using var second = CreateContext();
        using var firstTransaction = first.Database.BeginTransaction(IsolationLevel.Snapshot);
        using var secondTransaction = second.Database.BeginTransaction(IsolationLevel.Snapshot);

        first.Customers.Add(new Customer { Name = "First" });
        first.SaveChanges();
        firstTransaction.Commit();

        second.Customers.Add(new Customer { Name = "Second" });
        second.SaveChanges();
        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() => secondTransaction.Commit());

        Assert.AreEqual(RelationalInMemoryErrorCode.WriteConflict, exception.Code);
    }

    [TestMethod]
    public void Transaction_ReportsItsIsolationLevel()
    {
        using var context = CreateContext();
        using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);

        Assert.AreEqual(IsolationLevel.Serializable, transaction.GetDbTransaction().IsolationLevel);
    }
}
