using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class RegressionTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void EnsureDeleted_DiscardsDataAndKeepAlive()
    {
        using (var context = CreateContext())
        {
            context.Customers.Add(new Customer { Name = "to delete" });
            context.SaveChanges();

            Assert.IsTrue(context.Database.EnsureDeleted());
        }

        Assert.IsFalse(RelationalInMemoryDatabase.Exists(DatabaseName));
        using var fresh = new TestDbContext(OptionsFor(DatabaseName));
        Assert.IsTrue(fresh.Database.EnsureCreated(), "the schema is gone, so it must be created again");
        Assert.AreEqual(0, fresh.Customers.Count());
    }

    [TestMethod]
    public async Task EnsureDeletedAsync_DiscardsData()
    {
        using (var context = CreateContext())
        {
            context.Customers.Add(new Customer { Name = "async delete" });
            context.SaveChanges();
            Assert.IsTrue(await context.Database.EnsureDeletedAsync());
        }

        using var fresh = new TestDbContext(OptionsFor(DatabaseName));
        Assert.IsTrue(await fresh.Database.EnsureCreatedAsync());
        Assert.AreEqual(0, fresh.Customers.Count());
    }

    [TestMethod]
    public void EnsureDeleted_OnOneDatabase_DoesNotTouchAnother()
    {
        var otherName = $"{DatabaseName}-other";
        try
        {
            using var keep = CreateContext();
            keep.Customers.Add(new Customer { Name = "kept" });
            keep.SaveChanges();

            using (var other = new TestDbContext(OptionsFor(otherName)))
            {
                other.Database.EnsureCreated();
                other.Customers.Add(new Customer { Name = "other" });
                other.SaveChanges();
                other.Database.EnsureDeleted();
            }

            using var verifier = CreateContext();
            Assert.AreEqual("kept", verifier.Customers.Single().Name);
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(otherName);
        }
    }

    [TestMethod]
    public void EnsureDeleted_IsNotSharedAcrossDatabaseNames_ThroughServiceCache()
    {
        var otherName = $"{DatabaseName}-cache";
        try
        {
            // Build and use the first database so its service provider is cached by EF.
            using (var first = CreateContext())
            {
                first.Database.EnsureCreated();
            }

            using var second = new TestDbContext(OptionsFor(otherName));
            Assert.IsTrue(second.Database.EnsureCreated());

            Assert.IsTrue(RelationalInMemoryDatabase.Exists(DatabaseName), "first database must be untouched");
            Assert.IsTrue(RelationalInMemoryDatabase.Exists(otherName));
            second.Database.EnsureDeleted();
            Assert.IsTrue(RelationalInMemoryDatabase.Exists(DatabaseName), "deleting the second must not drop the first");
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(otherName);
        }
    }

    [TestMethod]
    public void ForeignKeys_LastUseRelationalInMemoryCallWins_WhenOffThenOn()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, enforceForeignKeys: false).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .UseRelationalInMemory(DatabaseName, enforceForeignKeys: true).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        using var context = new TestDbContext(options);
        context.Database.EnsureCreated();

        Assert.AreEqual(1L, Pragma(context, "foreign_keys"));
        Assert.ThrowsExactly<DbUpdateException>(() =>
        {
            context.Orders.Add(new Order { CustomerId = 77 });
            context.SaveChanges();
        });
    }

    [TestMethod]
    public void ForeignKeys_LastUseRelationalInMemoryCallWins_WhenOnThenOff()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, enforceForeignKeys: true).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .UseRelationalInMemory(DatabaseName, enforceForeignKeys: false).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        using var context = new TestDbContext(options);
        context.Database.EnsureCreated();

        Assert.AreEqual(0L, Pragma(context, "foreign_keys"));
        context.Orders.Add(new Order { CustomerId = 78 });
        context.SaveChanges();
        Assert.AreEqual(1, context.Orders.Count());
    }

    [TestMethod]
    public async Task ForeignKeys_AreEnforced_WhenConnectionIsOpenedAsynchronously()
    {
        using var context = CreateContext();
        await context.Database.OpenConnectionAsync();

        Assert.AreEqual(1L, Pragma(context, "foreign_keys"));
        await Assert.ThrowsExactlyAsync<DbUpdateException>(async () =>
        {
            context.Orders.Add(new Order { CustomerId = 79 });
            await context.SaveChangesAsync();
        });
    }

    [TestMethod]
    public void Keepalive_IsCreatedOnce_UnderConcurrentUse()
    {
        // Many threads configure the same database at once; each must succeed and share one keep-alive.
        // Schema creation is not raced here: concurrent EnsureCreated has the same limits as any SQL database.
        Parallel.For(0, 32, _ =>
        {
            var options = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
            using var context = new TestDbContext(options);
            context.Database.OpenConnection();
            context.Database.CloseConnection();
        });

        Assert.IsTrue(RelationalInMemoryDatabase.Exists(DatabaseName));
        Assert.IsTrue(RelationalInMemoryDatabase.Drop(DatabaseName));
        Assert.IsFalse(RelationalInMemoryDatabase.Exists(DatabaseName));
    }

    [TestMethod]
    public void StringEquality_IsCaseSensitive_ForAsciiToo()
    {
        using var context = CreateContext();
        context.Customers.Add(new Customer { Name = "alice" });
        context.SaveChanges();

        Assert.AreEqual(0, context.Customers.Count(c => c.Name == "ALICE"));
        // The default dialect is PostgreSQL, whose LIKE is case-sensitive (see OperatorTests for the other dialects).
        Assert.AreEqual(0, context.Customers.Count(c => EF.Functions.Like(c.Name, "ALICE")));
    }

    /// <summary>
    /// Regression test for EF Core InMemory parity: <c>Nullable&lt;int&gt;.ToString()</c> inside a
    /// <c>Where</c> clause (dotnet/efcore#35299). The InMemory provider translates it; this library did not.
    /// </summary>
    [TestMethod]
    public void NullableInt_ToString_InWhere_IsTranslated()
    {
        using var context = CreateContext();
        context.Products.Add(new Product { Id = 7, Sku = "SKU-7", Price = 1 });
        var customer = new Customer { Name = "c" };
        context.Customers.Add(customer);
        context.SaveChanges();

        var order = new Order { CustomerId = customer.Id };
        context.Orders.Add(order);
        context.SaveChanges();

        context.OrderLines.Add(new OrderLine { OrderId = order.Id, ProductId = 7, Quantity = 1 });
        context.OrderLines.Add(new OrderLine { OrderId = order.Id, ProductId = null, Quantity = 2 });
        context.SaveChanges();

        Assert.AreEqual(1, context.OrderLines.Count(l => l.ProductId.ToString() == "7"));
    }

    /// <summary>A NULL <c>Nullable&lt;int&gt;</c> gives "" from <c>ToString()</c>, as in C# and EF Core's SQLite translation.</summary>
    [TestMethod]
    public void NullableInt_ToString_OfNull_IsEmptyString()
    {
        using var context = CreateContext();
        context.Products.Add(new Product { Id = 8, Sku = "SKU-8", Price = 1 });
        var customer = new Customer { Name = "c" };
        context.Customers.Add(customer);
        context.SaveChanges();

        var order = new Order { CustomerId = customer.Id };
        context.Orders.Add(order);
        context.SaveChanges();

        context.OrderLines.Add(new OrderLine { OrderId = order.Id, ProductId = null, Quantity = 2 });
        context.SaveChanges();

        var text = context.OrderLines.Select(l => l.ProductId.ToString()).Single();
        Assert.AreEqual(((int?)null).ToString(), text);
        Assert.AreEqual(1, context.OrderLines.Count(l => l.ProductId.ToString() == ""));
    }

    private static long Pragma(DbContext context, string pragma)
    {
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {pragma}";
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
