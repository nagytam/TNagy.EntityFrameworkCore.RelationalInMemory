using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Property graphs, COPY, XML schema collections, temporal keys and NOT ENFORCED constraints.</summary>
[TestClass]
public class SpecialisedFeatureTests : SqlFeatureTestBase
{
    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    [TestMethod]
    public void PropertyGraph_MatchesFixedLengthPaths()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(context, "CREATE TABLE person (id int primary key, name text)");
        Exec(context, "CREATE TABLE knows (id int primary key, a int, b int)");
        Exec(context, "INSERT INTO person VALUES (1, 'Ann'), (2, 'Bob'), (3, 'Cy')");
        Exec(context, "INSERT INTO knows VALUES (1, 1, 2), (2, 2, 3)");
        Exec(context, "CREATE PROPERTY GRAPH g VERTEX TABLES (person KEY (id)) EDGE TABLES (knows KEY (id) "
            + "SOURCE KEY (a) REFERENCES person (id) DESTINATION KEY (b) REFERENCES person (id))");

        AssertRows(Read(context, "SELECT f, t FROM GRAPH_TABLE (g MATCH (x IS person)-[IS knows]->(y IS person) COLUMNS (x.id AS f, y.id AS t)) ORDER BY f"), "1|2", "2|3");
        AssertRows(Read(context, "SELECT who FROM GRAPH_TABLE (g MATCH (x IS person WHERE x.id = 2)<-[IS knows]-(y IS person) COLUMNS (y.name AS who))"), "Ann");
        AssertRows(Read(context, "SELECT t FROM GRAPH_TABLE (g MATCH (x)-[]->()-[]->(z) WHERE x.id = 1 COLUMNS (z.name AS t))"), "Cy");
    }

    [TestMethod]
    public void Copy_WritesAndReadsCsv()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".csv");
        try
        {
            using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
            context.Database.ExecuteSqlRaw("CREATE TABLE a (id int primary key, name text)");
            context.Database.ExecuteSqlRaw("INSERT INTO a VALUES (1, 'Bob, \"B\"'), (2, NULL), (3, '')");
            context.Database.ExecuteSqlRaw($"COPY a TO '{path}' WITH (FORMAT csv, HEADER)");
            context.Database.ExecuteSqlRaw("CREATE TABLE b (id int primary key, name text)");
            context.Database.ExecuteSqlRaw($"COPY b FROM '{path}' CSV HEADER");

            AssertRows(Read(context, "SELECT id, name, name IS NULL FROM b ORDER BY id"), "1|Bob, \"B\"|0", "2|NULL|1", "3||0");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void XmlSchemas_TemporalKeys_AndNotEnforced()
    {
        using var sqlServer = Open(RelationalInMemoryCompatibility.SqlServer);
        Exec(sqlServer, "CREATE XML SCHEMA COLLECTION sc AS N'<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"a\" type=\"xs:int\"/></xs:schema>'");
        Exec(sqlServer, "CREATE TABLE x (id int primary key, doc xml(sc))");
        Exec(sqlServer, "INSERT INTO x VALUES (1, '<a>5</a>')");
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ExpectEngineError(sqlServer, "INSERT INTO x VALUES (2, '<a>no</a>')").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ExpectEngineError(sqlServer, "INSERT INTO x VALUES (3, '<b/>')").Code);

        using var mariaDb = Open(RelationalInMemoryCompatibility.MariaDb);
        Exec(mariaDb, "CREATE TABLE b (room int, s date, e date, PERIOD FOR p (s, e), UNIQUE (room, p WITHOUT OVERLAPS))");
        Exec(mariaDb, "INSERT INTO b VALUES (1, '2026-01-01', '2026-01-05'), (1, '2026-01-05', '2026-01-09'), (2, '2026-01-02', '2026-01-03')");
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ExpectEngineError(mariaDb, "INSERT INTO b VALUES (1, '2026-01-04', '2026-01-06')").Code);
        Exec(mariaDb, "CREATE TABLE c (id int, CONSTRAINT pos CHECK (id > 0) NOT ENFORCED, r int REFERENCES b(room) NOT ENFORCED)");
        Exec(mariaDb, "INSERT INTO c VALUES (-1, 99)");
    }

    [TestMethod]
    public void Copy_OutsideTheTemporaryDirectory_IsRefused()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(context, "CREATE TABLE a (id int)");
        var outside = Path.Combine(Path.GetTempPath(), "..", "copy.csv");
        var error = Assert.ThrowsExactly<RelationalInMemoryException>(() => context.Database.ExecuteSqlRaw($"COPY a TO '{outside}'"));
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }

    [TestMethod]
    public void Backup_KeepsSchemasGraphsAndTemporalKeys()
    {
        using var backup = new MemoryStream();
        using (var context = Open(RelationalInMemoryCompatibility.MariaDb))
        {
            Exec(context, "CREATE XML SCHEMA COLLECTION sc AS N'<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"a\" type=\"xs:int\"/></xs:schema>'");
            Exec(context, "CREATE TABLE x (id int primary key, doc xml(sc))");
            Exec(context, "CREATE TABLE b (room int, s date, e date, PERIOD FOR p (s, e), UNIQUE (room, p WITHOUT OVERLAPS))");
            Exec(context, "INSERT INTO b VALUES (1, '2026-01-01', '2026-01-05')");
            Exec(context, "CREATE PROPERTY GRAPH g VERTEX TABLES (x KEY (id))");
            context.Database.BackupToXml(backup);
            context.Database.EnsureDeleted();
        }

        using var restored = Open(RelationalInMemoryCompatibility.MariaDb);
        backup.Position = 0;
        restored.Database.RestoreFromXml(backup);

        Exec(restored, "INSERT INTO x VALUES (1, '<a>5</a>')");
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ExpectEngineError(restored, "INSERT INTO x VALUES (2, '<a>no</a>')").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ExpectEngineError(restored, "INSERT INTO b VALUES (1, '2026-01-02', '2026-01-03')").Code);
        AssertRows(Read(restored, "SELECT i FROM GRAPH_TABLE (g MATCH (v) COLUMNS (v.id AS i))"), "1");
    }
}
