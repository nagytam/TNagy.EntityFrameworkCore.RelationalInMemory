using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class BusyDatabaseSimulationTests : RelationalInMemoryTestBase
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(150);

    // Timers may wake a little early on some systems, so the lower bound leaves a small margin.
    private static readonly TimeSpan Floor = TimeSpan.FromMilliseconds(140);

    private DbContextOptions<TestDbContext> BusyOptions(
        TimeSpan query = default,
        TimeSpan write = default,
        TimeSpan commit = default,
        double jitter = 0,
        int? seed = null) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateBusyDatabase(query, write, commit, jitter, seed)
            .Options;

    /// <summary>Creates the schema without any simulation, so that setup is not slowed down.</summary>
    private void CreateSchema()
    {
        using var context = new TestDbContext(OptionsFor(DatabaseName));
        context.Database.EnsureCreated();
    }

    [TestMethod]
    public void QueryDelay_SlowsSynchronousReads()
    {
        CreateSchema();
        using var context = new TestDbContext(BusyOptions(query: Delay));

        var watch = Stopwatch.StartNew();
        _ = context.Customers.ToList();
        watch.Stop();

        Assert.IsTrue(watch.Elapsed >= Floor, $"read took {watch.Elapsed.TotalMilliseconds} ms");
    }

    [TestMethod]
    public async Task QueryDelay_SlowsAsynchronousReads()
    {
        CreateSchema();
        await using var context = new TestDbContext(BusyOptions(query: Delay));

        var watch = Stopwatch.StartNew();
        _ = await context.Customers.ToListAsync();
        watch.Stop();

        Assert.IsTrue(watch.Elapsed >= Floor, $"async read took {watch.Elapsed.TotalMilliseconds} ms");
    }

    [TestMethod]
    public void WriteDelay_SlowsSaveChanges()
    {
        CreateSchema();
        using var context = new TestDbContext(BusyOptions(write: Delay));
        context.Customers.Add(new Customer { Name = "Ada" });

        var watch = Stopwatch.StartNew();
        context.SaveChanges();
        watch.Stop();

        Assert.IsTrue(watch.Elapsed >= Floor, $"write took {watch.Elapsed.TotalMilliseconds} ms");
    }

    [TestMethod]
    public void WriteDelay_DoesNotSlowReads()
    {
        CreateSchema();
        using var context = new TestDbContext(BusyOptions(write: TimeSpan.FromSeconds(10)));

        var watch = Stopwatch.StartNew();
        _ = context.Customers.ToList();
        watch.Stop();

        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(5), "a read must not pay the write delay");
    }

    [TestMethod]
    public void CommitDelay_SlowsTransactionCommit()
    {
        CreateSchema();
        using var context = new TestDbContext(BusyOptions(commit: Delay));
        using var transaction = context.Database.BeginTransaction();
        context.Customers.Add(new Customer { Name = "Grace" });
        context.SaveChanges();

        var watch = Stopwatch.StartNew();
        transaction.Commit();
        watch.Stop();

        Assert.IsTrue(watch.Elapsed >= Floor, $"commit took {watch.Elapsed.TotalMilliseconds} ms");
    }

    [TestMethod]
    public async Task CommitDelay_SlowsAsynchronousCommit()
    {
        CreateSchema();
        await using var context = new TestDbContext(BusyOptions(commit: Delay));
        await using var transaction = await context.Database.BeginTransactionAsync();
        context.Customers.Add(new Customer { Name = "Edsger" });
        await context.SaveChangesAsync();

        var watch = Stopwatch.StartNew();
        await transaction.CommitAsync();
        watch.Stop();

        Assert.IsTrue(watch.Elapsed >= Floor, $"async commit took {watch.Elapsed.TotalMilliseconds} ms");
    }

    [TestMethod]
    public async Task CancellingADelayedQuery_ThrowsPromptly()
    {
        CreateSchema();
        await using var context = new TestDbContext(BusyOptions(query: TimeSpan.FromSeconds(30)));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var watch = Stopwatch.StartNew();
        try
        {
            await context.Customers.ToListAsync(cancellation.Token);
            Assert.Fail("The delayed query should have been cancelled.");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(10), "cancellation must not wait for the full delay");
    }

    [TestMethod]
    public void ZeroDelays_AddNoLatency()
    {
        CreateSchema();
        using var context = new TestDbContext(BusyOptions());
        context.Customers.Add(new Customer { Name = "Barbara" });

        var watch = Stopwatch.StartNew();
        context.SaveChanges();
        _ = context.Customers.ToList();
        watch.Stop();

        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public void NegativeDelay_IsRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new BusyDatabaseSimulation(queryDelay: TimeSpan.FromMilliseconds(-1)));
    }

    [TestMethod]
    public void JitterOutsideZeroToOne_IsRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new BusyDatabaseSimulation(jitter: 1.5));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new BusyDatabaseSimulation(jitter: -0.1));
    }

    [TestMethod]
    public void SimulateBusyDatabase_RequiresUseRelationalInMemory()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<TestDbContext>().SimulateBusyDatabase(queryDelay: Delay));
    }

    [TestMethod]
    public void SimulateBusyDatabase_IsReportedInDebugInfo()
    {
        var options = BusyOptions(query: Delay);

        var extension = options.FindExtension<RelationalInMemoryOptionsExtension>();

        Assert.IsNotNull(extension?.BusyDatabase);
        Assert.AreEqual(Delay, extension.BusyDatabase.QueryDelay);
    }
}
