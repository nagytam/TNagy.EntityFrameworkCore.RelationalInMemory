using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Full-text search, planar geometry, frame exclusion, hierarchy ordering, VALUES lists and SUMMARIZE.</summary>
[TestClass]
public class SearchFeatureTests : SqlFeatureTestBase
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
    public void PostgreSql_TextSearch_Geometry_AndFrameExclusion()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(context, "CREATE TABLE d (id int primary key, body text, loc text, embedding vector(3))");
        Exec(context, "CREATE INDEX i1 ON d USING gin (to_tsvector('english', body))");
        Exec(context, "CREATE INDEX i2 ON d USING hnsw (embedding vector_cosine_ops)");
        Exec(context, "INSERT INTO d VALUES (1, 'The quick brown fox', 'POINT(1 1)', '[1,0,0]'), (2, 'Lazy dogs sleep', 'POINT(4 5)', '[0,1,0]')");

        AssertRows(Read(context, "SELECT id FROM d WHERE to_tsvector('english', body) @@ to_tsquery('english', 'quick & fox')"), "1");
        AssertRows(Read(context, "SELECT id FROM d WHERE to_tsvector(body) @@ plainto_tsquery('lazy dogs')"), "2");
        AssertRows(Read(context, "SELECT ST_Distance(ST_Point(1, 1), loc) FROM d ORDER BY id"), "0", "5");
        AssertRows(Read(context, "SELECT id FROM d WHERE ST_Contains(ST_GeomFromText('POLYGON((0 0, 2 0, 2 2, 0 2, 0 0))'), loc)"), "1");
        AssertRows(
            Read(context, "SELECT id, SUM(id) OVER (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW EXCLUDE CURRENT ROW) FROM d ORDER BY id"),
            "1|NULL",
            "2|1");
    }

    [TestMethod]
    public void SqlServerAndMySql_TextSearch()
    {
        using var sqlServer = Open(RelationalInMemoryCompatibility.SqlServer);
        Exec(sqlServer, "CREATE TABLE d (id int primary key, body nvarchar(100))");
        Exec(sqlServer, "INSERT INTO d VALUES (1, 'The quick brown fox'), (2, 'Lazy dogs sleep')");
        AssertRows(Read(sqlServer, "SELECT id FROM d WHERE CONTAINS(body, '\"brown fox\" OR \"qui*\"')"), "1");
        AssertRows(Read(sqlServer, "SELECT id FROM d WHERE FREETEXT(body, 'sleeping dogs')"), "2");

        Exec(sqlServer, "DROP TABLE d");
        using var mySql = Open(RelationalInMemoryCompatibility.MySql);
        Exec(mySql, "CREATE TABLE d (id int primary key, body text, FULLTEXT KEY ft (body))");
        Exec(mySql, "INSERT INTO d VALUES (1, 'The quick brown fox'), (2, 'Lazy dogs sleep')");
        AssertRows(Read(mySql, "SELECT id FROM d WHERE MATCH(body) AGAINST ('quick')"), "1");
        AssertRows(Read(mySql, "SELECT id FROM d WHERE MATCH(body) AGAINST ('+lazy -fox' IN BOOLEAN MODE)"), "2");
    }

    [TestMethod]
    public void HierarchyCycles_ValuesLists_AndSummarize()
    {
        using var oracle = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(oracle, "CREATE TABLE e (id number primary key, boss number)");
        Exec(oracle, "INSERT INTO e VALUES (1, 3), (2, 1), (3, 1)");
        AssertRows(Read(oracle, "SELECT id, LEVEL FROM e START WITH id = 1 CONNECT BY NOCYCLE PRIOR id = boss ORDER SIBLINGS BY id DESC"), "1|1", "3|2", "2|2");

        using var db2 = Open(RelationalInMemoryCompatibility.Db2);
        AssertRows(Read(db2, "VALUES 1, 2"), "1", "2");

        Exec(db2, "DROP TABLE e");
        using var duck = Open(RelationalInMemoryCompatibility.DuckDb);
        Exec(duck, "CREATE TABLE t (a int, b varchar)");
        Exec(duck, "INSERT INTO t VALUES (1, 'x'), (2, NULL)");
        AssertRows(Read(duck, "SUMMARIZE t"), "a|int|1|2|2|2|0", "b|varchar|x|x|1|2|1");
    }
}
