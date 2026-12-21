using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>INSERT OR REPLACE, UPDATE ... FROM, DELETE ... USING, ON DUPLICATE KEY UPDATE, MERGE and WITH before a write.</summary>
[TestClass]
public class WriteStatementTests : SqlFeatureTestBase
{
    private static readonly string[] Items =
    [
        "CREATE TABLE item (sku TEXT PRIMARY KEY, qty INTEGER, code TEXT UNIQUE)",
        "INSERT INTO item (sku, qty, code) VALUES ('a', 1, 'X1')",
        "INSERT INTO item (sku, qty, code) VALUES ('b', 2, 'X2')",
    ];

    private static readonly string[] Pairs =
    [
        "CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER)",
        "CREATE TABLE u (id INTEGER PRIMARY KEY, a INTEGER)",
        "INSERT INTO t (id, a) VALUES (1, 10)",
        "INSERT INTO t (id, a) VALUES (2, 20)",
        "INSERT INTO t (id, a) VALUES (3, 30)",
        "INSERT INTO u (id, a) VALUES (1, 100)",
        "INSERT INTO u (id, a) VALUES (2, 200)",
    ];

    [TestMethod]
    public void InsertOrReplace_ReplacesTheRowWithTheSameKey()
    {
        using var context = OpenEngine();
        foreach (var statement in Items)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT OR REPLACE INTO item (sku, qty, code) VALUES ('a', 9, 'Z9')");
        AssertRows(Read(context, "SELECT sku, qty, code FROM item ORDER BY sku"), "a|9|Z9", "b|2|X2");
    }

    [TestMethod]
    public void Replace_DeletesARowThatHoldsAnyUniqueKeyOfTheNewRow()
    {
        // 'X2' is b's unique code, so REPLACE removes b even though the primary key differs.
        using var context = OpenEngine();
        foreach (var statement in Items)
        {
            Exec(context, statement);
        }

        Exec(context, "REPLACE INTO item (sku, qty, code) VALUES ('c', 3, 'X2')");
        AssertRows(Read(context, "SELECT sku, qty, code FROM item ORDER BY sku"), "a|1|X1", "c|3|X2");
    }

    [TestMethod]
    public void InsertOrReplace_WithoutConflict_InsertsTheRow()
    {
        using var context = OpenEngine();
        foreach (var statement in Items)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT OR REPLACE INTO item (sku, qty, code) VALUES ('d', 4, 'X4')");
        AssertRows(Read(context, "SELECT sku FROM item ORDER BY sku"), "a", "b", "d");
    }

    [TestMethod]
    public void InsertOrReplace_ANotNullViolation_IsStillAnError()
    {
        // REPLACE does not fill a NOT NULL column with a default; the write fails and nothing is deleted.
        using var context = OpenEngine();
        Exec(context, "CREATE TABLE n (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        Exec(context, "INSERT INTO n (id, name) VALUES (1, 'kept')");

        var error = ExpectEngineError(context, "INSERT OR REPLACE INTO n (id, name) VALUES (1, NULL)");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, error.Code);
        AssertRows(Read(context, "SELECT name FROM n"), "kept");
    }

    [TestMethod]
    public void UpdateFrom_SetsEachRowFromTheMatchingSourceRow()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "UPDATE t SET a = u.a FROM u WHERE t.id = u.id");
        AssertRows(Read(context, "SELECT id, a FROM t ORDER BY id"), "1|100", "2|200", "3|30");
    }

    [TestMethod]
    public void UpdateFrom_CanUseBothSidesInTheSetExpression()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "UPDATE t SET a = t.a + u.a FROM u WHERE u.id = t.id");
        AssertRows(Read(context, "SELECT id, a FROM t ORDER BY id"), "1|110", "2|220", "3|30");
    }

    [TestMethod]
    public void UpdateFrom_WithAliases_AndReturning()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        AssertRows(
            Read(context, "UPDATE t AS x SET a = v.a FROM u AS v WHERE x.id = v.id RETURNING x.id, x.a"),
            "1|100", "2|200");
    }

    [TestMethod]
    public void UpdateFrom_WithJoin_UsesTheJoinedTables()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "CREATE TABLE k (id INTEGER PRIMARY KEY, factor INTEGER)");
        Exec(context, "INSERT INTO k (id, factor) VALUES (1, 2)");
        Exec(context, "UPDATE t SET a = u.a * k.factor FROM u JOIN k ON k.id = u.id WHERE t.id = u.id");
        AssertRows(Read(context, "SELECT id, a FROM t ORDER BY id"), "1|200", "2|20", "3|30");
    }

    [TestMethod]
    public void DeleteUsing_RemovesTheRowsThatMatchTheUsingTable()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "DELETE FROM t USING u WHERE t.id = u.id");
        AssertRows(Read(context, "SELECT id FROM t ORDER BY id"), "3");
    }

    [TestMethod]
    public void DeleteUsing_KeepsARowThatMatchesNothing()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "DELETE FROM t AS x USING u AS v WHERE x.id = v.id AND v.a > 150");
        AssertRows(Read(context, "SELECT id FROM t ORDER BY id"), "1", "3");
    }

    [TestMethod]
    public void DeleteUsing_ReturningGivesTheDeletedRows()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        AssertRows(Read(context, "DELETE FROM t USING u WHERE t.id = u.id RETURNING t.id, t.a"), "1|10", "2|20");
    }

    [TestMethod]
    public void OnDuplicateKeyUpdate_UpdatesTheExistingRow_AndInsertsTheRest()
    {
        using var context = OpenEngine();
        foreach (var statement in Items)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('a', 5, 'Y5') ON DUPLICATE KEY UPDATE qty = qty + VALUES(qty)");
        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('c', 7, 'X7') ON DUPLICATE KEY UPDATE qty = VALUES(qty)");
        AssertRows(Read(context, "SELECT sku, qty, code FROM item ORDER BY sku"), "a|6|X1", "b|2|X2", "c|7|X7");
    }

    [TestMethod]
    public void OnDuplicateKeyUpdate_CanMatchAnyUniqueKey()
    {
        // The duplicate is found through the unique code, not the primary key.
        using var context = OpenEngine();
        foreach (var statement in Items)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('z', 4, 'X2') ON DUPLICATE KEY UPDATE qty = qty + VALUES(qty)");
        AssertRows(Read(context, "SELECT sku, qty FROM item ORDER BY sku"), "a|1", "b|6");
    }

    [TestMethod]
    public void Merge_UpdatesDeletesAndInserts()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "CREATE TABLE s (id INTEGER PRIMARY KEY, a INTEGER)");
        Exec(context, "INSERT INTO s (id, a) VALUES (2, 200)");
        Exec(context, "INSERT INTO s (id, a) VALUES (3, 300)");
        Exec(context, "INSERT INTO s (id, a) VALUES (4, 400)");

        Exec(
            context,
            "MERGE INTO t USING s ON t.id = s.id "
            + "WHEN MATCHED AND s.a > 250 THEN DELETE "
            + "WHEN MATCHED THEN UPDATE SET a = s.a "
            + "WHEN NOT MATCHED THEN INSERT (id, a) VALUES (s.id, s.a)");

        AssertRows(Read(context, "SELECT id, a FROM t ORDER BY id"), "1|10", "2|200", "4|400");
    }

    [TestMethod]
    public void Merge_WithOnlyNotMatched_InsertsTheMissingRows()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(
            context,
            "MERGE INTO t USING u ON t.id = u.id + 10 WHEN NOT MATCHED THEN INSERT VALUES (u.id + 10, u.a)");
        AssertRows(Read(context, "SELECT id, a FROM t ORDER BY id"), "1|10", "2|20", "3|30", "11|100", "12|200");
    }

    [TestMethod]
    public void Merge_MatchingOneTargetRowTwice_IsAnError()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "CREATE TABLE dup (id INTEGER, a INTEGER)");
        Exec(context, "INSERT INTO dup (id, a) VALUES (1, 1)");
        Exec(context, "INSERT INTO dup (id, a) VALUES (1, 2)");

        var error = ExpectEngineError(
            context,
            "MERGE INTO t USING dup ON t.id = dup.id WHEN MATCHED THEN UPDATE SET a = dup.a");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
        AssertRows(Read(context, "SELECT a FROM t WHERE id = 1"), "10");
    }

    [TestMethod]
    public void WithBeforeInsert_CanReadTheCommonTable()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "WITH c AS (SELECT 9 AS id, 90 AS a) INSERT INTO t (id, a) SELECT id, a FROM c");
        AssertRows(Read(context, "SELECT id, a FROM t WHERE id = 9"), "9|90");
    }

    [TestMethod]
    public void WithBeforeUpdate_CanReadTheCommonTable()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "WITH c AS (SELECT 2 AS id) UPDATE t SET a = 99 WHERE id IN (SELECT id FROM c)");
        AssertRows(Read(context, "SELECT id, a FROM t ORDER BY id"), "1|10", "2|99", "3|30");
    }

    [TestMethod]
    public void WithBeforeDelete_CanReadTheCommonTable()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "WITH c AS (SELECT 1 AS id) DELETE FROM t WHERE id IN (SELECT id FROM c)");
        AssertRows(Read(context, "SELECT id FROM t ORDER BY id"), "2", "3");
    }

    [TestMethod]
    public void WithRecursiveBeforeInsert_GeneratesTheRows()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE TABLE z (x INTEGER)");
        Exec(
            context,
            "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 3) INSERT INTO z (x) SELECT x FROM n");
        AssertRows(Read(context, "SELECT x FROM z ORDER BY x"), "1", "2", "3");
    }

    [TestMethod]
    public void WithBeforeWrite_DoesNotLeakTheCommonTableToLaterStatements()
    {
        using var context = OpenEngine();
        foreach (var statement in Pairs)
        {
            Exec(context, statement);
        }

        Exec(context, "WITH c AS (SELECT 1 AS id) DELETE FROM t WHERE id IN (SELECT id FROM c)");
        var error = ExpectEngineError(context, "SELECT id FROM c");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, error.Code);
    }
}
