using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>WITH clauses: named subqueries, column lists, chains, shadowing, and recursive expressions.</summary>
[TestClass]
public class CommonTableExpressionTests : SqlFeatureTestBase
{
    private static readonly string[] Staff =
    [
        "CREATE TABLE emp (id INTEGER PRIMARY KEY, name TEXT NOT NULL, boss INTEGER REFERENCES emp (id))",
        "INSERT INTO emp (id, name, boss) VALUES (1, 'Ada', NULL), (2, 'Ben', 1), (3, 'Cy', 1), (4, 'Dee', 2), (5, 'Eve', 4)",
        "CREATE TABLE t (a INTEGER)",
        "INSERT INTO t (a) VALUES (1), (2), (3)",
    ];

    [TestMethod]
    public void With_NamesASubquery_ThatTheBodyReads()
    {
        AssertMatchesSqlite(Staff, "WITH big AS (SELECT a FROM t WHERE a > 1) SELECT COUNT(*) FROM big");
    }

    [TestMethod]
    public void With_LaterExpressions_ReadEarlierOnes()
    {
        AssertMatchesSqlite(
            Staff,
            "WITH one AS (SELECT a FROM t WHERE a < 3), two AS (SELECT a * 10 AS b FROM one) SELECT b FROM two",
            ordered: false);
    }

    [TestMethod]
    public void With_ColumnList_RenamesTheColumns()
    {
        using var context = OpenEngine();
        foreach (var statement in Staff)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "WITH c(x, y) AS (SELECT id, name FROM emp WHERE id = 1) SELECT y, x FROM c"), "Ada|1");
    }

    [TestMethod]
    public void With_ColumnListWithTheWrongCount_IsAnError()
    {
        using var context = OpenEngine();
        var error = ExpectEngineError(context, "WITH c(x) AS (SELECT 1, 2) SELECT x FROM c");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void With_NameHidesTheTableOfTheSameName_OnlyInsideTheQuery()
    {
        using var context = OpenEngine();
        foreach (var statement in Staff)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "WITH t AS (SELECT 99 AS a) SELECT a FROM t"), "99");
        Assert.AreEqual(3L, Convert.ToInt64(Read(context, "SELECT COUNT(*) FROM t")[0][0]));
    }

    [TestMethod]
    public void With_CanBeReadByASubqueryAndAScalarSubquery()
    {
        AssertMatchesSqlite(
            Staff,
            "WITH c AS (SELECT a FROM t WHERE a >= 2) SELECT a FROM t WHERE a IN (SELECT a FROM c)");
        AssertMatchesSqlite(
            Staff,
            "SELECT (WITH c AS (SELECT MAX(a) AS m FROM t) SELECT m FROM c)");
    }

    [TestMethod]
    public void RecursiveWith_CountsUpWithUnionAll()
    {
        using var context = OpenEngine();
        AssertRows(
            Read(context, "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5) SELECT SUM(i), COUNT(*) FROM n"),
            "15|5");
        AssertMatchesSqlite([], "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5) SELECT i FROM n", ordered: false);
    }

    [TestMethod]
    public void RecursiveWith_WalksAHierarchy()
    {
        var query =
            "WITH RECURSIVE chain(id, depth) AS ("
            + " SELECT id, 0 FROM emp WHERE boss IS NULL"
            + " UNION ALL"
            + " SELECT e.id, c.depth + 1 FROM emp e JOIN chain c ON e.boss = c.id"
            + ") SELECT id, depth FROM chain ORDER BY id";
        AssertMatchesSqlite(Staff, query, ordered: true);
        using var context = OpenEngine();
        foreach (var statement in Staff)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, query), "1|0", "2|1", "3|1", "4|2", "5|3");
    }

    [TestMethod]
    public void RecursiveWith_WithUnion_StopsWhenNoNewRowIsProduced()
    {
        // The step maps 1 -> 2 -> 3 -> 1 again. UNION drops the repeated 1, so the expression ends.
        using var context = OpenEngine();
        AssertRowsUnordered(
            Read(context, "WITH RECURSIVE r(x) AS (SELECT 1 UNION SELECT x % 3 + 1 FROM r) SELECT x FROM r"),
            "1", "2", "3");
        AssertMatchesSqlite([], "WITH RECURSIVE r(x) AS (SELECT 1 UNION SELECT x % 3 + 1 FROM r) SELECT x FROM r");
    }

    [TestMethod]
    public void RecursiveKeyword_OnANonRecursiveExpression_RunsAsAPlainWith()
    {
        AssertMatchesSqlite(Staff, "WITH RECURSIVE c AS (SELECT a FROM t) SELECT a FROM c WHERE a > 1");
    }

    [TestMethod]
    public void RecursiveWith_OfTwoNames_BindsEachOneSeparately()
    {
        using var context = OpenEngine();
        AssertRows(
            Read(context,
                "WITH RECURSIVE a(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM a WHERE x < 3),"
                + " b(y) AS (SELECT x * 100 FROM a) SELECT y FROM b ORDER BY y"),
            "100", "200", "300");
    }

}
