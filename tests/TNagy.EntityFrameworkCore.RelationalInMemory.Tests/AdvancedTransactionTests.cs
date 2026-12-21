using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class AdvancedTransactionTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void NestedSavepoints_RollbackToMiddle_DiscardsInnerAndLaterWork_KeepsOuter()
    {
        using var context = CreateContext();
        using var tx = context.Database.BeginTransaction();

        context.Customers.Add(new Customer { Name = "outer" });
        context.SaveChanges();

        tx.CreateSavepoint("middle");
        context.Customers.Add(new Customer { Name = "middle" });
        context.SaveChanges();

        tx.CreateSavepoint("inner");
        context.Customers.Add(new Customer { Name = "inner" });
        context.SaveChanges();

        tx.RollbackToSavepoint("middle");
        // Rolled-back rows must also leave the change tracker; the engine may reuse their row ids.
        context.ChangeTracker.Clear();
        context.Customers.Add(new Customer { Name = "after" });
        context.SaveChanges();
        tx.Commit();

        using var verifier = CreateContext();
        CollectionAssert.AreEqual(new[] { "outer", "after" },
            verifier.Customers.OrderBy(c => c.Id).Select(c => c.Name).ToList());
    }

    [TestMethod]
    public void ForeignKeyViolation_InsideSavepoint_CanBeRolledBack_AndTransactionCommits()
    {
        using var context = CreateContext();
        using var tx = context.Database.BeginTransaction();

        context.Customers.Add(new Customer { Name = "valid" });
        context.SaveChanges();

        tx.CreateSavepoint("risky");
        context.Orders.Add(new Order { CustomerId = 9999 });
        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
        tx.RollbackToSavepoint("risky");

        // The failed insert must be gone from the change tracker too, so the context stays usable.
        context.ChangeTracker.Clear();
        context.Customers.Add(new Customer { Name = "second valid" });
        context.SaveChanges();
        tx.Commit();

        using var verifier = CreateContext();
        Assert.AreEqual(2, verifier.Customers.Count());
        Assert.AreEqual(0, verifier.Orders.Count());
    }

    [TestMethod]
    public void UpdatesAndDeletes_AreRolledBack_ToOriginalValues()
    {
        using (var seed = CreateContext())
        {
            SeedCustomerWithOrder(seed, "original");
        }

        using (var context = CreateContext())
        using (var tx = context.Database.BeginTransaction())
        {
            context.Customers.Single().Name = "changed";
            context.Orders.RemoveRange(context.Orders.ToList());
            context.SaveChanges();
            tx.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual("original", verifier.Customers.Single().Name);
        Assert.AreEqual(1, verifier.Orders.Count());
    }

    [TestMethod]
    public void BulkExecuteDelete_IsRolledBack()
    {
        using (var seed = CreateContext())
        {
            seed.Products.AddRange(Enumerable.Range(1, 10).Select(i => new Product { Sku = $"BULK-{i}", Price = i }));
            seed.SaveChanges();
        }

        using (var context = CreateContext())
        using (var tx = context.Database.BeginTransaction())
        {
            context.Products.Where(p => p.Price > 5).ExecuteDelete();
            Assert.AreEqual(5, context.Products.Count());
            tx.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(10, verifier.Products.Count());
    }

    [TestMethod]
    public void LargeBatch_WithLateForeignKeyViolation_PersistsNothing()
    {
        using var context = CreateContext();
        context.Customers.Add(new Customer { Name = "batch owner" });
        context.SaveChanges();
        var customerId = context.Customers.Single().Id;

        for (var i = 0; i < 500; i++)
        {
            context.Orders.Add(new Order { CustomerId = customerId });
        }

        // One invalid row among 500 valid ones, at the end of the batch.
        context.Orders.Add(new Order { CustomerId = 424242 });

        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Orders.Count(), "all 501 inserts must roll back together");
    }

    [TestMethod]
    public void UncommittedWrites_AreVisibleInsideTheTransaction()
    {
        using var context = CreateContext();
        using var tx = context.Database.BeginTransaction();

        context.Customers.Add(new Customer { Name = "in-flight" });
        context.SaveChanges();

        Assert.AreEqual(1, context.Customers.Count());
        tx.Rollback();
    }

    [TestMethod]
    public void UncommittedWrites_AreNotVisibleToOtherContexts_UntilCommit()
    {
        using var writer = CreateContext();
        using var tx = writer.Database.BeginTransaction();
        writer.Customers.Add(new Customer { Name = "hidden" });
        writer.SaveChanges();

        // The engine may block the reader until the writer's lock timeout instead of returning rows.
        // Either way, the uncommitted row must not be observed.
        try
        {
            using var reader = CreateContext();
            Assert.AreEqual(0, reader.Customers.Count());
        }
        catch (RelationalInMemoryException ex)
        {
            Assert.AreEqual(RelationalInMemoryErrorCode.LockTimeout, ex.Code, "expected a lock timeout");
        }

        tx.Commit();

        using var afterCommit = CreateContext();
        Assert.AreEqual(1, afterCommit.Customers.Count());
    }

    [TestMethod]
    public void TransactionRolledBack_CannotBeCommittedAfterwards()
    {
        using var context = CreateContext();
        var tx = context.Database.BeginTransaction();
        tx.Rollback();

        Assert.ThrowsExactly<InvalidOperationException>(() => tx.Commit());
    }

    [TestMethod]
    public void DisposingContext_WithOpenTransaction_RollsBackOnDispose()
    {
        var context = CreateContext();
        var tx = context.Database.BeginTransaction();
        context.Customers.Add(new Customer { Name = "abandoned" });
        context.SaveChanges();

        tx.Dispose();
        context.Dispose();

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Customers.Count());
    }

    [TestMethod]
    public void ReadYourWrites_ThroughRawSql_InsideTransaction()
    {
        using var context = CreateContext();
        using var tx = context.Database.BeginTransaction();
        context.Customers.Add(new Customer { Name = "raw" });
        context.SaveChanges();

        var count = context.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM Customers").Single();
        Assert.AreEqual(1, count);
        tx.Rollback();
    }

    [TestMethod]
    public void TransactionFailure_LeavesContextUsable_AfterRollback()
    {
        using var context = CreateContext();
        using (var tx = context.Database.BeginTransaction())
        {
            context.Orders.Add(new Order { CustomerId = 1 });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
            tx.Rollback();
        }

        context.ChangeTracker.Clear();
        context.Customers.Add(new Customer { Name = "after failure" });
        context.SaveChanges();

        Assert.AreEqual(1, context.Customers.Count());
    }
}
