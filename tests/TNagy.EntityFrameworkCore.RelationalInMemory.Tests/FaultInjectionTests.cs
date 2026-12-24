using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Tests of the statement-position, seeded-random and fault-log features of the fault injector.</summary>
[TestClass]
public class FaultInjectionTests : RelationalInMemoryTestBase
{
    private DbContextOptions<TestDbContext> OptionsWith(Action<FaultInjector>? faults = null, StatementRecorder? recorder = null)
    {
        CreateContext().Dispose();
        var builder = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        if (faults is not null)
        {
            builder = builder.InjectFaults(faults);
        }

        if (recorder is not null)
        {
            builder = builder.RecordStatements(recorder);
        }

        return builder.Options;
    }

    /// <summary>Runs the action, which must throw, and returns the exception.</summary>
    private static Exception Fails(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            return exception;
        }

        Assert.Fail("The action did not throw.");
        return null!;
    }

    [TestMethod]
    public void FailAt_FailsOnlyTheStatementAtThatPosition()
    {
        var recorder = new StatementRecorder();
        using var context = new TestDbContext(OptionsWith(f => f.FailAt(1, RelationalInMemoryErrorCode.Deadlock), recorder));

        _ = context.Customers.ToList();
        var thrown = Fails(() => context.Customers.ToList());
        Assert.AreEqual(RelationalInMemoryErrorCode.Deadlock, ErrorCodeOf(thrown));
        _ = context.Customers.ToList();

        var statements = recorder.Statements;
        Assert.AreEqual(3, statements.Count);
        Assert.IsNull(statements[0].Error);
        Assert.AreEqual(RelationalInMemoryErrorCode.Deadlock, statements[1].Error);
        Assert.IsNull(statements[2].Error);
    }

    [TestMethod]
    public void FailAt_CountsStatementsWhetherOrNotOtherRulesMatch()
    {
        using var context = new TestDbContext(OptionsWith(f => f
            .FailNext(RelationalInMemoryErrorCode.WriteConflict, sqlContains: "Orders")
            .FailAt(2, RelationalInMemoryErrorCode.Deadlock)));

        _ = context.Customers.ToList();
        _ = context.Customers.ToList();
        var thrown = Fails(() => context.Customers.ToList());
        Assert.AreEqual(RelationalInMemoryErrorCode.Deadlock, ErrorCodeOf(thrown));
    }

    [TestMethod]
    public void FailAt_CommitsAreNotCounted()
    {
        using var context = new TestDbContext(OptionsWith(f => f.FailAt(1, RelationalInMemoryErrorCode.Deadlock)));

        using (var transaction = context.Database.BeginTransaction())
        {
            _ = context.Customers.ToList();
            transaction.Commit();
        }

        var thrown = Fails(() => context.Customers.ToList());
        Assert.AreEqual(RelationalInMemoryErrorCode.Deadlock, ErrorCodeOf(thrown));
    }

    [TestMethod]
    public void FailRandomly_SameSeed_FailsTheSameStatements()
    {
        var first = Outcomes(seed: 42, probability: 0.5);
        var second = Outcomes(seed: 42, probability: 0.5);

        CollectionAssert.AreEqual(first, second);
        Assert.IsTrue(first.Any(failed => failed), "no statement failed");
        Assert.IsTrue(first.Any(failed => !failed), "every statement failed");
    }

    [TestMethod]
    public void FailRandomly_ProbabilityZero_NeverFails()
    {
        var outcomes = Outcomes(seed: 7, probability: 0);
        Assert.IsTrue(outcomes.All(failed => !failed));
    }

    [TestMethod]
    public void FailRandomly_ProbabilityOne_AlwaysFails()
    {
        var outcomes = Outcomes(seed: 7, probability: 1);
        Assert.IsTrue(outcomes.All(failed => failed));
    }

    [TestMethod]
    public void FailRandomly_OutOfRangeProbability_IsRejected()
    {
        var injector = new FaultInjector();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => injector.FailRandomly(RelationalInMemoryErrorCode.Deadlock, 1.5, seed: 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => injector.FailRandomly(RelationalInMemoryErrorCode.Deadlock, -0.1, seed: 1));
    }

    [TestMethod]
    public void Log_RecordsEachFaultWithItsPositionAndSql()
    {
        var options = OptionsWith(f => f.FailNext(RelationalInMemoryErrorCode.Deadlock, sqlContains: "Customers"));
        var handle = options.FindExtension<RelationalInMemoryOptionsExtension>()!.Faults!;
        using var context = new TestDbContext(options);

        _ = Fails(() => context.Customers.ToList());

        Assert.AreEqual(1, handle.Injected);
        var fault = handle.Log.Single();
        Assert.AreEqual(0L, fault.StatementIndex);
        Assert.AreEqual(RelationalInMemoryErrorCode.Deadlock, fault.Code);
        StringAssert.Contains(fault.Sql!, "Customers");
    }

    [TestMethod]
    public void Clear_RemovesRulesButKeepsTheLog()
    {
        var options = OptionsWith(f => f.FailNext(RelationalInMemoryErrorCode.Deadlock));
        var handle = options.FindExtension<RelationalInMemoryOptionsExtension>()!.Faults!;
        using var context = new TestDbContext(options);

        _ = Fails(() => context.Customers.ToList());
        handle.Clear();
        _ = context.Customers.ToList();

        Assert.AreEqual(1, handle.Injected);
        Assert.AreEqual(1, handle.Log.Count);
    }

    /// <summary>Runs forty statements under a seeded injector and reports which of them failed.</summary>
    private bool[] Outcomes(int seed, double probability)
    {
        var recorder = new StatementRecorder();
        using var context = new TestDbContext(OptionsWith(f => f.FailRandomly(RelationalInMemoryErrorCode.Deadlock, probability, seed), recorder));

        for (var i = 0; i < 40; i++)
        {
            _ = Fails_OrSucceeds(() => context.Customers.ToList());
        }

        return recorder.Statements.Select(s => s.Error is not null).ToArray();
    }

    private static bool Fails_OrSucceeds(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }
}
