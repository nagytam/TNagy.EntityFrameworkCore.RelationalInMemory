using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>INSERT ... SELECT, INSERT OR IGNORE, and ON CONFLICT DO NOTHING or DO UPDATE with excluded.</summary>
[TestClass]
public class UpsertAndInsertSelectTests : SqlFeatureTestBase
{
    private static readonly string[] Stock =
    [
        "CREATE TABLE item (sku TEXT PRIMARY KEY, qty INTEGER NOT NULL CHECK (qty >= 0), code TEXT UNIQUE)",
        "INSERT INTO item (sku, qty, code) VALUES ('a', 1, 'A1'), ('b', 2, 'B2')",
    ];

    private static readonly string[] Source =
    [
        "CREATE TABLE src (n INTEGER, label TEXT)",
        "INSERT INTO src (n, label) VALUES (1, 'one'), (2, 'two'), (3, 'three')",
    ];

    [TestMethod]
    public void InsertSelect_CopiesTheQueryRows()
    {
        var setup = Source.Concat(["CREATE TABLE dst (n INTEGER, label TEXT)"]).ToArray();
        using var context = OpenEngine();
        foreach (var statement in setup)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO dst (n, label) SELECT n, label FROM src WHERE n > 1");
        AssertRowsUnordered(Read(context, "SELECT n, label FROM dst"), "2|two", "3|three");
    }

    [TestMethod]
    public void InsertSelect_FromTheSameTable_ReadsTheRowsBeforeWritingThem()
    {
        using var context = OpenEngine();
        foreach (var statement in Source)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO src (n, label) SELECT n + 10, label FROM src");
        Assert.AreEqual(6L, Convert.ToInt64(Read(context, "SELECT COUNT(*) FROM src")[0][0]));
        AssertMatchesSqlite(
            [.. Source, "INSERT INTO src (n, label) SELECT n + 10, label FROM src"],
            "SELECT n FROM src ORDER BY n",
            ordered: true);
    }

    [TestMethod]
    public void InsertSelect_OfACompoundQuery_InsertsTheCombinedRows()
    {
        using var context = OpenEngine();
        foreach (var statement in Source)
        {
            Exec(context, statement);
        }

        Exec(context, "CREATE TABLE combined (n INTEGER, label TEXT)");
        Exec(context, "INSERT INTO combined (n, label) SELECT n, label FROM src WHERE n = 1 UNION ALL SELECT n * 10, 'ten' FROM src WHERE n = 2");
        AssertRowsUnordered(Read(context, "SELECT n, label FROM combined"), "1|one", "20|ten");
    }

    [TestMethod]
    public void InsertSelect_WithAColumnList_FillsTheNamedColumns()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "CREATE TABLE copy (sku TEXT, qty INTEGER, code TEXT)");
        Exec(context, "INSERT INTO copy (sku, code) SELECT sku, code FROM item");
        AssertRowsUnordered(Read(context, "SELECT sku, qty, code FROM copy"), "a|NULL|A1", "b|NULL|B2");
    }

    [TestMethod]
    public void InsertSelect_WithAWrongColumnCount_IsAnError()
    {
        using var context = OpenEngine();
        foreach (var statement in Source)
        {
            Exec(context, statement);
        }

        Exec(context, "CREATE TABLE two (x INTEGER, y TEXT)");
        var error = ExpectEngineError(context, "INSERT INTO two (x, y) SELECT n FROM src");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void InsertSelect_ReturningRows_IsSupported()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "CREATE TABLE archive (sku TEXT, qty INTEGER, code TEXT)");
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "INSERT INTO archive (sku, qty, code) SELECT sku, qty, code FROM item RETURNING sku";
        var rows = ReadAll(command);
        Assert.AreEqual(2, rows.Count);
    }

    [TestMethod]
    public void InsertOrIgnore_SkipsARowThatBreaksAUniqueKey()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT OR IGNORE INTO item (sku, qty, code) VALUES ('a', 9, 'Z9'), ('c', 3, 'C3')");
        AssertRowsUnordered(Read(context, "SELECT sku, qty FROM item"), "a|1", "b|2", "c|3");
    }

    [TestMethod]
    public void InsertOrIgnore_SkipsARowThatBreaksNotNullOrCheck_ButKeepsTheOthers()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT OR IGNORE INTO item (sku, qty, code) VALUES ('c', -1, 'C3'), ('d', 4, 'D4')");
        AssertRowsUnordered(Read(context, "SELECT sku FROM item"), "a", "b", "d");
    }

    [TestMethod]
    public void InsertOrIgnore_MatchesSqlite_ForRowCounts()
    {
        AssertMatchesSqlite(
            [.. Stock, "INSERT OR IGNORE INTO item (sku, qty, code) VALUES ('a', 9, 'Z9'), ('c', 3, 'C3')"],
            "SELECT sku, qty FROM item ORDER BY sku",
            ordered: true);
    }


    [TestMethod]
    public void OnConflictDoNothing_KeepsTheExistingRow()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('a', 9, 'Z9') ON CONFLICT (sku) DO NOTHING");
        AssertRowsUnordered(Read(context, "SELECT sku, qty, code FROM item"), "a|1|A1", "b|2|B2");
    }

    [TestMethod]
    public void OnConflictDoUpdate_SetsColumnsFromTheProposedRow()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('a', 5, 'A1') ON CONFLICT (sku) DO UPDATE SET qty = excluded.qty");
        AssertRowsUnordered(Read(context, "SELECT sku, qty, code FROM item"), "a|5|A1", "b|2|B2");
    }

    [TestMethod]
    public void OnConflictDoUpdate_CanAddToTheStoredValue()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        // An unqualified column is the stored row; excluded.qty is the proposed one.
        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('a', 5, 'A1') ON CONFLICT (sku) DO UPDATE SET qty = qty + excluded.qty");
        AssertRowsUnordered(Read(context, "SELECT sku, qty FROM item"), "a|6", "b|2");
    }

    [TestMethod]
    public void OnConflictDoUpdate_WhereFalse_LeavesTheRowAlone()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('a', 5, 'A1') ON CONFLICT (sku) DO UPDATE SET qty = excluded.qty WHERE excluded.qty < 0");
        AssertRowsUnordered(Read(context, "SELECT sku, qty FROM item"), "a|1", "b|2");
    }

    [TestMethod]
    public void OnConflictDoUpdate_OnAUniqueColumn_ConflictsOnThatColumn()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        // 'B2' is the code of row b; the conflict is found on the unique column, and the row keeps its key.
        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('z', 7, 'B2') ON CONFLICT (code) DO UPDATE SET qty = excluded.qty");
        AssertRowsUnordered(Read(context, "SELECT sku, qty FROM item"), "a|1", "b|7");
    }

    [TestMethod]
    public void OnConflictWithoutTarget_MatchesAnyUniqueKey()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('z', 7, 'B2') ON CONFLICT DO NOTHING");
        AssertRowsUnordered(Read(context, "SELECT sku, qty FROM item"), "a|1", "b|2");
    }

    [TestMethod]
    public void OnConflictDoUpdate_ReturningTheUpdatedRow()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "INSERT INTO item (sku, qty, code) VALUES ('a', 5, 'A1') ON CONFLICT (sku) DO UPDATE SET qty = excluded.qty RETURNING sku, qty";
        AssertRows(ReadAll(command), "a|5");
    }

    [TestMethod]
    public void OnConflictDoUpdate_ChecksTheTableConstraints()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        var error = ExpectEngineError(context, "INSERT INTO item (sku, qty, code) VALUES ('a', -4, 'A1') ON CONFLICT (sku) DO UPDATE SET qty = excluded.qty");
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, error.Code);
        AssertRowsUnordered(Read(context, "SELECT sku, qty FROM item"), "a|1", "b|2");
    }

    [TestMethod]
    public void OnConflictTarget_ThatIsNoUniqueKey_IsAnError()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        var error = ExpectEngineError(context, "INSERT INTO item (sku, qty, code) VALUES ('c', 3, 'C3') ON CONFLICT (qty) DO NOTHING");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void OnConflictDoNothing_ForAConflictOnAnotherKey_StillFails()
    {
        // The target names sku, so a duplicate code is not covered by it and fails as a unique violation.
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        var error = ExpectEngineError(context, "INSERT INTO item (sku, qty, code) VALUES ('c', 3, 'B2') ON CONFLICT (sku) DO NOTHING");
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, error.Code);
    }

    [TestMethod]
    public void OnConflictDoUpdate_InsertsARowWhenThereIsNoConflict()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO item (sku, qty, code) VALUES ('c', 3, 'C3') ON CONFLICT (sku) DO UPDATE SET qty = excluded.qty");
        AssertRowsUnordered(Read(context, "SELECT sku, qty FROM item"), "a|1", "b|2", "c|3");
    }

    [TestMethod]
    public void OnConflict_AfterAnInsertSelect_IsRead()
    {
        using var context = OpenEngine();
        foreach (var statement in Stock)
        {
            Exec(context, statement);
        }

        Exec(context, "INSERT INTO item (sku, qty, code) SELECT 'a', 8, 'X' ON CONFLICT (sku) DO UPDATE SET qty = excluded.qty");
        AssertRowsUnordered(Read(context, "SELECT sku, qty FROM item"), "a|8", "b|2");
    }

    [TestMethod]
    public void OnConflict_MatchesSqlite_ForTheUpdatedValues()
    {
        AssertMatchesSqlite(
            [.. Stock, "INSERT INTO item (sku, qty, code) VALUES ('a', 5, 'A1') ON CONFLICT (sku) DO UPDATE SET qty = excluded.qty + item.qty"],
            "SELECT sku, qty FROM item ORDER BY sku",
            ordered: true);
    }
}
