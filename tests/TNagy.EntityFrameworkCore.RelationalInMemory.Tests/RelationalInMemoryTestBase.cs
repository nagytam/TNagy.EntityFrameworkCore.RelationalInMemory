using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Gives every test its own uniquely named database and drops it afterwards.
/// </summary>
public abstract class RelationalInMemoryTestBase
{
    protected string DatabaseName { get; private set; } = string.Empty;

    [TestInitialize]
    public void InitializeDatabaseName()
    {
        DatabaseName = $"test-{Guid.NewGuid():N}";
    }

    [TestCleanup]
    public void DropDatabase()
    {
        RelationalInMemoryDatabase.Drop(DatabaseName);
    }

    protected static DbContextOptions<TestDbContext> OptionsFor(string databaseName, bool enforceForeignKeys = true) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(databaseName, enforceForeignKeys)
            .Options;

    protected TestDbContext CreateContext(bool enforceForeignKeys = true)
    {
        var context = new TestDbContext(OptionsFor(DatabaseName, enforceForeignKeys));
        context.Database.EnsureCreated();
        return context;
    }

    /// <summary>Returns the SQLite extended error code carried by the exception chain, or null.</summary>
    protected static int? SqliteExtendedErrorCode(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite)
            {
                return sqlite.SqliteExtendedErrorCode;
            }
        }

        return null;
    }

    protected static void SeedCustomerWithOrder(TestDbContext context, string name = "Alice")
    {
        var customer = new Customer { Name = name };
        context.Customers.Add(customer);
        context.SaveChanges();

        context.Orders.Add(new Order { CustomerId = customer.Id });
        context.SaveChanges();
    }

    // Constants for SQLite extended result codes used in assertions.
    protected const int SqliteConstraintForeignKey = 787;
    protected const int SqliteConstraintUnique = 2067;
    protected const int SqliteConstraintNotNull = 1299;
    protected const int SqliteConstraintCheck = 275;
}
