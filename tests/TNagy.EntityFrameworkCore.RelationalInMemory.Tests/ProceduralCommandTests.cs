using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Data;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Cursors, prepared statements, notifications, exception conditions, packages and utility commands.</summary>
[TestClass]
public class ProceduralCommandTests : SqlFeatureTestBase
{
    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    private static RelationalInMemoryConnection Connection(DbContext context) => (RelationalInMemoryConnection)context.Database.GetDbConnection();

    private static void Seed(DbContext context)
    {
        Exec(context, "CREATE TABLE t (id int primary key, n int)");
        Exec(context, "INSERT INTO t VALUES (1, 10), (2, 20), (3, 30)");
    }

    [TestMethod]
    public void PostgreSql_TopLevelCursors()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Seed(context);
        ExpectEngineError(context, "DECLARE c CURSOR FOR SELECT n FROM t");

        Exec(context, "BEGIN");
        Exec(context, "DECLARE c SCROLL CURSOR FOR SELECT n FROM t ORDER BY id");
        AssertRows(Read(context, "FETCH c"), "10");
        AssertRows(Read(context, "FETCH 2 FROM c"), "20", "30");
        AssertRows(Read(context, "FETCH NEXT IN c"));
        AssertRows(Read(context, "FETCH PRIOR FROM c"), "30");
        AssertRows(Read(context, "FETCH FIRST FROM c"), "10");
        AssertRows(Read(context, "FETCH ABSOLUTE -1 FROM c"), "30");
        AssertRows(Read(context, "FETCH BACKWARD ALL FROM c"), "20", "10");
        Exec(context, "MOVE FORWARD 2 IN c");
        AssertRows(Read(context, "FETCH ALL FROM c"), "30");
        Exec(context, "DECLARE forward NO SCROLL CURSOR WITH HOLD FOR SELECT id FROM t");
        ExpectEngineError(context, "FETCH PRIOR FROM forward");
        Exec(context, "COMMIT");

        ExpectEngineError(context, "FETCH c");
        AssertRows(Read(context, "FETCH forward"), "1");
        Exec(context, "CLOSE forward");
        ExpectEngineError(context, "FETCH forward");
    }

    [TestMethod]
    public void PlPgSql_BoundAndRefCursors()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Seed(context);
        Exec(context, "CREATE TABLE o (v int)");
        Exec(context, "DO $$ DECLARE c CURSOR (low int) FOR SELECT n FROM t WHERE n > low ORDER BY n; rc refcursor; r record; v int; "
            + "BEGIN FOR x IN c(10) LOOP INSERT INTO o VALUES (x.n); END LOOP; "
            + "OPEN c(0); FETCH c INTO r; INSERT INTO o VALUES (r.n + 1); CLOSE c; "
            + "OPEN rc FOR SELECT id FROM t ORDER BY id DESC; LOOP FETCH rc INTO v; EXIT WHEN NOT FOUND; INSERT INTO o VALUES (v); END LOOP; CLOSE rc; END $$");
        AssertRows(Read(context, "SELECT v FROM o ORDER BY v"), "1", "2", "3", "11", "20", "30");
    }

    [TestMethod]
    public void SqlServer_Cursors_Print_WaitFor_AndDbcc()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        Seed(context);
        Exec(context, "DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT n FROM t ORDER BY id");
        Exec(context, "OPEN c");
        AssertRows(Read(context, "FETCH NEXT FROM c"), "10");
        AssertRows(Read(context, "SELECT @@FETCH_STATUS"), "0");
        ExpectEngineError(context, "FETCH PRIOR FROM c");
        Exec(context, "CLOSE c");
        Exec(context, "DEALLOCATE c");
        ExpectEngineError(context, "OPEN c");

        var printed = new List<string>();
        Connection(context).InfoMessage += (_, e) => printed.Add(e.Message);
        Exec(context, "CREATE PROCEDURE walk AS BEGIN DECLARE @n int; DECLARE c CURSOR FOR SELECT n FROM t ORDER BY id; OPEN c; "
            + "FETCH NEXT FROM c INTO @n; WHILE @@FETCH_STATUS = 0 BEGIN PRINT 'n=' + CAST(@n AS varchar(10)); FETCH NEXT FROM c INTO @n; END; "
            + "CLOSE c; DEALLOCATE c; END");
        Exec(context, "EXEC walk");
        Exec(context, "EXEC walk");
        CollectionAssert.AreEqual(new[] { "n=10", "n=20", "n=30", "n=10", "n=20", "n=30" }, printed);

        Exec(context, "WAITFOR DELAY '00:00:00.010'");
        using (var command = Connection(context).CreateCommand())
        {
            command.CommandText = "WAITFOR DELAY '00:00:30'";
            command.CommandTimeout = 1;
            Assert.AreEqual(RelationalInMemoryErrorCode.CommandTimeout,
                Assert.ThrowsExactly<RelationalInMemoryException>(() => command.ExecuteNonQuery()).Code);
        }

        Exec(context, "CREATE TABLE i (id int identity primary key, n int)");
        Exec(context, "DBCC CHECKIDENT ('i', RESEED, 100)");
        Exec(context, "INSERT INTO i (n) VALUES (1)");
        Exec(context, "DBCC CHECKIDENT ('i', RESEED, 200)");
        Exec(context, "INSERT INTO i (n) VALUES (2)");
        AssertRows(Read(context, "SELECT id FROM i ORDER BY id"), "100", "201");
        Exec(context, "DBCC CHECKDB");
        ExpectEngineError(context, "DBCC TRACEON (1222)");
        ExpectEngineError(context, "BACKUP DATABASE d TO DISK = 'x.bak'");
        ExpectEngineError(context, "KILL 52");
    }

    [TestMethod]
    public void PlSql_CursorLoops_Records_AndAttributes()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(context, "CREATE TABLE t (id number primary key, n number)");
        Exec(context, "INSERT INTO t VALUES (1, 10)");
        Exec(context, "INSERT INTO t VALUES (2, 20)");
        Exec(context, "CREATE TABLE o (v number)");
        Exec(context, "DECLARE CURSOR c (low NUMBER) IS SELECT id, n FROM t WHERE n > low ORDER BY id; r c%ROWTYPE; "
            + "BEGIN FOR x IN c(0) LOOP INSERT INTO o VALUES (x.n); END LOOP; "
            + "OPEN c(10); FETCH c INTO r; INSERT INTO o VALUES (r.n + 1); IF c%ROWCOUNT = 1 AND c%ISOPEN THEN INSERT INTO o VALUES (99); END IF; CLOSE c; END;");
        AssertRows(Read(context, "SELECT v FROM o ORDER BY v"), "10", "20", "21", "99");

        Exec(context, "DELETE FROM o");
        Exec(context, "DECLARE TYPE pair IS RECORD (a NUMBER, b NUMBER := 5); p pair; q pair; rc SYS_REFCURSOR; "
            + "BEGIN SELECT id, n INTO p FROM t WHERE id = 1; q := p; q.b := q.b + p.a; INSERT INTO o VALUES (q.b); "
            + "OPEN rc FOR SELECT n, id FROM t WHERE id = 2; FETCH rc INTO p; CLOSE rc; INSERT INTO o VALUES (p.a); END;");
        AssertRows(Read(context, "SELECT v FROM o ORDER BY v"), "11", "20");

        Exec(context, "CREATE TYPE point AS OBJECT (x NUMBER, y NUMBER)");
        Exec(context, "DECLARE p point := point(3, 4); BEGIN INSERT INTO o VALUES (p.x * p.y); p := point(5, p.x); INSERT INTO o VALUES (p.x + p.y); END;");
        AssertRows(Read(context, "SELECT v FROM o WHERE v IN (12, 8) ORDER BY v"), "8", "12");
        ExpectEngineError(context, "CREATE TABLE shapes (p point)");

        Exec(context, "DECLARE TYPE totals IS TABLE OF NUMBER INDEX BY VARCHAR2(10); m totals; k VARCHAR2(10); "
            + "BEGIN m('b') := 2; m('a') := 1; m('a') := m('a') + 10; m('c') := 3; m.DELETE('c'); k := m.FIRST; "
            + "WHILE k IS NOT NULL LOOP INSERT INTO o VALUES (m(k) * 100); k := m.NEXT(k); END LOOP; "
            + "IF m.EXISTS('a') AND m.COUNT = 2 THEN INSERT INTO o VALUES (-1); END IF; END;");
        AssertRows(Read(context, "SELECT v FROM o WHERE v >= 100 OR v < 0 ORDER BY v"), "-1", "200", "1100");
    }

    [TestMethod]
    public void ExceptionConditions()
    {
        using var oracle = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(oracle, "CREATE TABLE t (n number)");
        Exec(oracle, "INSERT INTO t VALUES (1)");
        Exec(oracle, "INSERT INTO t VALUES (2)");
        Exec(oracle, "CREATE TABLE log (what varchar2(30))");
        Exec(oracle, "DECLARE v NUMBER; boom EXCEPTION; BEGIN "
            + "BEGIN v := 1 / 0; EXCEPTION WHEN ZERO_DIVIDE THEN INSERT INTO log VALUES ('zero'); END; "
            + "BEGIN SELECT n INTO v FROM t; EXCEPTION WHEN TOO_MANY_ROWS THEN INSERT INTO log VALUES ('many'); END; "
            + "BEGIN SELECT n INTO v FROM t WHERE n = 9; EXCEPTION WHEN NO_DATA_FOUND THEN INSERT INTO log VALUES ('none'); END; "
            + "BEGIN v := TO_NUMBER('x'); EXCEPTION WHEN VALUE_ERROR THEN INSERT INTO log VALUES ('value'); END; "
            + "BEGIN BEGIN RAISE boom; EXCEPTION WHEN boom THEN INSERT INTO log VALUES ('boom'); RAISE; END; "
            + "EXCEPTION WHEN boom THEN INSERT INTO log VALUES ('again'); END; END;");
        AssertRows(Read(oracle, "SELECT what FROM log"), "zero", "many", "none", "value", "again");

        Exec(oracle, "DROP TABLE log");
        Exec(oracle, "DROP TABLE t");
        using var postgres = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(postgres, "CREATE TABLE p (n int)");
        Exec(postgres, "INSERT INTO p VALUES (1), (2)");
        Exec(postgres, "CREATE TABLE plog (what text)");
        Exec(postgres, "DO $$ DECLARE v int; BEGIN "
            + "BEGIN v := 1 / 0; EXCEPTION WHEN division_by_zero THEN INSERT INTO plog VALUES ('zero'); END; "
            + "BEGIN SELECT n INTO STRICT v FROM p; EXCEPTION WHEN too_many_rows THEN INSERT INTO plog VALUES ('many'); END; "
            + "BEGIN RAISE EXCEPTION 'x'; EXCEPTION WHEN raise_exception THEN INSERT INTO plog VALUES ('raised'); END; "
            + "BEGIN RAISE unique_violation; EXCEPTION WHEN SQLSTATE '23505' THEN INSERT INTO plog VALUES ('state'); "
            + "WHEN OTHERS THEN INSERT INTO plog VALUES ('other'); END; END $$");
        AssertRows(Read(postgres, "SELECT what FROM plog"), "zero", "many", "raised", "state");
    }

    [TestMethod]
    public void Oracle_PackageTypesCursorsInitialisation_AndUnqualifiedCalls()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(context, "CREATE TABLE t (n number)");
        Exec(context, "INSERT INTO t VALUES (1)");
        Exec(context, "INSERT INTO t VALUES (2)");
        Exec(context, "CREATE TABLE o (v number)");
        Exec(context, "CREATE PACKAGE pk AS TYPE pair IS RECORD (a NUMBER, b NUMBER); PROCEDURE run; END pk;");
        Exec(context, "CREATE PACKAGE BODY pk AS factor NUMBER; CURSOR c IS SELECT n FROM t ORDER BY n; "
            + "FUNCTION scaled(x NUMBER) RETURN NUMBER IS BEGIN RETURN x * factor; END scaled; "
            + "FUNCTION twice(x NUMBER) RETURN NUMBER IS BEGIN RETURN scaled(x) * 2; END; "
            + "PROCEDURE put(x NUMBER) IS BEGIN INSERT INTO o VALUES (x); END; "
            + "PROCEDURE run IS p pair; v NUMBER; BEGIN p.a := 7; put(p.a); FOR r IN c LOOP put(twice(r.n)); END LOOP; "
            + "OPEN c; FETCH c INTO v; step; CLOSE c; END; "
            + "PROCEDURE step IS v NUMBER; BEGIN FETCH c INTO v; put(v * 1000); END; "
            + "BEGIN factor := 10; END pk;");
        Exec(context, "BEGIN pk.run; END;");

        AssertRows(Read(context, "SELECT v FROM o ORDER BY v"), "7", "20", "40", "2000");
        AssertRows(Read(context, "SELECT pk.twice(3) FROM dual"), "60");
    }

    [TestMethod]
    public void PostgreSql_PreparedStatements_AndShow()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Seed(context);
        Exec(context, "PREPARE add (int, int) AS INSERT INTO t VALUES ($1, $2)");
        Exec(context, "PREPARE find AS SELECT n FROM t WHERE id = $1");
        Exec(context, "EXECUTE add(4, 40)");
        AssertRows(Read(context, "EXECUTE find(4)"), "40");
        ExpectEngineError(context, "EXECUTE find(1, 2)");
        ExpectEngineError(context, "PREPARE find AS SELECT 1");
        Exec(context, "DEALLOCATE find");
        ExpectEngineError(context, "EXECUTE find(4)");
        Exec(context, "DEALLOCATE ALL");
        ExpectEngineError(context, "EXECUTE add(5, 50)");

        AssertRows(Read(context, "SHOW server_encoding"), "UTF8");
        Exec(context, "SET statement_timeout = 5000");
        AssertRows(Read(context, "SHOW statement_timeout"), "5000");
        Exec(context, "RESET statement_timeout");
        AssertRows(Read(context, "SHOW statement_timeout"), "0");
        Exec(context, "SET app.tenant = 'a'");
        AssertRows(Read(context, "SHOW app.tenant"), "a");
        Assert.IsTrue(Read(context, "SHOW ALL").Count > 5);
        ExpectEngineError(context, "SHOW nonsense");
    }

    [TestMethod]
    public void PostgreSql_ListenAndNotify()
    {
        using var listener = Open(RelationalInMemoryCompatibility.PostgreSql);
        using var sender = Open(RelationalInMemoryCompatibility.PostgreSql);
        var received = new List<string>();
        Connection(listener).Notification += (_, e) => received.Add(e.Channel + ":" + e.Payload);

        Exec(sender, "NOTIFY jobs, 'lost'");
        Exec(listener, "LISTEN jobs");
        Exec(sender, "NOTIFY Jobs, 'a'");
        Exec(sender, "BEGIN");
        Exec(sender, "NOTIFY jobs, 'b'");
        Exec(sender, "NOTIFY jobs, 'b'");
        Exec(sender, "SAVEPOINT s");
        Exec(sender, "NOTIFY jobs, 'undone'");
        Exec(sender, "ROLLBACK TO SAVEPOINT s");
        Assert.AreEqual(1, received.Count);
        Exec(sender, "COMMIT");
        Exec(sender, "BEGIN");
        Exec(sender, "NOTIFY jobs, 'rolled back'");
        Exec(sender, "ROLLBACK");
        Exec(sender, "SELECT pg_notify('jobs', 'c')");
        Exec(listener, "UNLISTEN *");
        Exec(sender, "NOTIFY jobs, 'd'");

        CollectionAssert.AreEqual(new[] { "jobs:a", "jobs:b", "jobs:c" }, received);
    }

    [TestMethod]
    public void MySql_PreparedStatements_AndUtilityCommands()
    {
        using var context = Open(RelationalInMemoryCompatibility.MySql);
        Exec(context, "CREATE TABLE t (id int primary key auto_increment, name varchar(20) NOT NULL DEFAULT 'x', n int)");
        Exec(context, "CREATE INDEX ix_n ON t (n)");
        Exec(context, "PREPARE add FROM 'INSERT INTO t (name, n) VALUES (?, ?)'");
        Exec(context, "CREATE PROCEDURE fill() BEGIN PREPARE q FROM 'INSERT INTO t (name) VALUES (''?'')'; EXECUTE q; DEALLOCATE PREPARE q; END");
        using (var command = Connection(context).CreateCommand())
        {
            command.CommandText = "EXECUTE add USING @a, @b";
            foreach (var (name, value) in new (string, object)[] { ("@a", "one"), ("@b", 1) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }

            Assert.AreEqual(1, command.ExecuteNonQuery());
        }

        Exec(context, "CALL fill()");
        Exec(context, "DROP PREPARE add");
        ExpectEngineError(context, "EXECUTE add");

        var columns = Read(context, "DESCRIBE t");
        CollectionAssert.AreEqual(new[] { "id|PRI", "name|", "n|MUL" }, columns.Select(r => r[0] + "|" + r[3]).ToArray());
        Assert.AreEqual(1, Read(context, "SHOW COLUMNS FROM t LIKE 'na%'").Count);
        StringAssert.Contains((string)Read(context, "SHOW CREATE TABLE t")[0][1]!, "KEY `ix_n` (`n`)");

        Exec(context, "HANDLER t OPEN AS h");
        AssertRows(Read(context, "SELECT 1"), "1");
        Assert.AreEqual("one", Read(context, "HANDLER h READ FIRST")[0][1]);
        Assert.AreEqual("?", Read(context, "HANDLER h READ NEXT")[0][1]);
        Assert.AreEqual(0, Read(context, "HANDLER h READ NEXT").Count);
        Exec(context, "HANDLER h CLOSE");
        ExpectEngineError(context, "HANDLER h READ NEXT");

        Exec(context, "RENAME TABLE t TO u");
        AssertRows(Read(context, "SELECT COUNT(*) FROM u"), "2");
    }

    [TestMethod]
    public void Oracle_Flashback_AndDialectGates()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(context, "CREATE TABLE t (id number primary key)");
        Exec(context, "INSERT INTO t VALUES (1)");
        Exec(context, "DROP TABLE t");
        ExpectEngineError(context, "SELECT * FROM t");
        Exec(context, "FLASHBACK TABLE t TO BEFORE DROP RENAME TO u");
        AssertRows(Read(context, "SELECT id FROM u"), "1");
        ExpectEngineError(context, "INSERT INTO u VALUES (1)");
        Exec(context, "DROP TABLE u PURGE");
        ExpectEngineError(context, "FLASHBACK TABLE u TO BEFORE DROP");
        ExpectEngineError(context, "PRINT 'x'");
        ExpectEngineError(context, "LISTEN a");
    }

    [TestMethod]
    public void Sqlite_AttachIsRefused()
    {
        using var context = OpenEngine();
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ExpectEngineError(context, "ATTACH DATABASE ':memory:' AS aux").Code);
    }
}
