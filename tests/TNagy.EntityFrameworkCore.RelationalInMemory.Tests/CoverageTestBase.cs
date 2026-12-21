using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Shared setup for the database-feature coverage tests, which use <see cref="CoverageDbContext"/>.</summary>
public abstract class CoverageTestBase
{
    // SQLite extended result codes.
    protected const int ForeignKey = 787;
    protected const int Unique = 2067;
    protected const int PrimaryKey = 1555;
    protected const int NotNull = 1299;
    protected const int Check = 275;

    protected string DatabaseName { get; private set; } = string.Empty;

    [TestInitialize]
    public void InitializeDatabaseName() => DatabaseName = $"coverage-{Guid.NewGuid():N}";

    [TestCleanup]
    public void DropDatabase() => RelationalInMemoryDatabase.Drop(DatabaseName);

    protected CoverageDbContext CreateContext(bool enforceForeignKeys = true)
    {
        var options = new DbContextOptionsBuilder<CoverageDbContext>()
            .UseRelationalInMemory(DatabaseName, enforceForeignKeys)
            .Options;
        var context = new CoverageDbContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    protected static int ExtendedCode(Action action)
    {
        var ex = Assert.ThrowsExactly<SqliteException>(action);
        return ex.SqliteExtendedErrorCode;
    }

    protected static int ExtendedCode(DbUpdateException ex) =>
        ((SqliteException)ex.InnerException!).SqliteExtendedErrorCode;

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
