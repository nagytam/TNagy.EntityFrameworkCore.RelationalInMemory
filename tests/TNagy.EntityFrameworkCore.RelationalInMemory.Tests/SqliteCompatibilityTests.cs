using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>SQLite statements that the engine ran as an error or looped on, now run as SQLite runs them.</summary>
[TestClass]
public class SqliteCompatibilityTests : SqlFeatureTestBase
{
    private static readonly string[] Setup =
    [
        "CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, b TEXT)",
        "INSERT INTO t (id, a, b) VALUES (1, 10, 'x')",
        "INSERT INTO t (id, a, b) VALUES (2, 20, 'y')",
        "INSERT INTO t (id, a, b) VALUES (3, NULL, NULL)",
    ];

    private TestDbContext Open()
    {
        var context = OpenEngine();
        foreach (var statement in Setup)
        {
            Exec(context, statement);
        }

        return context;
    }

    private static List<object?[]> ReadWithParameters(DbContext context, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return ReadAll(command);
    }

    [TestMethod]
    public void Placeholder_QuestionMark_BindsUnnamedParametersInOrder()
    {
        using var context = Open();
        var connection = context.Database.GetDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT b FROM t WHERE a = ? AND id = ?";
        command.Parameters.Add(command.CreateParameter());
        command.Parameters.Add(command.CreateParameter());
        command.Parameters[0].Value = 20L;
        command.Parameters[1].Value = 2L;
        AssertRows(ReadAll(command), "y");
    }

    [TestMethod]
    public void Placeholder_QuestionMarkWithNumber_BindsThatNumber()
    {
        // ?2 is the second value however often it is used; a bare ? after ?2 takes number 3.
        using var context = Open();
        AssertRows(
            ReadWithParameters(context, "SELECT ?2, ?1, ?2 + ? FROM t WHERE id = 1", ("1", 5L), ("2", 7L), ("3", 100L)),
            "7|5|107");
    }

    [TestMethod]
    public void Placeholder_DollarName_BindsTheNamedParameter()
    {
        using var context = Open();
        AssertRows(ReadWithParameters(context, "SELECT b FROM t WHERE id = $key", ("@key", 2L)), "y");
    }

    [TestMethod]
    public void Placeholder_QuestionMarkInsideAString_IsText()
    {
        using var context = Open();
        AssertRows(Read(context, "SELECT 'a?b', '$x'"), "a?b|$x");
    }

    [TestMethod]
    public void Strict_ConvertsValuesThatLoseNothing_ToTheDeclaredType()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE s (id INTEGER PRIMARY KEY, n INT, r REAL, t TEXT, b BLOB, a ANY) STRICT");
        Exec(context, "INSERT INTO s (id, n, r, t, b, a) VALUES (1, '5', 2, 7, x'01', 'any')");
        Exec(context, "INSERT INTO s (id, n, r, t, b, a) VALUES (2, 3.0, '2.5', 'x', x'02', 9)");
        AssertRows(Read(context, "SELECT n, typeof(n), r, typeof(r), t, typeof(t) FROM s WHERE id = 1"), "5|integer|2|real|7|text");
        AssertRows(Read(context, "SELECT typeof(a), a FROM s WHERE id = 1"), "text|any");
        AssertRows(Read(context, "SELECT n, r, typeof(a) FROM s WHERE id = 2"), "3|2.5|integer");
    }

    [TestMethod]
    public void Strict_RejectsAValueThatDoesNotFitTheType()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE s (id INTEGER PRIMARY KEY, n INT, b BLOB) STRICT");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "INSERT INTO s (id, n) VALUES (1, 'abc')").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "INSERT INTO s (id, n) VALUES (2, 2.5)").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "INSERT INTO s (id, b) VALUES (3, 'text')").Code);
        Exec(context, "INSERT INTO s (id, n) VALUES (4, 1)");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "UPDATE s SET n = 'x' WHERE id = 4").Code);
        AssertRows(Read(context, "SELECT n FROM s WHERE id = 4"), "1");
    }

    [TestMethod]
    public void Strict_TableDeclaresOnlySqliteTypes()
    {
        using var context = Open();
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, ExpectEngineError(context, "CREATE TABLE s (v VARCHAR(20)) STRICT").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, ExpectEngineError(context, "CREATE TABLE s (v) STRICT").Code);
    }

    [TestMethod]
    public void Strict_CanBeCombinedWithWithoutRowId()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE s (k TEXT PRIMARY KEY, v INT) WITHOUT ROWID, STRICT");
        Exec(context, "INSERT INTO s (k, v) VALUES ('a', '4')");
        AssertRows(Read(context, "SELECT v FROM s"), "4");
        Exec(context, "CREATE TABLE s2 (k TEXT PRIMARY KEY, v INT) STRICT, WITHOUT ROWID");
        AssertRows(Read(context, "SELECT count(*) FROM s2"), "0");
    }

    [TestMethod]
    public void PragmaTableFunction_TableInfo_ReturnsTheColumnsAsARowSource()
    {
        using var context = Open();
        AssertRows(Read(context, "SELECT name, pk FROM pragma_table_info('t') WHERE pk > 0"), "id|1");
        AssertRows(Read(context, "SELECT count(*) FROM pragma_table_info('t')"), "3");
        AssertRows(Read(context, "SELECT p.name FROM pragma_table_info('t') AS p ORDER BY p.cid DESC"), "b", "a", "id");
    }

    [TestMethod]
    public void PragmaTableFunction_IndexList_MatchesThePragmaStatement()
    {
        using var context = Open();
        Exec(context, "CREATE INDEX t_a ON t (a)");
        var statement = Read(context, "PRAGMA index_list(t)");
        var function = Read(context, "SELECT seq, name, \"unique\", origin, partial FROM pragma_index_list('t')");
        Assert.AreEqual(statement.Count, function.Count);
        AssertRows(function, statement.Select(Render).ToArray());
    }

    [TestMethod]
    public void RecursiveCte_LimitInsideTheRecursion_StopsTheRecursion()
    {
        // The LIMIT of the compound ends the recursion; without it the recursion would never end.
        using var context = Open();
        AssertRows(Read(context, "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c LIMIT 3) SELECT n FROM c"), "1", "2", "3");
    }

    [TestMethod]
    public void RecursiveCte_LimitAndOffsetInsideTheRecursion_PagesTheRows()
    {
        using var context = Open();
        AssertRows(
            Read(context, "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c LIMIT 2 OFFSET 2) SELECT n FROM c"),
            "3", "4");
    }

    [TestMethod]
    public void RecursiveCte_WithOrderByAndLimit_IsRefused()
    {
        using var context = Open();
        var error = ExpectEngineError(context, "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c ORDER BY 1 LIMIT 3) SELECT n FROM c");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }

    [TestMethod]
    public void RecursiveCte_WithAConditionAndNoLimit_StillEnds()
    {
        using var context = Open();
        AssertRows(Read(context, "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 4) SELECT n FROM c"), "1", "2", "3", "4");
    }

    [TestMethod]
    public void Count_WithNoArgument_CountsTheRows()
    {
        using var context = Open();
        AssertRows(Read(context, "SELECT count(), count(*), count(a) FROM t"), "3|3|2");
        AssertRows(Read(context, "SELECT count() FROM t WHERE a > 5"), "2");
    }

    [TestMethod]
    public void CommonTableExpression_MaterializedHint_IsAccepted()
    {
        using var context = Open();
        AssertRows(Read(context, "WITH x(n) AS MATERIALIZED (SELECT 1) SELECT n FROM x"), "1");
        AssertRows(Read(context, "WITH x(n) AS NOT MATERIALIZED (SELECT 2) SELECT n FROM x"), "2");
    }

    [TestMethod]
    public void BacktickQuotedIdentifiers_AreIdentifiers()
    {
        using var context = Open();
        AssertRows(Read(context, "SELECT `id`, `b` FROM `t` WHERE `id` = 1"), "1|x");
    }

    [TestMethod]
    public void RowId_HasSQLiteAliases_RowidUnderscoreRowidAndOid()
    {
        using var context = Open();
        AssertRows(Read(context, "SELECT _rowid_, oid, rowid FROM t WHERE id = 2"), "2|2|2");
        AssertRows(Read(context, "SELECT id FROM t WHERE oid = 3"), "3");
    }

    [TestMethod]
    public void RowValueIn_WithValuesList_MatchesTheRow()
    {
        using var context = Open();
        AssertRows(Read(context, "SELECT id FROM t WHERE (a, id) IN (VALUES (10, 1), (30, 3)) ORDER BY id"), "1");
        AssertRows(Read(context, "SELECT id FROM t WHERE id IN (VALUES (1), (3)) ORDER BY id"), "1", "3");
    }

    [TestMethod]
    public void InsertOrAbort_IsTheDefault_AndStillRaisesTheConflict()
    {
        using var context = Open();
        var error = ExpectEngineError(context, "INSERT OR ABORT INTO t (id, a) VALUES (1, 9)");
        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, error.Code);
    }

    [TestMethod]
    public void InsertOrFail_KeepsTheRowsBeforeTheViolation_AndStillFails()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE f (id INTEGER PRIMARY KEY, v TEXT)");
        Exec(context, "INSERT INTO f (id, v) VALUES (1, 'one')");
        var abort = ExpectEngineError(context, "INSERT INTO f (id, v) VALUES (1, 'dup')").Code;
        var error = ExpectEngineError(context, "INSERT OR FAIL INTO f (id, v) VALUES (2, 'two'), (1, 'dup'), (3, 'three')");
        Assert.AreEqual(abort, error.Code);
        AssertRows(Read(context, "SELECT id FROM f ORDER BY id"), "1", "2");
    }

    [TestMethod]
    public void InsertOrRollback_InsideATransaction_UndoesTheWholeTransaction()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE f (id INTEGER PRIMARY KEY, v TEXT)");
        Exec(context, "INSERT INTO f (id, v) VALUES (1, 'one')");
        Exec(context, "BEGIN");
        Exec(context, "INSERT INTO f (id, v) VALUES (5, 'five')");
        var abort = ExpectEngineError(context, "INSERT INTO f (id, v) VALUES (1, 'dup')").Code;
        Assert.AreEqual(abort, ExpectEngineError(context, "INSERT OR ROLLBACK INTO f (id, v) VALUES (1, 'dup')").Code);
        AssertRows(Read(context, "SELECT id FROM f ORDER BY id"), "1");
    }

    [TestMethod]
    public void InsertOrRollback_OutsideATransaction_ActsAsAbort()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE f (id INTEGER PRIMARY KEY, v TEXT)");
        Exec(context, "INSERT INTO f (id, v) VALUES (1, 'one')");
        var abort = ExpectEngineError(context, "INSERT INTO f (id, v) VALUES (1, 'dup')").Code;
        Assert.AreEqual(abort, ExpectEngineError(context, "INSERT OR ROLLBACK INTO f (id, v) VALUES (7, 'seven'), (1, 'dup')").Code);
        AssertRows(Read(context, "SELECT id FROM f ORDER BY id"), "1");
    }

    [TestMethod]
    public void UpdateOrIgnore_SkipsTheRowThatWouldConflict_AndUpdatesTheOthers()
    {
        using var context = Open();
        Exec(context, "UPDATE OR IGNORE t SET id = 2 WHERE id = 1");
        Exec(context, "UPDATE OR IGNORE t SET a = a + 1 WHERE id IN (1, 2)");
        AssertRows(Read(context, "SELECT id, a FROM t ORDER BY id"), "1|11", "2|21", "3|NULL");
    }

    [TestMethod]
    public void UpdateOrIgnore_SkipsTheRowThatWouldViolateNotNull()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE n (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
        Exec(context, "INSERT INTO n (id, v) VALUES (1, 'a'), (2, 'b')");
        Exec(context, "UPDATE OR IGNORE n SET v = NULL WHERE id = 1");
        AssertRows(Read(context, "SELECT id, v FROM n ORDER BY id"), "1|a", "2|b");
    }

    [TestMethod]
    public void UpdateOrReplace_DeletesTheRowThatHoldsTheKey()
    {
        using var context = Open();
        Exec(context, "UPDATE OR REPLACE t SET id = 2 WHERE id = 1");
        AssertRows(Read(context, "SELECT id, a, b FROM t ORDER BY id"), "2|10|x", "3|NULL|NULL");
    }

    [TestMethod]
    public void UpdateOrFail_KeepsTheRowsBeforeTheViolation_AndStillFails()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE u (id INTEGER PRIMARY KEY, v INTEGER UNIQUE)");
        Exec(context, "INSERT INTO u (id, v) VALUES (1, 10), (2, 20), (3, 30)");
        var abort = ExpectEngineError(context, "UPDATE u SET v = 5").Code;
        Assert.AreEqual(abort, ExpectEngineError(context, "UPDATE OR FAIL u SET v = 5").Code);
        AssertRows(Read(context, "SELECT id, v FROM u ORDER BY id"), "1|5", "2|20", "3|30");
    }

    [TestMethod]
    public void UpdateOrRollback_InsideATransaction_UndoesTheWholeTransaction()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE u (id INTEGER PRIMARY KEY, v INTEGER UNIQUE)");
        Exec(context, "INSERT INTO u (id, v) VALUES (1, 10), (2, 20), (3, 30)");
        Exec(context, "BEGIN");
        Exec(context, "INSERT INTO u (id, v) VALUES (4, 40)");
        var abort = ExpectEngineError(context, "UPDATE u SET v = 5").Code;
        Assert.AreEqual(abort, ExpectEngineError(context, "UPDATE OR ROLLBACK u SET v = 5").Code);
        AssertRows(Read(context, "SELECT id FROM u ORDER BY id"), "1", "2", "3");
    }

    [TestMethod]
    public void UpdateOrIgnore_WithoutConflict_IsAnOrdinaryUpdate()
    {
        using var context = Open();
        Exec(context, "UPDATE OR IGNORE t SET b = 'z' WHERE id = 3");
        AssertRows(Read(context, "SELECT b FROM t WHERE id = 3"), "z");
    }

    [TestMethod]
    public void UserVersion_DefaultsToZero_AndKeepsTheValueSet()
    {
        using var context = Open();
        AssertRows(Read(context, "PRAGMA user_version"), "0");
        Exec(context, "PRAGMA user_version = 7");
        AssertRows(Read(context, "PRAGMA user_version"), "7");
    }

    [TestMethod]
    public void UserVersion_IsSeenByOtherConnections()
    {
        var databaseName = $"{DatabaseName}-user-version-{Guid.NewGuid():N}";
        using var first = OpenEngine(databaseName);
        Exec(first, "CREATE TABLE t (id INTEGER PRIMARY KEY)");
        Exec(first, "PRAGMA user_version = 3");
        using var second = OpenEngine(databaseName);
        AssertRows(Read(second, "PRAGMA user_version"), "3");
    }

    [TestMethod]
    public void UserVersion_RollsBackWithTheTransaction()
    {
        using var context = Open();
        using var transaction = context.Database.BeginTransaction();
        Exec(context, "PRAGMA user_version = 9");
        transaction.Rollback();
        AssertRows(Read(context, "PRAGMA user_version"), "0");
    }

    [TestMethod]
    public void IntegrityCheckAndEncoding_ReportAHealthyUtf8Database()
    {
        using var context = Open();
        AssertRows(Read(context, "PRAGMA integrity_check"), "ok");
        AssertRows(Read(context, "PRAGMA quick_check"), "ok");
        AssertRows(Read(context, "PRAGMA encoding"), "UTF-8");
    }

    [TestMethod]
    public void Sqlite_EncodingIsChosenOnlyBeforeTheFirstTable()
    {
        using var context = OpenEngine();
        Exec(context, "PRAGMA encoding = 'UTF-16'");
        AssertRows(Read(context, "PRAGMA encoding"), "UTF-16le");
        Exec(context, "CREATE TABLE e (v TEXT)");
        Exec(context, "PRAGMA encoding = 'UTF-8'");
        AssertRows(Read(context, "PRAGMA encoding"), "UTF-16le");
    }

    [TestMethod]
    [Timeout(20000)]
    public void Sqlite_OuterLimitStopsAnEndlessRecursiveCte()
    {
        using var context = Open();
        AssertRows(Read(context, "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT i FROM n LIMIT 3"), "1", "2", "3");
        AssertRows(Read(context, "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT i FROM n LIMIT 2 OFFSET 2"), "3", "4");
    }

    [TestMethod]
    public void WithoutRowId_CreatesATableThatRequiresAPrimaryKeyValue()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE w (k TEXT PRIMARY KEY, v INTEGER) WITHOUT ROWID");
        Exec(context, "INSERT INTO w (k, v) VALUES ('a', 1)");
        AssertRows(Read(context, "SELECT k, v FROM w"), "a|1");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, ExpectEngineError(context, "INSERT INTO w (k, v) VALUES (NULL, 2)").Code);
        // A WITHOUT ROWID table has no rowid, _rowid_ or oid, so those names are unknown columns.
        foreach (var name in new[] { "rowid", "_rowid_", "oid" })
        {
            Assert.IsNotNull(ExpectEngineError(context, $"SELECT {name} FROM w"));
        }
    }

    [TestMethod]
    public void WithoutRowId_IntegerPrimaryKeyIsNotGenerated()
    {
        // Only a rowid table makes an INTEGER primary key the rowid alias, which generates a missing value.
        using var context = Open();
        Exec(context, "CREATE TABLE w (id INTEGER PRIMARY KEY, v TEXT) WITHOUT ROWID");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, ExpectEngineError(context, "INSERT INTO w (v) VALUES ('x')").Code);
    }

    [TestMethod]
    public void WithoutRowId_WithoutAPrimaryKey_IsRefused()
    {
        using var context = Open();
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, ExpectEngineError(context, "CREATE TABLE w (v TEXT) WITHOUT ROWID").Code);
    }
}
