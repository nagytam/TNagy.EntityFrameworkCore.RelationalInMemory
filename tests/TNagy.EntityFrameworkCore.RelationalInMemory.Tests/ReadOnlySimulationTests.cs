using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class ReadOnlySimulationTests : RelationalInMemoryTestBase
{
    private DbContextOptions<TestDbContext> ReadOnlyOptions(
        bool readOnly = true,
        RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateReadOnly(readOnly)
            .Options;

    private static ReadOnlySimulation ReadOnlyOf(DbContextOptions options) =>
        options.FindExtension<RelationalInMemoryOptionsExtension>()!.ReadOnly!;

    /// <summary>Creates the schema without the read-only simulation, so that setup is not refused.</summary>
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

    /// <summary>Runs the action and returns the exception it throws, or null.</summary>
    private static Exception? CaptureError(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    [TestMethod]
    public void ReadOnly_WriteFailsWithReadOnlyError()
    {
        CreateSchema();
        using var context = new TestDbContext(ReadOnlyOptions());
        context.Customers.Add(new Customer { Name = "Ada" });

        var error = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.ReadOnly, ErrorCodeOf(error));
    }

    [TestMethod]
    public void ReadOnly_StillAllowsReads()
    {
        CreateSchema();
        using var context = new TestDbContext(ReadOnlyOptions());

        Assert.AreEqual(0, context.Customers.Count());
    }

    [TestMethod]
    public void ReadOnly_FailedWrite_HasNoEffect()
    {
        CreateSchema();
        using (var context = new TestDbContext(ReadOnlyOptions()))
        {
            context.Customers.Add(new Customer { Name = "Ada" });
            Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
        }

        Assert.AreEqual(0, CustomerCount());
    }

    [TestMethod]
    public void ReadOnly_RawWriteSql_IsRefused()
    {
        CreateSchema();
        using var context = new TestDbContext(ReadOnlyOptions());

        var error = CaptureError(() => context.Database.ExecuteSqlRaw(
            "INSERT INTO \"Customers\" (\"Name\") VALUES ('Raw')"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ReadOnly, ErrorCodeOf(error!));
        Assert.AreEqual(0, CustomerCount());
    }

    [TestMethod]
    public void ReadOnly_DdlIsRefused()
    {
        var error = CaptureError(() =>
        {
            using var context = new TestDbContext(ReadOnlyOptions());
            context.Database.EnsureCreated();
        });

        Assert.AreEqual(RelationalInMemoryErrorCode.ReadOnly, ErrorCodeOf(error!));
    }

    [TestMethod]
    public void ReadOnly_EnsureCreatedOnExistingTables_DoesNotFail()
    {
        CreateSchema();

        using var context = new TestDbContext(ReadOnlyOptions());
        var created = context.Database.EnsureCreated();

        Assert.IsFalse(created);
    }

    [TestMethod]
    public void ReadOnly_DefaultsToReadOnlyWhenNoArgumentIsGiven()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateReadOnly()
            .Options;

        Assert.IsTrue(ReadOnlyOf(options).IsReadOnly);
    }

    [TestMethod]
    public void Disable_RestoresWrites()
    {
        CreateSchema();
        var options = ReadOnlyOptions();
        using var context = new TestDbContext(options);
        context.Customers.Add(new Customer { Name = "Blocked" });
        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        ReadOnlyOf(options).Disable();
        context.SaveChanges();

        Assert.AreEqual(1, CustomerCount());
    }

    [TestMethod]
    public void Enable_StopsWritesUntilDisabled()
    {
        CreateSchema();
        var options = ReadOnlyOptions(readOnly: false);
        using var context = new TestDbContext(options);
        context.Customers.Add(new Customer { Name = "Before" });
        context.SaveChanges();

        ReadOnlyOf(options).Enable();
        context.Customers.Add(new Customer { Name = "During" });
        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(1, CustomerCount());
    }

    [TestMethod]
    public void ReadOnlyFalse_StartsWritable()
    {
        CreateSchema();
        using var context = new TestDbContext(ReadOnlyOptions(readOnly: false));

        context.Customers.Add(new Customer { Name = "Ada" });
        context.SaveChanges();

        Assert.AreEqual(1, CustomerCount());
    }

    [TestMethod]
    public void ReadOnly_CommitOfReadOnlyTransaction_Succeeds()
    {
        CreateSchema();
        using var context = new TestDbContext(ReadOnlyOptions());
        using var transaction = context.Database.BeginTransaction();

        _ = context.Customers.Count();
        transaction.Commit();

        Assert.AreEqual(0, CustomerCount());
    }

    [TestMethod]
    public void ReadOnly_ContextsFromTheSameOptions_ShareTheState()
    {
        CreateSchema();
        var options = ReadOnlyOptions(readOnly: false);
        using var first = new TestDbContext(options);
        using var second = new TestDbContext(options);

        ReadOnlyOf(options).Enable();
        second.Customers.Add(new Customer { Name = "Second" });

        Assert.ThrowsExactly<DbUpdateException>(() => second.SaveChanges());
        Assert.AreEqual(0, CustomerCount());
    }

    [TestMethod]
    public void ReadOnly_ErrorNumberAndSqlState_FollowTheDialect()
    {
        CreateSchema();
        using (var postgres = new TestDbContext(ReadOnlyOptions(compatibility: RelationalInMemoryCompatibility.PostgreSql)))
        {
            postgres.Customers.Add(new Customer { Name = "A" });
            var error = Assert.ThrowsExactly<DbUpdateException>(() => postgres.SaveChanges());

            Assert.AreEqual("25006", EngineErrorOf(error)?.SqlState);
        }

        using var sqlServer = new TestDbContext(ReadOnlyOptions(compatibility: RelationalInMemoryCompatibility.SqlServer));
        sqlServer.Customers.Add(new Customer { Name = "B" });
        var sqlServerError = Assert.ThrowsExactly<DbUpdateException>(() => sqlServer.SaveChanges());

        Assert.AreEqual(3906, EngineErrorOf(sqlServerError)?.ErrorCode);
    }

    [TestMethod]
    public void SimulateReadOnly_RequiresUseRelationalInMemory()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<TestDbContext>().SimulateReadOnly());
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
}
