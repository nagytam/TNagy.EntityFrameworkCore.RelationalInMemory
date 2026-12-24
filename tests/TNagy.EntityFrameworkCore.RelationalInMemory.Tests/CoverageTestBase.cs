using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Shared setup for the database-feature coverage tests, which use <see cref="CoverageDbContext"/>.</summary>
public abstract class CoverageTestBase
{
    protected string DatabaseName { get; private set; } = string.Empty;

    [TestInitialize]
    public void InitializeDatabaseName() => DatabaseName = $"coverage-{Guid.NewGuid():N}";

    [TestCleanup]
    public void DropDatabase() => RelationalInMemoryDatabase.Drop(DatabaseName);

    protected CoverageDbContext CreateContext(bool enforceForeignKeys = true)
    {
        var options = new DbContextOptionsBuilder<CoverageDbContext>()
            .UseRelationalInMemory(DatabaseName, enforceForeignKeys).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        var context = new CoverageDbContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    protected static RelationalInMemoryErrorCode ErrorCodeOf(Action action) =>
        Assert.ThrowsExactly<RelationalInMemoryException>(action).Code;

    protected static RelationalInMemoryErrorCode ErrorCodeOf(DbUpdateException ex) =>
        ((RelationalInMemoryException)ex.InnerException!).Code;

    /// <summary>Returns the rows of a PRAGMA as a list of column-to-value maps.</summary>
    protected static List<Dictionary<string, object>> Pragma(DbContext context, string sql)
    {
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();

        var rows = new List<Dictionary<string, object>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object>();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }
}
