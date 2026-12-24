using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class OptionsTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void Extension_CarriesDatabaseNameAndForeignKeySetting()
    {
        var options = OptionsFor(DatabaseName, enforceForeignKeys: false);

        var extension = options.FindExtension<RelationalInMemoryOptionsExtension>();

        Assert.IsNotNull(extension);
        Assert.AreEqual(DatabaseName, extension.DatabaseName);
        Assert.IsFalse(extension.EnforceForeignKeys);
    }

    [TestMethod]
    public void Extension_DefaultsToEnforcingForeignKeys()
    {
        var options = OptionsFor(DatabaseName);

        Assert.IsTrue(options.FindExtension<RelationalInMemoryOptionsExtension>()!.EnforceForeignKeys);
    }

    [TestMethod]
    public void Extension_IsTheDatabaseProvider()
    {
        var options = OptionsFor(DatabaseName);

        Assert.IsTrue(options.FindExtension<RelationalInMemoryOptionsExtension>()!.Info.IsDatabaseProvider);
    }

    [TestMethod]
    public void Extension_ReportsDatabaseInDebugInfo()
    {
        var options = OptionsFor(DatabaseName);
        var debugInfo = new Dictionary<string, string>();

        options.FindExtension<RelationalInMemoryOptionsExtension>()!.Info.PopulateDebugInfo(debugInfo);

        Assert.AreEqual(DatabaseName, debugInfo["RelationalInMemory:DatabaseName"]);
        Assert.AreEqual("True", debugInfo["RelationalInMemory:EnforceForeignKeys"]);
    }

    [TestMethod]
    public void Extension_RejectsBlankName()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new RelationalInMemoryOptionsExtension(" ", true));
    }

    [TestMethod]
    public void GenericBuilder_ConfiguresTheProvider()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        using var context = new TestDbContext(options);
        context.Database.EnsureCreated();

        Assert.IsTrue(RelationalInMemoryDatabase.Exists(DatabaseName));
        Assert.AreEqual(1L, ScalarPragma(context, "foreign_keys"));
    }

    [TestMethod]
    public void ProviderName_IsThisProvider()
    {
        using var context = CreateContext();

        Assert.AreEqual("TNagy.EntityFrameworkCore.RelationalInMemory", context.Database.ProviderName);
    }

    private static long ScalarPragma(DbContext context, string pragma)
    {
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {pragma}";
        return Convert.ToInt64(command.ExecuteScalar());
    }
}

[TestClass]
public class QueryTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void Include_LoadsRelatedRows()
    {
        using (var context = CreateContext())
        {
            var product = new Product { Sku = "Q-1", Price = 10 };
            var customer = new Customer { Name = "Grace" };
            var order = new Order { Customer = customer };
            order.Lines.Add(new OrderLine { Product = product, Quantity = 4 });
            order.Lines.Add(new OrderLine { Product = product, Quantity = 1 });
            context.AddRange(product, customer, order);
            context.SaveChanges();
        }

        using var verifier = CreateContext();
        var loaded = verifier.Orders.Include(o => o.Lines).Include(o => o.Customer).Single();

        Assert.AreEqual("Grace", loaded.Customer!.Name);
        Assert.AreEqual(2, loaded.Lines.Count);
        Assert.AreEqual(5, loaded.Lines.Sum(l => l.Quantity));
    }

    [TestMethod]
    public void Where_OrderBy_Count_Work()
    {
        using var context = CreateContext();
        context.Products.AddRange(
            new Product { Sku = "P1", Price = 30 },
            new Product { Sku = "P2", Price = 10 },
            new Product { Sku = "P3", Price = 20 });
        context.SaveChanges();

        var skus = context.Products.Where(p => p.Price >= 20).OrderBy(p => p.Price).Select(p => p.Sku).ToList();

        CollectionAssert.AreEqual(new[] { "P3", "P1" }, skus);
        Assert.AreEqual(1, context.Products.Count(p => p.Price < 15));
    }

    [TestMethod]
    public void ExecuteDelete_RespectsForeignKeyCascade()
    {
        using var context = CreateContext();
        var customer = new Customer { Name = "Heidi" };
        var order = new Order { Customer = customer };
        order.Lines.Add(new OrderLine { Quantity = 1 });
        context.AddRange(customer, order);
        context.SaveChanges();

        context.Orders.ExecuteDelete();

        Assert.AreEqual(0, context.OrderLines.Count());
        Assert.AreEqual(1, context.Customers.Count());
    }

    [TestMethod]
    public void Join_AcrossForeignKey_ReturnsMatches()
    {
        using var context = CreateContext();
        SeedCustomerWithOrder(context, "Ivan");
        SeedCustomerWithOrder(context, "Judy");

        var names = context.Orders.Join(context.Customers, o => o.CustomerId, c => c.Id, (o, c) => c.Name)
            .OrderBy(n => n)
            .ToList();

        CollectionAssert.AreEqual(new[] { "Ivan", "Judy" }, names);
    }
}
