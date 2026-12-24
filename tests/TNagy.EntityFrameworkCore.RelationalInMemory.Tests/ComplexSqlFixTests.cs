using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Regression tests for complex SQL the engine got wrong: derived tables without an alias, VALUES as a table, text that
/// starts with a number, integer overflow, and GROUP BY on a select alias. SQLite is the reference wherever it is the dialect.
/// </summary>
[TestClass]
public class ComplexSqlFixTests : SqlFeatureTestBase
{
    private static readonly string[] Employees =
    [
        "CREATE TABLE emp (id INTEGER PRIMARY KEY, name TEXT, dept TEXT, salary INTEGER, mgr INTEGER)",
        "INSERT INTO emp VALUES (1,'Ann','eng',100,NULL),(2,'Bob','eng',80,1),(3,'Cid','eng',80,1),(4,'Dee','ops',NULL,1),(5,'Eve','ops',60,4),(6,'Fay',NULL,70,2)",
        "CREATE TABLE dept (code TEXT PRIMARY KEY, title TEXT)",
        "INSERT INTO dept VALUES ('eng','Engineering'),('hr','Human'),('ops','Operations')",
    ];

    /// <summary>Opens the engine in the given dialect, with the Employees tables created on it.</summary>
    private TestDbContext OpenDialect(RelationalInMemoryCompatibility compatibility)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory($"{DatabaseName}-{compatibility}", true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    // Derived tables without an alias (SQLite)

    [TestMethod]
    public void DerivedTable_WithoutAlias_IsAcceptedInSqlite()
    {
        AssertMatchesSqlite(Employees, "SELECT x FROM (SELECT 1 AS x UNION ALL SELECT 2 UNION ALL SELECT NULL) ORDER BY x", ordered: true);
    }

    [TestMethod]
    public void DerivedTable_WithoutAlias_KeepsItsRowNumberFilter()
    {
        // The classic "top row per group" query: a window in a subquery with no alias, filtered by the outer query.
        AssertMatchesSqlite(
            Employees,
            "SELECT * FROM (SELECT id, ROW_NUMBER() OVER (PARTITION BY dept ORDER BY salary DESC, id) rn FROM emp) WHERE rn = 1 ORDER BY id",
            ordered: true);
    }

    [TestMethod]
    public void DerivedTable_WithoutAlias_CanBeGroupedAndJoined()
    {
        AssertMatchesSqlite(
            Employees,
            "SELECT dept, COUNT(*) FROM (SELECT * FROM emp ORDER BY id) GROUP BY dept ORDER BY dept",
            ordered: true);
        AssertMatchesSqlite(
            Employees,
            "SELECT e.name, title FROM emp e JOIN (SELECT code, title FROM dept) ON code = e.dept ORDER BY e.id",
            ordered: true);
    }

    [TestMethod]
    public void DerivedTable_WithoutAlias_StillNeedsAliasInSqlServer()
    {
        using var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, RelationalInMemoryCompatibility.SqlServer).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(
            () => Read(context, "SELECT x FROM (SELECT 1 AS x)"));
        Assert.IsNotNull(exception);
    }

    // VALUES as a table (SQLite, PostgreSQL, MySQL, MariaDB)

    [TestMethod]
    public void Values_AsDerivedTable_NamesItsColumnsLikeSqlite()
    {
        AssertMatchesSqlite(Employees, "SELECT column1, column2 FROM (VALUES (1,'a'),(2,'b'),(3,NULL)) ORDER BY column1", ordered: true);
    }

    [TestMethod]
    public void Values_JoinedToATable_MatchesSqlite()
    {
        AssertMatchesSqlite(
            Employees,
            "SELECT e.id, v.column2 FROM emp e JOIN (VALUES ('eng', 1), ('ops', 2)) AS v ON v.column1 = e.dept ORDER BY e.id",
            ordered: true);
    }

    [TestMethod]
    public void Values_WithAggregateAndOrderAndLimit_MatchesSqlite()
    {
        AssertMatchesSqlite(Employees, "SELECT COUNT(*), SUM(column1) FROM (VALUES (1),(2),(NULL))");
        AssertMatchesSqlite(Employees, "SELECT column1 FROM (VALUES (5),(1),(3)) ORDER BY column1 DESC LIMIT 2", ordered: true);
    }

    [TestMethod]
    public void Values_AsTable_IsRejectedInMySql_WhichSpellsARowAsRow()
    {
        using var context = OpenDialect(RelationalInMemoryCompatibility.MySql);

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(
            () => Read(context, "SELECT column1 FROM (VALUES (1),(2)) AS v"));
        Assert.IsNotNull(exception);
    }

    [TestMethod]
    public void Values_InsertStillUsesTheValuesClause()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE TABLE t (a INTEGER)");
        Exec(context, "INSERT INTO t VALUES (1), (2)");

        AssertRows(Read(context, "SELECT a FROM t ORDER BY a"), "1", "2");
    }

    // Text that starts with a number (SQLite)

    [TestMethod]
    public void Cast_TextWithLeadingNumber_ReadsThePrefixLikeSqlite()
    {
        AssertMatchesSqlite(
            Employees,
            "SELECT CAST('12abc' AS INTEGER), CAST(' 7 apples' AS INTEGER), CAST('3.9kg' AS REAL), CAST('x12' AS INTEGER), CAST('1e3z' AS INTEGER)",
            ordered: true);
        // An integer cast keeps only the whole digits; a REAL cast reads the exponent too.
        AssertMatchesSqlite(
            Employees,
            "SELECT CAST('1e3z' AS INTEGER), CAST('-4.2e1 ' AS INTEGER), CAST('1e3z' AS REAL), CAST('2.5e-1q' AS REAL), CAST('9999999999999999999999' AS INTEGER)",
            ordered: true);
    }

    [TestMethod]
    public void Arithmetic_TextWithLeadingNumber_ReadsThePrefixLikeSqlite()
    {
        AssertMatchesSqlite(Employees, "SELECT '5 items' + 1, '2.5x' * 2, 'abc' + 1, '' + 3", ordered: true);
        AssertMatchesSqlite(Employees, "SELECT '1e3z' + 0, '1e' + 1, '.5' + 0, '  -8x' * 1", ordered: true);
    }

    // Integer overflow (SQLite)

    [TestMethod]
    public void Arithmetic_OverflowingInteger_BecomesARealLikeSqlite()
    {
        AssertMatchesSqlite(
            Employees,
            "SELECT 9223372036854775807 + 1, -9223372036854775807 - 10, 4611686018427387904 * 4, 2 * 3, 7 - 9",
            ordered: true);
    }

    [TestMethod]
    public void Arithmetic_IntegerThatFits_StaysAnInteger()
    {
        using var context = OpenEngine();
        AssertRows(Read(context, "SELECT 9223372036854775806 + 1, 3 * 4"), "9223372036854775807|12");
    }

    // GROUP BY on a select alias (SQLite, PostgreSQL, MySQL, MariaDB)

    [TestMethod]
    public void GroupBy_SelectAlias_GroupsByItsExpression_LikeSqlite()
    {
        AssertMatchesSqlite(Employees, "SELECT dept AS d, COUNT(*) FROM emp GROUP BY d ORDER BY d", ordered: true);
        AssertMatchesSqlite(
            Employees,
            "SELECT CASE WHEN salary IS NULL THEN 'n' WHEN salary >= 80 THEN 'hi' ELSE 'lo' END k, COUNT(*) FROM emp GROUP BY k ORDER BY k",
            ordered: true);
        AssertMatchesSqlite(
            Employees,
            "SELECT salary / 50 AS band, COUNT(*) FROM emp WHERE salary IS NOT NULL GROUP BY band ORDER BY band",
            ordered: true);
    }

    [TestMethod]
    public void GroupBy_InputColumnWinsOverSelectAlias_LikeSqlite()
    {
        // "dept" is a column of emp, so it groups by the column even though a select item is named dept.
        AssertMatchesSqlite(Employees, "SELECT id AS dept, COUNT(*) FROM emp GROUP BY dept ORDER BY dept", ordered: true);
        AssertMatchesSqlite(Employees, "SELECT dept AS id, COUNT(*) FROM emp GROUP BY id ORDER BY id", ordered: true);
    }

    [TestMethod]
    public void GroupBy_SelectAlias_WorksInPostgreSql()
    {
        using var context = OpenDialect(RelationalInMemoryCompatibility.PostgreSql);
        foreach (var statement in Employees)
        {
            Exec(context, statement);
        }

        AssertRows(
            Read(context, "SELECT dept AS d, COUNT(*) FROM emp WHERE dept IS NOT NULL GROUP BY d ORDER BY d"),
            "eng|3", "ops|2");
    }

    [TestMethod]
    public void GroupBy_SelectAlias_IsRejectedInSqlServer()
    {
        using var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, RelationalInMemoryCompatibility.SqlServer).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        foreach (var statement in Employees)
        {
            Exec(context, statement);
        }

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(
            () => Read(context, "SELECT dept AS d, COUNT(*) FROM emp GROUP BY d"));
        Assert.IsNotNull(exception);
    }
}
