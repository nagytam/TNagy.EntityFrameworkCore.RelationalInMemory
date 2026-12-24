using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public sealed class SchemaObjectTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;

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

    private static void Run(DbContext context, params string[] statements)
    {
        foreach (var statement in statements)
        {
            Exec(context, statement);
        }
    }

    private void Refused(DbContext context, RelationalInMemoryErrorCode code, string sql) =>
        Assert.AreEqual(code, ExpectEngineError(context, sql).Code, sql);

    private void NotSupported(DbContext context, string sql) => Refused(context, RelationalInMemoryErrorCode.NotSupported, sql);

    [TestMethod]
    public void Inheritance_ParentReadsAndWritesItsChildren()
    {
        using var context = Open();
        Run(context,
            "CREATE TABLE city (name text NOT NULL, pop integer CHECK (pop >= 0))",
            "CREATE TABLE capital (state text) INHERITS (city)",
            "INSERT INTO city VALUES ('a', 1)",
            "INSERT INTO capital VALUES ('b', 2, 'x')");
        AssertRows(Read(context, "SELECT * FROM city ORDER BY name"), "a|1", "b|2");
        AssertRows(Read(context, "SELECT name FROM ONLY city"), "a");
        AssertRows(Read(context, "SELECT * FROM capital"), "b|2|x");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO capital VALUES ('c', -1, 'x')");

        Run(context, "UPDATE city SET pop = pop + 10", "UPDATE ONLY city SET pop = pop + 100");
        AssertRows(Read(context, "SELECT pop FROM city ORDER BY name"), "111", "12");
        Run(context, "ALTER TABLE city ADD COLUMN area integer");
        AssertRows(Read(context, "SELECT area FROM capital"), "NULL");
        NotSupported(context, "DROP TABLE city");
        Run(context, "DELETE FROM city");
        AssertRows(Read(context, "SELECT count(*) FROM capital"), "0");
        Run(context, "DROP TABLE capital", "DROP TABLE city");
    }

    [TestMethod]
    public void RangePartitions_RouteRows_CheckBounds_AndMoveThemOnUpdate()
    {
        using var context = Open();
        Run(context,
            "CREATE TABLE m (id serial, d date NOT NULL, v integer, PRIMARY KEY (id, d)) PARTITION BY RANGE (d)",
            "CREATE TABLE m24 PARTITION OF m FOR VALUES FROM ('2024-01-01') TO ('2025-01-01')",
            "CREATE TABLE m25 PARTITION OF m FOR VALUES FROM ('2025-01-01') TO (MAXVALUE)",
            "INSERT INTO m (d, v) VALUES ('2024-05-01', 1), ('2025-05-01', 2)");
        AssertRows(Read(context, "SELECT id, v FROM m24"), "1|1");
        AssertRows(Read(context, "SELECT id, v FROM m25"), "2|2");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO m (d, v) VALUES ('2023-01-01', 3)");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO m24 (id, d, v) VALUES (9, '2025-01-01', 3)");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "CREATE TABLE bad PARTITION OF m FOR VALUES FROM ('2024-06-01') TO ('2024-07-01')");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "UPDATE m24 SET d = '2025-02-02'");

        Run(context, "UPDATE m SET d = '2025-02-02' WHERE v = 1");
        AssertRows(Read(context, "SELECT count(*) FROM m24"), "0");
        AssertRows(Read(context, "SELECT count(*) FROM m25"), "2");
        AssertRows(Read(context, "SELECT sum(v) FROM m"), "3");
        Run(context, "DELETE FROM m WHERE v = 1", "DROP TABLE m");
        Refused(context, RelationalInMemoryErrorCode.NotFound, "SELECT * FROM m25");
    }

    [TestMethod]
    public void ListPartitions_Default_AttachAndDetach()
    {
        using var context = Open();
        Run(context,
            "CREATE TABLE p (region text, n integer) PARTITION BY LIST (region)",
            "CREATE TABLE p_eu PARTITION OF p FOR VALUES IN ('de', 'fr')",
            "CREATE TABLE p_rest PARTITION OF p DEFAULT",
            "INSERT INTO p VALUES ('de', 1), ('us', 2), (NULL, 3)");
        AssertRows(Read(context, "SELECT n FROM p_rest ORDER BY n"), "2", "3");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "CREATE TABLE p_us PARTITION OF p FOR VALUES IN ('us')");

        Run(context, "CREATE TABLE p_jp (region text, n integer)", "INSERT INTO p_jp VALUES ('cn', 4)");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "ALTER TABLE p ATTACH PARTITION p_jp FOR VALUES IN ('jp')");
        Run(context, "UPDATE p_jp SET region = 'jp'", "ALTER TABLE p ATTACH PARTITION p_jp FOR VALUES IN ('jp')", "INSERT INTO p VALUES ('jp', 5)");
        AssertRows(Read(context, "SELECT count(*) FROM p"), "5");
        Run(context, "ALTER TABLE p DETACH PARTITION p_jp");
        AssertRows(Read(context, "SELECT count(*) FROM p"), "3");
        AssertRows(Read(context, "SELECT count(*) FROM p_jp"), "2");

        NotSupported(context, "CREATE TABLE h (id int) PARTITION BY HASH (id)");
        Refused(context, RelationalInMemoryErrorCode.InvalidValue, "CREATE TABLE u (id int PRIMARY KEY, k int) PARTITION BY RANGE (k)");
        NotSupported(context, "CREATE TABLE f (region text REFERENCES p (region))");
        Assert.ThrowsExactly<RelationalInMemoryException>(() => context.Database.BackupToXml(_file));
    }

    [TestMethod]
    public void GraphTables_AndMatch()
    {
        using var context = Open(SqlServer);
        Run(context,
            "CREATE TABLE person (id int PRIMARY KEY, name nvarchar(20)) AS NODE",
            "CREATE TABLE likes (since int) AS EDGE",
            "INSERT INTO person VALUES (1, 'ann'), (2, 'bob'), (3, 'cid')",
            "INSERT INTO likes VALUES ((SELECT $node_id FROM person WHERE id = 1), (SELECT $node_id FROM person WHERE id = 2), 2020)",
            "INSERT INTO likes ($from_id, $to_id, since) SELECT a.$node_id, b.$node_id, 2021 FROM person a, person b WHERE a.id = 2 AND b.id = 3");
        AssertRows(
            Read(context, "SELECT a.name, c.name FROM person a, likes l, person b, likes m, person c WHERE MATCH(a-(l)->b-(m)->c)"),
            "ann|cid");
        AssertRows(Read(context, "SELECT b.name FROM person a, likes l, person b WHERE MATCH(b<-(l)-a) AND a.name = 'ann'"), "bob");
        AssertRows(Read(context, "SELECT name, is_edge FROM sys.tables ORDER BY name"), "likes|1", "person|0");
        Refused(context, RelationalInMemoryErrorCode.InvalidValue, "INSERT INTO likes VALUES ('x', 'y', 1)");
    }

    [TestMethod]
    public void CompositeTypes_AndAlterType()
    {
        using var context = Open();
        Run(context,
            "CREATE TYPE addr AS (city text, zip integer)",
            "CREATE TABLE t (id int, a addr)",
            "INSERT INTO t VALUES (1, ROW('New York', 100))",
            "INSERT INTO t VALUES (2, '(Paris,75)')");
        AssertRows(Read(context, "SELECT a FROM t ORDER BY id"), "(\"New York\",100)", "(Paris,75)");
        AssertRows(Read(context, "SELECT (a).city, (a).zip + 1 FROM t ORDER BY id"), "New York|101", "Paris|76");
        Refused(context, RelationalInMemoryErrorCode.InvalidValue, "INSERT INTO t VALUES (3, '(only)')");
        NotSupported(context, "ALTER TYPE addr ADD ATTRIBUTE country text");

        Run(context,
            "CREATE TYPE mood AS ENUM ('sad', 'happy')",
            "CREATE TABLE p (m mood)",
            "INSERT INTO p VALUES ('sad')");
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO p VALUES ('ok')");
        Run(context,
            "ALTER TYPE mood ADD VALUE 'ok' BEFORE 'happy'",
            "ALTER TYPE mood ADD VALUE IF NOT EXISTS 'ok'",
            "INSERT INTO p VALUES ('ok')",
            "ALTER TYPE mood RENAME VALUE 'sad' TO 'blue'",
            "ALTER TYPE mood RENAME TO feeling",
            "CREATE TABLE q (m feeling)",
            "INSERT INTO q VALUES ('blue')");
        AssertRows(Read(context, "SELECT m FROM p ORDER BY m"), "blue", "ok");
    }

    [TestMethod]
    public void TableTypes_AndVariables()
    {
        using var context = Open(SqlServer);
        Run(context,
            "CREATE TYPE dbo.ids AS TABLE (id int PRIMARY KEY)",
            "CREATE TABLE t (id int)",
            "CREATE PROCEDURE add_all @rows dbo.ids READONLY AS BEGIN INSERT INTO t SELECT id FROM @rows END",
            "BEGIN DECLARE @v dbo.ids; INSERT INTO @v VALUES (1), (2); EXEC add_all @v; END",
            "BEGIN DECLARE @w TABLE (id int, n int); INSERT INTO @w VALUES (3, 1); UPDATE @w SET n = 2; INSERT INTO t SELECT id + n FROM @w; END");
        AssertRows(Read(context, "SELECT id FROM t ORDER BY id"), "1", "2", "5");
        Refused(context, RelationalInMemoryErrorCode.PrimaryKeyViolation, "BEGIN DECLARE @v ids; INSERT INTO @v VALUES (1), (1); END");
        Run(context, "BEGIN DECLARE @v ids; END", "DROP TYPE ids");
    }

    [TestMethod]
    public void Views_AlterRenameAndCreateOrAlter()
    {
        using var sql = Open(SqlServer);
        Run(sql, "CREATE TABLE t (a int)", "INSERT INTO t VALUES (1), (2)", "CREATE OR ALTER VIEW v AS SELECT a FROM t WHERE a = 1");
        Run(sql, "CREATE OR ALTER VIEW v AS SELECT a FROM t WHERE a = 2");
        AssertRows(Read(sql, "SELECT * FROM v"), "2");
        Run(sql, "ALTER VIEW v AS SELECT a + 10 AS b FROM t");
        AssertRows(Read(sql, "SELECT b FROM v ORDER BY b"), "11", "12");
        Refused(sql, RelationalInMemoryErrorCode.NotFound, "ALTER VIEW missing AS SELECT 1");

        using var pg = Open(Pg, "pg");
        Run(pg, "CREATE TABLE t (a int)", "INSERT INTO t VALUES (7)", "CREATE VIEW v AS SELECT a FROM t", "ALTER VIEW v RENAME TO w");
        AssertRows(Read(pg, "SELECT * FROM w"), "7");
        pg.Database.BackupToXml(_file);
        using var copy = Open(Pg, "copy");
        copy.Database.RestoreFromXml(_file);
        AssertRows(Read(copy, "SELECT * FROM w"), "7");
    }

    [TestMethod]
    public void Synonyms_StandForTablesAndViews()
    {
        using var context = Open(SqlServer);
        Run(context,
            "CREATE TABLE dbo.long_name (a int)",
            "CREATE SYNONYM dbo.s FOR dbo.long_name",
            "INSERT INTO s VALUES (1)",
            "UPDATE s SET a = 2",
            "CREATE VIEW v AS SELECT a FROM long_name",
            "CREATE SYNONYM sv FOR v");
        AssertRows(Read(context, "SELECT a FROM dbo.s"), "2");
        AssertRows(Read(context, "SELECT a FROM sv"), "2");
        AssertRows(Read(context, "SELECT name, base_object_name FROM sys.synonyms ORDER BY name"), "s|long_name", "sv|v");
        NotSupported(context, "DROP TABLE s");
        Refused(context, RelationalInMemoryErrorCode.InvalidValue, "CREATE TABLE s (a int)");
        Run(context, "DROP SYNONYM s", "DROP SYNONYM IF EXISTS s");
        Refused(context, RelationalInMemoryErrorCode.NotFound, "SELECT * FROM s");
    }

    [TestMethod]
    public void PostgresObjects_RulesAggregatesExtensionsPublications()
    {
        using var context = Open();
        Run(context,
            "CREATE EXTENSION IF NOT EXISTS \"uuid-ossp\"",
            "CREATE TABLESPACE fast LOCATION '/tmp/x'",
            "CREATE TABLE t (g int, v int)",
            "INSERT INTO t VALUES (1, 2), (1, 3), (2, NULL), (2, 5)",
            "CREATE FUNCTION mul(int, int) RETURNS int LANGUAGE sql STRICT AS 'SELECT $1 * $2'",
            "CREATE AGGREGATE product(int) (SFUNC = mul, STYPE = int)",
            "CREATE PUBLICATION pub FOR TABLE t",
            "CREATE STATISTICS st ON g, v FROM t");
        AssertRows(Read(context, "SELECT g, product(v) FROM t GROUP BY g ORDER BY g"), "1|6", "2|5");
        AssertRows(Read(context, "SELECT extname FROM pg_extension"), "uuid-ossp");
        AssertRows(Read(context, "SELECT pubname FROM pg_publication"), "pub");

        Run(context, "CREATE RULE nodelete AS ON DELETE TO t DO INSTEAD NOTHING", "DELETE FROM t");
        AssertRows(Read(context, "SELECT count(*) FROM t"), "4");
        Run(context, "DROP RULE nodelete ON t", "DELETE FROM t", "DROP PUBLICATION pub", "DROP AGGREGATE product(int)", "DROP EXTENSION \"uuid-ossp\"");
        AssertRows(Read(context, "SELECT count(*) FROM t"), "0");

        NotSupported(context, "CREATE EXTENSION postgis");
        NotSupported(context, "CREATE RULE r AS ON INSERT TO t DO ALSO DELETE FROM t");
        NotSupported(context, "CREATE SERVER s FOREIGN DATA WRAPPER postgres_fdw");
        NotSupported(context, "CREATE FOREIGN TABLE f (a int) SERVER s");
        NotSupported(context, "CREATE DATABASE other");

        using var mySql = Open(MySql, "my");
        NotSupported(mySql, "CREATE EVENT e ON SCHEDULE EVERY 1 DAY DO DELETE FROM t");
        Run(mySql, "DROP EVENT IF EXISTS e");
    }

    [TestMethod]
    public void SqlServerIndexesAndServerObjects()
    {
        using var context = Open(SqlServer);
        Run(context,
            "CREATE TABLE t (id int PRIMARY KEY, a int, b int)",
            "CREATE UNIQUE NONCLUSTERED INDEX ux ON dbo.t (a) WITH (FILLFACTOR = 80, ONLINE = OFF) ON [PRIMARY]",
            "CREATE NONCLUSTERED COLUMNSTORE INDEX cs ON t (b)",
            "INSERT INTO t VALUES (1, 1, 1)");
        Refused(context, RelationalInMemoryErrorCode.UniqueViolation, "INSERT INTO t VALUES (2, 1, 1)");
        AssertRows(
            Read(context, "SELECT name, type_desc, is_unique, is_disabled FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.t') ORDER BY index_id"),
            "PK_t|CLUSTERED|1|0", "ux|NONCLUSTERED|1|0", "cs|NONCLUSTERED COLUMNSTORE|0|0");

        Run(context, "ALTER INDEX ux ON t DISABLE", "INSERT INTO t VALUES (2, 1, 1)");
        AssertRows(Read(context, "SELECT is_disabled FROM sys.indexes WHERE name = 'ux'"), "1");
        Refused(context, RelationalInMemoryErrorCode.UniqueViolation, "ALTER INDEX ux ON t REBUILD");
        Run(context, "DELETE FROM t WHERE id = 2", "ALTER INDEX ALL ON t REBUILD", "ALTER INDEX ux ON t REORGANIZE");
        Refused(context, RelationalInMemoryErrorCode.UniqueViolation, "INSERT INTO t VALUES (2, 1, 1)");
        Refused(context, RelationalInMemoryErrorCode.NotFound, "ALTER INDEX nope ON t REBUILD");
        NotSupported(context, "CREATE INDEX i ON t (b) WITH (IGNORE_DUP_KEY = ON)");

        Run(context,
            "CREATE LOGIN bob WITH PASSWORD = 'x'",
            "CREATE STATISTICS s ON t (a)",
            "UPDATE STATISTICS t",
            "DROP STATISTICS t.s",
            "CREATE FULLTEXT CATALOG c AS DEFAULT",
            "CREATE PARTITION FUNCTION pf (int) AS RANGE LEFT FOR VALUES (1, 100)",
            "CREATE PARTITION SCHEME ps AS PARTITION pf ALL TO ([PRIMARY])",
            "CREATE TABLE onscheme (a int) ON ps (a)",
            "ALTER DATABASE CURRENT SET RECOVERY SIMPLE",
            "ALTER DATABASE mydb SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE",
            "DROP LOGIN bob");
        NotSupported(context, "ALTER DATABASE mydb SET READ_ONLY");
        NotSupported(context, "CREATE ASSEMBLY a FROM 'a.dll'");
        Refused(context, RelationalInMemoryErrorCode.InvalidValue, "CREATE TABLE two (a int IDENTITY, b int IDENTITY)");
        AssertRows(Read(context, "SELECT constraint_type FROM information_schema.table_constraints WHERE table_name = 't' ORDER BY 1"), "PRIMARY KEY", "UNIQUE");
    }

    [TestMethod]
    public void Postgres_AllowsSeveralIdentityColumns_EachWithItsOwnCounter()
    {
        using var context = Open();
        Run(context,
            "CREATE TABLE t (a serial, b int GENERATED BY DEFAULT AS IDENTITY, n int)",
            "INSERT INTO t (n) VALUES (1), (2)",
            "ALTER TABLE t ADD COLUMN c serial",
            "INSERT INTO t (n) VALUES (3)");
        AssertRows(Read(context, "SELECT a, b, c FROM t ORDER BY n"), "1|1|1", "2|2|2", "3|3|3");
    }

    [TestMethod]
    public void Rtree_MatchesSqlite()
    {
        string[] setup =
        [
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1, y0, y1)",
            "INSERT INTO r VALUES (1, 1.1, 2.2, -3.3, -0.1)",
            "INSERT INTO r (x0, x1, y0, y1) VALUES (5, 6, 5, 6)",
            "CREATE VIRTUAL TABLE i USING rtree_i32(id, a, b)",
            "INSERT INTO i VALUES (7, 1, 2)",
        ];
        AssertMatchesSqlite(setup, "SELECT * FROM r ORDER BY id", ordered: true);
        AssertMatchesSqlite(setup, "SELECT id FROM r WHERE x0 <= 5.5 AND x1 >= 5.5");
        AssertMatchesSqlite(setup, "SELECT * FROM i");

        using var context = OpenEngine();
        Run(context, setup);
        Refused(context, RelationalInMemoryErrorCode.CheckViolation, "INSERT INTO r VALUES (9, 2, 1, 0, 0)");
        context.Database.BackupToXml(_file);
        using var copy = OpenEngine(DatabaseName + "copy");
        copy.Database.RestoreFromXml(_file);
        Exec(copy, "INSERT INTO r VALUES (9, 1.1, 1.2, 0, 0)");
        AssertRows(Read(copy, "SELECT count(*) FROM r WHERE x0 < 1.1"), "2");
    }
}
