using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Value rules that differ between the emulated databases: blank-padded comparison, rounding casts, text in arithmetic,
/// domain errors, SUBSTRING from position 0, AVG, and the dialect-specific syntax for one-row sources, TOP, DECODE and VALUES.
/// Each test states the result of the real database it emulates.
/// </summary>
[TestClass]
public class DialectSemanticsTests : RelationalInMemoryTestBase
{
    private const RelationalInMemoryCompatibility PostgreSql = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility MariaDb = RelationalInMemoryCompatibility.MariaDb;
    private const RelationalInMemoryCompatibility Oracle = RelationalInMemoryCompatibility.Oracle;
    private const RelationalInMemoryCompatibility Db2 = RelationalInMemoryCompatibility.Db2;
    private const RelationalInMemoryCompatibility Sqlite = RelationalInMemoryCompatibility.Sqlite;

    private TestDbContext Open(RelationalInMemoryCompatibility compatibility)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    private static void Exec(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> Rows(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(reader.IsDBNull(0) ? "NULL" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
        }

        return rows;
    }

    private static RelationalInMemoryErrorCode? ErrorOf(DbContext context, string sql)
    {
        try
        {
            Rows(context, sql);
            return null;
        }
        catch (Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is RelationalInMemoryException engine)
                {
                    return engine.Code;
                }
            }

            throw;
        }
    }

    /// <summary>A table of three integers and one NULL, used by the aggregate and TOP tests.</summary>
    private void CreateNumbers(DbContext context)
    {
        Exec(context, "CREATE TABLE pr (x INTEGER, s VARCHAR(10))");
        Exec(context, "INSERT INTO pr (x, s) VALUES (1, 'a')");
        Exec(context, "INSERT INTO pr (x, s) VALUES (2, NULL)");
        Exec(context, "INSERT INTO pr (x, s) VALUES (3, 'b')");
    }

    [TestMethod]
    [DataRow(PostgreSql, "0")]
    [DataRow(SqlServer, "1")]
    [DataRow(MySql, "1")]
    [DataRow(MariaDb, "1")]
    [DataRow(Oracle, "1")]
    [DataRow(Db2, "1")]
    [DataRow(Sqlite, "0")]
    public void TextComparison_PadsWithSpacesOnlyWhereTheDialectDoes(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT 'abc' = 'abc '", expected);
    }

    [TestMethod]
    [DataRow(PostgreSql, "4")]
    [DataRow(Oracle, "4")]
    [DataRow(MySql, "4")]
    [DataRow(MariaDb, "4")]
    [DataRow(SqlServer, "3")]
    [DataRow(Db2, "3")]
    [DataRow(Sqlite, "3")]
    public void CastToInteger_RoundsOnlyWhereTheDialectDoes(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT CAST(3.7 AS INTEGER)", expected);
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(Oracle)]
    [DataRow(Db2)]
    [DataRow(SqlServer)]
    public void Arithmetic_OnTextThatIsNotANumber_IsAnError(RelationalInMemoryCompatibility compatibility)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ErrorOf(context, "SELECT '5 items' + 1"));
    }

    [TestMethod]
    [DataRow(MySql, "6")]
    [DataRow(MariaDb, "6")]
    [DataRow(Sqlite, "6")]
    public void Arithmetic_OnTextWithANumericPrefix_ReadsThePrefix(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT '5 items' + 1", expected);
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    [DataRow(Oracle)]
    [DataRow(Db2)]
    public void SquareRootOfNegative_IsAnError_InTheStrictDialects(RelationalInMemoryCompatibility compatibility)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ErrorOf(context, "SELECT SQRT(-1)"));
    }

    [TestMethod]
    [DataRow(MySql)]
    [DataRow(MariaDb)]
    [DataRow(Sqlite)]
    public void SquareRootOfNegative_IsNull_InTheMySqlFamilyAndSqlite(RelationalInMemoryCompatibility compatibility)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT SQRT(-1)", "NULL");
    }

    [TestMethod]
    [DataRow(PostgreSql, "h")]
    [DataRow(SqlServer, "h")]
    [DataRow(Sqlite, "h")]
    [DataRow(MySql, "")]
    [DataRow(MariaDb, "")]
    [DataRow(Oracle, "he")]
    public void Substring_FromPositionZero_FollowsTheDialect(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT SUBSTRING('hello', 0, 2)", expected);
    }

    [TestMethod]
    [DataRow(PostgreSql, "1.5")]
    [DataRow(Oracle, "1.5")]
    [DataRow(Db2, "1.5")]
    [DataRow(MySql, "1.5")]
    [DataRow(MariaDb, "1.5")]
    [DataRow(Sqlite, "1.5")]
    [DataRow(SqlServer, "1")]
    public void Average_OfIntegers_IsAnIntegerOnlyInSqlServer(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        Exec(context, "CREATE TABLE pr (x INTEGER, s VARCHAR(10))");
        Exec(context, "INSERT INTO pr (x, s) VALUES (1, 'a')");
        Exec(context, "INSERT INTO pr (x, s) VALUES (2, 'b')");
        AssertRows(context, "SELECT AVG(x) FROM pr", expected);
    }

    [TestMethod]
    [DataRow(Oracle, "a")]
    [DataRow(PostgreSql, "NULL")]
    [DataRow(SqlServer, "NULL")]
    [DataRow(Db2, "NULL")]
    [DataRow(MySql, "NULL")]
    [DataRow(Sqlite, "NULL")]
    public void Concatenation_WithANullOperand_TreatsNullAsEmptyOnlyInOracle(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT 'a' || NULL", expected);
    }

    [TestMethod]
    [DataRow(PostgreSql, "a")]
    [DataRow(SqlServer, "a")]
    [DataRow(Oracle, "a")]
    [DataRow(Sqlite, "a")]
    [DataRow(Db2, "NULL")]
    [DataRow(MySql, "NULL")]
    [DataRow(MariaDb, "NULL")]
    public void Concat_WithANullArgument_ReturnsNullOnlyInDb2AndTheMySqlFamily(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT CONCAT('a', NULL)", expected);
    }

    [TestMethod]
    [DataRow(PostgreSql, "1")]
    [DataRow(Oracle, "1")]
    [DataRow(Db2, "1")]
    [DataRow(MySql, "1")]
    [DataRow(SqlServer, "1")]
    [DataRow(Sqlite, "1")]
    public void SelectFromDual_ReturnsOneRow_InEveryDialect(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT 1 FROM DUAL", expected);
    }

    [TestMethod]
    [DataRow(SqlServer)]
    public void Top_LimitsTheRowsAfterOrderBy(RelationalInMemoryCompatibility compatibility)
    {
        using var context = Open(compatibility);
        CreateNumbers(context);
        AssertRows(context, "SELECT TOP 2 x FROM pr ORDER BY x DESC", "3", "2");
    }

    [TestMethod]
    public void Top_WithParentheses_IsTheSameLimit()
    {
        using var context = Open(SqlServer);
        CreateNumbers(context);
        AssertRows(context, "SELECT TOP (1) x FROM pr ORDER BY x", "1");
    }

    [TestMethod]
    public void Top_CombinedWithLimit_IsRejected()
    {
        using var context = Open(SqlServer);
        CreateNumbers(context);
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ErrorOf(context, "SELECT TOP 1 x FROM pr ORDER BY x LIMIT 1"));
    }

    [TestMethod]
    [DataRow(Oracle, "b")]
    [DataRow(Sqlite, "b")]
    public void Decode_ReturnsTheMatchingResult_AndNullMatchesNull(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT DECODE(2, 1, 'a', 2, 'b', 'z')", expected);
        AssertRows(context, "SELECT DECODE(NULL, NULL, 'n', 'x')", "n");
        AssertRows(context, "SELECT DECODE(9, 1, 'a', 'default')", "default");
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    [DataRow(Oracle)]
    [DataRow(Db2)]
    public void Values_AsDerivedTable_IsAQueryInEveryDialect(RelationalInMemoryCompatibility compatibility)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT v.column2 FROM (VALUES ('eng', 1), ('ops', 2)) AS v WHERE v.column1 = 'ops'", "2");
    }

    [TestMethod]
    [DataRow(MySql)]
    [DataRow(MariaDb)]
    public void Values_RowForm_IsAQueryInTheMySqlFamily(RelationalInMemoryCompatibility compatibility)
    {
        using var context = Open(compatibility);
        AssertRows(context, "SELECT v.column2 FROM (VALUES ROW('eng', 1), ROW('ops', 2)) AS v WHERE v.column1 = 'ops'", "2");
    }

    private static void AssertRows(DbContext context, string sql, params string[] expected)
    {
        CollectionAssert.AreEqual(expected, Rows(context, sql), sql);
    }
}
