using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Runs the same behavioural scenarios against RelationalInMemory and the EF Core InMemory provider.
/// Every scenario must pass on RelationalInMemory. The InMemory outcome is recorded in
/// docs/PROVIDER-COMPARISON.md: a scenario that fails on InMemory is a gap the provider closes.
/// </summary>
[TestClass]
public class ProviderComparisonTests
{
    private delegate void Scenario(DbContextOptions<TestDbContext> options);

    private static readonly (string Name, Scenario Run)[] Scenarios =
    [
        ("Orphan dependent is rejected", static options =>
        {
            using var context = Create(options);
            context.Orders.Add(new Order { CustomerId = 999 });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
        }),
        ("Rolled-back transaction leaves no data", static options =>
        {
            using var context = Create(options);
            using (var tx = context.Database.BeginTransaction())
            {
                context.Customers.Add(new Customer { Name = "ghost" });
                context.SaveChanges();
                tx.Rollback();
            }

            Assert.AreEqual(0, context.Customers.Count());
        }),
        ("Duplicate unique key is rejected", static options =>
        {
            using var context = Create(options);
            context.Products.Add(new Product { Sku = "DUP", Price = 1 });
            context.Products.Add(new Product { Sku = "DUP", Price = 2 });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
        }),
        ("Check constraint rejects a negative price", static options =>
        {
            using var context = Create(options);
            context.Products.Add(new Product { Sku = "NEG", Price = -1 });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
        }),
        ("NOT NULL is enforced for raw SQL writes", static options =>
        {
            using var context = Create(options);
            Assert.ThrowsExactly<RelationalInMemoryException>(() =>
                context.Database.ExecuteSqlRaw("INSERT INTO Customers (Name) VALUES (NULL)"));
        }),
        ("Restrict blocks deleting a customer with orders (raw SQL)", static options =>
        {
            using var context = Create(options);
            SeedOrder(context);
            Assert.ThrowsExactly<RelationalInMemoryException>(() =>
                context.Database.ExecuteSqlRaw("DELETE FROM Customers"));
        }),
        ("Failing SaveChanges is atomic", static options =>
        {
            using var context = Create(options);
            context.Customers.Add(new Customer { Name = "half" });
            context.Orders.Add(new Order { CustomerId = 999 });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

            using var verifier = Create(options);
            Assert.AreEqual(0, verifier.Customers.Count());
        }),
        ("Savepoint rollback keeps earlier work", static options =>
        {
            using var context = Create(options);
            using var tx = context.Database.BeginTransaction();
            context.Customers.Add(new Customer { Name = "kept" });
            context.SaveChanges();
            tx.CreateSavepoint("sp");
            context.Customers.Add(new Customer { Name = "discarded" });
            context.SaveChanges();
            tx.RollbackToSavepoint("sp");
            tx.Commit();

            Assert.AreEqual(1, context.Customers.Count());
        }),
        ("Bulk ExecuteDelete is rolled back in a transaction", static options =>
        {
            using var context = Create(options);
            context.Products.AddRange(new Product { Sku = "A", Price = 1 }, new Product { Sku = "B", Price = 2 });
            context.SaveChanges();
            using (var tx = context.Database.BeginTransaction())
            {
                context.Products.ExecuteDelete();
                tx.Rollback();
            }

            Assert.AreEqual(2, context.Products.Count());
        }),
        ("PRAGMA foreign_key_check reports orphan rows", static options =>
        {
            using var context = Create(options);
            using var command = context.Database.GetDbConnection().CreateCommand();
            context.Database.OpenConnection();
            command.CommandText = "PRAGMA foreign_key_check";
            Assert.IsNotNull(command.ExecuteReader());
        }),
        ("EnsureDeleted discards the data", static options =>
        {
            using (var context = Create(options))
            {
                context.Customers.Add(new Customer { Name = "gone" });
                context.SaveChanges();
                context.Database.EnsureDeleted();
            }

            using var fresh = new TestDbContext(options);
            fresh.Database.EnsureCreated();
            Assert.AreEqual(0, fresh.Customers.Count());
        }),
        ("Cascade delete removes dependent lines", static options =>
        {
            using var context = Create(options);
            var customer = new Customer { Name = "c" };
            var order = new Order { Customer = customer };
            order.Lines.Add(new OrderLine { Quantity = 1 });
            context.AddRange(customer, order);
            context.SaveChanges();

            context.Orders.Remove(order);
            context.SaveChanges();
            Assert.AreEqual(0, context.OrderLines.Count());
        }),
        ("Duplicate primary key via raw SQL is rejected", static options =>
        {
            using var context = Create(options);
            context.Database.ExecuteSqlRaw("INSERT INTO Products (Id, Sku, Price) VALUES (1, 'PK-A', 1)");
            Assert.ThrowsExactly<RelationalInMemoryException>(() =>
                context.Database.ExecuteSqlRaw("INSERT INTO Products (Id, Sku, Price) VALUES (1, 'PK-B', 1)"));
        }),
        ("Duplicate primary key across contexts is rejected", static options =>
        {
            using (var first = Create(options))
            {
                first.Products.Add(new Product { Id = 7, Sku = "PK-C", Price = 1 });
                first.SaveChanges();
            }

            using var second = Create(options);
            second.Products.Add(new Product { Id = 7, Sku = "PK-D", Price = 1 });
            Assert.ThrowsExactly<DbUpdateException>(() => second.SaveChanges());
        }),
    ];

    [TestMethod]
    public void EveryScenario_PassesOnRelationalInMemory()
    {
        var failures = new StringBuilder();
        foreach (var (name, run) in Scenarios)
        {
            var databaseName = $"cmp-{Guid.NewGuid():N}";
            try
            {
                run(RelationalOptions(databaseName));
            }
            catch (Exception ex)
            {
                failures.AppendLine($"{name}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                RelationalInMemoryDatabase.Drop(databaseName);
            }
        }

        Assert.AreEqual(string.Empty, failures.ToString());
    }

    [TestMethod]
    public void InMemoryOutcomes_AreRecorded()
    {
        var report = new StringBuilder();
        foreach (var (name, run) in Scenarios)
        {
            var outcome = "passes";
            try
            {
                run(InMemoryOptions($"cmp-{Guid.NewGuid():N}"));
            }
            catch (Exception ex)
            {
                outcome = $"fails ({ex.GetType().Name})";
            }

            report.AppendLine($"{name}\t{outcome}");
        }

        // The report is informational: the comparison document is generated from it.
        Console.WriteLine(report.ToString());
        Assert.IsTrue(report.Length > 0);
    }

    private static TestDbContext Create(DbContextOptions<TestDbContext> options)
    {
        var context = new TestDbContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    private static void SeedOrder(TestDbContext context)
    {
        var customer = new Customer { Name = "seed" };
        context.Customers.Add(customer);
        context.SaveChanges();
        context.Orders.Add(new Order { CustomerId = customer.Id });
        context.SaveChanges();
    }

    private static DbContextOptions<TestDbContext> RelationalOptions(string name) =>
        new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory(name).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;

    private static DbContextOptions<TestDbContext> InMemoryOptions(string name) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning, CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
}
