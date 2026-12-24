using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class DiskFullSimulationTests : RelationalInMemoryTestBase
{
    private DbContextOptions<TestDbContext> DiskOptions(
        int? writesBeforeFull = null,
        bool full = false,
        RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateDiskFull(writesBeforeFull, full)
            .Options;

    private static DiskFullSimulation DiskOf(DbContextOptions options) =>
        options.FindExtension<RelationalInMemoryOptionsExtension>()!.DiskFull!;

    /// <summary>Creates the schema without the disk simulation, so that setup does not use the write allowance.</summary>
    private void CreateSchema()
    {
        using var context = new TestDbContext(OptionsFor(DatabaseName));
        context.Database.EnsureCreated();
    }

    private int CustomerCount()
    {
        using var context = new TestDbContext(OptionsFor(DatabaseName));
        return context.Customers.Count();
    }

    /// <summary>Returns the engine error in an exception chain, or null.</summary>
    private static RelationalInMemoryException? EngineErrorOf(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is RelationalInMemoryException engine)
            {
                return engine;
            }
        }

        return null;
    }

    [TestMethod]
    public void FullDisk_FailsSaveChangesWithDiskFullError()
    {
        CreateSchema();
        using var context = new TestDbContext(DiskOptions(full: true));
        context.Customers.Add(new Customer { Name = "Ada" });

        var error = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.DiskFull, EngineErrorOf(error)?.Code);
    }

    [TestMethod]
    public void FullDisk_StillAllowsReads()
    {
        CreateSchema();
        using var context = new TestDbContext(DiskOptions(full: true));

        var count = context.Customers.Count();

        Assert.AreEqual(0, count);
    }

    [TestMethod]
    public void FailedWrite_HasNoEffect()
    {
        CreateSchema();
        using (var context = new TestDbContext(DiskOptions(full: true)))
        {
            context.Customers.Add(new Customer { Name = "Ada" });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
        }

        Assert.AreEqual(0, CustomerCount());
    }

    [TestMethod]
    public void WritesBeforeFull_FillsAfterTheAllowance()
    {
        CreateSchema();
        var options = DiskOptions(writesBeforeFull: 1);
        using var context = new TestDbContext(options);

        context.Customers.Add(new Customer { Name = "First" });
        context.SaveChanges();

        context.Customers.Add(new Customer { Name = "Second" });
        var error = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.DiskFull, EngineErrorOf(error)?.Code);
        Assert.IsTrue(DiskOf(options).IsFull);
        Assert.AreEqual(1, CustomerCount());
    }

    [TestMethod]
    public void Free_RestoresWrites()
    {
        CreateSchema();
        var options = DiskOptions(full: true);
        using var context = new TestDbContext(options);
        context.Customers.Add(new Customer { Name = "Blocked" });
        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        DiskOf(options).Free();
        context.SaveChanges();

        Assert.AreEqual(1, CustomerCount());
    }

    [TestMethod]
    public void Fill_StopsWritesUntilFreed()
    {
        CreateSchema();
        var options = DiskOptions();
        using var context = new TestDbContext(options);
        context.Customers.Add(new Customer { Name = "Before" });
        context.SaveChanges();

        DiskOf(options).Fill();
        context.Customers.Add(new Customer { Name = "During" });
        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(1, CustomerCount());
    }

    [TestMethod]
    public void CommitOnFullDisk_RollsBackTheTransaction()
    {
        CreateSchema();
        var options = DiskOptions();
        using var context = new TestDbContext(options);
        using var transaction = context.Database.BeginTransaction();
        context.Customers.Add(new Customer { Name = "Pending" });
        context.SaveChanges();

        DiskOf(options).Fill();
        Exception? error = null;
        try
        {
            transaction.Commit();
        }
        catch (Exception exception)
        {
            error = exception;
        }

        Assert.IsNotNull(error, "the commit should have failed");
        Assert.AreEqual(RelationalInMemoryErrorCode.DiskFull, EngineErrorOf(error)?.Code);

        DiskOf(options).Free();
        Assert.AreEqual(0, CustomerCount(), "a failed commit must not keep the transaction's rows");
    }

    [TestMethod]
    public void ContextsFromTheSameOptions_ShareTheDiskState()
    {
        CreateSchema();
        var options = DiskOptions();
        using var first = new TestDbContext(options);
        using var second = new TestDbContext(options);

        DiskOf(options).Fill();
        second.Customers.Add(new Customer { Name = "Second" });

        Assert.ThrowsExactly<DbUpdateException>(() => second.SaveChanges());
        Assert.AreEqual(0, CustomerCount());
    }

    [TestMethod]
    public void ErrorNumberAndSqlState_FollowTheDialect()
    {
        CreateSchema();
        using (var postgres = new TestDbContext(DiskOptions(full: true, compatibility: RelationalInMemoryCompatibility.PostgreSql)))
        {
            postgres.Customers.Add(new Customer { Name = "A" });
            var error = Assert.ThrowsExactly<DbUpdateException>(() => postgres.SaveChanges());

            Assert.AreEqual("53100", EngineErrorOf(error)?.SqlState);
        }

        using var sqlite = new TestDbContext(DiskOptions(full: true, compatibility: RelationalInMemoryCompatibility.Sqlite));
        sqlite.Customers.Add(new Customer { Name = "B" });
        var sqliteError = Assert.ThrowsExactly<DbUpdateException>(() => sqlite.SaveChanges());

        Assert.AreEqual(13, EngineErrorOf(sqliteError)?.ErrorCode);
    }

    [TestMethod]
    public void NegativeWriteAllowance_IsRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new DiskFullSimulation(writesBeforeFull: -1));
    }

    [TestMethod]
    public void SimulateDiskFull_RequiresUseRelationalInMemory()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<TestDbContext>().SimulateDiskFull(full: true));
    }
}
