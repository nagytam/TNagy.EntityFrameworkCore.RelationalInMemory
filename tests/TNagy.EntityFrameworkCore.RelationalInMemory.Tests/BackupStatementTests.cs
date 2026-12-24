using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>The SQL BACKUP and RESTORE statements.</summary>
[TestClass]
public class BackupStatementTests
{
    private readonly string _directory = Directory.CreateTempSubdirectory("backup-tests").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    public void Restore_ReturnsTheDatabaseToTheBackup()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        var file = File("full.bak");
        Run(context, "CREATE TABLE t (id int IDENTITY PRIMARY KEY, a int)");
        Run(context, "CREATE TABLE audit (a int)");
        Run(context, "CREATE TRIGGER tr ON t AFTER INSERT AS INSERT INTO audit SELECT a FROM inserted");
        Run(context, "CREATE SEQUENCE s START WITH 5");
        Run(context, "INSERT INTO t (a) VALUES (1)");
        Scalar(context, "SELECT NEXT VALUE FOR s");
        Run(context, $"BACKUP DATABASE [{Name(context)}] TO DISK = '{file}' WITH INIT, COMPRESSION, STATS = 10");

        Run(context, "INSERT INTO t (a) VALUES (2)");
        Run(context, "CREATE TABLE later (a int)");
        Scalar(context, "SELECT NEXT VALUE FOR s");
        Run(context, $"RESTORE VERIFYONLY FROM DISK = '{file}'");
        Assert.AreEqual(2L, Scalar(context, "SELECT COUNT(*) FROM t"));
        Run(context, $"RESTORE DATABASE [{Name(context)}] FROM DISK = N'{file}' WITH REPLACE");

        Assert.AreEqual(1L, Scalar(context, "SELECT COUNT(*) FROM t"));
        // The trigger did not fire again for the restored row.
        Assert.AreEqual(1L, Scalar(context, "SELECT COUNT(*) FROM audit"));
        Assert.AreEqual(6L, Scalar(context, "SELECT NEXT VALUE FOR s"));
        Refused(context, "SELECT a FROM later", RelationalInMemoryErrorCode.NotFound);
        Run(context, "INSERT INTO t (a) VALUES (3)");
        Assert.AreEqual(2L, Scalar(context, "SELECT MAX(id) FROM t"));
    }

    [TestMethod]
    public void ExhaustedSequence_StaysExhausted_AndKeepsItsGrants()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        using var backup = new MemoryStream();
        Run(context, "CREATE SEQUENCE s MAXVALUE 1");
        Run(context, "CREATE ROLE bob");
        Run(context, "GRANT USAGE ON SEQUENCE s TO bob");
        Scalar(context, "SELECT nextval('s')");
        context.Database.BackupToXml(backup);

        using var target = Open(RelationalInMemoryCompatibility.PostgreSql);
        backup.Position = 0;
        target.Database.RestoreFromXml(backup);

        Refused(target, "SELECT nextval('s')", RelationalInMemoryErrorCode.InvalidValue);
        Run(target, "ALTER SEQUENCE s MAXVALUE 5");
        Run(target, "SET ROLE bob");
        Assert.AreEqual(2L, Scalar(target, "SELECT nextval('s')"));
    }

    [TestMethod]
    public void FailedXmlRestore_LeavesSequencesWhereTheyWere()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        using var backup = new MemoryStream();
        Run(context, "CREATE SEQUENCE s");
        Run(context, "CREATE TABLE parent (id int PRIMARY KEY)");
        Run(context, "CREATE TABLE child (parent_id int)");
        Run(context, "INSERT INTO child VALUES (7)");
        context.Database.BackupToXml(backup);

        using var target = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(target, "CREATE SEQUENCE s START WITH 100");
        Run(target, "CREATE TABLE parent (id int PRIMARY KEY)");
        Run(target, "CREATE TABLE child (parent_id int REFERENCES parent (id))");
        backup.Position = 0;

        Assert.ThrowsExactly<InvalidDataException>(() => target.Database.RestoreFromXml(backup));

        Assert.AreEqual(100L, Scalar(target, "SELECT nextval('s')"));
    }

    [TestMethod]
    public void OtherDialects_HaveTheirOwnForms()
    {
        using var sqlite = Open(RelationalInMemoryCompatibility.Sqlite);
        Run(sqlite, "CREATE TABLE t (a int)");
        Run(sqlite, $"VACUUM INTO '{File("copy.db")}'");
        Refused(sqlite, $"VACUUM INTO '{File("copy.db")}'", RelationalInMemoryErrorCode.NotSupported);

        using var h2 = Open(RelationalInMemoryCompatibility.H2);
        Run(h2, $"BACKUP TO '{File("h2.zip")}'");

        using var tidb = Open(RelationalInMemoryCompatibility.TiDb);
        Run(tidb, "CREATE TABLE t (a int)");
        Run(tidb, $"BACKUP DATABASE * TO 'local://{File("tidb")}'");
        Run(tidb, "INSERT INTO t VALUES (1)");
        Run(tidb, $"RESTORE DATABASE * FROM 'local://{File("tidb")}'");
        Assert.AreEqual(0L, Scalar(tidb, "SELECT COUNT(*) FROM t"));

        using var postgres = Open(RelationalInMemoryCompatibility.PostgreSql);
        Refused(postgres, $"BACKUP DATABASE x TO DISK = '{File("x")}'", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void WhatCannotBeDone_IsRefused_AndChangesNothing()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        var name = Name(context);
        var file = File("one.bak");
        Run(context, "CREATE TABLE t (a int)");
        Run(context, $"BACKUP DATABASE [{name}] TO DISK = '{file}'");
        Run(context, "INSERT INTO t VALUES (1)");
        System.IO.File.WriteAllText(File("broken.bak"), "<RelationalInMemoryBackup version=\"1\"><Schema>");

        Refused(context, $"BACKUP DATABASE [{name}] TO DISK = '{file}' WITH NOINIT", RelationalInMemoryErrorCode.NotSupported);
        Refused(context, $"BACKUP DATABASE [{name}] TO DISK = '{file}' WITH DIFFERENTIAL", RelationalInMemoryErrorCode.NotSupported);
        Refused(context, $"BACKUP LOG [{name}] TO DISK = '{file}'", RelationalInMemoryErrorCode.NotSupported);
        Refused(context, $"BACKUP DATABASE other TO DISK = '{file}'", RelationalInMemoryErrorCode.NotFound);
        Refused(context, $"BACKUP DATABASE [{name}] TO DISK = '/etc/x.bak'", RelationalInMemoryErrorCode.NotSupported);
        Refused(context, $"RESTORE DATABASE [{name}] FROM DISK = '{File("missing.bak")}'", RelationalInMemoryErrorCode.InvalidValue);
        Refused(context, $"RESTORE DATABASE [{name}] FROM DISK = '{File("broken.bak")}'", RelationalInMemoryErrorCode.InvalidValue);
        Refused(context, $"BEGIN TRANSACTION; RESTORE DATABASE [{name}] FROM DISK = '{file}'", RelationalInMemoryErrorCode.NotSupported);

        Assert.AreEqual(1L, Scalar(context, "SELECT COUNT(*) FROM t"));
    }

    [TestMethod]
    public void Variables_NameTheDatabaseAndTheFile()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        Run(context, "CREATE TABLE t (a int)");

        Run(context, $"DECLARE @d nvarchar(100) = '{Name(context)}', @f nvarchar(400) = '{File("v.bak")}'; BACKUP DATABASE @d TO DISK = @f");

        Assert.IsTrue(System.IO.File.Exists(File("v.bak")));
    }

    private string File(string name) => Path.Combine(_directory, name);

    private static string Name(DbContext context) => context.Database.GetDbConnection().Database;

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
        Assert.AreEqual(code, Assert.ThrowsExactly<RelationalInMemoryException>(() => Run(context, sql)).Code, sql);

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
