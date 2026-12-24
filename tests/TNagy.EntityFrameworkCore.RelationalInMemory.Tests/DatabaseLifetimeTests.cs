using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class DatabaseLifetimeTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void ContextsWithSameName_ShareData()
    {
        using (var writer = CreateContext())
        {
            writer.Customers.Add(new Customer { Name = "Shared" });
            writer.SaveChanges();
        }

        using var reader = CreateContext();
        Assert.AreEqual("Shared", reader.Customers.Single().Name);
    }

    [TestMethod]
    public void ContextsWithDifferentNames_AreIsolated()
    {
        using var first = CreateContext();
        first.Customers.Add(new Customer { Name = "Only in first" });
        first.SaveChanges();

        var otherOptions = OptionsFor($"{DatabaseName}-other");
        using var second = new TestDbContext(otherOptions);
        second.Database.EnsureCreated();

        Assert.AreEqual(0, second.Customers.Count());
        RelationalInMemoryDatabase.Drop($"{DatabaseName}-other");
    }

    [TestMethod]
    public void OmittedDatabaseName_CreatesUniqueDatabases()
    {
        var first = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var second = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;

        var firstName = first.FindExtension<RelationalInMemoryOptionsExtension>()!.DatabaseName;
        var secondName = second.FindExtension<RelationalInMemoryOptionsExtension>()!.DatabaseName;

        Assert.AreNotEqual(firstName, secondName);
        using (var context = new TestDbContext(first))
        {
            context.Database.EnsureCreated();
            // Unnamed databases are owned by their options and are not in the named registry.
            Assert.IsFalse(RelationalInMemoryDatabase.Exists(firstName));
        }
    }

    [TestMethod]
    public void EnsureCreated_ReturnsTrue_OnlyTheFirstTime()
    {
        using var context = new TestDbContext(OptionsFor(DatabaseName));

        Assert.IsTrue(context.Database.EnsureCreated());
        Assert.IsFalse(context.Database.EnsureCreated());
    }

    [TestMethod]
    public void Exists_IsTrue_WhileDatabaseIsAlive()
    {
        Assert.IsFalse(RelationalInMemoryDatabase.Exists(DatabaseName));

        using var context = CreateContext();

        Assert.IsTrue(RelationalInMemoryDatabase.Exists(DatabaseName));
    }

    [TestMethod]
    public void Drop_RemovesDataAndSchema()
    {
        using (var context = CreateContext())
        {
            context.Customers.Add(new Customer { Name = "Gone soon" });
            context.SaveChanges();
        }

        Assert.IsTrue(RelationalInMemoryDatabase.Drop(DatabaseName));
        Assert.IsFalse(RelationalInMemoryDatabase.Exists(DatabaseName));

        using var fresh = CreateContext();
        Assert.AreEqual(0, fresh.Customers.Count());
    }

    [TestMethod]
    public void Drop_UnknownDatabase_ReturnsFalse()
    {
        Assert.IsFalse(RelationalInMemoryDatabase.Drop($"never-created-{Guid.NewGuid():N}"));
    }

    [TestMethod]
    public void DatabaseName_WithWhitespace_IsSupported()
    {
        var name = $"my database {Guid.NewGuid():N}";
        using (var context = new TestDbContext(OptionsFor(name)))
        {
            context.Database.EnsureCreated();
            context.Customers.Add(new Customer { Name = "Spaces" });
            context.SaveChanges();
        }

        using var verifier = new TestDbContext(OptionsFor(name));
        Assert.AreEqual("Spaces", verifier.Customers.Single().Name);
        RelationalInMemoryDatabase.Drop(name);
    }

    [TestMethod]
    public void Exists_RejectsBlankName()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RelationalInMemoryDatabase.Exists("   "));
    }

    [TestMethod]
    public void Exists_ReportsWhetherTheNamedDatabaseIsAlive()
    {
        var name = $"exists-{Guid.NewGuid():N}";
        Assert.IsFalse(RelationalInMemoryDatabase.Exists(name));

        using var context = new TestDbContext(OptionsFor(name));
        context.Database.EnsureCreated();
        Assert.IsTrue(RelationalInMemoryDatabase.Exists(name));

        Assert.IsTrue(RelationalInMemoryDatabase.Drop(name));
        Assert.IsFalse(RelationalInMemoryDatabase.Exists(name));
        Assert.IsFalse(RelationalInMemoryDatabase.Drop(name));
    }

    [TestMethod]
    public void UseRelationalInMemory_RejectsBlankName()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory("  ").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    }

    [TestMethod]
    public void UseRelationalInMemory_RejectsNullBuilder()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            ((DbContextOptionsBuilder)null!).UseRelationalInMemory("x").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    }

    [TestMethod]
    public void Drop_KeepsOpenConnectionUsable_UntilItCloses()
    {
        using var context = CreateContext();
        context.Customers.Add(new Customer { Name = "Before drop" });
        context.SaveChanges();

        // An open connection keeps the shared-cache memory database alive even after Drop.
        context.Database.OpenConnection();
        Assert.IsTrue(RelationalInMemoryDatabase.Drop(DatabaseName));

        Assert.AreEqual(1, context.Customers.Count());
    }

    [TestMethod]
    public void Drop_WithNoOpenConnection_DiscardsData_ForNextContext()
    {
        using (var context = CreateContext())
        {
            context.Customers.Add(new Customer { Name = "Dropped" });
            context.SaveChanges();
        }

        RelationalInMemoryDatabase.Drop(DatabaseName);

        using var next = new TestDbContext(OptionsFor(DatabaseName));
        Assert.IsTrue(next.Database.EnsureCreated(), "the schema was discarded, so EnsureCreated recreates it");
        Assert.AreEqual(0, next.Customers.Count());
    }
}
