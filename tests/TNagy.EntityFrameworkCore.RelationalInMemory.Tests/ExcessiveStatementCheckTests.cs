using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class ExcessiveStatementCheckTests : RelationalInMemoryTestBase
{
    /// <summary>A clock the test moves by hand, so the sliding window is deterministic.</summary>
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private DbContextOptions<TestDbContext> CheckedOptions(
        int? maxStatements = null,
        TimeSpan? window = null,
        int? maxRepeatedStatements = null,
        int? maxRowsPerStatement = null,
        TimeSpan? maxStatementDuration = null,
        StatementCheckMode mode = StatementCheckMode.Throw,
        TimeProvider? clock = null) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .CheckExcessiveStatements(maxStatements, window, maxRepeatedStatements, maxRowsPerStatement, maxStatementDuration, mode, clock)
            .Options;

    private static ExcessiveStatementCheck CheckOf(DbContextOptions options) =>
        options.FindExtension<RelationalInMemoryOptionsExtension>()!.StatementCheck!;

    /// <summary>Creates the schema and some customers without any check, so setup does not count against the limits.</summary>
    private void SeedCustomers(int count)
    {
        using var context = new TestDbContext(OptionsFor(DatabaseName));
        context.Database.EnsureCreated();
        for (var i = 1; i <= count; i++)
        {
            context.Customers.Add(new Customer { Name = $"Customer {i}" });
        }

        context.SaveChanges();
    }

    /// <summary>Runs the action and returns the exception it throws. Fails the test if it throws nothing.</summary>
    private static Exception Capture(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            return exception;
        }

        Assert.Fail("Expected an exception.");
        return null!;
    }

    /// <summary>Returns the excessive-statement violation in an exception chain, or null.</summary>
    private static ExcessiveStatementException? ViolationOf(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ExcessiveStatementException violation)
            {
                return violation;
            }
        }

        return null;
    }

    [TestMethod]
    public void TooManyStatements_ThrowsOnceTheWindowLimitIsExceeded()
    {
        SeedCustomers(1);
        using var context = new TestDbContext(CheckedOptions(maxStatements: 3, clock: new ManualClock()));

        _ = context.Customers.Count();
        _ = context.Customers.Count();
        _ = context.Customers.Count();
        var error = Capture(() => context.Customers.Count());

        var violation = ViolationOf(error);
        Assert.IsNotNull(violation, "the fourth statement should violate the limit");
        Assert.AreEqual(StatementViolationKind.TooManyStatements, violation.Violation.Kind);
        Assert.AreEqual(4, violation.Violation.Observed);
        Assert.AreEqual(3, violation.Violation.Limit);
    }

    [TestMethod]
    public void Window_SlidesSoOldStatementsStopCounting()
    {
        SeedCustomers(1);
        var clock = new ManualClock();
        var options = CheckedOptions(maxStatements: 2, window: TimeSpan.FromSeconds(60), clock: clock);
        using var context = new TestDbContext(options);

        _ = context.Customers.Count();
        _ = context.Customers.Count();
        clock.Now = clock.Now.AddSeconds(61);
        _ = context.Customers.Count();
        _ = context.Customers.Count();

        Assert.AreEqual(2, CheckOf(options).StatementsInWindow);
        Assert.AreEqual(0, CheckOf(options).Violations.Count);
    }

    [TestMethod]
    public void RepeatedStatement_DetectsAnNPlusOneQuery()
    {
        SeedCustomers(5);
        using var context = new TestDbContext(CheckedOptions(maxRepeatedStatements: 3, clock: new ManualClock()));

        var error = Capture(() =>
        {
            foreach (var customer in context.Customers.ToList())
            {
                _ = context.Orders.Where(order => order.CustomerId == customer.Id).ToList();
            }
        });

        var violation = ViolationOf(error);
        Assert.IsNotNull(violation, "the per-customer query should repeat past the limit");
        Assert.AreEqual(StatementViolationKind.RepeatedStatement, violation.Violation.Kind);
        Assert.AreEqual(4, violation.Violation.Observed);
    }

    [TestMethod]
    public void TooManyRows_ThrowsWhenAStatementReturnsTooMuch()
    {
        SeedCustomers(3);
        using var context = new TestDbContext(CheckedOptions(maxRowsPerStatement: 2));

        var error = Capture(() => context.Customers.ToList());

        var violation = ViolationOf(error);
        Assert.IsNotNull(violation);
        Assert.AreEqual(StatementViolationKind.TooManyRows, violation.Violation.Kind);
        Assert.AreEqual(3, violation.Violation.Observed);
        Assert.AreEqual(2, violation.Violation.Limit);
    }

    [TestMethod]
    public void TooSlow_ThrowsWhenAStatementExceedsItsDuration()
    {
        SeedCustomers(1);
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateBusyDatabase(queryDelay: TimeSpan.FromMilliseconds(200))
            .CheckExcessiveStatements(maxStatementDuration: TimeSpan.FromMilliseconds(50))
            .Options;
        using var context = new TestDbContext(options);

        var error = Capture(() => context.Customers.ToList());

        var violation = ViolationOf(error);
        Assert.IsNotNull(violation);
        Assert.AreEqual(StatementViolationKind.TooSlow, violation.Violation.Kind);
    }

    [TestMethod]
    public void RecordMode_CollectsViolationsWithoutThrowing()
    {
        SeedCustomers(1);
        var options = CheckedOptions(maxStatements: 1, mode: StatementCheckMode.Record, clock: new ManualClock());
        using var context = new TestDbContext(options);

        _ = context.Customers.Count();
        _ = context.Customers.Count();
        _ = context.Customers.Count();

        var check = CheckOf(options);
        Assert.AreEqual(2, check.Violations.Count);
        Assert.IsTrue(check.Violations.All(v => v.Kind == StatementViolationKind.TooManyStatements));

        check.ClearViolations();
        Assert.AreEqual(0, check.Violations.Count);
    }

    [TestMethod]
    public void ChecksSharedAcrossContextsFromTheSameOptions()
    {
        SeedCustomers(1);
        var options = CheckedOptions(maxStatements: 1, clock: new ManualClock());
        using var first = new TestDbContext(options);
        using var second = new TestDbContext(options);

        _ = first.Customers.Count();
        var error = Capture(() => second.Customers.Count());
        Assert.IsNotNull(ViolationOf(error));
    }

    [TestMethod]
    public void NoLimits_RecordsNothing()
    {
        SeedCustomers(2);
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .CheckExcessiveStatements()
            .Options;
        using var context = new TestDbContext(options);

        _ = context.Customers.ToList();
        _ = context.Customers.Count();

        Assert.AreEqual(0, CheckOf(options).Violations.Count);
    }

    [TestMethod]
    public void InvalidLimits_AreRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ExcessiveStatementCheck(maxStatements: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ExcessiveStatementCheck(maxRepeatedStatements: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ExcessiveStatementCheck(maxRowsPerStatement: -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ExcessiveStatementCheck(maxStatementDuration: TimeSpan.Zero));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ExcessiveStatementCheck(maxStatements: 5, window: TimeSpan.Zero));
    }

    [TestMethod]
    public void CheckExcessiveStatements_RequiresUseRelationalInMemory()
    {
        Capture(() =>
            new DbContextOptionsBuilder<TestDbContext>().CheckExcessiveStatements(maxStatements: 1));
    }

    [TestMethod]
    public void Defaults_UseOneMinuteWindowAndThrowMode()
    {
        var check = new ExcessiveStatementCheck(maxStatements: 1);

        Assert.AreEqual(TimeSpan.FromMinutes(1), check.Window);
        Assert.AreEqual(StatementCheckMode.Throw, check.Mode);
    }
}
