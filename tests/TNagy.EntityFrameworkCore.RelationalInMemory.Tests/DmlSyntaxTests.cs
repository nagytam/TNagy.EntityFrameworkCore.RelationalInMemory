using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Row value comparisons, multi-table UPDATE and DELETE, row assignments, INSERT ... SET, ON CONSTRAINT, view check
/// options and INSTEAD OF triggers on tables.
/// </summary>
[TestClass]
public sealed class DmlSyntaxTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility Oracle = RelationalInMemoryCompatibility.Oracle;

    private TestDbContext Open(RelationalInMemoryCompatibility dialect = Pg)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        context.Database.OpenConnection();
        return context;
    }

    private void Refused(DbContext context, RelationalInMemoryErrorCode code, string sql) =>
        Assert.AreEqual(code, ExpectEngineError(context, sql).Code, sql);

    private static void Check(DbContext context, string query, params string[] rows) => AssertRows(Read(context, query), rows);

    [TestMethod]
    [DataRow("(1, 2) = (1, 2)", "1")]
    [DataRow("(1, 2) = (1, 3)", "0")]
    [DataRow("(1, NULL) = (2, 1)", "0")]
    [DataRow("(1, NULL) = (1, 1)", "NULL")]
    [DataRow("(1, NULL) <> (2, 1)", "1")]
    [DataRow("(1, NULL) <> (1, 1)", "NULL")]
    [DataRow("(1, 2) < (1, 3)", "1")]
    [DataRow("(1, 2) < (1, 2)", "0")]
    [DataRow("(1, 2) <= (1, 2)", "1")]
    [DataRow("(2, NULL) > (1, 5)", "1")]
    [DataRow("(1, NULL) >= (1, 5)", "NULL")]
    [DataRow("(NULL, 1) < (2, 2)", "NULL")]
    [DataRow("ROW(1, 2) = ROW(1, 2)", "1")]
    [DataRow("(1, 2) IN ((3, 4), (1, 2))", "1")]
    [DataRow("(1, 2) NOT IN ((3, 4), (1, NULL))", "NULL")]
    [DataRow("(1, 2) IN (SELECT 1, 2)", "1")]
    [DataRow("(1, 2) IN (SELECT 1, NULL)", "NULL")]
    [DataRow("(1, 2) NOT IN (SELECT 3, NULL)", "1")]
    [DataRow("(1, NULL) IN (SELECT 1, 2 WHERE 1 = 0)", "0")]
    [DataRow("(1, 2) = (SELECT 1, 2)", "1")]
    [DataRow("(1, 2) = (SELECT 1, 2 WHERE 1 = 0)", "NULL")]
    [DataRow("(1, 2) = ANY (SELECT 1, 2)", "1")]
    [DataRow("(1, 2) > ALL (SELECT 1, 1)", "1")]
    public void RowValues_CompareWithThreeValuedLogic(string condition, string expected)
    {
        using var context = Open();
        Check(context, $"SELECT CASE WHEN ({condition}) IS NULL THEN 'NULL' WHEN ({condition}) THEN '1' ELSE '0' END", expected);
    }

    [TestMethod]
    public void RowValues_FilterRows_AndAreRefusedWhereTheDialectLacksThem()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE t (a integer, b integer)");
        Exec(context, "INSERT INTO t VALUES (1, 1), (1, 2), (2, 1)");
        Check(context, "SELECT a, b FROM t WHERE (a, b) > (1, 1) ORDER BY a, b", "1|2", "2|1");
        Refused(context, RelationalInMemoryErrorCode.InvalidValue, "SELECT (1, 2) = (1, 2, 3)");
        Refused(context, RelationalInMemoryErrorCode.InvalidValue, "SELECT (1, 2) IN (SELECT 1)");

        using var sqlServer = Open(SqlServer);
        Refused(sqlServer, RelationalInMemoryErrorCode.NotSupported, "SELECT a FROM t WHERE (a, b) = (1, 1)");
        using var oracle = Open(Oracle);
        Refused(oracle, RelationalInMemoryErrorCode.NotSupported, "SELECT a FROM t WHERE (a, b) < (1, 1)");
    }

    private void Orders(DbContext context)
    {
        Exec(context, "CREATE TABLE c (id int PRIMARY KEY, name varchar(20), total int)");
        Exec(context, "CREATE TABLE o (id int PRIMARY KEY, customer int, amount int)");
        Exec(context, "INSERT INTO c VALUES (1, 'ann', 0), (2, 'bob', 0), (3, 'cy', 0)");
        Exec(context, "INSERT INTO o VALUES (10, 1, 5), (11, 1, 7), (12, 2, 9)");
    }

    [TestMethod]
    public void MySql_UpdatesJoinedTables()
    {
        using var context = Open(MySql);
        Orders(context);
        Exec(context, "UPDATE c JOIN o ON o.customer = c.id SET c.total = o.amount, o.amount = o.amount + 100");
        Check(context, "SELECT total FROM c ORDER BY id", "5", "9", "0");
        Check(context, "SELECT amount FROM o ORDER BY id", "105", "107", "109");

        Exec(context, "UPDATE c x, o y SET name = 'z', y.amount = 0 WHERE x.id = y.customer AND y.id = 12");
        Check(context, "SELECT name FROM c ORDER BY id", "ann", "z", "cy");
        Check(context, "SELECT amount FROM o ORDER BY id", "105", "107", "0");

        Exec(context, "UPDATE c LEFT JOIN o ON o.customer = c.id SET c.total = -1 WHERE o.id IS NULL");
        Check(context, "SELECT total FROM c ORDER BY id", "5", "9", "-1");
        Exec(context, "UPDATE c k SET k.total = 1 WHERE k.id = 1");
        Check(context, "SELECT total FROM c WHERE id = 1", "1");
        Refused(context, RelationalInMemoryErrorCode.NotFound, "UPDATE c, o SET id = 1");
    }

    [TestMethod]
    public void MySql_DeletesFromJoinedTables()
    {
        using var context = Open(MySql);
        Orders(context);
        Exec(context, "DELETE o FROM o JOIN c ON c.id = o.customer WHERE c.name = 'bob'");
        Check(context, "SELECT id FROM o ORDER BY id", "10", "11");
        Exec(context, "DELETE x, y FROM c AS x INNER JOIN o AS y ON y.customer = x.id WHERE y.id = 10");
        Check(context, "SELECT id FROM c ORDER BY id", "2", "3");
        Check(context, "SELECT id FROM o", "11");
        Exec(context, "DELETE FROM c, o USING c, o WHERE c.id = 2 AND o.id = 11");
        Check(context, "SELECT id FROM c", "3");
        Check(context, "SELECT COUNT(*) FROM o", "0");
    }

    [TestMethod]
    public void SqlServer_NamesTheWrittenTableInFrom()
    {
        using var context = Open(SqlServer);
        Orders(context);
        Exec(context, "UPDATE x SET x.total = o.amount FROM c AS x JOIN o ON o.customer = x.id WHERE o.id <> 10");
        Check(context, "SELECT total FROM c ORDER BY id", "7", "9", "0");
        Exec(context, "UPDATE c SET total = 1 FROM c JOIN o ON o.customer = c.id WHERE o.id = 12");
        Check(context, "SELECT total FROM c ORDER BY id", "7", "1", "0");
        Exec(context, "DELETE c FROM c JOIN o ON o.customer = c.id WHERE o.amount = 9");
        Check(context, "SELECT id FROM c ORDER BY id", "1", "3");
        Exec(context, "DELETE FROM a FROM o AS a WHERE a.id = 10");
        Check(context, "SELECT id FROM o ORDER BY id", "11", "12");
    }

    [TestMethod]
    public void Set_AssignsARowOfColumns()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, a int, b int)");
        Exec(context, "INSERT INTO t VALUES (1, 1, 2)");
        Exec(context, "UPDATE t SET (a, b) = (b, a)");
        Check(context, "SELECT a, b FROM t", "2|1");
        Exec(context, "UPDATE t SET (a, b) = (SELECT 7, id + 7)");
        Check(context, "SELECT a, b FROM t", "7|8");
        Exec(context, "UPDATE t SET (a, b) = (SELECT 1, 1 WHERE 1 = 0)");
        Check(context, "SELECT a, b FROM t", "NULL|NULL");
        Exec(context, "INSERT INTO t VALUES (1, 0, 0) ON CONFLICT (id) DO UPDATE SET (a, b) = ROW(3, 4)");
        Check(context, "SELECT a, b FROM t", "3|4");
        Refused(context, RelationalInMemoryErrorCode.SyntaxError, "UPDATE t SET (a, b) = (1, 2, 3)");

        using var mySql = Open(MySql);
        Refused(mySql, RelationalInMemoryErrorCode.NotSupported, "UPDATE t SET (a, b) = (1, 2)");
    }

    [TestMethod]
    public void MySql_InsertSet()
    {
        using var context = Open(MySql);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, a int DEFAULT 5, b int)");
        Exec(context, "INSERT INTO t SET id = 7, b = 1");
        Exec(context, "INSERT INTO t SET id = 7, b = 9 ON DUPLICATE KEY UPDATE b = 2");
        Check(context, "SELECT id, a, b FROM t", "7|5|2");
    }

    [TestMethod]
    public void OnConflict_OnConstraint_NamesTheTarget()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, code text, n int, CONSTRAINT uq_code UNIQUE (code))");
        Exec(context, "INSERT INTO t VALUES (1, 'a', 1)");
        Exec(context, "INSERT INTO t VALUES (2, 'a', 5) ON CONFLICT ON CONSTRAINT uq_code DO UPDATE SET n = excluded.n");
        Exec(context, "INSERT INTO t VALUES (1, 'b', 9) ON CONFLICT ON CONSTRAINT t_pkey DO NOTHING");
        Check(context, "SELECT id, code, n FROM t", "1|a|5");
        Refused(context, RelationalInMemoryErrorCode.NotFound, "INSERT INTO t VALUES (3, 'c', 1) ON CONFLICT ON CONSTRAINT nope DO NOTHING");
        Refused(context, RelationalInMemoryErrorCode.PrimaryKeyViolation, "INSERT INTO t VALUES (1, 'c', 1) ON CONFLICT ON CONSTRAINT uq_code DO NOTHING");
    }

    [TestMethod]
    public void CheckOption_RefusesRowsTheViewWouldNotShow()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, n int)");
        Exec(context, "CREATE VIEW positive AS SELECT id, n AS amount FROM t WHERE n > 0");
        Exec(context, "CREATE VIEW small AS SELECT id, amount FROM positive WHERE amount < 10 WITH LOCAL CHECK OPTION");
        Exec(context, "CREATE VIEW strict AS SELECT * FROM positive WHERE amount < 10 WITH CHECK OPTION");

        // LOCAL checks its own condition only; CASCADED (the default) checks the views below too.
        Exec(context, "INSERT INTO small VALUES (1, -5)");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO small VALUES (2, 50)");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO strict VALUES (2, -5)");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO strict (id, amount) VALUES (2, 50)");
        Exec(context, "INSERT INTO strict VALUES (3, 3)");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "UPDATE strict SET amount = 0");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO strict VALUES (3, 1) ON CONFLICT (id) DO UPDATE SET n = 99");
        Exec(context, "UPDATE strict SET amount = amount + 1");
        Check(context, "SELECT id, n FROM t ORDER BY id", "1|-5", "3|4");

        // A write that does not go through the view is not checked.
        Exec(context, "UPDATE t SET n = 100 WHERE id = 3");
        Exec(context, "UPDATE positive SET amount = -1 WHERE id = 3");

        Refused(context, RelationalInMemoryErrorCode.NotSupported, "CREATE VIEW v AS SELECT COUNT(*) FROM t WITH CHECK OPTION");
        using var sqlServer = Open(SqlServer);
        Exec(sqlServer, "CREATE VIEW v AS SELECT id, n FROM t WHERE n > 0 WITH CHECK OPTION");
        Refused(sqlServer, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO v VALUES (8, -1)");
    }

    [TestMethod]
    public void SqlServer_InsteadOfTriggersOnTables()
    {
        using var context = Open(SqlServer);
        Exec(context, "CREATE TABLE t (id int IDENTITY(1,1) PRIMARY KEY, name nvarchar(20) NOT NULL, deleted int NOT NULL DEFAULT 0)");
        Exec(context, "CREATE TABLE log (seen_id int, name nvarchar(20))");
        Exec(context, "CREATE TRIGGER ti ON t INSTEAD OF INSERT AS BEGIN INSERT INTO log SELECT id, name FROM inserted; INSERT INTO t (name) SELECT UPPER(name) FROM inserted; END");
        Exec(context, "INSERT INTO t (name) VALUES ('a'), ('b')");
        Check(context, "SELECT id, name, deleted FROM t ORDER BY id", "1|A|0", "2|B|0");
        Check(context, "SELECT seen_id, name FROM log ORDER BY name", "0|a", "0|b");

        Exec(context, "CREATE TRIGGER td ON t INSTEAD OF DELETE AS UPDATE t SET deleted = 1 WHERE id IN (SELECT id FROM deleted)");
        Exec(context, "DELETE FROM t WHERE id = 2");
        Check(context, "SELECT id, deleted FROM t ORDER BY id", "1|0", "2|1");

        Exec(context, "CREATE TRIGGER tu ON t INSTEAD OF UPDATE AS INSERT INTO log SELECT id, name FROM inserted");
        Exec(context, "DELETE FROM log");
        Exec(context, "UPDATE t SET name = 'x' WHERE id = 1");
        Check(context, "SELECT name FROM t WHERE id = 1", "A");
        Check(context, "SELECT seen_id, name FROM log", "1|x");
        Refused(context, RelationalInMemoryErrorCode.NotSupported, "UPDATE a SET name = 'y' FROM t AS a JOIN log ON log.seen_id = a.id");

        using var pg = Open();
        Refused(pg, RelationalInMemoryErrorCode.NotSupported, "CREATE TRIGGER p INSTEAD OF INSERT ON log FOR EACH ROW BEGIN DELETE FROM log; END");
    }
}
