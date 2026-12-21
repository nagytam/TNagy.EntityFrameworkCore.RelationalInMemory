using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>UNION, INTERSECT and EXCEPT, with and without ALL, and their ORDER BY, LIMIT and column rules.</summary>
[TestClass]
public class SetOperationTests : SqlFeatureTestBase
{
    private static readonly string[] Numbers =
    [
        "CREATE TABLE t (a INTEGER)",
        "CREATE TABLE u (a INTEGER)",
        "INSERT INTO t (a) VALUES (1), (1), (2), (3)",
        "INSERT INTO u (a) VALUES (1), (2), (2)",
    ];

    [TestMethod]
    public void Union_RemovesDuplicateRows()
    {
        using var context = OpenEngine();
        AssertRowsUnordered(Read(context, "SELECT 1 UNION SELECT 1 UNION SELECT 2"), "1", "2");
    }

    [TestMethod]
    public void UnionAll_KeepsDuplicateRows()
    {
        using var context = OpenEngine();
        AssertRowsUnordered(Read(context, "SELECT 1 UNION ALL SELECT 1 UNION ALL SELECT 2"), "1", "1", "2");
    }

    [TestMethod]
    public void Union_TreatsNullsAsEqualRows()
    {
        using var context = OpenEngine();
        AssertRows(Read(context, "SELECT NULL UNION SELECT NULL"), "NULL");
    }

    [TestMethod]
    public void Union_OfTables_MatchesSqlite()
    {
        AssertMatchesSqlite(Numbers, "SELECT a FROM t UNION SELECT a FROM u");
        AssertMatchesSqlite(Numbers, "SELECT a FROM t UNION ALL SELECT a FROM u");
    }

    [TestMethod]
    public void Intersect_ReturnsDistinctRowsInBothOperands()
    {
        AssertMatchesSqlite(Numbers, "SELECT a FROM t INTERSECT SELECT a FROM u");
        using var context = OpenEngine();
        foreach (var statement in Numbers)
        {
            Exec(context, statement);
        }

        AssertRowsUnordered(Read(context, "SELECT a FROM t INTERSECT SELECT a FROM u"), "1", "2");
    }

    [TestMethod]
    public void IntersectAll_KeepsRowsAsOftenAsBothSidesHoldThem()
    {
        // t holds 1 twice and u once, so one 1 survives; 2 is held once by t and twice by u, so one 2 survives.
        // SQLite has no INTERSECT ALL, so the expected rows are written out rather than compared with it.
        using var context = OpenEngine();
        foreach (var statement in Numbers)
        {
            Exec(context, statement);
        }

        AssertRowsUnordered(Read(context, "SELECT a FROM t INTERSECT ALL SELECT a FROM u"), "1", "2");
    }

    [TestMethod]
    public void Except_RemovesRowsOfTheRightOperand()
    {
        AssertMatchesSqlite(Numbers, "SELECT a FROM t EXCEPT SELECT a FROM u");
        using var context = OpenEngine();
        foreach (var statement in Numbers)
        {
            Exec(context, statement);
        }

        AssertRowsUnordered(Read(context, "SELECT a FROM t EXCEPT SELECT a FROM u"), "3");
    }

    [TestMethod]
    public void ExceptAll_CancelsOneCopyPerRightRow()
    {
        // t has 1,1,2,3 and u has 1,2,2: each right row cancels one left copy, leaving one 1 and one 3.
        // SQLite has no EXCEPT ALL, so the expected rows are written out rather than compared with it.
        using var context = OpenEngine();
        foreach (var statement in Numbers)
        {
            Exec(context, statement);
        }

        AssertRowsUnordered(Read(context, "SELECT a FROM t EXCEPT ALL SELECT a FROM u"), "1", "3");
    }

    [TestMethod]
    public void SetOperations_AssociateToTheLeft()
    {
        // Read left to right, (1 UNION ALL 2) EXCEPT 2 is {1}. Read right to left, 1 UNION ALL (2 EXCEPT 2) would be {1, 1}.
        AssertMatchesSqlite([], "SELECT 1 UNION ALL SELECT 2 EXCEPT SELECT 2");
        using var context = OpenEngine();
        AssertRows(Read(context, "SELECT 1 UNION ALL SELECT 2 EXCEPT SELECT 2"), "1");
    }

    [TestMethod]
    public void ParenthesisedOperand_OverridesTheOrder()
    {
        using var context = OpenEngine();
        AssertRows(Read(context, "(SELECT 1 UNION SELECT 2) INTERSECT SELECT 2"), "2");
    }

    [TestMethod]
    public void OrderBy_AndLimit_ApplyToTheWholeResult()
    {
        using var context = OpenEngine();
        foreach (var statement in Numbers)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT a FROM t UNION SELECT a FROM u ORDER BY a DESC LIMIT 2"), "3", "2");
        AssertMatchesSqlite(Numbers, "SELECT a FROM t UNION SELECT a FROM u ORDER BY a DESC LIMIT 2", ordered: true);
    }

    [TestMethod]
    public void OrderBy_ByPosition_OnACompoundQuery()
    {
        using var context = OpenEngine();
        foreach (var statement in Numbers)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT a FROM t UNION SELECT a + 10 FROM u ORDER BY 1 DESC"), "12", "11", "3", "2", "1");
    }

    [TestMethod]
    public void OrderBy_OnACompoundQuery_NamesAResultColumn()
    {
        using var context = OpenEngine();
        foreach (var statement in Numbers)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT a AS v FROM t UNION ALL SELECT a FROM u ORDER BY v"), "1", "1", "1", "2", "2", "2", "3");
        var error = ExpectEngineError(context, "SELECT a FROM t UNION SELECT a FROM u ORDER BY missing");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, error.Code);
    }

    [TestMethod]
    public void OrderBy_PositionOutOfRange_IsAnError()
    {
        using var context = OpenEngine();
        var error = ExpectEngineError(context, "SELECT 1 UNION SELECT 2 ORDER BY 3");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void UnionOfDifferentColumnCounts_IsAnError()
    {
        using var context = OpenEngine();
        var error = ExpectEngineError(context, "SELECT 1, 2 UNION SELECT 1");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void Result_TakesItsColumnNamesFromTheFirstSelect()
    {
        using var context = OpenEngine();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT 1 AS first UNION ALL SELECT 2 AS second";
        using var reader = command.ExecuteReader();
        Assert.AreEqual("first", reader.GetName(0));
    }

    [TestMethod]
    public void SetOperation_InsideSubqueries_AndInSet()
    {
        var setup = Numbers.Concat(["CREATE TABLE v (name TEXT)", "INSERT INTO v (name) VALUES ('x')"]).ToArray();
        AssertMatchesSqlite(setup, "SELECT a FROM t WHERE a IN (SELECT a FROM u UNION SELECT 3)");
        AssertMatchesSqlite(setup, "SELECT name FROM v WHERE EXISTS (SELECT 1 FROM t INTERSECT SELECT 1)");
    }

    [TestMethod]
    public void SetOperation_OfDerivedTables()
    {
        AssertMatchesSqlite(Numbers, "SELECT x.a FROM (SELECT a FROM t EXCEPT SELECT a FROM u) AS x");
    }

    [TestMethod]
    public void IntersectAndExcept_AreNotAliases()
    {
        // INTERSECT and EXCEPT end a select item, so they are not read as an alias of it.
        AssertMatchesSqlite([], "SELECT 1 INTERSECT SELECT 1");
        AssertMatchesSqlite([], "SELECT 1 EXCEPT SELECT 2");
    }
}
