using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Documents the behaviour gaps of the EF Core InMemory provider that RelationalInMemory closes.
/// These tests run the same operations against both providers.
/// </summary>
[TestClass]
public class InMemoryComparisonTests
{
    private static DbContextOptions<TestDbContext> InMemoryOptions(string name) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning, CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

    private static DbContextOptions<TestDbContext> RelationalOptions(string name) =>
        new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory(name).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;

    [TestMethod]
    public void InMemory_AcceptsForeignKeyViolation_WhichRelationalInMemoryRejects()
    {
        var inMemoryName = $"cmp-{Guid.NewGuid():N}";
        var relationalName = $"cmp-{Guid.NewGuid():N}";
        try
        {
            using (var inMemory = new TestDbContext(InMemoryOptions(inMemoryName)))
            {
                inMemory.Orders.Add(new Order { CustomerId = 404 });
                inMemory.SaveChanges(); // no error: InMemory does not enforce referential integrity
            }

            using var relational = new TestDbContext(RelationalOptions(relationalName));
            relational.Database.EnsureCreated();
            relational.Orders.Add(new Order { CustomerId = 404 });
            Assert.ThrowsExactly<DbUpdateException>(() => relational.SaveChanges());
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(relationalName);
        }
    }

    [TestMethod]
    public void InMemory_DoesNotRollBack_WhenTransactionIsRolledBack_UnlikeRelationalInMemory()
    {
        var inMemoryName = $"cmp-{Guid.NewGuid():N}";
        var relationalName = $"cmp-{Guid.NewGuid():N}";
        try
        {
            using (var inMemory = new TestDbContext(InMemoryOptions(inMemoryName)))
            using (var tx = inMemory.Database.BeginTransaction())
            {
                inMemory.Customers.Add(new Customer { Name = "ghost" });
                inMemory.SaveChanges();
                tx.Rollback();
            }

            using (var inMemoryVerifier = new TestDbContext(InMemoryOptions(inMemoryName)))
            {
                Assert.AreEqual(1, inMemoryVerifier.Customers.Count(), "InMemory keeps rolled-back data");
            }

            using (var relational = new TestDbContext(RelationalOptions(relationalName)))
            {
                relational.Database.EnsureCreated();
                using var tx = relational.Database.BeginTransaction();
                relational.Customers.Add(new Customer { Name = "ghost" });
                relational.SaveChanges();
                tx.Rollback();
            }

            using var relationalVerifier = new TestDbContext(RelationalOptions(relationalName));
            Assert.AreEqual(0, relationalVerifier.Customers.Count());
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(relationalName);
        }
    }

    [TestMethod]
    public void InMemory_DoesNotRejectDuplicateUniqueKeys_WhichRelationalInMemoryRejects()
    {
        var inMemoryName = $"cmp-{Guid.NewGuid():N}";
        var relationalName = $"cmp-{Guid.NewGuid():N}";
        try
        {
            using (var inMemory = new TestDbContext(InMemoryOptions(inMemoryName)))
            {
                inMemory.Products.Add(new Product { Sku = "DUP", Price = 1 });
                inMemory.Products.Add(new Product { Sku = "DUP", Price = 2 });
                inMemory.SaveChanges();
                Assert.AreEqual(2, inMemory.Products.Count(p => p.Sku == "DUP"));
            }

            using var relational = new TestDbContext(RelationalOptions(relationalName));
            relational.Database.EnsureCreated();
            relational.Products.Add(new Product { Sku = "DUP", Price = 1 });
            relational.Products.Add(new Product { Sku = "DUP", Price = 2 });
            Assert.ThrowsExactly<DbUpdateException>(() => relational.SaveChanges());
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(relationalName);
        }
    }

    [TestMethod]
    public void InMemory_DoesNotEnforceCheckConstraints_WhichRelationalInMemoryRejects()
    {
        var inMemoryName = $"cmp-{Guid.NewGuid():N}";
        var relationalName = $"cmp-{Guid.NewGuid():N}";
        try
        {
            using (var inMemory = new TestDbContext(InMemoryOptions(inMemoryName)))
            {
                inMemory.Products.Add(new Product { Sku = "NEG", Price = -10 });
                inMemory.SaveChanges();
            }

            using var relational = new TestDbContext(RelationalOptions(relationalName));
            relational.Database.EnsureCreated();
            relational.Products.Add(new Product { Sku = "NEG", Price = -10 });
            Assert.ThrowsExactly<DbUpdateException>(() => relational.SaveChanges());
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(relationalName);
        }
    }
}
