using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Tests of the command timeout, the simulated clock, the statement recorder, fault injection and transient retry.</summary>
[TestClass]
public class RuntimeFeatureTests : RelationalInMemoryTestBase
{
    /// <summary>A clock the test moves by hand.</summary>
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 14, 9, 26, 53, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private void CreateSchema()
    {
        using var context = new TestDbContext(OptionsFor(DatabaseName));
        context.Database.EnsureCreated();
    }

    private DbContextOptions<TestDbContext> BuildOptions(Action<DbContextOptionsBuilder> configure)
    {
        var builder = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        configure(builder);
        return builder.Options;
    }

    private static RelationalInMemoryOptionsExtension Extension(DbContextOptions options) =>
        options.FindExtension<RelationalInMemoryOptionsExtension>()!;

    private static DbCommand Command(DbContext context, string sql)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            connection.Open();
        }

        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private static void AddCustomer(DbContext context, string name)
    {
        context.Set<Customer>().Add(new Customer { Name = name });
        context.SaveChanges();
    }

    // ---- command timeout ----

    [TestMethod]
    public void CommandTimeout_WriteLongerThanTimeout_FailsWithoutEffect()
    {
        CreateSchema();
        var options = BuildOptions(b => b.SimulateBusyDatabase(writeDelay: TimeSpan.FromSeconds(2)));
        using var context = new TestDbContext(options);
        context.Database.SetCommandTimeout(1);

        var error = Assert.ThrowsExactly<DbUpdateException>(() => AddCustomer(context, "Late"));

        Assert.AreEqual(RelationalInMemoryErrorCode.CommandTimeout, ErrorCodeOf(error));
        using var check = new TestDbContext(OptionsFor(DatabaseName));
        Assert.AreEqual(0, check.Customers.Count());
    }

    [TestMethod]
    public void CommandTimeout_DelayWithinTimeout_Succeeds()
    {
        CreateSchema();
        var options = BuildOptions(b => b.SimulateBusyDatabase(writeDelay: TimeSpan.FromMilliseconds(100)));
        using var context = new TestDbContext(options);
        context.Database.SetCommandTimeout(1);

        AddCustomer(context, "Prompt");

        Assert.AreEqual(1, context.Customers.Count());
    }

    [TestMethod]
    public async Task CommandTimeout_AsyncReadLongerThanTimeout_Fails()
    {
        CreateSchema();
        var options = BuildOptions(b => b.SimulateBusyDatabase(queryDelay: TimeSpan.FromSeconds(2)));
        using var context = new TestDbContext(options);
        context.Database.SetCommandTimeout(1);

        var error = await Assert.ThrowsExactlyAsync<RelationalInMemoryException>(() => context.Customers.ToListAsync());

        Assert.AreEqual(RelationalInMemoryErrorCode.CommandTimeout, ErrorCodeOf(error));
    }

    [TestMethod]
    public void CommandTimeout_ZeroWaitsIndefinitely()
    {
        CreateSchema();
        var options = BuildOptions(b => b.SimulateBusyDatabase(writeDelay: TimeSpan.FromMilliseconds(1200)));
        using var context = new TestDbContext(options);
        context.Database.SetCommandTimeout(0);

        AddCustomer(context, "Patient");

        Assert.AreEqual(1, context.Customers.Count());
    }

    [TestMethod]
    public void CommandTimeout_NegativeValue_IsRejected()
    {
        using var context = new TestDbContext(OptionsFor(DatabaseName));
        var command = Command(context, "SELECT 1");

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => command.CommandTimeout = -1);
    }

    // ---- simulated clock ----

    [TestMethod]
    public void SimulatedClock_CurrentTimestamp_ReadsTheInjectedClock()
    {
        CreateSchema();
        var clock = new ManualClock();
        var options = BuildOptions(b => b.SimulateClock(clock));
        using var context = new TestDbContext(options);

        var first = DateTime.Parse((string)Command(context, "SELECT CURRENT_TIMESTAMP").ExecuteScalar()!, CultureInfo.InvariantCulture);
        clock.Now = clock.Now.AddDays(10).AddHours(2);
        var second = DateTime.Parse((string)Command(context, "SELECT CURRENT_TIMESTAMP").ExecuteScalar()!, CultureInfo.InvariantCulture);

        Assert.AreEqual(new DateTime(2026, 3, 14, 9, 26, 53), first);
        Assert.AreEqual(new DateTime(2026, 3, 24, 11, 26, 53), second);
    }

    [TestMethod]
    public void SimulatedClock_CurrentDate_ReadsTheInjectedClock()
    {
        CreateSchema();
        var options = BuildOptions(b => b.SimulateClock(new ManualClock()));
        using var context = new TestDbContext(options);

        var date = DateTime.Parse((string)Command(context, "SELECT CURRENT_DATE").ExecuteScalar()!, CultureInfo.InvariantCulture);

        Assert.AreEqual(new DateTime(2026, 3, 14), date.Date);
    }

    [TestMethod]
    public void SimulatedClock_SameDatabase_TwoClocks_AreIndependent()
    {
        CreateSchema();
        var early = new ManualClock { Now = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var late = new ManualClock { Now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        using var earlyContext = new TestDbContext(BuildOptions(b => b.SimulateClock(early)));
        using var lateContext = new TestDbContext(BuildOptions(b => b.SimulateClock(late)));

        var earlyYear = DateTime.Parse((string)Command(earlyContext, "SELECT CURRENT_TIMESTAMP").ExecuteScalar()!, CultureInfo.InvariantCulture).Year;
        var lateYear = DateTime.Parse((string)Command(lateContext, "SELECT CURRENT_TIMESTAMP").ExecuteScalar()!, CultureInfo.InvariantCulture).Year;

        Assert.AreEqual(2020, earlyYear);
        Assert.AreEqual(2030, lateYear);
    }

    // ---- statement recorder ----

    [TestMethod]
    public void StatementRecorder_CapturesSqlParametersAndRowCount()
    {
        CreateSchema();
        var options = BuildOptions(b => b.RecordStatements());
        var recorder = Extension(options).Recorder!;
        using var context = new TestDbContext(options);

        AddCustomer(context, "Recorded");

        var insert = recorder.Statements.Single(s => s.Sql.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase));
        Assert.IsNull(insert.Error);
        Assert.AreEqual(1, insert.RowCount);
        Assert.IsTrue(insert.Parameters.Any(p => Equals(p.Value, "Recorded")));
    }

    [TestMethod]
    public void StatementRecorder_RecordsFailedStatementWithItsError()
    {
        CreateSchema();
        var options = BuildOptions(b => b.RecordStatements());
        var recorder = Extension(options).Recorder!;
        using var context = new TestDbContext(options);

        var command = Command(context, "SELECT * FROM no_such_table");
        Assert.ThrowsExactly<RelationalInMemoryException>(() => command.ExecuteNonQuery());

        var failed = recorder.Statements.Single();
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, failed.Error);
        Assert.AreEqual(0, failed.RowCount);
    }

    [TestMethod]
    public void StatementRecorder_WhereAndClear()
    {
        CreateSchema();
        var options = BuildOptions(b => b.RecordStatements());
        var recorder = Extension(options).Recorder!;
        using var context = new TestDbContext(options);
        AddCustomer(context, "One");
        AddCustomer(context, "Two");

        Assert.IsTrue(recorder.Where("insert into").Count >= 2);
        Assert.AreEqual(0, recorder.Where("no such text").Count);

        recorder.Clear();
        Assert.AreEqual(0, recorder.Count);
    }

    [TestMethod]
    public async Task StatementRecorder_RecordsAsyncStatements()
    {
        CreateSchema();
        var options = BuildOptions(b => b.RecordStatements());
        var recorder = Extension(options).Recorder!;
        using var context = new TestDbContext(options);

        await context.Customers.AddAsync(new Customer { Name = "Async" });
        await context.SaveChangesAsync();

        Assert.IsTrue(recorder.Statements.Any(s => s.Parameters.Any(p => Equals(p.Value, "Async"))));
    }

    // ---- fault injection ----

    [TestMethod]
    public void FaultInjection_FailNext_RaisesOnceThenSucceeds()
    {
        CreateSchema();
        var options = BuildOptions(b => b.InjectFaults(f => f.FailNext(RelationalInMemoryErrorCode.Deadlock)));
        using var context = new TestDbContext(options);

        var error = Assert.ThrowsExactly<DbUpdateException>(() => AddCustomer(context, "First"));

        Assert.AreEqual(RelationalInMemoryErrorCode.Deadlock, ErrorCodeOf(error));
        Assert.AreEqual(1, Extension(options).Faults!.Injected);

        // The failed entity is still tracked by the first context, so the retry uses a new one.
        using var retry = new TestDbContext(options);
        AddCustomer(retry, "Second");
        Assert.AreEqual(1, retry.Customers.Count());
    }

    [TestMethod]
    public void FaultInjection_FailAfter_LetsEarlierStatementsRun()
    {
        CreateSchema();
        var options = BuildOptions(b => b.InjectFaults(f => f.FailAfter(1, RelationalInMemoryErrorCode.LockTimeout, 1, "INSERT INTO")));
        using var context = new TestDbContext(options);

        AddCustomer(context, "Allowed");
        Assert.ThrowsExactly<DbUpdateException>(() => AddCustomer(context, "Refused"));

        Assert.AreEqual(1, context.Customers.Count());
    }

    [TestMethod]
    public void FaultInjection_ConnectionLost_ClosesConnectionAndRollsBack()
    {
        CreateSchema();
        var options = BuildOptions(b => b.InjectFaults(f => f.FailNext(RelationalInMemoryErrorCode.ConnectionLost, 1, "INSERT INTO")));
        using var context = new TestDbContext(options);

        var error = Assert.ThrowsExactly<DbUpdateException>(() => AddCustomer(context, "Lost"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ConnectionLost, ErrorCodeOf(error));
        Assert.AreEqual(ConnectionState.Closed, context.Database.GetDbConnection().State);
        Assert.AreEqual(0, context.Customers.Count());
    }

    [TestMethod]
    public void FaultInjection_FailCommit_RollsBackTheWork()
    {
        CreateSchema();
        var options = BuildOptions(b => b.InjectFaults(f => f.FailCommit(RelationalInMemoryErrorCode.Deadlock)));
        using var context = new TestDbContext(options);

        Assert.ThrowsExactly<DbUpdateException>(() => AddCustomer(context, "Uncommitted"));

        Assert.AreEqual(0, context.Customers.Count());
    }

    [TestMethod]
    public void FaultInjection_InjectedFaultIsTransientOnlyWhenTheCodeIs()
    {
        var deadlock = new RelationalInMemoryException(RelationalInMemoryErrorCode.Deadlock, "x");
        var timeout = new RelationalInMemoryException(RelationalInMemoryErrorCode.LockTimeout, "x");

        Assert.IsTrue(deadlock.IsTransient);
        Assert.IsFalse(timeout.IsTransient);
    }

    // ---- transient retry ----

    [TestMethod]
    public void RetryTransientFailures_RetriesDeadlocksUntilTheWorkSucceeds()
    {
        CreateSchema();
        var options = BuildOptions(b => b
            .InjectFaults(f => f.FailNext(RelationalInMemoryErrorCode.Deadlock, times: 2, sqlContains: "INSERT INTO"))
            .RetryTransientFailures(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromMilliseconds(10)));
        using var context = new TestDbContext(options);

        AddCustomer(context, "Retried");

        Assert.AreEqual(2, Extension(options).Faults!.Injected);
        Assert.AreEqual(1, context.Customers.Count());
    }

    [TestMethod]
    public void RetryTransientFailures_GivesUpAfterTheRetryLimit()
    {
        CreateSchema();
        var options = BuildOptions(b => b
            .InjectFaults(f => f.FailNext(RelationalInMemoryErrorCode.Deadlock, times: 10, sqlContains: "INSERT INTO"))
            .RetryTransientFailures(maxRetryCount: 2, maxRetryDelay: TimeSpan.FromMilliseconds(10)));
        using var context = new TestDbContext(options);

        var error = Assert.ThrowsExactly<RetryLimitExceededException>(() => AddCustomer(context, "Never"));

        Assert.AreEqual(RelationalInMemoryErrorCode.Deadlock, ErrorCodeOf(error));
        Assert.AreEqual(3, Extension(options).Faults!.Injected);
    }

    [TestMethod]
    public void RetryTransientFailures_DoesNotRetryOtherErrors()
    {
        CreateSchema();
        var options = BuildOptions(b => b
            .InjectFaults(f => f.FailNext(RelationalInMemoryErrorCode.LockTimeout, times: 1, sqlContains: "INSERT INTO"))
            .RetryTransientFailures(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromMilliseconds(10)));
        using var context = new TestDbContext(options);

        var error = Assert.ThrowsExactly<DbUpdateException>(() => AddCustomer(context, "Once"));

        Assert.AreEqual(RelationalInMemoryErrorCode.LockTimeout, ErrorCodeOf(error));
        Assert.AreEqual(1, Extension(options).Faults!.Injected);
    }
}
