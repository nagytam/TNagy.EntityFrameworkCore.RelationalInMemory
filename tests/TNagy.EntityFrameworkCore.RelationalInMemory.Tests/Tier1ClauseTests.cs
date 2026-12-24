using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Query and write clauses added in tier 1: FETCH ... WITH TIES, DISTINCT ON, ROLLUP, CUBE, GROUPING SETS with GROUPING(),
/// FOR UPDATE and NOWAIT, LATERAL and CROSS/OUTER APPLY, and MERGE with NOT MATCHED BY SOURCE and RETURNING.
/// </summary>
[TestClass]
public class Tier1ClauseTests : SqlFeatureTestBase
{
    private static readonly string[] Sales =
    [
        "CREATE TABLE sale (id INTEGER PRIMARY KEY, grp TEXT, sub INTEGER, v INTEGER)",
        "INSERT INTO sale (id, grp, sub, v) VALUES (1, 'a', 1, 10), (2, 'a', 1, 20), (3, 'a', 2, 5), (4, 'b', 1, 7), (5, 'b', 2, 9)",
    ];

    private static void Setup(DbContext context, string[] statements)
    {
        foreach (var statement in statements)
        {
            Exec(context, statement);
        }
    }

    [TestMethod]
    public void FetchWithTies_KeepsRowsThatTieTheLastOne()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE t (val INTEGER)",
            "INSERT INTO t (val) VALUES (1), (2), (2), (3)",
        ]);
        AssertRows(Read(context, "SELECT val FROM t ORDER BY val FETCH FIRST 2 ROWS WITH TIES"), "1", "2", "2");
    }

    [TestMethod]
    public void FetchWithoutTies_StopsAtTheLimit()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE t (val INTEGER)",
            "INSERT INTO t (val) VALUES (1), (2), (2), (3)",
        ]);
        AssertRows(Read(context, "SELECT val FROM t ORDER BY val FETCH FIRST 2 ROWS ONLY"), "1", "2");
    }

    [TestMethod]
    public void DistinctOn_KeepsTheFirstRowOfEachGroup()
    {
        using var context = OpenEngine();
        Setup(context, Sales);
        AssertRows(
            Read(context, "SELECT DISTINCT ON (grp) grp, v FROM sale ORDER BY grp, v DESC"),
            "a|20",
            "b|9");
    }

    [TestMethod]
    public void Rollup_AddsSubtotalsAndTheGrandTotal()
    {
        using var context = OpenEngine();
        Setup(context, Sales);
        AssertRowsUnordered(
            Read(context, "SELECT grp, sub, SUM(v) FROM sale GROUP BY ROLLUP (grp, sub)"),
            "a|1|30",
            "a|2|5",
            "a|NULL|35",
            "b|1|7",
            "b|2|9",
            "b|NULL|16",
            "NULL|NULL|51");
    }

    [TestMethod]
    public void Cube_GroupsByEverySubset()
    {
        using var context = OpenEngine();
        Setup(context, Sales);
        // Four sets: (grp, sub), (grp), (sub) and (). Two grp values and two sub values give 4 + 2 + 2 + 1 rows.
        var rows = Read(context, "SELECT grp, sub, SUM(v) FROM sale GROUP BY CUBE (grp, sub)");
        Assert.AreEqual(4 + 2 + 2 + 1, rows.Count);
        AssertRowsUnordered(
            Read(context, "SELECT NULL, sub, SUM(v) FROM sale GROUP BY CUBE (grp, sub) HAVING GROUPING(grp) = 1 AND GROUPING(sub) = 0"),
            "NULL|1|37",
            "NULL|2|14");
    }

    [TestMethod]
    public void GroupingSets_WithTheEmptySet_GivesTheGrandTotal()
    {
        using var context = OpenEngine();
        Setup(context, Sales);
        AssertRowsUnordered(
            Read(context, "SELECT grp, SUM(v) FROM sale GROUP BY GROUPING SETS ((grp), ())"),
            "a|35",
            "b|16",
            "NULL|51");
    }

    [TestMethod]
    public void Grouping_ReportsWhichColumnIsRolledUp()
    {
        using var context = OpenEngine();
        Setup(context, Sales);
        AssertRowsUnordered(
            Read(context, "SELECT grp, sub, GROUPING(grp, sub), COUNT(*) FROM sale GROUP BY ROLLUP (grp, sub)"),
            "a|1|0|2",
            "a|2|0|1",
            "a|NULL|1|3",
            "b|1|0|1",
            "b|2|0|1",
            "b|NULL|1|2",
            "NULL|NULL|3|5");
    }

    [TestMethod]
    public void ForUpdate_InATransaction_BlocksAnotherWriterWithNowait()
    {
        using var first = OpenEngine();
        Setup(first, Sales);
        Exec(first, "BEGIN");
        Read(first, "SELECT id FROM sale WHERE id = 1 FOR UPDATE");

        using var second = OpenEngine(DatabaseName);
        Exec(second, "BEGIN");
        var error = ExpectEngineError(second, "SELECT id FROM sale WHERE id = 1 FOR UPDATE NOWAIT");
        Assert.AreEqual(RelationalInMemoryErrorCode.LockTimeout, error.Code);
        Exec(second, "ROLLBACK");

        Exec(first, "COMMIT");
    }

    [TestMethod]
    public void ForUpdate_OutsideATransaction_TakesNoLock()
    {
        using var first = OpenEngine();
        Setup(first, Sales);
        using var second = OpenEngine(DatabaseName);
        // Not in a transaction, so the locking read releases its lock at once and the second writer is not blocked.
        Read(first, "SELECT id FROM sale FOR UPDATE NOWAIT");
        Exec(second, "BEGIN");
        Exec(second, "UPDATE sale SET v = v + 1 WHERE id = 1");
        Exec(second, "COMMIT");
    }

    [TestMethod]
    public void ForUpdate_SkipLocked_ReadsEveryRowWhenNoOtherWriterHoldsTheLock()
    {
        using var context = OpenEngine();
        Setup(context, Sales);
        Exec(context, "BEGIN");
        Assert.IsNotEmpty(Read(context, "SELECT id FROM sale FOR UPDATE SKIP LOCKED"));
        using var second = OpenEngine(DatabaseName);
        var error = ExpectEngineError(second, "SELECT id FROM sale FOR UPDATE SKIP LOCKED");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
        Exec(context, "ROLLBACK");
    }

    [TestMethod]
    public void CrossApply_JoinsALateralSubquery()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE dept (id INTEGER PRIMARY KEY, name TEXT)",
            "CREATE TABLE emp (id INTEGER PRIMARY KEY, dept_id INTEGER, salary INTEGER)",
            "INSERT INTO dept (id, name) VALUES (1, 'eng'), (2, 'ops'), (3, 'empty')",
            "INSERT INTO emp (id, dept_id, salary) VALUES (1, 1, 100), (2, 1, 150), (3, 2, 90)",
        ]);
        AssertRows(
            Read(context, "SELECT d.name, x.top FROM dept d CROSS APPLY (SELECT MAX(e.salary) AS top FROM emp e WHERE e.dept_id = d.id) x ORDER BY d.name"),
            "empty|NULL",
            "eng|150",
            "ops|90");
    }

    [TestMethod]
    public void OuterApply_KeepsTheRowWithoutResults()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE dept (id INTEGER PRIMARY KEY, name TEXT)",
            "CREATE TABLE emp (id INTEGER PRIMARY KEY, dept_id INTEGER, salary INTEGER)",
            "INSERT INTO dept (id, name) VALUES (1, 'eng'), (3, 'empty')",
            "INSERT INTO emp (id, dept_id, salary) VALUES (1, 1, 100)",
        ]);
        AssertRows(
            Read(context, "SELECT d.name, x.salary FROM dept d OUTER APPLY (SELECT e.salary FROM emp e WHERE e.dept_id = d.id) x ORDER BY d.name"),
            "empty|NULL",
            "eng|100");
    }

    [TestMethod]
    public void LeftJoinLateral_WithOn_KeepsUnmatchedRows()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE dept (id INTEGER PRIMARY KEY, name TEXT)",
            "CREATE TABLE emp (id INTEGER PRIMARY KEY, dept_id INTEGER, salary INTEGER)",
            "INSERT INTO dept (id, name) VALUES (1, 'eng'), (3, 'empty')",
            "INSERT INTO emp (id, dept_id, salary) VALUES (1, 1, 100), (2, 1, 40)",
        ]);
        AssertRowsUnordered(
            Read(context, "SELECT d.name, x.salary FROM dept d LEFT JOIN LATERAL (SELECT e.salary FROM emp e WHERE e.dept_id = d.id) x ON TRUE"),
            "eng|100",
            "eng|40",
            "empty|NULL");
    }

    [TestMethod]
    public void Merge_NotMatchedBySource_DeletesTargetRowsWithoutSource()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE target (id INTEGER PRIMARY KEY, v INTEGER)",
            "CREATE TABLE source (id INTEGER PRIMARY KEY, v INTEGER)",
            "INSERT INTO target (id, v) VALUES (1, 1), (2, 2), (3, 3)",
            "INSERT INTO source (id, v) VALUES (2, 20), (4, 40)",
        ]);
        Exec(context, """
            MERGE INTO target t USING source s ON t.id = s.id
            WHEN MATCHED THEN UPDATE SET v = s.v
            WHEN NOT MATCHED THEN INSERT (id, v) VALUES (s.id, s.v)
            WHEN NOT MATCHED BY SOURCE THEN DELETE
            """);
        AssertRows(Read(context, "SELECT id, v FROM target ORDER BY id"), "2|20", "4|40");
    }

    [TestMethod]
    public void Merge_NotMatchedBySource_CanUpdate()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE target (id INTEGER PRIMARY KEY, v INTEGER)",
            "CREATE TABLE source (id INTEGER PRIMARY KEY, v INTEGER)",
            "INSERT INTO target (id, v) VALUES (1, 1), (2, 2)",
            "INSERT INTO source (id, v) VALUES (2, 20)",
        ]);
        Exec(context, """
            MERGE INTO target t USING source s ON t.id = s.id
            WHEN MATCHED THEN UPDATE SET v = s.v
            WHEN NOT MATCHED BY SOURCE THEN UPDATE SET v = 0
            """);
        AssertRows(Read(context, "SELECT id, v FROM target ORDER BY id"), "1|0", "2|20");
    }

    [TestMethod]
    public void Merge_Returning_ReturnsTheWrittenRows()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE target (id INTEGER PRIMARY KEY, v INTEGER)",
            "CREATE TABLE source (id INTEGER PRIMARY KEY, v INTEGER)",
            "INSERT INTO target (id, v) VALUES (1, 1)",
            "INSERT INTO source (id, v) VALUES (1, 10), (2, 20)",
        ]);
        AssertRowsUnordered(
            Read(context, """
                MERGE INTO target t USING source s ON t.id = s.id
                WHEN MATCHED THEN UPDATE SET v = s.v
                WHEN NOT MATCHED THEN INSERT (id, v) VALUES (s.id, s.v)
                RETURNING id, v
                """),
            "1|10",
            "2|20");
    }

    [TestMethod]
    public void JsonTable_ReadsOneRowPerArrayElement()
    {
        using var context = OpenEngine();
        AssertRows(
            Read(context, "SELECT j.id, j.name FROM JSON_TABLE('[{\"id\":2,\"name\":\"b\"},{\"id\":1,\"name\":\"a\"}]', '$' COLUMNS (id INTEGER, name TEXT)) AS j ORDER BY j.id"),
            "1|a",
            "2|b");
    }

    [TestMethod]
    public void JsonTable_ReadsAColumnPath()
    {
        using var context = OpenEngine();
        AssertRows(
            Read(context, "SELECT j.v FROM JSON_TABLE('{\"items\":[{\"q\":{\"n\":7}}]}', '$.items' COLUMNS (v INTEGER PATH '$.q.n')) AS j"),
            "7");
    }

    [TestMethod]
    public void JsonTable_ReadsTheDocumentOfEachLeftRow()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE docs (id INTEGER PRIMARY KEY, body TEXT)",
            "INSERT INTO docs (id, body) VALUES (1, '[{\"x\":\"p\"},{\"x\":\"q\"}]'), (2, '[{\"x\":\"r\"}]')",
        ]);
        AssertRowsUnordered(
            Read(context, "SELECT d.id, j.x FROM docs d CROSS JOIN JSON_TABLE(d.body, '$' COLUMNS (x TEXT)) AS j"),
            "1|p",
            "1|q",
            "2|r");
    }
}
