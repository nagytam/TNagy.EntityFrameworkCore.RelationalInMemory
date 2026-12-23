using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Tests of the lock inspector: the writer lock, its holder, and every open transaction.</summary>
[TestClass]
public class LockInspectorTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void Inspect_UnknownDatabase_ReturnsNull()
    {
        Assert.IsNull(RelationalInMemoryDatabase.InspectLocks($"missing-{Guid.NewGuid():N}"));
    }

    [TestMethod]
    public void Inspect_IdleDatabase_HasNoLockAndNoTransactions()
    {
        using var context = CreateContext();

        var state = RelationalInMemoryDatabase.InspectLocks(DatabaseName);

        Assert.IsNotNull(state);
        Assert.AreEqual(DatabaseName, state.DatabaseName);
        Assert.IsFalse(state.WriterLockHeld);
        Assert.IsNull(state.Holder);
        Assert.AreEqual(0, state.Transactions.Count);
        Assert.AreEqual(0, state.WaitingCount);
    }

    [TestMethod]
    public void Inspect_TransactionWithWrite_HoldsTheWriterLock()
    {
        using var context = CreateContext();
        using var transaction = context.Database.BeginTransaction();
        context.Customers.Add(new Customer { Name = "Ada" });
        context.SaveChanges();

        var state = RelationalInMemoryDatabase.InspectLocks(DatabaseName)!;

        Assert.IsTrue(state.WriterLockHeld);
        Assert.AreEqual(1, state.Transactions.Count);
        var open = state.Transactions[0];
        Assert.IsTrue(open.HoldsWriterLock);
        Assert.IsFalse(open.WaitingForWriterLock);
        Assert.AreEqual(0, open.SavepointCount);
        Assert.AreEqual(open, state.Holder);
        Assert.AreEqual(IsolationLevel.Serializable, open.Isolation);
    }

    [TestMethod]
    public void Inspect_TransactionThatOnlyReads_DoesNotTakeTheLock()
    {
        using var context = CreateContext();
        using var transaction = context.Database.BeginTransaction();
        _ = context.Customers.ToList();

        var state = RelationalInMemoryDatabase.InspectLocks(DatabaseName)!;

        Assert.IsFalse(state.WriterLockHeld);
        Assert.IsNull(state.Holder);
        Assert.AreEqual(1, state.Transactions.Count);
        Assert.IsFalse(state.Transactions[0].HoldsWriterLock);
    }

    [TestMethod]
    public void Inspect_Savepoint_IsCountedOnTheTransaction()
    {
        using var context = CreateContext();
        using var transaction = context.Database.BeginTransaction();
        context.Customers.Add(new Customer { Name = "Ada" });
        context.SaveChanges();
        transaction.CreateSavepoint("before_more");

        var open = RelationalInMemoryDatabase.InspectLocks(DatabaseName)!.Holder!;

        Assert.AreEqual(1, open.SavepointCount);
    }

    [TestMethod]
    public void Inspect_AfterCommitOrRollback_TheLockIsReleased()
    {
        using var context = CreateContext();

        using (var committed = context.Database.BeginTransaction())
        {
            context.Customers.Add(new Customer { Name = "Ada" });
            context.SaveChanges();
            committed.Commit();
        }

        Assert.AreEqual(0, RelationalInMemoryDatabase.InspectLocks(DatabaseName)!.Transactions.Count);

        using (var rolledBack = context.Database.BeginTransaction())
        {
            context.Customers.Add(new Customer { Name = "Grace" });
            context.SaveChanges();
            Assert.IsTrue(RelationalInMemoryDatabase.InspectLocks(DatabaseName)!.WriterLockHeld);
            rolledBack.Rollback();
        }

        var state = RelationalInMemoryDatabase.InspectLocks(DatabaseName)!;
        Assert.IsFalse(state.WriterLockHeld);
        Assert.AreEqual(0, state.Transactions.Count);
    }

    [TestMethod]
    public void Inspect_SecondWriter_IsReportedAsWaiting()
    {
        using var first = CreateContext();
        using var second = new TestDbContext(OptionsFor(DatabaseName));

        using var holder = first.Database.BeginTransaction();
        first.Customers.Add(new Customer { Name = "Ada" });
        first.SaveChanges();
        var holderId = RelationalInMemoryDatabase.InspectLocks(DatabaseName)!.Holder!.Id;

        var waiter = Task.Run(() =>
        {
            using var transaction = second.Database.BeginTransaction();
            second.Customers.Add(new Customer { Name = "Grace" });
            second.SaveChanges();
            transaction.Commit();
        });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (RelationalInMemoryDatabase.InspectLocks(DatabaseName)!.WaitingCount == 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }

        var waiting = RelationalInMemoryDatabase.InspectLocks(DatabaseName)!;
        Assert.AreEqual(1, waiting.WaitingCount);
        Assert.AreEqual(holderId, waiting.Holder!.Id);
        Assert.AreEqual(2, waiting.Transactions.Count);
        Assert.IsTrue(waiting.Transactions.Single(t => t.WaitingForWriterLock).Id != holderId);

        holder.Rollback();
        Assert.IsTrue(waiter.Wait(TimeSpan.FromSeconds(10)), "the waiting writer did not finish");

        var after = RelationalInMemoryDatabase.InspectLocks(DatabaseName)!;
        Assert.AreEqual(0, after.WaitingCount);
        Assert.AreEqual(0, after.Transactions.Count);
    }
}
