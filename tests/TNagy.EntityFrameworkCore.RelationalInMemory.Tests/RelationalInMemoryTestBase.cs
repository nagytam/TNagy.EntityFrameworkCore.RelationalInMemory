using Microsoft.EntityFrameworkCore.Diagnostics;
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
            .UseRelationalInMemory(databaseName, enforceForeignKeys).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

    /// <summary>Options for the SQLite dialect, used by tests of SQLite-written DDL.</summary>
    protected static DbContextOptions<TestDbContext> SqliteOptionsFor(string databaseName, bool enforceForeignKeys = true) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(databaseName, enforceForeignKeys, RelationalInMemoryCompatibility.Sqlite).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

    protected TestDbContext CreateContext(bool enforceForeignKeys = true)
    {
        var context = new TestDbContext(OptionsFor(DatabaseName, enforceForeignKeys));
        context.Database.EnsureCreated();
        return context;
    }

    /// <summary>Returns the engine error code carried by the exception chain, or null.</summary>
    protected static RelationalInMemoryErrorCode? ErrorCodeOf(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is RelationalInMemoryException engine)
            {
                return engine.Code;
            }
        }

        return null;
    }

    /// <summary>Runs <c>PRAGMA name('argument')</c> and returns each row keyed by its column name.</summary>
    protected static List<Dictionary<string, object?>> PragmaRows(DbContext context, string pragma, string argument)
    {
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"PRAGMA {pragma}('{argument.Replace("'", "''", StringComparison.Ordinal)}')";
        using var reader = command.ExecuteReader();

        var rows = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    protected static void SeedCustomerWithOrder(TestDbContext context, string name = "Alice")
    {
        var customer = new Customer { Name = name };
        context.Customers.Add(customer);
        context.SaveChanges();

        context.Orders.Add(new Order { CustomerId = customer.Id });
        context.SaveChanges();
    }
}
