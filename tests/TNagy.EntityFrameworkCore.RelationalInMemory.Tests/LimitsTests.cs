using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Column and object privileges, DENY, ownership, disabled constraints, deferrable keys, EXPLAIN and text search.</summary>
[TestClass]
public sealed class LimitsTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility Oracle = RelationalInMemoryCompatibility.Oracle;

    private TestDbContext Open(RelationalInMemoryCompatibility dialect = Pg, string? name = null, params string[] setup)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(name ?? DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        context.Database.OpenConnection();
        foreach (var sql in setup)
        {
            Exec(context, sql);
        }

        return context;
    }

    private void Fails(DbContext context, RelationalInMemoryErrorCode code, string sql) =>
        Assert.AreEqual(code, ExpectEngineError(context, sql).Code, sql);

    private void Denied(DbContext context, string sql) => Fails(context, RelationalInMemoryErrorCode.PermissionDenied, sql);

    private TestDbContext OpenStaff() => Open(Pg, null,
        "CREATE TABLE staff (id integer PRIMARY KEY, name text, salary integer)",
        "INSERT INTO staff VALUES (1, 'ann', 100), (2, 'bob', 200)",
        "CREATE ROLE clerk");

    [TestMethod]
    public void ColumnPrivileges_LimitReadingAndWriting()
    {
        using var context = OpenStaff();
        Exec(context, "GRANT SELECT (id, name), UPDATE (name), INSERT (id, name) ON staff TO clerk");
        Exec(context, "SET ROLE clerk");
        AssertRows(Read(context, "SELECT id, name FROM staff WHERE id = 1"), "1|ann");
        AssertRows(Read(context, "SELECT count(*) FROM staff"), "2");
        foreach (var sql in new[]
        {
            "SELECT * FROM staff", "SELECT salary FROM staff", "SELECT id FROM staff WHERE salary = 100",
            "SELECT id FROM staff ORDER BY salary", "SELECT max(s.salary) FROM staff s",
            "SELECT id FROM staff WHERE EXISTS (SELECT 1 FROM staff x WHERE x.salary > 0)",
            "UPDATE staff SET salary = 1", "UPDATE staff SET name = salary", "UPDATE staff SET name = 'x' WHERE salary = 100",
            "UPDATE staff SET name = 'x' RETURNING salary", "INSERT INTO staff VALUES (3, 'c', 1)", "DELETE FROM staff",
        })
        {
            Denied(context, sql);
        }

        Exec(context, "UPDATE staff SET name = 'eve' WHERE id = 2");
        Exec(context, "INSERT INTO staff (id, name) VALUES (3, 'cat')");
        Exec(context, "RESET ROLE");
        AssertRows(Read(context, "SELECT name, salary FROM staff WHERE id = 2"), "eve|200");

        Exec(context, "ALTER TABLE staff RENAME COLUMN name TO full_name");
        Exec(context, "SET ROLE clerk");
        AssertRows(Read(context, "SELECT full_name FROM staff WHERE id = 1"), "ann");
        Exec(context, "RESET ROLE");
        Exec(context, "REVOKE SELECT ON staff FROM clerk");
        Exec(context, "SET ROLE clerk");
        Denied(context, "SELECT id FROM staff");
    }

    [TestMethod]
    public void Deny_BeatsGrants_InSqlServerOnly()
    {
        using var context = Open(SqlServer, null,
            "CREATE TABLE p (id int, secret int)", "INSERT INTO p VALUES (1, 2)", "CREATE ROLE readers", "CREATE USER u",
            "ALTER ROLE readers ADD MEMBER u", "GRANT SELECT ON p TO readers", "DENY SELECT ON p (secret) TO u");
        Exec(context, "EXECUTE AS USER = 'u'");
        AssertRows(Read(context, "SELECT id FROM p"), "1");
        Denied(context, "SELECT secret FROM p");
        Exec(context, "REVERT");
        Exec(context, "DENY SELECT ON p TO u");
        Exec(context, "EXECUTE AS USER = 'u'");
        Denied(context, "SELECT id FROM p");
        Exec(context, "REVERT");
        Exec(context, "REVOKE SELECT ON p FROM u");
        Exec(context, "EXECUTE AS USER = 'u'");
        AssertRows(Read(context, "SELECT id, secret FROM p"), "1|2");

        using var postgres = Open(Pg, "pg", "CREATE TABLE p (id int)", "CREATE ROLE u");
        Fails(postgres, RelationalInMemoryErrorCode.NotSupported, "DENY SELECT ON p TO u");
    }

    [TestMethod]
    public void Schemas_Routines_AndSequences_AreChecked()
    {
        using var context = Open(Pg, null,
            "CREATE SCHEMA app", "CREATE TABLE app.t (id integer)", "CREATE SEQUENCE s",
            "CREATE FUNCTION twice(x integer) RETURNS integer LANGUAGE sql AS 'SELECT x * 2'",
            "CREATE ROLE r", "GRANT SELECT ON app.t TO r");
        Exec(context, "SET ROLE r");
        Denied(context, "SELECT * FROM app.t");
        Denied(context, "SELECT nextval('s')");
        AssertRows(Read(context, "SELECT twice(2)"), "4");
        Exec(context, "RESET ROLE");
        Exec(context, "GRANT USAGE ON SCHEMA app TO r");
        Exec(context, "GRANT USAGE ON SEQUENCE s TO r");
        Exec(context, "REVOKE EXECUTE ON FUNCTION twice(integer) FROM PUBLIC");
        Exec(context, "SET ROLE r");
        AssertRows(Read(context, "SELECT * FROM app.t"));
        AssertRows(Read(context, "SELECT nextval('s')"), "1");
        Denied(context, "SELECT twice(2)");
        Exec(context, "RESET ROLE");
        Exec(context, "GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA public TO r");
        Exec(context, "SET ROLE r");
        AssertRows(Read(context, "SELECT twice(2)"), "4");
    }

    [TestMethod]
    public void SqlServerProcedures_NeedExecute_AndSchemaGrantsCoverTables()
    {
        using var context = Open(SqlServer, null,
            "CREATE TABLE app.t (id int)", "INSERT INTO app.t VALUES (7)", "CREATE PROCEDURE p AS SELECT 1", "CREATE USER u");
        Exec(context, "EXECUTE AS USER = 'u'");
        Denied(context, "EXEC p");
        Exec(context, "REVERT");
        Exec(context, "GRANT EXECUTE ON p TO u");
        Exec(context, "GRANT SELECT ON SCHEMA::app TO u");
        Exec(context, "EXECUTE AS USER = 'u'");
        AssertRows(Read(context, "EXEC p"), "1");
        AssertRows(Read(context, "SELECT id FROM app.t"), "7");
    }

    [TestMethod]
    public void SchemaGrants_DoNotReachTables_OutsideSqlServerAndMySql()
    {
        using var context = OpenStaff();
        Exec(context, "GRANT ALL ON SCHEMA public TO clerk");
        Fails(context, RelationalInMemoryErrorCode.NotSupported, "GRANT SELECT ON SCHEMA public TO clerk");
        Exec(context, "SET ROLE clerk");
        Denied(context, "SELECT id FROM staff");
    }

    [TestMethod]
    public void Owners_HaveEveryRightOnTheirTable()
    {
        using var context = OpenStaff();
        Exec(context, "CREATE ROLE other");
        Exec(context, "ALTER TABLE staff ENABLE ROW LEVEL SECURITY");
        Exec(context, "ALTER TABLE staff OWNER TO clerk");
        Fails(context, RelationalInMemoryErrorCode.InvalidValue, "DROP ROLE clerk");
        Fails(context, RelationalInMemoryErrorCode.NotFound, "ALTER TABLE staff OWNER TO nobody");
        Exec(context, "SET ROLE clerk");
        AssertRows(Read(context, "SELECT count(*) FROM staff"), "2");
        Exec(context, "GRANT SELECT ON staff TO other");
        Exec(context, "RESET ROLE");
        Exec(context, "ALTER TABLE staff FORCE ROW LEVEL SECURITY");
        Exec(context, "SET ROLE clerk");
        AssertRows(Read(context, "SELECT count(*) FROM staff"), "0");
        Exec(context, "SET ROLE other");
        Denied(context, "DROP TABLE staff");
        Exec(context, "SET ROLE clerk");
        Exec(context, "DROP TABLE staff");
    }

    [TestMethod]
    public void RenamingATableKeepsItsRowLevelSecurity()
    {
        using var context = OpenStaff();
        Exec(context, "GRANT SELECT ON staff TO clerk");
        Exec(context, "ALTER TABLE staff ENABLE ROW LEVEL SECURITY");
        Exec(context, "CREATE POLICY mine ON staff USING (name = 'ann')");
        Exec(context, "ALTER TABLE staff RENAME TO people");
        Exec(context, "SET ROLE clerk");
        AssertRows(Read(context, "SELECT id FROM people"), "1");
    }

    [TestMethod]
    public void SqlServer_ConstraintsCanBeDisabled_AndAddedWithoutChecking()
    {
        using var context = Open(SqlServer, null,
            "CREATE TABLE p (id int PRIMARY KEY)", "INSERT INTO p VALUES (1)",
            "CREATE TABLE c (id int, p int, v int)", "INSERT INTO c VALUES (1, 9, -1)",
            "ALTER TABLE c WITH NOCHECK ADD CONSTRAINT fk FOREIGN KEY (p) REFERENCES p (id), CONSTRAINT ck CHECK (v > 0)");
        Fails(context, RelationalInMemoryErrorCode.ForeignKeyViolation, "INSERT INTO c VALUES (2, 9, 1)");
        Fails(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO c VALUES (2, 1, 0)");
        Exec(context, "ALTER TABLE c NOCHECK CONSTRAINT ALL");
        Exec(context, "INSERT INTO c VALUES (2, 9, 0)");
        Fails(context, RelationalInMemoryErrorCode.CheckViolation, "ALTER TABLE c WITH CHECK CHECK CONSTRAINT ck");
        Exec(context, "ALTER TABLE c CHECK CONSTRAINT ALL");
        Fails(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO c VALUES (3, 1, 0)");
        Exec(context, "DELETE FROM c");
        Exec(context, "ALTER TABLE c WITH CHECK CHECK CONSTRAINT ALL");

        Exec(context, "ALTER TABLE c ADD CONSTRAINT df DEFAULT 5 FOR v");
        Exec(context, "ALTER TABLE c DROP CONSTRAINT df");
        Exec(context, "INSERT INTO c (id) VALUES (4)");
        AssertRows(Read(context, "SELECT v FROM c"), "NULL");
    }

    [TestMethod]
    public void PostgreSql_NotValid_Validate_AndTriggers()
    {
        using var context = Open(Pg, null,
            "CREATE TABLE p (id integer PRIMARY KEY)", "CREATE TABLE c (id integer, p integer)", "INSERT INTO c VALUES (1, 9)",
            "ALTER TABLE c ADD CONSTRAINT fk FOREIGN KEY (p) REFERENCES p (id) NOT VALID");
        Fails(context, RelationalInMemoryErrorCode.ForeignKeyViolation, "ALTER TABLE c VALIDATE CONSTRAINT fk");
        Fails(context, RelationalInMemoryErrorCode.ForeignKeyViolation, "INSERT INTO c VALUES (2, 8)");
        Exec(context, "ALTER TABLE c DISABLE TRIGGER ALL");
        Exec(context, "INSERT INTO c VALUES (2, 8)");
        Exec(context, "ALTER TABLE c ENABLE TRIGGER ALL");
        Fails(context, RelationalInMemoryErrorCode.ForeignKeyViolation, "INSERT INTO c VALUES (3, 7)");
        Exec(context, "DELETE FROM c");
        Exec(context, "ALTER TABLE c VALIDATE CONSTRAINT fk");
    }

    [TestMethod]
    public void DisabledTriggers_DoNotFire()
    {
        using var context = Open(SqlServer, null,
            "CREATE TABLE t (id int)", "CREATE TABLE log (id int)",
            "CREATE TRIGGER tr ON t AFTER INSERT AS INSERT INTO log SELECT id FROM inserted");
        Exec(context, "DISABLE TRIGGER tr ON t");
        Exec(context, "INSERT INTO t VALUES (1)");
        Exec(context, "ALTER TABLE t ENABLE TRIGGER tr");
        Exec(context, "INSERT INTO t VALUES (2)");
        AssertRows(Read(context, "SELECT id FROM log"), "2");
    }

    [TestMethod]
    public void Oracle_DisableAndEnableConstraint()
    {
        using var context = Open(Oracle, null, "CREATE TABLE t (v number, CONSTRAINT ck CHECK (v > 0))");
        Exec(context, "ALTER TABLE t DISABLE CONSTRAINT ck");
        Exec(context, "INSERT INTO t VALUES (-1)");
        Fails(context, RelationalInMemoryErrorCode.CheckViolation, "ALTER TABLE t ENABLE CONSTRAINT ck");
        Exec(context, "ALTER TABLE t ENABLE NOVALIDATE CONSTRAINT ck");
        Fails(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO t VALUES (-2)");
    }

    [TestMethod]
    public void MySql_ForeignKeyChecks()
    {
        using var context = Open(MySql, null,
            "CREATE TABLE p (id int PRIMARY KEY)", "CREATE TABLE c (p int, FOREIGN KEY (p) REFERENCES p (id))");
        Exec(context, "SET FOREIGN_KEY_CHECKS = 0");
        Exec(context, "INSERT INTO c VALUES (1)");
        Exec(context, "SET @@session.foreign_key_checks = 1");
        Fails(context, RelationalInMemoryErrorCode.ForeignKeyViolation, "INSERT INTO c VALUES (2)");
    }

    [TestMethod]
    public void DeferrableKeys_AreCheckedAtTheEndOfTheStatementOrTheTransaction()
    {
        using var context = Open(Pg, null,
            "CREATE TABLE t (id integer PRIMARY KEY DEFERRABLE, pos integer, CONSTRAINT u UNIQUE (pos) DEFERRABLE INITIALLY DEFERRED)",
            "INSERT INTO t VALUES (1, 1), (2, 2)");
        // Every row passes through a taken value, which only a check at the end allows.
        Exec(context, "UPDATE t SET id = id + 1");
        Fails(context, RelationalInMemoryErrorCode.PrimaryKeyViolation, "UPDATE t SET id = 2");
        Fails(context, RelationalInMemoryErrorCode.UniqueViolation, "INSERT INTO t VALUES (9, 1)");

        Exec(context, "BEGIN");
        Exec(context, "UPDATE t SET pos = 2 WHERE id = 2");
        Exec(context, "UPDATE t SET pos = 1 WHERE id = 3");
        Exec(context, "COMMIT");
        AssertRows(Read(context, "SELECT id, pos FROM t ORDER BY id"), "2|2", "3|1");

        Exec(context, "BEGIN");
        Exec(context, "UPDATE t SET pos = 1");
        Fails(context, RelationalInMemoryErrorCode.UniqueViolation, "COMMIT");
    }

    [TestMethod]
    public void SecurityAndConstraintState_SurviveABackup()
    {
        using var context = Open(Pg, null,
            "CREATE TABLE t (id integer PRIMARY KEY DEFERRABLE, v integer, secret integer)", "INSERT INTO t VALUES (1, -1, 2)",
            "ALTER TABLE t ADD CONSTRAINT ck CHECK (v > 0) NOT VALID", "CREATE ROLE r", "CREATE ROLE o",
            "GRANT SELECT (id, v) ON t TO r", "ALTER TABLE t OWNER TO o",
            "CREATE FUNCTION one() RETURNS integer LANGUAGE sql AS 'SELECT 1'", "REVOKE EXECUTE ON FUNCTION one FROM PUBLIC");
        using var copy = Open(Pg, "copy");
        using var backup = new MemoryStream();
        context.Database.BackupToXml(backup);
        backup.Position = 0;
        copy.Database.RestoreFromXml(backup);

        Fails(copy, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO t VALUES (2, -1, 0)");
        Fails(copy, RelationalInMemoryErrorCode.PrimaryKeyViolation, "INSERT INTO t VALUES (1, 1, 0)");
        Exec(copy, "SET ROLE r");
        AssertRows(Read(copy, "SELECT id, v FROM t"), "1|-1");
        Denied(copy, "SELECT secret FROM t");
        Denied(copy, "SELECT one()");
        Exec(copy, "SET ROLE o");
        AssertRows(Read(copy, "SELECT secret FROM t"), "2");
    }

    [TestMethod]
    public void Explain_NamesTheAccessPath()
    {
        using var context = Open(Pg, null, "CREATE TABLE t (id integer PRIMARY KEY, a integer, b integer)", "CREATE INDEX ia ON t (a)");
        string Plan(string sql) => string.Join("; ", Read(context, "EXPLAIN " + sql).Select(r => r[3]));
        Assert.AreEqual("SEARCH t USING PRIMARY KEY (id=?)", Plan("SELECT * FROM t WHERE id = 1"));
        Assert.AreEqual("SEARCH t USING INDEX ia (a=?)", Plan("UPDATE t SET b = 1 WHERE a = 1"));
        Assert.AreEqual("SCAN t", Plan("DELETE FROM t WHERE b = 1"));
        Assert.AreEqual("SCAN t; NESTED LOOP INNER JOIN; SCAN t", Plan("SELECT 1 FROM t x JOIN t y ON x.id = y.id WHERE x.id = 1"));
    }

    [TestMethod]
    public void TextSearch_OtherConfigurations()
    {
        using var context = Open();
        string Scalar(string sql) => Convert.ToString(Read(context, sql).Single()[0], System.Globalization.CultureInfo.InvariantCulture)!.TrimStart('\uE001', '\uE002', '\uE003');
        Assert.AreEqual("'dogs' 'the'", Scalar("SELECT to_tsvector('simple', 'The dogs')"));
        Assert.AreEqual("'aufeinand' 'haus' 'kategori'", Scalar("SELECT to_tsvector('german', 'die Häuser aufeinander Kategorien')"));
        Assert.AreEqual("'bil' 'hus'", Scalar("SELECT to_tsvector('swedish', 'bilarna och husen')"));
        AssertRows(Read(context, "SELECT to_tsvector('german', 'viele Häuser') @@ to_tsquery('german', 'haus')"), "1");
        AssertRows(Read(context, "SELECT to_tsvector('simple', 'running') @@ plainto_tsquery('simple', 'run')"), "0");
        Fails(context, RelationalInMemoryErrorCode.NotSupported, "SELECT to_tsvector('french', 'x')");
    }
}
