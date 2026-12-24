using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class ConnectionLimitTests : RelationalInMemoryTestBase
{
    private DbContextOptions<TestDbContext> LimitedOptions(
        int maxConnections,
        RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateConnectionLimit(maxConnections)
            .Options;

    private static ConnectionLimit LimitOf(DbContextOptions options) =>
        options.FindExtension<RelationalInMemoryOptionsExtension>()!.ConnectionLimit!;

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

    /// <summary>Creates the schema without the limit, so that setup does not take the connection.</summary>
    private void CreateSchema()
    {
        using var context = new TestDbContext(OptionsFor(DatabaseName));
        context.Database.EnsureCreated();
    }

    [TestMethod]
    public void OpenBeyondTheLimit_FailsWithTooManyConnections()
    {
        CreateSchema();
        var options = LimitedOptions(1);
        using var first = new TestDbContext(options);
        using var second = new TestDbContext(options);
        first.Database.OpenConnection();

        var error = CaptureError(() => second.Database.OpenConnection());

        Assert.AreEqual(RelationalInMemoryErrorCode.TooManyConnections, ErrorCodeOf(error!));
        Assert.AreEqual(1, LimitOf(options).OpenConnections);
    }

    [TestMethod]
    public void Query_WhenTheLimitIsReached_Fails()
    {
        CreateSchema();
        var options = LimitedOptions(1);
        using var holder = new TestDbContext(options);
        holder.Database.OpenConnection();

        using var blocked = new TestDbContext(options);
        var error = CaptureError(() => blocked.Customers.ToList());

        Assert.AreEqual(RelationalInMemoryErrorCode.TooManyConnections, ErrorCodeOf(error!));
    }

    [TestMethod]
    public void DisposingAContext_FreesItsPlace()
    {
        CreateSchema();
        var options = LimitedOptions(1);
        var first = new TestDbContext(options);
        first.Database.OpenConnection();
        first.Dispose();

        using var second = new TestDbContext(options);
        second.Database.OpenConnection();

        Assert.AreEqual(1, LimitOf(options).OpenConnections);
    }

    [TestMethod]
    public void CloseConnection_FreesItsPlace()
    {
        CreateSchema();
        var options = LimitedOptions(1);
        using var context = new TestDbContext(options);
        context.Database.OpenConnection();

        context.Database.CloseConnection();

        Assert.AreEqual(0, LimitOf(options).OpenConnections);
    }

    [TestMethod]
    public void OpenTwice_TakesOnePlace()
    {
        CreateSchema();
        var options = LimitedOptions(2);
        using var context = new TestDbContext(options);

        context.Database.OpenConnection();
        context.Database.OpenConnection();

        Assert.AreEqual(1, LimitOf(options).OpenConnections);
    }

    [TestMethod]
    public void ZeroLimit_RefusesEveryConnection()
    {
        CreateSchema();
        using var context = new TestDbContext(LimitedOptions(0));

        var error = CaptureError(() => context.Customers.Count());

        Assert.AreEqual(RelationalInMemoryErrorCode.TooManyConnections, ErrorCodeOf(error!));
    }

    [TestMethod]
    public async Task OpenAsyncBeyondTheLimit_FailsWithTooManyConnections()
    {
        CreateSchema();
        var options = LimitedOptions(1);
        using var first = new TestDbContext(options);
        using var second = new TestDbContext(options);
        await first.Database.OpenConnectionAsync();

        var error = await Assert.ThrowsExactlyAsync<RelationalInMemoryException>(
            () => second.Database.OpenConnectionAsync());

        Assert.AreEqual(RelationalInMemoryErrorCode.TooManyConnections, error.Code);
    }

    [TestMethod]
    public void LostConnection_FreesItsPlace()
    {
        CreateSchema();
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .SimulateConnectionLimit(1)
            .InjectFaults(f => f.FailNext(RelationalInMemoryErrorCode.ConnectionLost, 1, "Customers"))
            .Options;
        using var context = new TestDbContext(options);
        context.Database.OpenConnection();
        Assert.AreEqual(1, LimitOf(options).OpenConnections);

        // The lost connection closes itself, which gives its place back before the next statement reopens one.
        var error = CaptureError(() => context.Customers.ToList());

        Assert.AreEqual(RelationalInMemoryErrorCode.ConnectionLost, ErrorCodeOf(error!));
        Assert.AreEqual(0, LimitOf(options).OpenConnections);
    }

    [TestMethod]
    public void ContextsFromTheSameOptions_ShareTheLimit()
    {
        CreateSchema();
        var options = LimitedOptions(2);
        using var first = new TestDbContext(options);
        using var second = new TestDbContext(options);
        using var third = new TestDbContext(options);

        first.Database.OpenConnection();
        second.Database.OpenConnection();
        var error = CaptureError(() => third.Database.OpenConnection());

        Assert.AreEqual(RelationalInMemoryErrorCode.TooManyConnections, ErrorCodeOf(error!));
        Assert.AreEqual(2, LimitOf(options).OpenConnections);
    }

    [TestMethod]
    public void ErrorNumberAndSqlState_FollowTheDialect()
    {
        CreateSchema();
        using var holder = new TestDbContext(LimitedOptions(0, RelationalInMemoryCompatibility.PostgreSql));
        var postgresError = CaptureError(() => holder.Database.OpenConnection());
        Assert.AreEqual("53300", EngineErrorOf(postgresError!)?.SqlState);

        using var mysql = new TestDbContext(LimitedOptions(0, RelationalInMemoryCompatibility.MySql));
        var mysqlError = CaptureError(() => mysql.Database.OpenConnection());
        Assert.AreEqual(1040, EngineErrorOf(mysqlError!)?.ErrorCode);
    }

    [TestMethod]
    public void TooManyConnections_IsNotTransient()
    {
        var error = new RelationalInMemoryException(RelationalInMemoryErrorCode.TooManyConnections, "full");

        Assert.IsFalse(error.IsTransient);
    }

    [TestMethod]
    public void NegativeLimit_IsRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ConnectionLimit(-1));
    }

    [TestMethod]
    public void SimulateConnectionLimit_RequiresUseRelationalInMemory()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<TestDbContext>().SimulateConnectionLimit(1));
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
