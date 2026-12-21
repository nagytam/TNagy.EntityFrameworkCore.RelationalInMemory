using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Tier 3 features that fit an in-memory engine: system-versioned temporal tables (history, FOR SYSTEM_TIME) and the
/// SQL Server fuzzy string functions.
/// </summary>
[TestClass]
public class Tier3FeatureTests : SqlFeatureTestBase
{
    private const string EmployeeTable =
        "CREATE TABLE emp (id INTEGER PRIMARY KEY, salary INTEGER, " +
        "valid_from TEXT GENERATED ALWAYS AS ROW START, valid_to TEXT GENERATED ALWAYS AS ROW END, " +
        "PERIOD FOR SYSTEM_TIME (valid_from, valid_to)) " +
        "WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = emp_history))";

    private static void Setup(DbContext context, string[] statements)
    {
        foreach (var statement in statements)
        {
            Exec(context, statement);
        }
    }

    /// <summary>The engine's current time, read the way a test can compare it with the period columns.</summary>
    private static string Now(DbContext context) => (string)Read(context, "SELECT CURRENT_TIMESTAMP")[0][0]!;

    /// <summary>Gives the next statement a clock reading later than the one before it.</summary>
    private static void Tick() => Thread.Sleep(20);

    // ---- system-versioned tables ----

    [TestMethod]
    public void SystemVersioning_UpdateKeepsThePreviousVersionInHistory()
    {
        using var context = OpenEngine();
        Setup(context, [EmployeeTable, "INSERT INTO emp (id, salary) VALUES (1, 100)"]);
        Tick();
        var beforeRaise = Now(context);
        Tick();
        Exec(context, "UPDATE emp SET salary = 200 WHERE id = 1");
        Tick();
        var afterRaise = Now(context);

        AssertRows(Read(context, $"SELECT salary FROM emp FOR SYSTEM_TIME AS OF '{beforeRaise}'"), "100");
        AssertRows(Read(context, $"SELECT salary FROM emp FOR SYSTEM_TIME AS OF '{afterRaise}'"), "200");
        AssertRows(Read(context, "SELECT salary FROM emp"), "200");
        AssertRows(Read(context, "SELECT salary FROM emp FOR SYSTEM_TIME ALL ORDER BY salary"), "100", "200");
    }

    [TestMethod]
    public void SystemVersioning_DeleteMovesTheRowOutOfTheCurrentTable()
    {
        using var context = OpenEngine();
        Setup(context, [EmployeeTable, "INSERT INTO emp (id, salary) VALUES (1, 100)"]);
        Tick();
        var alive = Now(context);
        Tick();
        Exec(context, "DELETE FROM emp WHERE id = 1");

        AssertRows(Read(context, "SELECT COUNT(*) FROM emp"), "0");
        AssertRows(Read(context, $"SELECT salary FROM emp FOR SYSTEM_TIME AS OF '{alive}'"), "100");
    }

    [TestMethod]
    public void SystemVersioning_FromToAndBetweenFindVersionsActiveInAPeriod()
    {
        using var context = OpenEngine();
        Setup(context, [EmployeeTable, "INSERT INTO emp (id, salary) VALUES (1, 100)"]);
        Tick();
        var first = Now(context);
        Tick();
        Exec(context, "UPDATE emp SET salary = 200 WHERE id = 1");
        Tick();
        var second = Now(context);
        Tick();
        Exec(context, "UPDATE emp SET salary = 300 WHERE id = 1");

        // The version that is 100 ends at the first update, so FROM first TO second sees it; the version 200 too.
        AssertRows(
            Read(context, $"SELECT salary FROM emp FOR SYSTEM_TIME FROM '{first}' TO '{second}' ORDER BY salary"),
            "100", "200");
        AssertRows(
            Read(context, $"SELECT salary FROM emp FOR SYSTEM_TIME BETWEEN '{second}' AND '{second}' ORDER BY salary"),
            "200");
    }

    [TestMethod]
    public void SystemVersioning_ContainedInKeepsOnlyVersionsInsideTheWindow()
    {
        using var context = OpenEngine();
        Setup(context, [EmployeeTable, "INSERT INTO emp (id, salary) VALUES (1, 100)"]);
        Tick();
        var start = Now(context);
        Tick();
        Exec(context, "UPDATE emp SET salary = 200 WHERE id = 1");
        Tick();
        Exec(context, "UPDATE emp SET salary = 300 WHERE id = 1");
        Tick();
        var end = Now(context);

        // The 200 version lies entirely inside the window; 100 started before it, and 300 is still open.
        AssertRows(
            Read(context, $"SELECT salary FROM emp FOR SYSTEM_TIME CONTAINED IN ('{start}', '{end}')"),
            "200");
    }

    [TestMethod]
    public void SystemVersioning_PeriodColumnsCannotBeWritten()
    {
        using var context = OpenEngine();
        Setup(context, [EmployeeTable]);
        var insert = ExpectEngineError(context, "INSERT INTO emp (id, salary, valid_from) VALUES (1, 1, '2000-01-01 00:00:00.0000000')");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, insert.Code);
    }

    [TestMethod]
    public void SystemVersioning_TemporalClauseNeedsAVersionedTable()
    {
        using var context = OpenEngine();
        Setup(context, ["CREATE TABLE plain (id INTEGER PRIMARY KEY)"]);
        var error = ExpectEngineError(context, "SELECT id FROM plain FOR SYSTEM_TIME ALL");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }

    [TestMethod]
    public void SystemVersioning_DropRemovesTheHistoryTableToo()
    {
        using var context = OpenEngine();
        Setup(context, [EmployeeTable, "DROP TABLE emp"]);
        var error = ExpectEngineError(context, "SELECT COUNT(*) FROM emp_history");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, error.Code);
    }

    [TestMethod]
    public void SystemVersioning_TruncateIsRefused()
    {
        using var context = OpenEngine();
        Setup(context, [EmployeeTable]);
        var error = ExpectEngineError(context, "TRUNCATE TABLE emp");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }

    [TestMethod]
    public void SystemVersioning_NeedsBothPeriodColumns()
    {
        using var context = OpenEngine();
        var error = ExpectEngineError(context,
            "CREATE TABLE half (id INTEGER PRIMARY KEY, valid_from TEXT GENERATED ALWAYS AS ROW START) " +
            "WITH (SYSTEM_VERSIONING = ON)");
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, error.Code);
    }

    [TestMethod]
    public void SystemVersioning_BackupIsRefusedRatherThanLosingHistory()
    {
        using var context = OpenEngine();
        Setup(context, [EmployeeTable]);
        var path = Path.Combine(Path.GetTempPath(), $"rim-temporal-{Guid.NewGuid():N}.xml");
        try
        {
            Assert.ThrowsExactly<RelationalInMemoryException>(() => context.Database.BackupToXml(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- fuzzy string matching ----

    [TestMethod]
    public void EditDistance_CountsSingleCharacterEdits()
    {
        using var context = OpenEngine();
        AssertRows(Read(context, "SELECT EDIT_DISTANCE('kitten', 'sitting')"), "3");
        AssertRows(Read(context, "SELECT EDIT_DISTANCE('same', 'same')"), "0");
    }

    [TestMethod]
    public void EditDistanceSimilarity_IsAPercentage()
    {
        using var context = OpenEngine();
        AssertRows(Read(context, "SELECT EDIT_DISTANCE_SIMILARITY('dog', 'dog')"), "100");
        AssertRows(Read(context, "SELECT EDIT_DISTANCE_SIMILARITY('kitten', 'sitting')"), "57");
        AssertRows(Read(context, "SELECT EDIT_DISTANCE_SIMILARITY('', '')"), "100");
    }

    [TestMethod]
    public void JaroWinkler_MatchesTheReferenceValues()
    {
        using var context = OpenEngine();
        Assert.AreEqual(0.961, (double)Read(context, "SELECT JARO_WINKLER_DISTANCE('MARTHA', 'MARHTA')")[0][0]!, 0.001);
        Assert.AreEqual(0.813, (double)Read(context, "SELECT JARO_WINKLER_DISTANCE('DIXON', 'DICKSONX')")[0][0]!, 0.001);
        Assert.AreEqual(1.0, (double)Read(context, "SELECT JARO_WINKLER_DISTANCE('same', 'same')")[0][0]!, 0.0001);
        Assert.AreEqual(0.0, (double)Read(context, "SELECT JARO_WINKLER_DISTANCE('abc', 'xyz')")[0][0]!, 0.0001);
    }
}
