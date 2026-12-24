using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using TNagy.EntityFrameworkCore.RelationalInMemory.Data;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class ReviewFixTests
{
    [TestMethod]
    public void RowLevelSecurity_CannotBeBypassedThroughInheritance()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE p (id int)");
        Run(context, "ALTER TABLE p ENABLE ROW LEVEL SECURITY");

        Refused(context, "CREATE TABLE c (extra int) INHERITS (p)", RelationalInMemoryErrorCode.NotSupported);

        Run(context, "CREATE TABLE base (id int)");
        Run(context, "CREATE TABLE child (extra int) INHERITS (base)");
        Refused(context, "ALTER TABLE base ENABLE ROW LEVEL SECURITY", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void ReadOnly_RefusesAWriteThatOnlyParsesWithTheCatalog()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        Run(context, "CREATE TABLE t (id int)");
        Run(context, "CREATE TYPE ids AS TABLE (id int)");
        ReadOnly(context);

        Refused(context, "SELECT 1; DECLARE @v ids; INSERT INTO @v VALUES (2); INSERT INTO t SELECT id FROM @v", RelationalInMemoryErrorCode.ReadOnly);
        Assert.AreEqual(0, Count(context, "SELECT COUNT(*) FROM t"));
    }

    [TestMethod]
    public void ReadOnly_ClassifiesExecuteByThePreparedStatement()
    {
        using var context = Open(RelationalInMemoryCompatibility.MySql);
        Run(context, "CREATE TABLE t (id int)");
        Run(context, "PREPARE r FROM 'SELECT id FROM t'");
        Run(context, "PREPARE w FROM 'INSERT INTO t VALUES (1)'");
        ReadOnly(context);

        Run(context, "EXECUTE r");
        Refused(context, "EXECUTE w", RelationalInMemoryErrorCode.ReadOnly);
    }

    [TestMethod]
    public void FailedCommit_SendsNoNotification()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        var received = new List<string>();
        ((RelationalInMemoryConnection)context.Database.GetDbConnection()).Notification += (_, e) => received.Add(e.Payload);
        Run(context, "CREATE TABLE p (id int primary key)");
        Run(context, "CREATE TABLE c (p int REFERENCES p (id) DEFERRABLE INITIALLY DEFERRED)");
        Run(context, "LISTEN jobs");

        Run(context, "BEGIN");
        Run(context, "NOTIFY jobs, 'failed'");
        Run(context, "INSERT INTO c VALUES (1)");
        Assert.ThrowsExactly<RelationalInMemoryException>(() => Run(context, "COMMIT"));
        Run(context, "BEGIN");
        Run(context, "NOTIFY jobs, 'committed'");
        Run(context, "COMMIT");

        CollectionAssert.AreEqual(new[] { "committed" }, received);
    }

    [TestMethod]
    public void DropRoutine_RefusesASynonym()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Run(context, "CREATE OR REPLACE FUNCTION f RETURN NUMBER AS BEGIN RETURN 1; END;");
        Run(context, "CREATE OR REPLACE PROCEDURE pr AS BEGIN NULL; END;");
        Run(context, "CREATE SYNONYM sf FOR f");
        Run(context, "CREATE SYNONYM sp FOR pr");

        Refused(context, "DROP FUNCTION sf", RelationalInMemoryErrorCode.NotSupported);
        Refused(context, "DROP PROCEDURE sp", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void DisabledTrigger_IsNotListedAsAnIndex()
    {
        using var context = Open(RelationalInMemoryCompatibility.Sqlite);
        Run(context, "CREATE TABLE t (id int)");
        Run(context, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; END");
        Run(context, "ALTER TABLE t DISABLE TRIGGER tr");

        Assert.AreEqual(0, Count(context, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index'"));
    }

    private static Context Open(RelationalInMemoryCompatibility compatibility)
    {
        var context = new Context(compatibility);
        context.Database.OpenConnection();
        return context;
    }

    private static void ReadOnly(DbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<RelationalInMemoryOptionsExtension>()!.ReadOnly!.Enable();

    private static void Run(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Refused(DbContext context, string sql, RelationalInMemoryErrorCode code) =>
        Assert.AreEqual(code, Assert.ThrowsExactly<RelationalInMemoryException>(() => Run(context, sql)).Code);

    private static int Count(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class Context(RelationalInMemoryCompatibility compatibility) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseRelationalInMemory(Guid.NewGuid().ToString(), true, compatibility)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .SimulateReadOnly(false);
    }
}
