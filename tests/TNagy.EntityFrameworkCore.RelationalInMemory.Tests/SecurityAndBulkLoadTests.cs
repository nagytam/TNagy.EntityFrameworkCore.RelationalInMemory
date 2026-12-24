using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public sealed class SecurityAndBulkLoadTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rim-{Guid.NewGuid():N}.dat");

    [TestCleanup]
    public void DeleteFile() => File.Delete(_file);

    private TestDbContext Open(RelationalInMemoryCompatibility dialect = Pg)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        context.Database.OpenConnection();
        return context;
    }

    private TestDbContext OpenDocs()
    {
        var context = Open();
        Exec(context, "CREATE TABLE docs (id integer PRIMARY KEY, owner text NOT NULL, body text)");
        Exec(context, "INSERT INTO docs VALUES (1, 'ann', 'a'), (2, 'bob', 'b'), (3, 'ann', 'c')");
        Exec(context, "CREATE ROLE ann");
        Exec(context, "CREATE USER bob WITH PASSWORD 'x'");
        Exec(context, "GRANT SELECT, INSERT, UPDATE, DELETE ON docs TO ann, bob");
        return context;
    }

    private TestDbContext OpenProtectedDocs()
    {
        var context = OpenDocs();
        Exec(context, "ALTER TABLE docs ENABLE ROW LEVEL SECURITY");
        Exec(context, "CREATE POLICY own ON docs USING (owner = current_user) WITH CHECK (owner = current_user)");
        return context;
    }

    private void Denied(DbContext context, string sql) =>
        Assert.AreEqual(RelationalInMemoryErrorCode.PermissionDenied, ExpectEngineError(context, sql).Code, sql);

    [TestMethod]
    public void Grant_And_Revoke_DecideWhatARoleMayDo()
    {
        using var context = OpenDocs();
        Exec(context, "CREATE ROLE eve");
        Exec(context, "SET ROLE eve");
        Denied(context, "SELECT * FROM docs");
        Denied(context, "INSERT INTO docs VALUES (9, 'eve', 'x')");
        Denied(context, "UPDATE docs SET body = 'x'");
        Denied(context, "DELETE FROM docs");
        Denied(context, "TRUNCATE TABLE docs");
        Exec(context, "RESET ROLE");

        Exec(context, "GRANT SELECT ON TABLE public.docs TO eve");
        Exec(context, "SET ROLE eve");
        Assert.AreEqual(3, Read(context, "SELECT * FROM docs").Count);
        Denied(context, "DELETE FROM docs");
        Exec(context, "RESET ROLE");

        Exec(context, "REVOKE ALL PRIVILEGES ON docs FROM eve");
        Exec(context, "SET ROLE eve");
        Denied(context, "SELECT count(*) FROM docs");
        Denied(context, "SELECT * FROM (SELECT * FROM docs) AS s");
    }

    [TestMethod]
    public void Privileges_ComeFromMembershipPublicAndAllTables()
    {
        using var context = OpenDocs();
        Exec(context, "CREATE ROLE readers");
        Exec(context, "CREATE ROLE carl IN ROLE readers");
        Exec(context, "CREATE ROLE dana");
        Exec(context, "GRANT SELECT ON ALL TABLES IN SCHEMA public TO readers");
        Exec(context, "SET ROLE carl");
        Assert.AreEqual(3, Read(context, "SELECT * FROM docs").Count);
        Exec(context, "RESET ROLE");

        Exec(context, "REVOKE readers FROM carl");
        Exec(context, "SET ROLE carl");
        Denied(context, "SELECT * FROM docs");
        Exec(context, "RESET ROLE");

        Exec(context, "GRANT SELECT ON docs TO PUBLIC");
        Exec(context, "SET ROLE dana");
        Assert.AreEqual(3, Read(context, "SELECT * FROM docs").Count);
    }

    [TestMethod]
    public void ARestrictedRole_CannotChangeSchemaSecurityOrFiles()
    {
        using var context = OpenProtectedDocs();
        Exec(context, "SET ROLE ann");
        foreach (var sql in new[]
        {
            "CREATE TABLE t (id integer)", "DROP TABLE docs", "ALTER TABLE docs DISABLE ROW LEVEL SECURITY", "DROP POLICY own ON docs",
            "GRANT TRUNCATE ON docs TO ann", "CREATE ROLE boss SUPERUSER", "ALTER ROLE ann BYPASSRLS", "DROP ROLE bob",
            "CREATE VIEW v AS SELECT * FROM docs", $"COPY docs FROM '{_file}'", $"COPY docs TO '{_file}'",
        })
        {
            Denied(context, sql);
        }

        Assert.ThrowsExactly<RelationalInMemoryException>(() => context.Database.BackupToXml(_file));
    }

    [TestMethod]
    public void RowLevelSecurity_CoversJoinedWritesMergeAndCascades()
    {
        using var context = OpenProtectedDocs();
        Exec(context, "CREATE TABLE ids (id integer PRIMARY KEY)");
        Exec(context, "INSERT INTO ids VALUES (1), (2), (8)");
        Exec(context, "CREATE TABLE notes (doc integer REFERENCES docs (id) ON DELETE CASCADE)");
        Exec(context, "INSERT INTO notes VALUES (1), (2)");
        Exec(context, "GRANT SELECT ON ids TO ann");
        Exec(context, "SET ROLE ann");
        Exec(context, "UPDATE docs SET body = 'u' FROM ids WHERE ids.id = docs.id");
        Exec(context, "MERGE INTO docs USING ids ON docs.id = ids.id WHEN MATCHED THEN UPDATE SET body = body || 'm'");
        Exec(context, "DELETE FROM docs USING ids WHERE ids.id = docs.id");
        Exec(context, "RESET ROLE");
        AssertRows(Read(context, "SELECT id, body FROM docs ORDER BY id"), "2|b", "3|c");
        AssertRows(Read(context, "SELECT doc FROM notes"), "2");
    }

    [TestMethod]
    public void SessionAuthorization_BoundsSetRole()
    {
        using var context = OpenDocs();
        Exec(context, "SET SESSION AUTHORIZATION ann");
        Denied(context, "SET ROLE bob");
        AssertRows(Read(context, "SELECT current_user, session_user"), "ann|ann");
        Exec(context, "RESET SESSION AUTHORIZATION");
        AssertRows(Read(context, "SELECT current_user"), "postgres");
    }

    [TestMethod]
    public void RowLevelSecurity_FiltersEveryReadAndWrite()
    {
        using var context = OpenProtectedDocs();
        Assert.AreEqual(3, Read(context, "SELECT * FROM docs").Count, "The superuser is not restricted.");
        Exec(context, "SET ROLE ann");
        AssertRows(Read(context, "SELECT id FROM docs ORDER BY id"), "1", "3");
        AssertRows(Read(context, "SELECT id FROM docs WHERE id = 2"));
        AssertRows(Read(context, "SELECT count(*) FROM docs d JOIN docs e ON d.id = e.id"), "2");

        Exec(context, "UPDATE docs SET body = 'z'");
        Exec(context, "DELETE FROM docs WHERE id IN (2, 3)");
        Exec(context, "INSERT INTO docs VALUES (4, 'ann', 'd')");
        Denied(context, "INSERT INTO docs VALUES (5, 'bob', 'e')");
        Denied(context, "UPDATE docs SET owner = 'bob' WHERE id = 1");
        Denied(context, "INSERT INTO docs VALUES (2, 'ann', 'x') ON CONFLICT (id) DO UPDATE SET body = 'x'");

        Exec(context, "RESET ROLE");
        AssertRows(Read(context, "SELECT id, owner, body FROM docs ORDER BY id"), "1|ann|z", "2|bob|b", "4|ann|d");
    }

    [TestMethod]
    public void Policies_AreDefaultDeny_PermissiveOrRestrictive_AndPerRole()
    {
        using var context = OpenDocs();
        Exec(context, "ALTER TABLE docs ENABLE ROW LEVEL SECURITY");
        Exec(context, "SET ROLE ann");
        AssertRows(Read(context, "SELECT id FROM docs"));
        Exec(context, "RESET ROLE");

        Exec(context, "CREATE POLICY everything ON docs FOR SELECT TO ann USING (true)");
        Exec(context, "CREATE POLICY not_three ON docs AS RESTRICTIVE FOR SELECT USING (id <> 3)");
        Exec(context, "SET ROLE ann");
        AssertRows(Read(context, "SELECT id FROM docs ORDER BY id"), "1", "2");
        Exec(context, "UPDATE docs SET body = 'q'");
        Exec(context, "SET ROLE NONE");
        Exec(context, "SET ROLE bob");
        AssertRows(Read(context, "SELECT id FROM docs"));
        Exec(context, "RESET ROLE");
        AssertRows(Read(context, "SELECT count(*) FROM docs WHERE body = 'q'"), "0");

        Exec(context, "ALTER ROLE bob BYPASSRLS");
        Exec(context, "SET ROLE bob");
        Assert.AreEqual(3, Read(context, "SELECT * FROM docs").Count);
    }

    [TestMethod]
    public void Policies_CanReadSettingsAndOtherTables()
    {
        using var context = OpenDocs();
        Exec(context, "CREATE TABLE members (name text, team text)");
        Exec(context, "INSERT INTO members VALUES ('ann', 'red')");
        Exec(context, "ALTER TABLE docs ENABLE ROW LEVEL SECURITY");
        Exec(context, "CREATE POLICY team ON docs USING (current_setting('app.team', true) IN (SELECT team FROM members WHERE members.name = docs.owner))");
        Exec(context, "SET ROLE bob");
        AssertRows(Read(context, "SELECT id FROM docs"));
        Exec(context, "SET app.team = 'red'");
        AssertRows(Read(context, "SELECT id FROM docs ORDER BY id"), "1", "3");
        Denied(context, "SELECT * FROM members");
    }

    [TestMethod]
    public void Views_ReadWithTheOwnersRights_AndNeedTheirOwnGrant()
    {
        using var context = OpenProtectedDocs();
        Exec(context, "CREATE VIEW titles AS SELECT id FROM docs");
        Exec(context, "SET ROLE ann");
        Denied(context, "SELECT * FROM titles");
        Exec(context, "RESET ROLE");
        Exec(context, "GRANT SELECT ON titles TO ann");
        Exec(context, "SET ROLE ann");
        Assert.AreEqual(3, Read(context, "SELECT * FROM titles").Count);
    }

    [TestMethod]
    public void Security_SurvivesBackupAndRestore()
    {
        using (var source = OpenProtectedDocs())
        {
            Exec(source, "CREATE ROLE team");
            Exec(source, "GRANT team TO ann");
            source.Database.BackupToXml(_file);
        }

        using var target = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName + "-copy", true, Pg).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        target.Database.OpenConnection();
        target.Database.RestoreFromXml(_file);

        Exec(target, "SET ROLE ann");
        AssertRows(Read(target, "SELECT id FROM docs ORDER BY id"), "1", "3");
        Exec(target, "SET ROLE team");
        Denied(target, "SELECT * FROM docs");
    }

    [TestMethod]
    public void RenameAndDrop_KeepSecurityConsistent()
    {
        using var context = OpenDocs();
        Exec(context, "ALTER TABLE docs RENAME TO papers");
        Exec(context, "SET ROLE ann");
        Assert.AreEqual(3, Read(context, "SELECT * FROM papers").Count);
        Exec(context, "RESET ROLE");
        Exec(context, "DROP TABLE papers");
        Exec(context, "CREATE TABLE papers (id integer)");
        Exec(context, "SET ROLE ann");
        Denied(context, "SELECT * FROM papers");
    }

    [TestMethod]
    public void HiddenRows_AreNotEvaluated_AndSqliteCatalogOmitsSecurity()
    {
        using var context = OpenProtectedDocs();
        Exec(context, "SET ROLE ann");
        // Row 2 would divide by zero if the WHERE clause saw it.
        Exec(context, "UPDATE docs SET body = 'n' WHERE 10 / (id - 2) > 100");
        Exec(context, "DELETE FROM docs WHERE 10 / (id - 2) > 100");

        using var sqlite = Open(Sqlite);
        Assert.IsTrue(Read(sqlite, "SELECT type FROM sqlite_master").All(row => (string)row[0]! == "table"));
    }

    [TestMethod]
    public void MySql_UsersAndDatabaseGrants()
    {
        using var context = Open(MySql);
        Exec(context, "CREATE TABLE t (id int)");
        Exec(context, "CREATE USER IF NOT EXISTS 'app'@'localhost' IDENTIFIED BY 'secret'");
        Exec(context, "GRANT SELECT, INSERT ON shop.* TO 'app'@'localhost'");
        Exec(context, "SET ROLE app");
        Exec(context, "INSERT INTO t VALUES (1)");
        Denied(context, "DELETE FROM t");
        Exec(context, "SET ROLE DEFAULT");
        Exec(context, "DROP USER 'app'@'localhost'");
    }

    [TestMethod]
    public void SqlServer_ExecuteAsUser_AndRevert()
    {
        using var context = Open(SqlServer);
        Exec(context, "CREATE TABLE t (id int)");
        Exec(context, "CREATE USER app WITHOUT LOGIN");
        Exec(context, "CREATE ROLE readers");
        Exec(context, "ALTER ROLE readers ADD MEMBER app");
        Exec(context, "GRANT SELECT ON OBJECT::dbo.t TO readers");
        Exec(context, "EXECUTE AS USER = 'app'");
        AssertRows(Read(context, "SELECT * FROM t"));
        Denied(context, "INSERT INTO t VALUES (1)");
        Exec(context, "REVERT");
        Exec(context, "INSERT INTO t VALUES (1)");
    }

    [TestMethod]
    public void MySql_LoadDataInfile()
    {
        using var context = Open(MySql);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, name varchar(20), note varchar(20))");
        Exec(context, "INSERT INTO t VALUES (2, 'old', 'old')");
        File.WriteAllText(_file, "id,name,note\n1,\"a,b\",\\N\n2,new,x\\ty\n");

        var load = $"LOAD DATA LOCAL INFILE '{_file}' REPLACE INTO TABLE t FIELDS TERMINATED BY ',' OPTIONALLY ENCLOSED BY '\"' LINES TERMINATED BY '\\n' IGNORE 1 LINES";
        Exec(context, load);
        AssertRows(Read(context, "SELECT id, name, note FROM t ORDER BY id"), "1|a,b|NULL", "2|new|x\ty");

        Exec(context, "DELETE FROM t WHERE id = 1");
        Exec(context, load.Replace("REPLACE", "IGNORE"));
        AssertRows(Read(context, "SELECT id FROM t ORDER BY id"), "1", "2");
    }

    [TestMethod]
    public void SqlServer_BulkInsert()
    {
        using var context = Open(SqlServer);
        Exec(context, "CREATE TABLE t (id int, name varchar(20))");
        File.WriteAllText(_file, "id|name\r\n1|a\r\n2|\r\n");
        Exec(context, $"BULK INSERT dbo.t FROM '{_file}' WITH (FIELDTERMINATOR = '|', ROWTERMINATOR = '\\n', FIRSTROW = 2, TABLOCK)");
        File.WriteAllText(_file, "id,name\n3,\"c,d\"\n");
        Exec(context, $"BULK INSERT t FROM '{_file}' WITH (FORMAT = 'CSV', FIRSTROW = 2)");
        AssertRows(Read(context, "SELECT id, name FROM t ORDER BY id"), "1|a", "2|NULL", "3|c,d");
    }
}
