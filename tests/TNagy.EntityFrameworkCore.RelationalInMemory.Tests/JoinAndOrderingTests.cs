using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>RIGHT and FULL joins, USING and NATURAL joins, ORDER BY positions and NULLS FIRST or LAST, and LIMIT.</summary>
[TestClass]
public class JoinAndOrderingTests : SqlFeatureTestBase
{
    private static readonly string[] Pairs =
    [
        "CREATE TABLE l (id INTEGER, name TEXT)",
        "CREATE TABLE r (id INTEGER, v TEXT)",
        "INSERT INTO l (id, name) VALUES (1, 'a'), (2, 'b')",
        "INSERT INTO r (id, v) VALUES (2, 'x'), (3, 'y')",
    ];

    private static readonly string[] Scores =
    [
        "CREATE TABLE s (id INTEGER, score INTEGER)",
        "INSERT INTO s (id, score) VALUES (1, 30), (2, NULL), (3, 10), (4, NULL), (5, 20)",
    ];

    [TestMethod]
    public void RightJoin_KeepsEveryRowOfTheRightSide()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        AssertRowsUnordered(
            Read(context, "SELECT l.name, r.v FROM l RIGHT JOIN r ON l.id = r.id"),
            "b|x", "NULL|y");
        AssertMatchesSqlite(Pairs, "SELECT l.name, r.v FROM l RIGHT OUTER JOIN r ON l.id = r.id");
    }

    [TestMethod]
    public void FullJoin_KeepsUnmatchedRowsOfBothSides()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        AssertRowsUnordered(
            Read(context, "SELECT l.name, r.v FROM l FULL OUTER JOIN r ON l.id = r.id"),
            "a|NULL", "b|x", "NULL|y");
        AssertMatchesSqlite(Pairs, "SELECT l.name, r.v FROM l FULL OUTER JOIN r ON l.id = r.id");
    }

    [TestMethod]
    public void FullJoin_WithoutTheOuterKeyword_IsAccepted()
    {
        AssertMatchesSqlite(Pairs, "SELECT l.name, r.v FROM l FULL JOIN r ON l.id = r.id");
    }

    [TestMethod]
    public void UsingJoin_ListsTheSharedColumnOnce_InStar()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT * FROM l JOIN r USING (id)";
        using var reader = command.ExecuteReader();
        Assert.AreEqual(3, reader.FieldCount);
        Assert.AreEqual("id", reader.GetName(0));
        Assert.AreEqual("name", reader.GetName(1));
        Assert.AreEqual("v", reader.GetName(2));
        Assert.IsTrue(reader.Read());
        Assert.AreEqual(2L, Convert.ToInt64(reader.GetValue(0)));
        Assert.AreEqual("b", reader.GetString(1));
        Assert.AreEqual("x", reader.GetString(2));
    }

    [TestMethod]
    public void UsingJoin_AllowsQualifiedAndUnqualifiedReferences()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT id, r.id, name, v FROM l JOIN r USING (id)"), "2|2|b|x");
        AssertRows(Read(context, "SELECT r.id FROM l JOIN r USING (id)"), "2");
    }

    [TestMethod]
    public void UsingJoin_MatchesSqlite()
    {
        AssertMatchesSqlite(Pairs, "SELECT * FROM l JOIN r USING (id)");
        AssertMatchesSqlite(Pairs, "SELECT * FROM l LEFT JOIN r USING (id)");
    }

    [TestMethod]
    public void FullUsingJoin_CoalescesTheSharedColumn()
    {
        // The shared id of an unmatched right row is taken from the right side, as COALESCE would.
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        AssertRowsUnordered(Read(context, "SELECT id FROM l FULL JOIN r USING (id)"), "1", "2", "3");
        AssertMatchesSqlite(Pairs, "SELECT name, v FROM l FULL JOIN r USING (id)");
    }

    [TestMethod]
    public void NaturalJoin_JoinsOnEveryCommonColumn()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT * FROM l NATURAL JOIN r"), "2|b|x");
        AssertMatchesSqlite(Pairs, "SELECT name, v FROM l NATURAL JOIN r");
    }

    [TestMethod]
    public void NaturalJoin_WithNoCommonColumn_IsACrossJoin()
    {
        var setup = new[]
        {
            "CREATE TABLE p (x INTEGER)", "CREATE TABLE q (y INTEGER)",
            "INSERT INTO p (x) VALUES (1), (2)", "INSERT INTO q (y) VALUES (7), (8)",
        };
        AssertMatchesSqlite(setup, "SELECT x, y FROM p NATURAL JOIN q");
    }

    [TestMethod]
    public void NaturalRightJoin_KeepsTheUnmatchedRightRow()
    {
        AssertMatchesSqlite(Pairs, "SELECT name, v FROM l NATURAL RIGHT JOIN r");
    }

    [TestMethod]
    public void UsingWithAMissingColumn_IsAnError()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        var error = ExpectEngineError(context, "SELECT * FROM l JOIN r USING (name)");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, error.Code);
    }

    [TestMethod]
    public void OrderByPosition_SortsByTheSelectedColumn()
    {
        using var context = OpenEngine();
        foreach (var statement in Scores)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT id, score FROM s WHERE score IS NOT NULL ORDER BY 2 DESC"), "1|30", "5|20", "3|10");
        AssertMatchesSqlite(Scores, "SELECT id, score FROM s ORDER BY 2, id", ordered: true);
    }

    [TestMethod]
    public void OrderByPosition_OutOfRange_IsAnError()
    {
        using var context = OpenEngine();
        foreach (var statement in Scores)
        {
            Exec(context, statement);
        }

        var error = ExpectEngineError(context, "SELECT id FROM s ORDER BY 2");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void OrderBy_DefaultNullPlacement_FollowsTheDialect()
    {
        // SQLite puts NULL first in an ascending sort and last in a descending one.
        AssertMatchesSqlite(Scores, "SELECT id FROM s ORDER BY score, id", ordered: true);
        AssertMatchesSqlite(Scores, "SELECT id FROM s ORDER BY score DESC, id", ordered: true);
    }

    [TestMethod]
    public void OrderBy_NullsLast_PutsNullAfterTheValues()
    {
        using var context = OpenEngine();
        foreach (var statement in Scores)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT id FROM s ORDER BY score ASC NULLS LAST, id"), "3", "5", "1", "2", "4");
        AssertRows(Read(context, "SELECT id FROM s ORDER BY score DESC NULLS LAST, id"), "1", "5", "3", "2", "4");
    }

    [TestMethod]
    public void OrderBy_NullsFirst_PutsNullBeforeTheValues()
    {
        using var context = OpenEngine();
        foreach (var statement in Scores)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "SELECT id FROM s ORDER BY score DESC NULLS FIRST, id"), "2", "4", "1", "5", "3");
        AssertRows(Read(context, "SELECT id FROM s ORDER BY score ASC NULLS FIRST, id"), "2", "4", "3", "5", "1");
    }

    [TestMethod]
    public void Limit_NegativeMeansNoLimit_AsInSqlite()
    {
        AssertMatchesSqlite(Scores, "SELECT id FROM s ORDER BY id LIMIT -1", ordered: true);
        using var context = OpenEngine();
        foreach (var statement in Scores)
        {
            Exec(context, statement);
        }

        Assert.AreEqual(5, Read(context, "SELECT id FROM s LIMIT -1").Count);
    }

    [TestMethod]
    public void Offset_NegativeSkipsNothing()
    {
        using var context = OpenEngine();
        foreach (var statement in Scores)
        {
            Exec(context, statement);
        }

        Assert.AreEqual(5, Read(context, "SELECT id FROM s ORDER BY id LIMIT 10 OFFSET -3").Count);
    }

    [TestMethod]
    public void JoinKeywords_AreNotReadAsTableAliases()
    {
        // FULL, NATURAL and USING end a table reference, so they are not read as the alias of the table before them.
        AssertMatchesSqlite(Pairs, "SELECT COUNT(*) FROM l FULL JOIN r ON l.id = r.id");
        AssertMatchesSqlite(Pairs, "SELECT COUNT(*) FROM l NATURAL JOIN r");
    }
}
