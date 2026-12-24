using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class UnnamedDatabaseTests
{
    [TestMethod]
    public void UnnamedDatabase_IsSharedByContextsFromTheSameOptions()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;

        using (var writer = new TestDbContext(options))
        {
            writer.Database.EnsureCreated();
            writer.Customers.Add(new Customer { Name = "unnamed" });
            writer.SaveChanges();
        }

        using var reader = new TestDbContext(options);
        Assert.AreEqual("unnamed", reader.Customers.Single().Name);
    }

    [TestMethod]
    public void UnnamedDatabases_FromDifferentOptions_AreIsolated()
    {
        var first = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var second = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;

        using (var writer = new TestDbContext(first))
        {
            writer.Database.EnsureCreated();
            writer.Customers.Add(new Customer { Name = "only first" });
            writer.SaveChanges();
        }

        using var other = new TestDbContext(second);
        other.Database.EnsureCreated();
        Assert.AreEqual(0, other.Customers.Count());
    }

    [TestMethod]
    public void UnnamedDatabase_IsNotRegisteredAsNamed()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var name = options.FindExtension<RelationalInMemoryOptionsExtension>()!.DatabaseName;

        using var context = new TestDbContext(options);
        context.Database.EnsureCreated();

        Assert.IsFalse(RelationalInMemoryDatabase.Exists(name), "unnamed databases are not visible to Exists or Drop");
    }

    [TestMethod]
    public void UnnamedDatabase_EnsureDeleted_DiscardsData()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;

        using (var context = new TestDbContext(options))
        {
            context.Database.EnsureCreated();
            context.Customers.Add(new Customer { Name = "gone" });
            context.SaveChanges();
            Assert.IsTrue(context.Database.EnsureDeleted());
        }

        using var fresh = new TestDbContext(options);
        Assert.IsTrue(fresh.Database.EnsureCreated());
        Assert.AreEqual(0, fresh.Customers.Count());
    }

    [TestMethod]
    public void UnnamedDatabase_IsReleased_WhenItsOptionsAreCollected()
    {
        // Creating and dropping many unnamed databases must not grow the process-wide registry.
        var before = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < 50; i++)
        {
            var options = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
            using var context = new TestDbContext(options);
            context.Database.EnsureCreated();
        }

        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        var after = GC.GetTotalMemory(forceFullCollection: true);
        Assert.IsTrue(after - before < 20 * 1024 * 1024, $"memory grew by {(after - before) / 1024} KB; unnamed databases are leaking");
    }
}

[TestClass]
public class SchemaCreationConcurrencyTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void ConcurrentEnsureCreated_CreatesTheSchemaExactlyOnce()
    {
        var created = 0;
        Parallel.For(0, 16, _ =>
        {
            using var context = new TestDbContext(OptionsFor(DatabaseName));
            if (context.Database.EnsureCreated())
            {
                Interlocked.Increment(ref created);
            }
        });

        Assert.AreEqual(1, created);
    }

    [TestMethod]
    public async Task ConcurrentEnsureCreatedAsync_CreatesTheSchemaExactlyOnce()
    {
        var created = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, 16), async (_, ct) =>
        {
            await using var context = new TestDbContext(OptionsFor(DatabaseName));
            if (await context.Database.EnsureCreatedAsync(ct))
            {
                Interlocked.Increment(ref created);
            }
        });

        Assert.AreEqual(1, created);
    }
}
