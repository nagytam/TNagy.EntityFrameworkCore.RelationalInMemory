using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Referential actions, deferred keys, sequences, functions, views, types and value ranges.</summary>
[TestClass]
public class SchemaFeatureTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;

    private TestDbContext Open(RelationalInMemoryCompatibility dialect = Pg)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    [TestMethod]
    public void OnUpdateCascade_AndOnDeleteSetDefault_ChangeTheDependents()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE p (id int primary key)");
        Exec(context, "CREATE TABLE c (id int primary key, p int DEFAULT 1 REFERENCES p(id) ON UPDATE CASCADE ON DELETE SET DEFAULT)");
        Exec(context, "INSERT INTO p VALUES (1), (2)");
        Exec(context, "INSERT INTO c VALUES (10, 2)");

        Exec(context, "UPDATE p SET id = 3 WHERE id = 2");
        AssertRows(Read(context, "SELECT p FROM c"), "3");
        Exec(context, "DELETE FROM p WHERE id = 3");
        AssertRows(Read(context, "SELECT p FROM c"), "1");
    }

    [TestMethod]
    public void DeferredForeignKey_IsCheckedAtCommit()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE p (id int primary key)");
        Exec(context, "CREATE TABLE c (id int primary key, p int REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED)");

        Exec(context, "BEGIN");
        Exec(context, "INSERT INTO c VALUES (1, 5)");
        Exec(context, "INSERT INTO p VALUES (5)");
        Exec(context, "COMMIT");

        Exec(context, "BEGIN");
        Exec(context, "INSERT INTO c VALUES (2, 99)");
        var error = ExpectEngineError(context, "COMMIT");
        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, error.Code);
        AssertRows(Read(context, "SELECT COUNT(*) FROM c"), "1");
    }

    [TestMethod]
    public void Sequences_HaveBounds_Cycle_AndRestart()
    {
        using var context = Open();
        Exec(context, "CREATE SEQUENCE s MINVALUE 1 MAXVALUE 2 CYCLE");
        AssertRows(Read(context, "SELECT nextval('s'), nextval('s'), nextval('s')"), "1|2|1");

        Exec(context, "CREATE SEQUENCE once MAXVALUE 1");
        Read(context, "SELECT nextval('once')");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "SELECT nextval('once')").Code);
        Exec(context, "ALTER SEQUENCE once RESTART WITH 1");
        AssertRows(Read(context, "SELECT nextval('once')"), "1");
    }

    [TestMethod]
    public void SqlFunctions_AreCalledLikeBuiltIns()
    {
        using var context = Open();
        Exec(context, "CREATE FUNCTION add_(a int, b int) RETURNS int AS $$ SELECT a + b $$ LANGUAGE sql");
        Exec(context, "CREATE FUNCTION twice(a int) RETURNS int LANGUAGE sql AS 'SELECT $1 * 2'");

        AssertRows(Read(context, "SELECT add_(1, 2), twice(5)"), "3|10");
        Exec(context, "DROP FUNCTION twice");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ExpectEngineError(context, "SELECT twice(1)").Code);
    }

    [TestMethod]
    public void SimpleViews_AreUpdatable_AndAggregateViewsAreNot()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE t (id int primary key, name text, n int)");
        Exec(context, "INSERT INTO t VALUES (1, 'a', 1), (2, 'b', 2), (3, 'c', -1)");
        Exec(context, "CREATE VIEW v AS SELECT id, name AS title FROM t WHERE n > 0");

        Exec(context, "UPDATE v SET title = 'z' WHERE id = 1");
        Exec(context, "DELETE FROM v WHERE title = 'b'");
        Exec(context, "DELETE FROM v WHERE title = 'c'");
        AssertRows(Read(context, "SELECT id, name FROM t ORDER BY id"), "1|z", "3|c");

        Exec(context, "CREATE VIEW totals AS SELECT COUNT(*) AS c FROM t");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ExpectEngineError(context, "DELETE FROM totals").Code);
    }

    [TestMethod]
    public void MaterializedViews_ChangeOnlyOnRefresh_AndTablesCanBeCreatedFromQueries()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE t (id int primary key)");
        Exec(context, "INSERT INTO t VALUES (1)");
        Exec(context, "CREATE MATERIALIZED VIEW m AS SELECT COUNT(*) AS c FROM t");
        Exec(context, "INSERT INTO t VALUES (2)");

        AssertRows(Read(context, "SELECT c FROM m"), "1");
        Exec(context, "REFRESH MATERIALIZED VIEW m");
        AssertRows(Read(context, "SELECT c FROM m"), "2");

        Exec(context, "CREATE TABLE copy AS SELECT id FROM t WHERE id > 1");
        AssertRows(Read(context, "SELECT id FROM copy"), "2");
    }

    [TestMethod]
    public void EnumsAndDomains_CheckTheirColumns()
    {
        using var context = Open();
        Exec(context, "CREATE TYPE mood AS ENUM ('happy', 'sad')");
        Exec(context, "CREATE DOMAIN positive AS int CHECK (VALUE > 0)");
        Exec(context, "CREATE TABLE t (id int primary key, m mood, q positive)");

        Exec(context, "INSERT INTO t VALUES (1, 'happy', 5)");
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ExpectEngineError(context, "INSERT INTO t VALUES (2, 'angry', 5)").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ExpectEngineError(context, "INSERT INTO t VALUES (3, 'sad', -1)").Code);
    }

    [TestMethod]
    public void IntegerRanges_CharPadding_PrimaryKeyDrop_AndGeneratedColumns()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE t (id int primary key, a smallint, c char(3))");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "INSERT INTO t VALUES (1, 100000, 'x')").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "SELECT CAST(40000 AS smallint)").Code);

        Exec(context, "INSERT INTO t VALUES (1, 2, 'x')");
        AssertRows(Read(context, "SELECT c, LENGTH(c) FROM t"), "x  |3");

        Exec(context, "ALTER TABLE t ADD COLUMN g int GENERATED ALWAYS AS (id * 2) STORED");
        AssertRows(Read(context, "SELECT g FROM t"), "2");
        Exec(context, "ALTER TABLE t DROP CONSTRAINT t_pkey");
        Exec(context, "INSERT INTO t (id, a, c) VALUES (1, 2, 'y')");
        AssertRows(Read(context, "SELECT COUNT(*) FROM t"), "2");
    }

    [TestMethod]
    public void SqlServer_SelectInto_AndScalarFunctions()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        Exec(context, "CREATE TABLE t (id int primary key, name varchar(10))");
        Exec(context, "INSERT INTO t VALUES (1, 'a')");
        Exec(context, "SELECT id, name INTO t_copy FROM t");
        AssertRows(Read(context, "SELECT * FROM t_copy"), "1|a");

        Exec(context, "CREATE FUNCTION dbo.twice(@a int) RETURNS int AS BEGIN RETURN @a * 2 END");
        AssertRows(Read(context, "SELECT dbo.twice(4)"), "8");
    }

    [TestMethod]
    public void Backup_KeepsFunctionsTypesAndMaterializedViews()
    {
        using var backup = new MemoryStream();
        using (var context = Open())
        {
            Exec(context, "CREATE TYPE mood AS ENUM ('happy', 'sad')");
            Exec(context, "CREATE TABLE t (id int primary key, m mood)");
            Exec(context, "INSERT INTO t VALUES (1, 'sad')");
            Exec(context, "CREATE FUNCTION twice(a int) RETURNS int LANGUAGE sql AS 'SELECT $1 * 2'");
            Exec(context, "CREATE MATERIALIZED VIEW m AS SELECT COUNT(*) AS c FROM t");
            context.Database.BackupToXml(backup);
            context.Database.EnsureDeleted();
        }

        using var restored = Open();
        backup.Position = 0;
        restored.Database.RestoreFromXml(backup);

        AssertRows(Read(restored, "SELECT twice(id), m FROM t"), "2|sad");
        Exec(restored, "INSERT INTO t VALUES (2, 'happy')");
        Exec(restored, "REFRESH MATERIALIZED VIEW m");
        AssertRows(Read(restored, "SELECT c FROM m"), "2");
    }

    [TestMethod]
    public void TemporaryTables_BelongToTheConnection_AndFollowTransactions()
    {
        using var context = Open();
        Exec(context, "CREATE TEMP TABLE tt (id int primary key)");
        Exec(context, "INSERT INTO tt VALUES (1)");
        Exec(context, "BEGIN");
        Exec(context, "INSERT INTO tt VALUES (2)");
        Exec(context, "ROLLBACK");
        AssertRows(Read(context, "SELECT id FROM tt"), "1");

        Exec(context, "CREATE TEMP TABLE once (id int) ON COMMIT DELETE ROWS");
        Exec(context, "BEGIN");
        Exec(context, "INSERT INTO once VALUES (1)");
        AssertRows(Read(context, "SELECT COUNT(*) FROM once"), "1");
        Exec(context, "COMMIT");
        AssertRows(Read(context, "SELECT COUNT(*) FROM once"), "0");

        using var other = Open();
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, ExpectEngineError(other, "SELECT * FROM tt").Code);
    }

    [TestMethod]
    public void ExpressionIndexes_AndExclusionConstraints_RejectConflictingRows()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE u (id int primary key, e text)");
        Exec(context, "CREATE UNIQUE INDEX ux ON u (lower(e))");
        Exec(context, "INSERT INTO u VALUES (1, 'A@x')");
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ExpectEngineError(context, "INSERT INTO u VALUES (2, 'a@X')").Code);
        Exec(context, "DROP INDEX ux");
        Exec(context, "INSERT INTO u VALUES (2, 'a@X')");

        Exec(context, "CREATE TABLE r (room int, during int[], EXCLUDE USING gist (room WITH =, during WITH &&))");
        Exec(context, "INSERT INTO r VALUES (1, ARRAY[1,2])");
        Exec(context, "INSERT INTO r VALUES (2, ARRAY[2,3])");
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ExpectEngineError(context, "INSERT INTO r VALUES (1, ARRAY[2,3])").Code);
    }
}
