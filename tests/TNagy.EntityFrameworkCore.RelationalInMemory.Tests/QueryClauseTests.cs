using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Named windows, table functions, sampling, pivots, FOR JSON, casts, formatting and system views.</summary>
[TestClass]
public class QueryClauseTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility Ms = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility Ora = RelationalInMemoryCompatibility.Oracle;

    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    private TestDbContext OpenItems(RelationalInMemoryCompatibility dialect)
    {
        var context = Open(dialect);
        Exec(context, "CREATE TABLE t (id int primary key, name varchar(20), price decimal(10,2), dept int)");
        Exec(context, "INSERT INTO t VALUES (1,'a',10.5,1),(2,'b',9.25,1),(3,'c',100,2)");
        return context;
    }

    [TestMethod]
    public void DecimalColumns_SortAndAggregateAsNumbers()
    {
        using var context = OpenItems(Pg);
        Exec(context, "CREATE VIEW v AS SELECT price FROM t");

        AssertRows(Read(context, "SELECT price FROM t ORDER BY price"), "9.25", "10.5", "100");
        AssertRows(Read(context, "SELECT MAX(price), MIN(price) FROM t"), "100|9.25");
        AssertRows(Read(context, "SELECT price FROM v ORDER BY 1 DESC"), "100", "10.5", "9.25");
        AssertRows(Read(context, "SELECT x.price p FROM (SELECT price FROM t) x ORDER BY p"), "9.25", "10.5", "100");
        AssertRows(Read(context, "SELECT price FROM t UNION SELECT price FROM t ORDER BY 1"), "9.25", "10.5", "100");
    }

    [TestMethod]
    public void NamedWindows_FilterAndWithinGroup_OverAWindow()
    {
        using var context = OpenItems(Pg);

        AssertRows(Read(context, "SELECT COUNT(*) OVER w FROM t WINDOW w AS (ORDER BY id)"), "1", "2", "3");
        AssertRows(Read(context, "SELECT COUNT(*) OVER (w ORDER BY id) FROM t WINDOW w AS (PARTITION BY dept) ORDER BY id"), "1", "2", "1");
        AssertRows(Read(context, "SELECT COUNT(*) FILTER (WHERE price > 10) OVER () FROM t"), "2", "2", "2");
        AssertRows(Read(context, "SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY price) OVER (PARTITION BY dept) FROM t ORDER BY id"), "9.875", "9.875", "100");
        AssertRows(Read(context, "SELECT string_agg(name, ',' ORDER BY price) FROM t"), "b,a,c");
    }

    [TestMethod]
    public void TableFunctions_Sampling_AndTypedLiterals()
    {
        using var context = OpenItems(Pg);

        AssertRows(Read(context, "SELECT * FROM generate_series(1,3)"), "1", "2", "3");
        AssertRows(Read(context, "SELECT g.n FROM generate_series(5,1,-2) g(n)"), "5", "3", "1");
        AssertRows(Read(context, "SELECT s FROM unnest(ARRAY[4,5]) AS s"), "4", "5");
        AssertRows(Read(context, "SELECT x.value FROM t CROSS JOIN LATERAL STRING_SPLIT(t.name || ',z', ',') x WHERE t.id = 1"), "a", "z");
        AssertRows(Read(context, "SELECT COUNT(*) FROM t TABLESAMPLE BERNOULLI (100)"), "3");
        AssertRows(Read(context, "SELECT COUNT(*) FROM t TABLESAMPLE SYSTEM (0)"), "0");
        AssertRows(Read(context, "SELECT date '2024-01-02', 2 ^ 3"), "2024-01-02|8");
        AssertRows(Read(context, "SELECT to_char(date '2024-03-05', 'DD Mon YYYY')"), "05 Mar 2024");
    }

    [TestMethod]
    public void JsonAggregates_AndSystemViews_AndNoEffectStatements()
    {
        using var context = OpenItems(Pg);
        Exec(context, "CREATE ROLE someone");
        Exec(context, "GRANT SELECT ON t TO someone");
        Exec(context, "VACUUM");

        AssertRows(Read(context, "SELECT json_object_agg(name, id), json_agg(id), jsonb_build_object('k', 1) FROM t"),
            "{\"a\":1,\"b\":2,\"c\":3}|[1,2,3]|{\"k\":1}");
        AssertRows(Read(context, "SELECT column_name FROM information_schema.columns WHERE table_name = 't' AND ordinal_position < 3"), "id", "name");
        AssertRows(Read(context, "SELECT tablename FROM pg_catalog.pg_tables"), "t");
        AssertRows(Read(context, "SELECT name FROM public.t WHERE id = 1"), "a");
        Assert.IsTrue(Read(context, "EXPLAIN SELECT * FROM t WHERE id = 1").Single()[3]!.ToString()!.StartsWith("SEARCH t", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SqlServer_TopPercent_Pivot_ForJson_AndConversions()
    {
        using var context = OpenItems(Ms);

        AssertRows(Read(context, "SELECT TOP 34 PERCENT name FROM dbo.t WITH (NOLOCK) ORDER BY price DESC"), "c", "a");
        AssertRows(Read(context, "SELECT TRY_CAST('x' AS int), TRY_CONVERT(int,'3'), ISNULL(NULL, 1), CHOOSE(2,'a','b')"), "NULL|3|1|b");
        AssertRows(Read(context, "SELECT CONVERT(varchar(10), '2024-03-05', 101), FORMAT(1234.5, 'N2')"), "03/05/2024|1,234.50");
        AssertRows(Read(context, "SELECT JSON_OBJECTAGG(name : id), JSON_OBJECT('k':1) FROM t"), "{\"a\":1,\"b\":2,\"c\":3}|{\"k\":1}");
        AssertRows(Read(context, "SELECT id, name FROM t WHERE id < 3 FOR JSON PATH"), "[{\"id\":1,\"name\":\"a\"},{\"id\":2,\"name\":\"b\"}]");
        AssertRows(Read(context, "SELECT * FROM (SELECT dept, name, id FROM t) s PIVOT (SUM(id) FOR name IN ([a],[c])) AS p ORDER BY dept"), "1|1|NULL", "2|NULL|3");
        AssertRows(Read(context, "SELECT col, val FROM (SELECT id, dept FROM t WHERE id = 3) s UNPIVOT (val FOR col IN (id, dept)) u"), "id|3", "dept|2");
        AssertRows(Read(context, "SELECT value FROM STRING_SPLIT('a,b', ',')"), "a", "b");
    }

    [TestMethod]
    public void Oracle_Rownum_LimitsAndNumbersRows()
    {
        using var context = Open(Ora);
        Exec(context, "CREATE TABLE r (id number primary key, name varchar2(10))");
        Exec(context, "INSERT INTO r VALUES (3,'c')");
        Exec(context, "INSERT INTO r VALUES (1,'a')");
        Exec(context, "INSERT INTO r VALUES (2,'b')");

        AssertRows(Read(context, "SELECT name, ROWNUM FROM r WHERE ROWNUM <= 2"), "c|1", "a|2");
        AssertRows(Read(context, "SELECT ROWNUM, name FROM (SELECT name FROM r ORDER BY name) WHERE ROWNUM = 1"), "1|a");
    }
}
