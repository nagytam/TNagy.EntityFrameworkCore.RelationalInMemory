using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class TransactionTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void CommittedTransaction_PersistsChanges_ForOtherContexts()
    {
        using (var context = CreateContext())
        using (var transaction = context.Database.BeginTransaction())
        {
            context.Customers.Add(new Customer { Name = "Committed" });
            context.SaveChanges();
            transaction.Commit();
        }

        using var verifier = CreateContext();
        Assert.AreEqual("Committed", verifier.Customers.Single().Name);
    }

    [TestMethod]
    public void RolledBackTransaction_DiscardsChanges()
    {
        using var context = CreateContext();
        using (var transaction = context.Database.BeginTransaction())
        {
            context.Customers.Add(new Customer { Name = "Temporary" });
            context.SaveChanges();
            transaction.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Customers.Count());
    }

    [TestMethod]
    public void UncommittedTransaction_IsRolledBack_WhenDisposed()
    {
        using (var context = CreateContext())
        using (var transaction = context.Database.BeginTransaction())
        {
            context.Customers.Add(new Customer { Name = "Forgotten" });
            context.SaveChanges();
            // no Commit: dispose must roll back
        }

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Customers.Count());
    }

    [TestMethod]
    public void ConstraintViolationInsideTransaction_LeavesNoPartialWrites_AfterRollback()
    {
        using var context = CreateContext();
        using (var transaction = context.Database.BeginTransaction())
        {
            context.Customers.Add(new Customer { Name = "Frank" });
            context.SaveChanges();

            context.Orders.Add(new Order { CustomerId = 12345 });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

            transaction.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Customers.Count());
    }

    [TestMethod]
    public void Savepoint_RollbackToSavepoint_KeepsWorkBeforeIt()
    {
        using var context = CreateContext();
        using (var transaction = context.Database.BeginTransaction())
        {
            context.Customers.Add(new Customer { Name = "Kept" });
            context.SaveChanges();

            transaction.CreateSavepoint("before-discarded");

            context.Customers.Add(new Customer { Name = "Discarded" });
            context.SaveChanges();

            transaction.RollbackToSavepoint("before-discarded");
            transaction.Commit();
        }

        using var verifier = CreateContext();
        CollectionAssert.AreEqual(new[] { "Kept" }, verifier.Customers.Select(c => c.Name).ToList());
    }

    [TestMethod]
    public void Savepoint_ReleasedSavepoint_KeepsWorkOnCommit()
    {
        using var context = CreateContext();
        using (var transaction = context.Database.BeginTransaction())
        {
            transaction.CreateSavepoint("sp");
            context.Customers.Add(new Customer { Name = "Released" });
            context.SaveChanges();
            transaction.ReleaseSavepoint("sp");
            transaction.Commit();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(1, verifier.Customers.Count());
    }

    [TestMethod]
    public void Transaction_CanNotBeNested_UsingAnotherBeginTransaction()
    {
        using var context = CreateContext();
        using var transaction = context.Database.BeginTransaction();

        Assert.ThrowsExactly<InvalidOperationException>(() => context.Database.BeginTransaction());
    }

    [TestMethod]
    public void SaveChanges_OutsideExplicitTransaction_IsAtomic()
    {
        using var context = CreateContext();
        context.Customers.Add(new Customer { Name = "Atomic" });
        context.Orders.Add(new Order { CustomerId = 555 });

        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Customers.Count());
    }

    [TestMethod]
    public void ForeignKeyCascade_IsRolledBack_WithTransaction()
    {
        using (var seed = CreateContext())
        {
            SeedCustomerWithOrder(seed);
        }

        using (var context = CreateContext())
        using (var transaction = context.Database.BeginTransaction())
        {
            context.Customers.Remove(context.Customers.Single());
            context.Orders.RemoveRange(context.Orders.ToList());
            context.SaveChanges();
            transaction.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(1, verifier.Customers.Count());
        Assert.AreEqual(1, verifier.Orders.Count());
    }
}
