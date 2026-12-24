using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>ALTER forms of the dialects.</summary>
[TestClass]
public class AlterSupportTests
{
    [TestMethod]
    public void Columns_AreRenamedInChecksAndGeneratedExpressions()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE t (a int CHECK (a > 0), b int GENERATED ALWAYS AS (a * 2) STORED)");

        Run(context, "ALTER TABLE t RENAME COLUMN a TO z");
        Run(context, "INSERT INTO t (z) VALUES (4)");

        Assert.AreEqual(8L, Scalar(context, "SELECT b FROM t"));
        Refused(context, "INSERT INTO t (z) VALUES (-1)", RelationalInMemoryErrorCode.CheckViolation);
    }

    [TestMethod]
    public void TypeAndExpressionChanges_RewriteTheRows()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE t (a int, b int GENERATED ALWAYS AS (a + 1) STORED)");
        Run(context, "INSERT INTO t (a) VALUES (5)");

        Run(context, "ALTER TABLE t ALTER a TYPE bigint USING a * 10");
        Run(context, "ALTER TABLE t ALTER b SET EXPRESSION AS (a + 2)");
        Assert.AreEqual(52L, Scalar(context, "SELECT b FROM t"));

        Run(context, "ALTER TABLE t ALTER b DROP EXPRESSION");
        Run(context, "UPDATE t SET b = 1");
        Assert.AreEqual(1L, Scalar(context, "SELECT b FROM t"));
    }

    [TestMethod]
    public void Constraints_UseIndexesAndAreDroppedByColumns()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Run(context, "CREATE TABLE t (id int NOT NULL, code int)");
        Run(context, "CREATE UNIQUE INDEX ux ON t (code)");
        Run(context, "ALTER TABLE t ADD CONSTRAINT uq UNIQUE USING INDEX ux");
        Run(context, "INSERT INTO t VALUES (1, 1)");
        Refused(context, "INSERT INTO t VALUES (2, 1)", RelationalInMemoryErrorCode.UniqueViolation);

        Run(context, "ALTER TABLE t DROP UNIQUE (code)");
        Run(context, "INSERT INTO t VALUES (2, 1)");
    }

    [TestMethod]
    public void ReadOnlyTable_RefusesWrites()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Run(context, "CREATE TABLE t (a int)");
        Run(context, "INSERT INTO t VALUES (1)");
        Run(context, "ALTER TABLE t READ ONLY");

        foreach (var write in new[] { "INSERT INTO t VALUES (2)", "UPDATE t SET a = 2", "DELETE FROM t", "TRUNCATE TABLE t" })
        {
            Refused(context, write, RelationalInMemoryErrorCode.NotSupported);
        }

        Run(context, "ALTER TABLE t READ WRITE");
        Run(context, "DELETE FROM t");
    }

    [TestMethod]
    public void ReadOnlyTable_SurvivesBackupAndRestore()
    {
        using var source = Open(RelationalInMemoryCompatibility.Oracle);
        Run(source, "CREATE TABLE t (a int)");
        Run(source, "INSERT INTO t VALUES (1)");
        Run(source, "ALTER TABLE t READ ONLY");
        using var backup = new MemoryStream();
        source.Database.BackupToXml(backup);
        backup.Position = 0;

        using var target = Open(RelationalInMemoryCompatibility.Oracle);
        target.Database.RestoreFromXml(backup);

        Assert.AreEqual(1L, Scalar(target, "SELECT COUNT(*) FROM t"));
        Refused(target, "INSERT INTO t VALUES (2)", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void Inherit_AddsAndRemovesAParent()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE p (a int)");
        Run(context, "CREATE TABLE c (a int)");
        Run(context, "INSERT INTO c VALUES (1)");

        Run(context, "ALTER TABLE c INHERIT p");
        Assert.AreEqual(1L, Scalar(context, "SELECT COUNT(*) FROM p"));
        Run(context, "ALTER TABLE c NO INHERIT p");
        Assert.AreEqual(0L, Scalar(context, "SELECT COUNT(*) FROM p"));

        Run(context, "ALTER TABLE p ENABLE ROW LEVEL SECURITY");
        Refused(context, "ALTER TABLE c INHERIT p", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void Domain_ChangesReachItsColumns()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE DOMAIN d AS int");
        Run(context, "CREATE TABLE t (a d, b int)");

        Run(context, "ALTER DOMAIN d ADD CONSTRAINT positive CHECK (VALUE > 0)");
        Run(context, "ALTER DOMAIN d SET DEFAULT 7");
        Refused(context, "INSERT INTO t VALUES (-1, 0)", RelationalInMemoryErrorCode.CheckViolation);
        Run(context, "INSERT INTO t (b) VALUES (0)");
        Assert.AreEqual(7L, Scalar(context, "SELECT a FROM t"));

        Run(context, "ALTER DOMAIN d RENAME TO e");
        Run(context, "ALTER DOMAIN e DROP CONSTRAINT positive");
        Run(context, "INSERT INTO t VALUES (-1, 0)");
        Refused(context, "ALTER DOMAIN e ADD CHECK (VALUE > 0)", RelationalInMemoryErrorCode.CheckViolation);
    }

    [TestMethod]
    public void Objects_AreRenamed()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE SEQUENCE s");
        Run(context, "CREATE VIEW v AS SELECT 1 AS a");
        Run(context, "CREATE MATERIALIZED VIEW m AS SELECT 2 AS a");
        Run(context, "CREATE FUNCTION f(x int) RETURNS int LANGUAGE sql AS 'SELECT x'");

        Run(context, "ALTER SEQUENCE s RENAME TO s2");
        Run(context, "ALTER VIEW v RENAME COLUMN a TO z");
        Run(context, "ALTER MATERIALIZED VIEW m RENAME TO n");
        Run(context, "ALTER FUNCTION f(int) RENAME TO g");

        Assert.AreEqual(1L, Scalar(context, "SELECT nextval('s2')"));
        Assert.AreEqual(1L, Scalar(context, "SELECT z FROM v"));
        Assert.AreEqual(2L, Scalar(context, "SELECT a FROM n"));
        Assert.AreEqual(3L, Scalar(context, "SELECT g(3)"));
        Refused(context, "ALTER FUNCTION f(int) RENAME TO h", RelationalInMemoryErrorCode.NotFound);
    }

    [TestMethod]
    public void Sequence_TakesBoundsAndCycle()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE SEQUENCE s");

        Run(context, "ALTER SEQUENCE s START WITH 2 MAXVALUE 3 CYCLE RESTART");

        Assert.AreEqual(2L, Scalar(context, "SELECT nextval('s')"));
        Assert.AreEqual(3L, Scalar(context, "SELECT nextval('s')"));
        Assert.AreEqual(1L, Scalar(context, "SELECT nextval('s')"));
    }

    [TestMethod]
    public void Role_KeepsItsGrantsWhenRenamed()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE t (a int)");
        Run(context, "CREATE ROLE r");
        Run(context, "GRANT SELECT ON t TO r");

        Run(context, "ALTER ROLE r RENAME TO q");
        Run(context, "SET ROLE q");

        Assert.AreEqual(0L, Scalar(context, "SELECT COUNT(*) FROM t"));
        Refused(context, "ALTER ROLE q RENAME TO z", RelationalInMemoryErrorCode.PermissionDenied);
    }

    [TestMethod]
    public void SqlServer_RedefinesModulesAndSwitchesTables()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        Run(context, "CREATE PROCEDURE pr AS SELECT 1");
        Run(context, "ALTER PROCEDURE pr AS SELECT 2");
        Assert.AreEqual(2L, Scalar(context, "EXEC pr"));
        Refused(context, "ALTER PROCEDURE missing AS SELECT 2", RelationalInMemoryErrorCode.NotFound);

        Run(context, "CREATE TABLE a (id int)");
        Run(context, "CREATE TABLE b (id int)");
        Run(context, "INSERT INTO a VALUES (1)");
        Run(context, "ALTER TABLE a SWITCH TO b");
        Assert.AreEqual(0L, Scalar(context, "SELECT COUNT(*) FROM a"));
        Assert.AreEqual(1L, Scalar(context, "SELECT COUNT(*) FROM b"));
    }

    [TestMethod]
    public void ActionsThatWouldChangeData_AreNotSilentlyIgnored()
    {
        using var context = Open(RelationalInMemoryCompatibility.MySql);
        Run(context, "CREATE TABLE t (id int)");

        Refused(context, "ALTER TABLE t TRUNCATE PARTITION p0", RelationalInMemoryErrorCode.NotSupported);
        Refused(context, "ALTER TABLE t DROP PARTITION p0", RelationalInMemoryErrorCode.NotSupported);
        Run(context, "ALTER TABLE t FORCE");
    }

    [TestMethod]
    public void Swap_RefusesSecuredTables_AndTakesPrivilegesAlong()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE secret (a int)");
        Run(context, "CREATE TABLE pub (a int)");
        Run(context, "CREATE ROLE bob");
        Run(context, "GRANT SELECT ON pub TO bob");
        Run(context, "INSERT INTO secret VALUES (1)");

        Run(context, "ALTER TABLE secret SWAP WITH pub");
        Run(context, "SET ROLE bob");
        Refused(context, "SELECT a FROM pub", RelationalInMemoryErrorCode.PermissionDenied);
        Run(context, "RESET ROLE");

        Run(context, "ALTER TABLE secret ENABLE ROW LEVEL SECURITY");
        Refused(context, "ALTER TABLE secret SWAP WITH pub", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void Switch_KeepsProtectionsAndTargetConstraints()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        Run(context, "CREATE TABLE a (id int)");
        Run(context, "CREATE TABLE b (id int NOT NULL, CHECK (id > 5))");
        Run(context, "CREATE TABLE l (id int) WITH (LEDGER = ON (APPEND_ONLY = ON))");
        Run(context, "CREATE TABLE empty (id int)");
        Run(context, "INSERT INTO a VALUES (1)");
        Run(context, "INSERT INTO l VALUES (1)");

        Refused(context, "ALTER TABLE a SWITCH TO b", RelationalInMemoryErrorCode.CheckViolation);
        Refused(context, "ALTER TABLE l SWITCH TO empty", RelationalInMemoryErrorCode.NotSupported);
        Assert.AreEqual(1L, Scalar(context, "SELECT COUNT(*) FROM l"));
        Assert.AreEqual(1L, Scalar(context, "SELECT COUNT(*) FROM a"));
    }

    [TestMethod]
    public void ColumnRename_KeepsFilteredIndexesKeywordsAndQuotedNames()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE t (date date CHECK (date > date '2000-01-01'), c int, b int CHECK (b > 0))");
        Run(context, "CREATE UNIQUE INDEX ux ON t (c) WHERE b > 1");

        Run(context, "ALTER TABLE t RENAME COLUMN date TO born");
        Run(context, "ALTER TABLE t RENAME COLUMN b TO \"order\"");
        Run(context, "INSERT INTO t VALUES ('2001-01-01', 1, 2)");

        Refused(context, "INSERT INTO t VALUES ('2001-01-01', 1, 2)", RelationalInMemoryErrorCode.UniqueViolation);
        Refused(context, "INSERT INTO t VALUES ('1999-01-01', 2, 2)", RelationalInMemoryErrorCode.CheckViolation);
        Refused(context, "INSERT INTO t VALUES ('2001-01-01', 2, -1)", RelationalInMemoryErrorCode.CheckViolation);
    }

    [TestMethod]
    public void TypeUsing_AndCascadeDrop_KeepTheTableConsistent()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE t (a int NOT NULL)");
        Run(context, "INSERT INTO t VALUES (1)");
        Refused(context, "ALTER TABLE t ALTER a TYPE int USING NULL", RelationalInMemoryErrorCode.NotNullViolation);

        Run(context, "CREATE TABLE s (id int PRIMARY KEY, parent int REFERENCES s(id))");
        Refused(context, "ALTER TABLE s DROP COLUMN id", RelationalInMemoryErrorCode.NotSupported);
        Run(context, "ALTER TABLE s DROP COLUMN id CASCADE");
        Run(context, "INSERT INTO s VALUES (7)");
    }

    [TestMethod]
    public void RoutineNamedByAPolicy_CannotBeRenamed()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE FUNCTION me() RETURNS text LANGUAGE sql AS 'SELECT current_user'");
        Run(context, "CREATE TABLE t (owner text)");
        Run(context, "CREATE POLICY p ON t USING (owner = me())");

        Refused(context, "ALTER FUNCTION me() RENAME TO other", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void ColumnsNamedLikeClauses_AreAddedAndDropped()
    {
        using var context = Open(RelationalInMemoryCompatibility.MySql);
        Run(context, "CREATE TABLE t (id int)");

        Run(context, "ALTER TABLE t ADD partition int");
        Run(context, "ALTER TABLE t ADD unused int");
        Run(context, "INSERT INTO t (id, partition, unused) VALUES (1, 2, 3)");
        Run(context, "ALTER TABLE t DROP unused");
        Run(context, "ALTER TABLE t DROP partition");

        Refused(context, "SELECT unused FROM t", RelationalInMemoryErrorCode.NotFound);
        Refused(context, "SELECT partition FROM t", RelationalInMemoryErrorCode.NotFound);
    }

    [TestMethod]
    public void ExhaustedSequence_DoesNotRepeatAValue()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE SEQUENCE s MAXVALUE 2");
        Scalar(context, "SELECT nextval('s')");
        Scalar(context, "SELECT nextval('s')");

        Run(context, "ALTER SEQUENCE s CACHE 10");
        Refused(context, "SELECT nextval('s')", RelationalInMemoryErrorCode.InvalidValue);
        Run(context, "ALTER SEQUENCE s MAXVALUE 9");
        Assert.AreEqual(3L, Scalar(context, "SELECT nextval('s')"));
    }

    [TestMethod]
    public void SequenceRename_IsRolledBack()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE SEQUENCE s");

        using (var transaction = context.Database.BeginTransaction())
        {
            using var command = context.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = "ALTER SEQUENCE s RENAME TO other";
            command.ExecuteNonQuery();
            transaction.Rollback();
        }

        Assert.AreEqual(1L, Scalar(context, "SELECT nextval('s')"));
    }

    [TestMethod]
    public void RenamedAndReadOnlyObjects_SurviveBackupAndRestore()
    {
        using var source = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(source, "CREATE FUNCTION public.f(x int) RETURNS int LANGUAGE sql AS 'SELECT x'");
        Run(source, "ALTER FUNCTION f(int) RENAME TO g");
        Run(source, "CREATE VIEW \"My View\" AS SELECT 1 AS a");
        Run(source, "ALTER VIEW \"My View\" RENAME COLUMN a TO z");
        Run(source, "CREATE TABLE \"Order Lines\" (a int)");
        Run(source, "INSERT INTO \"Order Lines\" VALUES (1)");
        Run(source, "ALTER TABLE \"Order Lines\" READ ONLY");
        using var backup = new MemoryStream();
        source.Database.BackupToXml(backup);

        using var target = Open(RelationalInMemoryCompatibility.PostgreSql);
        foreach (var database in new[] { target, source })
        {
            backup.Position = 0;
            database.Database.RestoreFromXml(backup);
            Assert.AreEqual(2L, Scalar(database, "SELECT g(2)"));
            Assert.AreEqual(1L, Scalar(database, "SELECT z FROM \"My View\""));
            Assert.AreEqual(1L, Scalar(database, "SELECT COUNT(*) FROM \"Order Lines\""));
            Refused(database, "DELETE FROM \"Order Lines\"", RelationalInMemoryErrorCode.NotSupported);
        }
    }

    [TestMethod]
    public void Domain_FollowsItsColumnsAndRefusesEnums()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TYPE mood AS ENUM ('a', 'b')");
        Refused(context, "ALTER DOMAIN mood SET NOT NULL", RelationalInMemoryErrorCode.NotFound);

        Run(context, "CREATE DOMAIN d AS int CONSTRAINT positive CHECK (VALUE > 0)");
        Run(context, "CREATE TABLE t (x d, y d NOT NULL)");
        Run(context, "ALTER TABLE t RENAME COLUMN x TO z");
        Run(context, "ALTER DOMAIN d DROP CONSTRAINT positive");
        Run(context, "INSERT INTO t VALUES (-1, -1)");

        Run(context, "ALTER DOMAIN d SET NOT NULL");
        Run(context, "ALTER DOMAIN d DROP NOT NULL");
        Refused(context, "INSERT INTO t VALUES (1, NULL)", RelationalInMemoryErrorCode.NotNullViolation);

        Run(context, "ALTER TABLE t ALTER z TYPE text");
        Run(context, "ALTER DOMAIN d SET NOT NULL");
        Run(context, "INSERT INTO t VALUES (NULL, 1)");
    }

    [TestMethod]
    public void Inherit_TakesIfExistsAndOtherActions()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE p (a int)");
        Run(context, "CREATE TABLE c (a int)");

        Run(context, "ALTER TABLE IF EXISTS missing INHERIT p");
        Run(context, "ALTER TABLE c ADD b int, INHERIT p");
        Run(context, "INSERT INTO c VALUES (1, 2)");

        Assert.AreEqual(1L, Scalar(context, "SELECT COUNT(*) FROM p"));
    }

    private static Context Open(RelationalInMemoryCompatibility compatibility)
    {
        var context = new Context(compatibility);
        context.Database.OpenConnection();
        return context;
    }

    private static void Run(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Refused(DbContext context, string sql, RelationalInMemoryErrorCode code) =>
        Assert.AreEqual(code, Assert.ThrowsExactly<RelationalInMemoryException>(() => Run(context, sql)).Code);

    private static long Scalar(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class Context(RelationalInMemoryCompatibility compatibility) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseRelationalInMemory(Guid.NewGuid().ToString(), true, compatibility)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    }
}
