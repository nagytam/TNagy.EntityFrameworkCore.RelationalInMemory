using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>PL/pgSQL, PL/SQL and MySQL compound statements: blocks, loops, cursors, handlers and trigger functions.</summary>
[TestClass]
public class ProceduralLanguageTests : SqlFeatureTestBase
{
    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    // Exec and Read format their text, so the tests run PL/SQL, which holds no braces, as plain commands.
    [TestMethod]
    public void PlPgSql_DoBlocks_Functions_AndTriggerFunctions()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(context, "CREATE TABLE t (id int primary key, n int, updated int DEFAULT 0)");
        Exec(context, "CREATE TABLE log (id serial primary key, what text)");
        Exec(context, "DO $$ DECLARE i int := 0; BEGIN FOR i IN 1..3 LOOP INSERT INTO t (id, n) VALUES (i, i * 10); END LOOP; END $$");
        AssertRows(Read(context, "SELECT COUNT(*), SUM(n) FROM t"), "3|60");

        Exec(context, "CREATE FUNCTION upto(lim int) RETURNS int AS $$ DECLARE r record; acc int := 0; BEGIN "
            + "FOR r IN SELECT n FROM t WHERE id <= lim LOOP acc := acc + r.n; END LOOP; "
            + "IF acc > 25 THEN RETURN acc; ELSIF acc > 5 THEN RETURN -acc; ELSE RETURN 0; END IF; END $$ LANGUAGE plpgsql");
        AssertRows(Read(context, "SELECT upto(0), upto(1), upto(3)"), "0|-10|60");

        Exec(context, "CREATE FUNCTION stamp() RETURNS trigger AS $$ BEGIN IF NEW.n < 0 THEN RAISE EXCEPTION 'negative %', NEW.n; END IF; "
            + "NEW.updated := OLD.updated + 1; INSERT INTO log (what) VALUES (TG_OP || ':' || NEW.id); RETURN NEW; END $$ LANGUAGE plpgsql");
        Exec(context, "CREATE TRIGGER tr BEFORE UPDATE ON t FOR EACH ROW EXECUTE FUNCTION stamp()");
        Exec(context, "UPDATE t SET n = n + 1 WHERE id = 1");
        AssertRows(Read(context, "SELECT n, updated FROM t WHERE id = 1"), "11|1");
        AssertRows(Read(context, "SELECT what FROM log"), "UPDATE:1");
        StringAssert.Contains(ExpectEngineError(context, "UPDATE t SET n = -1 WHERE id = 1").Message, "negative -1");

        Exec(context, "CREATE PROCEDURE q() LANGUAGE plpgsql AS $$ DECLARE k int := 0; BEGIN LOOP k := k + 1; EXIT WHEN k >= 3; END LOOP; "
            + "WHILE k < 5 LOOP k := k + 1; END LOOP; INSERT INTO log (what) VALUES ('k=' || k); "
            + "BEGIN INSERT INTO t (id) VALUES (1); EXCEPTION WHEN unique_violation THEN INSERT INTO log (what) VALUES ('dup'); END; END $$");
        Exec(context, "CALL q()");
        AssertRows(Read(context, "SELECT what FROM log ORDER BY id"), "UPDATE:1", "k=5", "dup");
    }

    [TestMethod]
    public void PlSql_AnonymousBlocks_AndProceduresWithCursors()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(context, "CREATE TABLE t (id number primary key, n number)");
        Exec(context, "DECLARE v NUMBER; BEGIN INSERT INTO t VALUES (1, 5); SELECT n INTO v FROM t WHERE id = 1; "
            + "IF v = 5 THEN INSERT INTO t VALUES (2, v + 1); END IF; FOR i IN REVERSE 3..4 LOOP INSERT INTO t VALUES (i, i); END LOOP; END;");
        AssertRows(Read(context, "SELECT id, n FROM t ORDER BY id"), "1|5", "2|6", "3|3", "4|4");

        Exec(context, "CREATE PROCEDURE add_all(bonus IN NUMBER, total OUT NUMBER) IS acc NUMBER := 0; CURSOR c IS SELECT n FROM t; v NUMBER; "
            + "BEGIN OPEN c; LOOP FETCH c INTO v; EXIT WHEN c%NOTFOUND; acc := acc + v; END LOOP; CLOSE c; total := acc + bonus; END");
        AssertRows(Read(context, "CALL add_all(100, 0)"), "118");

        Exec(context, "BEGIN INSERT INTO t VALUES (1, 1); EXCEPTION WHEN DUP_VAL_ON_INDEX THEN INSERT INTO t VALUES (9, 9); END;");
        AssertRows(Read(context, "SELECT COUNT(*) FROM t"), "5");
    }

    [TestMethod]
    public void MySql_CompoundStatements_AndTSqlCursors()
    {
        using var context = Open(RelationalInMemoryCompatibility.MySql);
        Exec(context, "CREATE TABLE t (id int primary key, n int)");
        Exec(context, "CREATE PROCEDURE fill(IN lim INT, OUT total INT) BEGIN DECLARE i INT DEFAULT 0; DECLARE done INT DEFAULT 0; DECLARE v INT; "
            + "DECLARE c CURSOR FOR SELECT n FROM t; DECLARE CONTINUE HANDLER FOR NOT FOUND SET done = 1; SET total = 0; "
            + "WHILE i < lim DO SET i = i + 1; INSERT INTO t VALUES (i, i); END WHILE; "
            + "OPEN c; read_loop: LOOP FETCH c INTO v; IF done = 1 THEN LEAVE read_loop; END IF; SET total = total + v; END LOOP; CLOSE c; "
            + "REPEAT SET i = i - 1; UNTIL i <= 0 END REPEAT; END");
        Exec(context, "CALL fill(4, @x)");
        AssertRows(Read(context, "CALL fill(0, 0)"), "10");

        Exec(context, "CREATE FUNCTION dbl(a INT) RETURNS INT BEGIN DECLARE r INT; SET r = a * 2; RETURN r; END");
        AssertRows(Read(context, "SELECT dbl(21)"), "42");
    }

    [TestMethod]
    public void DynamicSql_AndOutputInto()
    {
        using var sqlServer = Open(RelationalInMemoryCompatibility.SqlServer);
        Exec(sqlServer, "CREATE TABLE t (id int primary key, n int)");
        Exec(sqlServer, "CREATE TABLE audit (id int, n int)");
        Exec(sqlServer, "INSERT INTO t OUTPUT inserted.id, inserted.n INTO audit VALUES (1, 10)");
        Exec(sqlServer, "EXEC ('INSERT INTO t VALUES (2, 20)')");
        AssertRows(Read(sqlServer, "EXEC sp_executesql N'SELECT n FROM t WHERE id = @k', N'@k int', @k = 2"), "20");
        AssertRows(Read(sqlServer, "SELECT id, n FROM audit"), "1|10");

        Exec(sqlServer, "DROP TABLE t");
        using var postgres = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(postgres, "CREATE TABLE s (id int primary key)");
        Exec(postgres, "DO $$ BEGIN EXECUTE 'INSERT INTO s VALUES (1)'; END $$");
        AssertRows(Read(postgres, "SELECT id FROM s"), "1");
    }

    [TestMethod]
    public void Oracle_Packages_Collections_Defaults_AndUsing()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(context, "CREATE TABLE t (a number)");
        Exec(context, "CREATE TABLE u (id number, n number)");
        Exec(context, "INSERT INTO t VALUES (1)");
        Exec(context, "CREATE PROCEDURE p IS BEGIN INSERT INTO t VALUES (2); END;");
        Exec(context, "BEGIN p; END;");
        Exec(context, "BEGIN EXECUTE IMMEDIATE 'INSERT INTO t VALUES (:1)' USING 5; END;");
        Exec(context, "CREATE PACKAGE pk AS PROCEDURE fill(k number); FUNCTION twice(x number DEFAULT 4) RETURN number; END pk;");
        Exec(context, "CREATE PACKAGE BODY pk AS PROCEDURE fill(k number) IS TYPE nums IS TABLE OF number INDEX BY PLS_INTEGER; v nums; "
            + "BEGIN SELECT a BULK COLLECT INTO v FROM t ORDER BY a; FORALL i IN 1..v.COUNT INSERT INTO u VALUES (v(i), k); END fill; "
            + "FUNCTION twice(x number DEFAULT 4) RETURN number IS r number; BEGIN r := x * 2; RETURN r; END twice; END pk;");
        Exec(context, "BEGIN pk.fill(7); END;");

        AssertRows(Read(context, "SELECT id, n FROM u ORDER BY id"), "1|7", "2|7", "5|7");
        AssertRows(Read(context, "SELECT pk.twice(), pk.twice(5) FROM dual"), "8|10");
    }
}
