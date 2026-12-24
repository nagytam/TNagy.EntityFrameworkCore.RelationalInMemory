using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public sealed class SchemaChangeAndSecurityPolicyTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility Oracle = RelationalInMemoryCompatibility.Oracle;

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rim-{Guid.NewGuid():N}.xml");

    [TestCleanup]
    public void DeleteFile() => File.Delete(_file);

    private TestDbContext Open(RelationalInMemoryCompatibility dialect = Pg, string suffix = "")
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName + suffix, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        context.Database.OpenConnection();
        return context;
    }

    private void Refused(DbContext context, RelationalInMemoryErrorCode code, string sql) =>
        Assert.AreEqual(code, ExpectEngineError(context, sql).Code, sql);

    [TestMethod]
    public void CreateTableLike_CopiesWhatItIsAskedTo()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE p (id integer PRIMARY KEY, n integer NOT NULL DEFAULT 7 CHECK (n > 0))");
        Exec(context, "CREATE TABLE plain (LIKE p, x text)");
        Exec(context, "INSERT INTO plain (id, n) VALUES (1, -1), (1, -1)");
        Refused(context, RelationalInMemoryErrorCode.NotNullViolation, "INSERT INTO plain (id) VALUES (2)");

        Exec(context, "CREATE TABLE full_copy (LIKE p INCLUDING ALL)");
        Exec(context, "INSERT INTO full_copy (id) VALUES (1)");
        AssertRows(Read(context, "SELECT * FROM full_copy"), "1|7");
        Refused(context, RelationalInMemoryErrorCode.PrimaryKeyViolation, "INSERT INTO full_copy (id) VALUES (1)");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO full_copy VALUES (2, -1)");

        using var mySql = Open(MySql, "my");
        Exec(mySql, "CREATE TABLE p (id int PRIMARY KEY AUTO_INCREMENT, name varchar(20))");
        Exec(mySql, "CREATE TABLE c LIKE p");
        Exec(mySql, "INSERT INTO c (name) VALUES ('a')");
        AssertRows(Read(mySql, "SELECT * FROM c"), "1|a");
    }

    [TestMethod]
    public void CreateTable_SkipsStorageOptions_AndRefusesPostgresPartitions()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE a (id integer, CONSTRAINT a_pk PRIMARY KEY (id) DEFERRABLE INITIALLY DEFERRED) WITH (fillfactor=70)");
        Refused(context, RelationalInMemoryErrorCode.NotSupported, "CREATE TABLE b (d date) PARTITION BY RANGE (d)");

        using var mySql = Open(MySql, "my");
        Exec(mySql, "CREATE TABLE q (id int) PARTITION BY HASH(id) PARTITIONS 4");
        Exec(mySql, "INSERT INTO q VALUES (1)");
    }

    [TestMethod]
    public void AlterTable_AddsAndDropsIdentity_AndRenamesConstraints()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE p (name text, CONSTRAINT ck CHECK (name <> ''))");
        Exec(context, "INSERT INTO p VALUES ('a'), ('b')");
        Exec(context, "ALTER TABLE ONLY p ADD COLUMN id integer GENERATED ALWAYS AS IDENTITY");
        Exec(context, "INSERT INTO p (name) VALUES ('c')");
        AssertRows(Read(context, "SELECT name, id FROM p ORDER BY id"), "a|1", "b|2", "c|3");
        Exec(context, "ALTER TABLE p ALTER COLUMN id RESTART WITH 10");
        Exec(context, "INSERT INTO p (name) VALUES ('d')");
        AssertRows(Read(context, "SELECT id FROM p WHERE name = 'd'"), "10");
        Exec(context, "ALTER TABLE p ALTER COLUMN id DROP IDENTITY");
        Refused(context, RelationalInMemoryErrorCode.NotNullViolation, "INSERT INTO p (name) VALUES ('e')");

        Exec(context, "ALTER TABLE p RENAME CONSTRAINT ck TO ck2");
        Exec(context, "ALTER TABLE p DROP CONSTRAINT ck2");
        Exec(context, "ALTER TABLE IF EXISTS missing ADD c integer");
        Exec(context, "ALTER TABLE p OWNER TO postgres");
        Exec(context, "ALTER TABLE p SET (fillfactor=70), ADD c integer");
        Exec(context, "ALTER TABLE p ALTER COLUMN name SET STATISTICS 10");
        AssertRows(Read(context, "SELECT count(c) FROM p"), "0");
    }

    [TestMethod]
    public void AlterTable_SqlServerLists()
    {
        using var context = Open(SqlServer);
        Exec(context, "CREATE TABLE p (id int)");
        Exec(context, "INSERT INTO p VALUES (1)");
        Exec(context, "ALTER TABLE p ADD a int, b int");
        Exec(context, "ALTER TABLE p WITH CHECK ADD CONSTRAINT ck CHECK (id > 0)");
        Exec(context, "ALTER TABLE p CHECK CONSTRAINT ck");
        Exec(context, "ALTER TABLE p ADD CONSTRAINT df DEFAULT 5 FOR a");
        Exec(context, "INSERT INTO p (id) VALUES (2)");
        AssertRows(Read(context, "SELECT id, a FROM p ORDER BY id"), "1|NULL", "2|5");
        Exec(context, "ALTER TABLE p DROP COLUMN a, b");
        AssertRows(Read(context, "SELECT * FROM p ORDER BY id"), "1", "2");
        Exec(context, "ALTER TABLE p NOCHECK CONSTRAINT ck");
        Exec(context, "INSERT INTO p (id) VALUES (-1)");
    }

    [TestMethod]
    public void AlterTable_MySqlAndOracleModify()
    {
        using var context = Open(MySql);
        Exec(context, "CREATE TABLE p (id int PRIMARY KEY, a int)");
        Exec(context, "INSERT INTO p VALUES (1, 2)");
        Exec(context, "ALTER TABLE p MODIFY id int AUTO_INCREMENT");
        Exec(context, "ALTER TABLE p CHANGE a b bigint NOT NULL DEFAULT 9");
        Exec(context, "ALTER TABLE p AUTO_INCREMENT = 100, ENGINE=InnoDB");
        Exec(context, "INSERT INTO p DEFAULT VALUES");
        AssertRows(Read(context, "SELECT id, b FROM p ORDER BY id"), "1|2", "100|9");
        Refused(context, RelationalInMemoryErrorCode.NotNullViolation, "UPDATE p SET b = NULL");

        using var oracle = Open(Oracle, "ora");
        Exec(oracle, "CREATE TABLE p (id number PRIMARY KEY)");
        Exec(oracle, "ALTER TABLE p ADD (a number, b number)");
        Exec(oracle, "ALTER TABLE p MODIFY (a DEFAULT 3 NOT NULL)");
        Exec(oracle, "INSERT INTO p (id) VALUES (1)");
        Exec(oracle, "ALTER TABLE p DROP (b)");
        AssertRows(Read(oracle, "SELECT * FROM p"), "1|3");
    }

    [TestMethod]
    public void AlterSchema_MovesTablesAndTheirGrants()
    {
        using var context = Open();
        Exec(context, "CREATE SCHEMA app");
        Exec(context, "CREATE TABLE app.x (id integer)");
        Exec(context, "CREATE ROLE ann");
        Exec(context, "GRANT SELECT ON app.x TO ann");
        Exec(context, "ALTER SCHEMA app RENAME TO api");
        Exec(context, "ALTER SCHEMA api OWNER TO postgres");
        Exec(context, "GRANT USAGE ON SCHEMA api TO ann");
        Exec(context, "SET ROLE ann");
        AssertRows(Read(context, "SELECT * FROM api.x"));
        Exec(context, "RESET ROLE");
        Exec(context, "ALTER TABLE api.x SET SCHEMA public");
        AssertRows(Read(context, "SELECT * FROM x"));

        using var sqlServer = Open(SqlServer, "ms");
        Exec(sqlServer, "CREATE TABLE p (id int)");
        Exec(sqlServer, "ALTER SCHEMA sales TRANSFER OBJECT::dbo.p");
        AssertRows(Read(sqlServer, "SELECT * FROM sales.p"));
        Exec(sqlServer, "ALTER SCHEMA dbo TRANSFER sales.p");
        AssertRows(Read(sqlServer, "SELECT * FROM p"));
    }

    [TestMethod]
    public void AlterPolicy_ChangesRolesExpressionsAndName_AndSurvivesBackup()
    {
        using (var context = Open())
        {
            Exec(context, "CREATE TABLE t (id integer, o text)");
            Exec(context, "INSERT INTO t VALUES (1, 'ann'), (2, 'bob')");
            Exec(context, "CREATE ROLE ann");
            Exec(context, "GRANT SELECT ON t TO ann");
            Exec(context, "ALTER TABLE t ENABLE ROW LEVEL SECURITY");
            Exec(context, "CREATE POLICY p ON t USING (o = current_user)");
            Exec(context, "ALTER POLICY p ON t TO ann USING (id = 2)");
            Exec(context, "ALTER POLICY p ON t RENAME TO q");
            context.Database.BackupToXml(_file);
        }

        using var copy = Open(Pg, "copy");
        copy.Database.RestoreFromXml(_file);
        Exec(copy, "SET ROLE ann");
        AssertRows(Read(copy, "SELECT id FROM t"), "2");
        Exec(copy, "RESET ROLE");
        Exec(copy, "DROP POLICY q ON t");
    }

    private TestDbContext OpenTenants()
    {
        var context = Open(SqlServer);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, tenant int)");
        Exec(context, "INSERT INTO t VALUES (1, 1), (2, 2)");
        Exec(context, "CREATE FUNCTION dbo.fn(@tenant int) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @tenant = CAST(SESSION_CONTEXT(N'Tenant') AS int)");
        Exec(context, "CREATE SECURITY POLICY dbo.sp ADD FILTER PREDICATE dbo.fn(tenant) ON dbo.t, ADD BLOCK PREDICATE dbo.fn(tenant) ON dbo.t AFTER INSERT WITH (STATE = ON)");
        Exec(context, "EXEC sp_set_session_context @key = N'Tenant', @value = 1");
        return context;
    }

    [TestMethod]
    public void SecurityPolicy_FiltersAndBlocks_EveryUser()
    {
        using var context = OpenTenants();
        AssertRows(Read(context, "SELECT id FROM t"), "1");
        Exec(context, "UPDATE t SET tenant = tenant");
        Exec(context, "DELETE FROM t WHERE id = 2");
        Exec(context, "INSERT INTO t VALUES (3, 1)");
        Refused(context, RelationalInMemoryErrorCode.PermissionDenied, "INSERT INTO t VALUES (4, 2)");
        Refused(context, RelationalInMemoryErrorCode.NotSupported, "TRUNCATE TABLE t");
        Refused(context, RelationalInMemoryErrorCode.NotSupported, "DROP TABLE t");
        Refused(context, RelationalInMemoryErrorCode.NotSupported, "DROP FUNCTION dbo.fn");

        Exec(context, "ALTER SECURITY POLICY sp WITH (STATE = OFF)");
        AssertRows(Read(context, "SELECT id FROM t ORDER BY id"), "1", "2", "3");
        Exec(context, "ALTER SECURITY POLICY sp ADD BLOCK PREDICATE dbo.fn(tenant) ON t BEFORE DELETE");
        Exec(context, "ALTER SECURITY POLICY sp DROP FILTER PREDICATE ON t");
        Exec(context, "ALTER SECURITY POLICY sp WITH (STATE = ON)");
        Refused(context, RelationalInMemoryErrorCode.PermissionDenied, "DELETE FROM t WHERE id = 2");
        Exec(context, "DROP SECURITY POLICY IF EXISTS sp");
        Exec(context, "DELETE FROM t WHERE id = 2");
    }

    [TestMethod]
    public void SecurityPolicy_BackupHoldsEveryRow()
    {
        using (var context = OpenTenants())
        {
            context.Database.BackupToXml(_file);
        }

        using var copy = Open(SqlServer, "copy");
        copy.Database.RestoreFromXml(_file);
        AssertRows(Read(copy, "SELECT id FROM t"));
        Exec(copy, "EXEC sp_set_session_context 'Tenant', 2");
        AssertRows(Read(copy, "SELECT id FROM t"), "2");
    }
}
