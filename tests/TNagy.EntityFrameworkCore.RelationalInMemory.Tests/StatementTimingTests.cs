using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Tests of the duration that the statement recorder keeps for each statement.</summary>
[TestClass]
public class StatementTimingTests : RelationalInMemoryTestBase
{
    // Timers may wake a little early on some systems, so the lower bound leaves a small margin.
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan Floor = TimeSpan.FromMilliseconds(140);

    [TestMethod]
    public void Duration_IncludesSimulatedBusyDelay()
    {
        using (var setup = new TestDbContext(OptionsFor(DatabaseName)))
        {
            setup.Database.EnsureCreated();
        }

        var recorder = new StatementRecorder();
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateBusyDatabase(Delay)
            .RecordStatements(recorder)
            .Options;

        using var context = new TestDbContext(options);
        _ = context.Customers.ToList();

        var statement = recorder.Statements.Single();
        Assert.IsNull(statement.Error);
        Assert.IsTrue(statement.Duration >= Floor, $"statement took {statement.Duration.TotalMilliseconds} ms");
    }

    [TestMethod]
    public void Duration_IsRecordedForFailedStatements()
    {
        CreateContext().Dispose();
        var recorder = new StatementRecorder();
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateBusyDatabase(Delay)
            .RecordStatements(recorder)
            .Options;

        using var failing = new TestDbContext(options);
        var thrown = false;
        try
        {
            failing.Database.ExecuteSqlRaw("SELECT * FROM missing_table");
        }
        catch (Exception)
        {
            thrown = true;
        }

        Assert.IsTrue(thrown, "the statement should have failed");

        var statement = recorder.Statements.Single();
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, statement.Error);
        Assert.IsTrue(statement.Duration >= Floor, $"failed statement took {statement.Duration.TotalMilliseconds} ms");
    }

    [TestMethod]
    public void Duration_IsZeroForStatementsRecordedWithoutOne()
    {
        var statement = new RecordedStatement("SELECT 1", [], DateTimeOffset.UnixEpoch, 1, null);

        Assert.AreEqual(TimeSpan.Zero, statement.Duration);
    }
}
