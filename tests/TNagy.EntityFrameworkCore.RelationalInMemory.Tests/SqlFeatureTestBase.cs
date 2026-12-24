using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Helpers for SQL feature tests. Statements run on the engine in its SQLite dialect and, for the differential checks, on
/// a real SQLite in-memory database (Microsoft.Data.Sqlite), so the engine's answer is compared with SQLite's.
/// </summary>
public abstract class SqlFeatureTestBase : RelationalInMemoryTestBase
{
    protected const RelationalInMemoryCompatibility Sqlite = RelationalInMemoryCompatibility.Sqlite;

    /// <summary>Opens a connection to the engine in the SQLite dialect. The tests create their own tables with raw SQL.</summary>
    protected TestDbContext OpenEngine(string? databaseName = null)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(databaseName ?? DatabaseName, true, Sqlite).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    protected static void Exec(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    protected static List<object?[]> Read(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return ReadAll(command);
    }

    protected static List<object?[]> ReadAll(DbCommand command)
    {
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>Renders a row as its values separated by |, with NULL spelled out, for comparison.</summary>
    protected static string Render(object?[] row) => string.Join("|", row.Select(RenderValue));

    private static string RenderValue(object? value) => value switch
    {
        null => "NULL",
        double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    /// <summary>Asserts the rows, rendered, in the given order.</summary>
    protected static void AssertRows(List<object?[]> actual, params string[] expected)
    {
        CollectionAssert.AreEqual(expected, actual.Select(Render).ToList());
    }

    /// <summary>Asserts the rows, rendered, as a set: the order is not part of the result.</summary>
    protected static void AssertRowsUnordered(List<object?[]> actual, params string[] expected)
    {
        CollectionAssert.AreEquivalent(expected, actual.Select(Render).ToList());
    }

    /// <summary>Runs the setup statements and the query on real SQLite and returns the rows it produced.</summary>
    protected static List<object?[]> SqliteRows(string[] setup, string sql)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        foreach (var statement in setup)
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }

        using var query = connection.CreateCommand();
        query.CommandText = sql;
        return ReadAll(query);
    }

    /// <summary>
    /// Runs the setup and the query on the engine and on SQLite and asserts that both return the same rows. Without
    /// <paramref name="ordered"/> the comparison ignores row order, since SQL leaves it open unless ORDER BY is given.
    /// </summary>
    protected void AssertMatchesSqlite(string[] setup, string sql, bool ordered = false)
    {
        // Each comparison gets its own database, so the setup can run here even when the test has already created its tables.
        var databaseName = $"{DatabaseName}-oracle-{Guid.NewGuid():N}";
        try
        {
            using var context = OpenEngine(databaseName);
            foreach (var statement in setup)
            {
                Exec(context, statement);
            }

            var engine = Read(context, sql).Select(Render).ToList();
            var sqlite = SqliteRows(setup, sql).Select(Render).ToList();
            CompareRows(engine, sqlite, sql, ordered);
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(databaseName);
        }
    }

    private static void CompareRows(List<string> engine, List<string> sqlite, string sql, bool ordered)
    {
        if (!ordered)
        {
            engine.Sort(StringComparer.Ordinal);
            sqlite.Sort(StringComparer.Ordinal);
        }

        CollectionAssert.AreEqual(sqlite, engine, sql);
    }

    /// <summary>Returns the engine error raised by the statement, or fails the test when it succeeds.</summary>
    protected RelationalInMemoryException ExpectEngineError(DbContext context, string sql)
    {
        try
        {
            Exec(context, sql);
        }
        catch (Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is RelationalInMemoryException engine)
                {
                    return engine;
                }
            }

            Assert.Fail($"Expected a RelationalInMemoryException for {sql} but got {exception}.");
        }

        Assert.Fail($"Expected an error for {sql}.");
        throw new InvalidOperationException();
    }
}
