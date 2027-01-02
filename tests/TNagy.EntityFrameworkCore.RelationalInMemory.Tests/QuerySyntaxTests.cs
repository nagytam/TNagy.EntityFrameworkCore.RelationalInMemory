using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Dialect query syntax: GROUPS frames, array slices, record functions, FOR XML, OPTION, WITH ROLLUP, user variables,
/// STRAIGHT_JOIN, FOUND_ROWS, JSON_TABLE, (+) joins, MATCH_RECOGNIZE, MODEL, flashback, json_each/json_tree and INDEXED BY.
/// </summary>
[TestClass]
public class QuerySyntaxTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility Ms = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility My = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility Ora = RelationalInMemoryCompatibility.Oracle;

    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    private TestDbContext OpenStaff(RelationalInMemoryCompatibility dialect)
    {
        var context = Open(dialect);
        Exec(context, "CREATE TABLE dept (id int primary key, name varchar(20))");
        Exec(context, "CREATE TABLE emp (id int primary key, name varchar(20), dept int, pay int)");
        Exec(context, "INSERT INTO dept VALUES (1,'dev'),(2,'ops'),(3,'hr')");
        Exec(context, "INSERT INTO emp VALUES (1,'ann',1,10),(2,'bob',1,20),(3,'cid',2,20),(4,'dee',NULL,30)");
        return context;
    }

    private static void Fails(DbContext context, string sql, RelationalInMemoryErrorCode? code = null)
    {
        var error = Assert.ThrowsExactly<RelationalInMemoryException>(() => Read(context, sql));
        if (code is { } expected)
        {
            Assert.AreEqual(expected, error.Code, error.Message);
        }
    }

    [TestMethod]
    public void GroupsFrames_CountPeerGroups()
    {
        using var context = OpenStaff(Pg);

        AssertRows(Read(context, "SELECT id, SUM(pay) OVER (ORDER BY pay GROUPS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM emp ORDER BY id"),
            "1|10", "2|50", "3|50", "4|70");
        AssertRows(Read(context, "SELECT id, COUNT(*) OVER (ORDER BY pay GROUPS BETWEEN 1 FOLLOWING AND UNBOUNDED FOLLOWING) FROM emp ORDER BY id"),
            "1|3", "2|1", "3|1", "4|0");
        Fails(context, "SELECT SUM(pay) OVER (GROUPS CURRENT ROW) FROM emp");
    }

    [TestMethod]
    public void ArraySlices()
    {
        using var context = Open(Pg);

        AssertRows(Read(context, "SELECT (ARRAY[1,2,3,4])[2:3], (ARRAY[1,2,3])[:2], (ARRAY[1,2,3])[2:], (ARRAY[1,2])[3:4], (ARRAY[1,2,3])[2]"),
            "{2,3}|{1,2}|{2,3}|{}|2");
    }

    [TestMethod]
    public void JsonRecordFunctions()
    {
        using var context = Open(Pg);
        Exec(context, "CREATE TABLE docs (id int primary key, body text)");
        Exec(context, "INSERT INTO docs VALUES (1, '[{\"a\":1,\"b\":\"x\"},{\"a\":2}]'), (2, '[]')");

        AssertRows(Read(context, "SELECT * FROM json_to_record('{\"a\":\"5\",\"b\":{\"c\":1},\"z\":0}') AS x(a int, b text)"), "5|{\"c\":1}");
        AssertRows(Read(context, "SELECT d.id, x.a, x.b FROM docs d CROSS JOIN LATERAL jsonb_to_recordset(d.body) AS x(a int, b text) ORDER BY x.a"),
            "1|1|x", "1|2|NULL");
        AssertRows(Read(context, "SELECT key, value FROM json_each_text('{\"a\":\"x\",\"b\":2}')"), "a|x", "b|2");
        AssertRows(Read(context, "SELECT * FROM json_object_keys('{\"a\":1,\"b\":2}') AS k"), "a", "b");
        Exec(context, "CREATE TABLE shape (a int, b text)");
        AssertRows(Read(context, "SELECT * FROM json_populate_record(NULL::shape, '{\"b\":\"y\",\"a\":3}')"), "3|y");
        AssertRows(Read(context, "SELECT id FROM docs d WHERE EXISTS (SELECT 1 FROM json_to_recordset(d.body) AS x(a int) WHERE x.a = 2)"), "1");
    }

    [TestMethod]
    public void ForXml_RawPathAndAuto()
    {
        using var context = OpenStaff(Ms);

        AssertRows(Read(context, "SELECT id, name, dept FROM emp WHERE id > 2 ORDER BY id FOR XML RAW"),
            "<row id=\"3\" name=\"cid\" dept=\"2\"/><row id=\"4\" name=\"dee\"/>");
        AssertRows(Read(context, "SELECT id, name FROM emp WHERE id = 1 FOR XML RAW('e'), ELEMENTS, ROOT('all')"),
            "<all><e><id>1</id><name>ann</name></e></all>");
        AssertRows(Read(context, "SELECT id AS [@id], name AS [who/first], pay AS [who/pay], '<&' FROM emp WHERE id = 1 FOR XML PATH('p')"),
            "<p id=\"1\"><who><first>ann</first><pay>10</pay></who>&lt;&amp;</p>");
        AssertRows(Read(context, "SELECT ',' + name FROM emp ORDER BY id FOR XML PATH('')"), ",ann,bob,cid,dee");
        AssertRows(
            Read(context, "SELECT d.name, STUFF((SELECT ',' + e.name FROM emp e WHERE e.dept = d.id ORDER BY e.id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, '') FROM dept d ORDER BY d.id"),
            "dev|ann,bob", "ops|cid", "hr|NULL");
        AssertRows(Read(context, "SELECT d.name, e.name AS who FROM dept d JOIN emp e ON e.dept = d.id ORDER BY d.id, e.id FOR XML AUTO"),
            "<d name=\"dev\"><e who=\"ann\"/><e who=\"bob\"/></d><d name=\"ops\"><e who=\"cid\"/></d>");
        AssertRows(Read(context, "SELECT name FROM emp WHERE id = 9 FOR XML PATH"));
        Fails(context, "SELECT name, name FROM emp FOR XML EXPLICIT", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void OptionHints_AndMaxRecursion()
    {
        using var context = OpenStaff(Ms);
        const string Count = "WITH n AS (SELECT 1 AS i UNION ALL SELECT i + 1 FROM n WHERE i < 5) SELECT COUNT(*) FROM n";
        var recursive = Count;

        AssertRows(Read(context, "SELECT COUNT(*) FROM emp OPTION (RECOMPILE, MAXDOP 1, OPTIMIZE FOR (@p = 1), HASH JOIN)"), "4");
        AssertRows(Read(context, recursive + " OPTION (MAXRECURSION 4)"), "5");
        Fails(context, recursive + " OPTION (MAXRECURSION 3)", RelationalInMemoryErrorCode.InvalidValue);
        Exec(context, "UPDATE emp SET pay = pay WHERE id = 1 OPTION (LOOP JOIN)");
        Fails(context, "SELECT 1 OPTION (NONSENSE)", RelationalInMemoryErrorCode.SyntaxError);
    }

    [TestMethod]
    public void SqlServer_RecursionStopsAfter100StepsUnlessMaxRecursionSaysOtherwise()
    {
        using var context = OpenStaff(Ms);
        const string Upto = "WITH n AS (SELECT 1 AS i UNION ALL SELECT i + 1 FROM n WHERE i < {0}) SELECT COUNT(*) FROM n";

        AssertRows(Read(context, string.Format(Upto, 101)), "101");
        Fails(context, string.Format(Upto, 102), RelationalInMemoryErrorCode.InvalidValue);
        AssertRows(Read(context, string.Format(Upto, 200) + " OPTION (MAXRECURSION 0)"), "200");
        AssertRows(Read(context, string.Format(Upto, 102) + " OPTION (MAXRECURSION 101)"), "102");
    }

    [TestMethod]
    public void MySqlWithRollup_ListsSubtotalsAfterTheirRows()
    {
        using var context = OpenStaff(My);

        AssertRows(Read(context, "SELECT dept, SUM(pay) FROM emp WHERE dept IS NOT NULL GROUP BY dept WITH ROLLUP"), "1|30", "2|20", "NULL|50");
        AssertRows(Read(context, "SELECT dept AS d, pay, COUNT(*) FROM emp WHERE dept IS NOT NULL GROUP BY 1, 2 WITH ROLLUP"),
            "1|10|1", "1|20|1", "1|NULL|2", "2|20|1", "2|NULL|1", "NULL|NULL|3");
    }

    [TestMethod]
    public void MySqlUserVariables()
    {
        using var context = OpenStaff(My);

        AssertRows(Read(context, "SELECT @v := 2, @v + 1"), "2|3");
        AssertRows(Read(context, "SELECT @v"), "2");
        Exec(context, "SET @n := 0, @m = 5");
        AssertRows(Read(context, "SELECT @n := @n + 1, name FROM emp ORDER BY id"), "1|ann", "2|bob", "3|cid", "4|dee");
        AssertRows(Read(context, "SELECT @n + @m"), "9");
        Fails(context, "SELECT @never_set");
    }

    [TestMethod]
    public void MySqlStraightJoin_AndFoundRows()
    {
        using var context = OpenStaff(My);

        AssertRows(Read(context, "SELECT e.name FROM emp e STRAIGHT_JOIN dept d ON d.id = e.dept ORDER BY e.id"), "ann", "bob", "cid");
        AssertRows(Read(context, "SELECT STRAIGHT_JOIN COUNT(*) FROM emp STRAIGHT_JOIN dept"), "12");
        AssertRows(Read(context, "SELECT SQL_CALC_FOUND_ROWS name FROM emp ORDER BY id LIMIT 1"), "ann");
        AssertRows(Read(context, "SELECT FOUND_ROWS()"), "4");
        AssertRows(Read(context, "SELECT FOUND_ROWS()"), "1");
        Read(context, "SELECT name FROM emp ORDER BY id LIMIT 1, 2");
        AssertRows(Read(context, "SELECT FOUND_ROWS()"), "3");
    }

    [TestMethod]
    public void JsonTable_WildcardsOrdinalityAndNestedPaths()
    {
        using var context = Open(My);

        AssertRows(Read(context, "SELECT * FROM JSON_TABLE('[{\"a\":1},{\"a\":2},{}]', '$[*]' COLUMNS (n FOR ORDINALITY, a INT PATH '$.a' DEFAULT '9' ON EMPTY, has INT EXISTS PATH '$.a')) AS t"),
            "1|1|1", "2|2|1", "3|9|0");
        AssertRows(Read(context, "SELECT * FROM JSON_TABLE('[{\"id\":1,\"tags\":[\"x\",\"y\"]},{\"id\":2,\"tags\":[]}]', '$[*]' COLUMNS (id INT PATH '$.id', NESTED PATH '$.tags[*]' COLUMNS (tag VARCHAR(10) PATH '$'))) AS t"),
            "1|x", "1|y", "2|NULL");
        AssertRows(Read(context, "SELECT * FROM JSON_TABLE('{\"a\":[1,2]}', '$.a[*]' COLUMNS (v INT PATH '$')) t"), "1", "2");
        Fails(context, "SELECT * FROM JSON_TABLE('[{}]', '$[*]' COLUMNS (a INT PATH '$.a' ERROR ON EMPTY)) t", RelationalInMemoryErrorCode.InvalidValue);
    }

    [TestMethod]
    public void OracleOuterJoinOperator()
    {
        using var context = OpenStaff(Ora);

        AssertRows(Read(context, "SELECT e.name, d.name FROM emp e, dept d WHERE e.dept = d.id(+) ORDER BY e.id"), "ann|dev", "bob|dev", "cid|ops", "dee|NULL");
        AssertRows(Read(context, "SELECT d.name, e.name FROM emp e, dept d WHERE d.id = e.dept(+) AND e.pay(+) > 10 ORDER BY d.id"), "dev|bob", "ops|cid", "hr|NULL");
        AssertRows(Read(context, "SELECT * FROM emp e, dept d WHERE e.dept(+) = d.id AND d.id = 3"), "NULL|NULL|NULL|NULL|3|hr");
        Fails(context, "SELECT 1 FROM emp e, dept d WHERE e.dept = d.id(+) OR e.id = 1");
    }

    [TestMethod]
    public void OracleMatchRecognize()
    {
        using var context = Open(Ora);
        Exec(context, "CREATE TABLE ticks (sym varchar(5), d int, price int)");
        Exec(context, "INSERT INTO ticks VALUES ('a',1,10),('a',2,8),('a',3,6),('a',4,9),('a',5,11),('a',6,7),('b',1,5),('b',2,6)");
        const string Pattern = "PATTERN (strt down+ up+) DEFINE down AS down.price < PREV(down.price), up AS up.price > PREV(up.price)";

        AssertRows(
            Read(context, "SELECT * FROM ticks MATCH_RECOGNIZE (PARTITION BY sym ORDER BY d MEASURES strt.d AS s, LAST(down.d) AS bottom, LAST(up.d) AS e, MATCH_NUMBER() AS m, COUNT(*) AS c, SUM(down.price) AS low ONE ROW PER MATCH " + Pattern + ")"),
            "a|1|3|5|1|5|14");
        AssertRows(
            Read(context, "SELECT d, cls, run FROM ticks MATCH_RECOGNIZE (PARTITION BY sym ORDER BY d MEASURES CLASSIFIER() AS cls, COUNT(*) AS run ALL ROWS PER MATCH " + Pattern + ") mr"),
            "1|STRT|1", "2|DOWN|2", "3|DOWN|3", "4|UP|4", "5|UP|5");
        AssertRows(
            Read(context, "SELECT s, e FROM ticks MATCH_RECOGNIZE (ORDER BY sym, d MEASURES FIRST(d) AS s, FINAL LAST(d) AS e AFTER MATCH SKIP TO NEXT ROW PATTERN (x{2}) DEFINE x AS price > 8)"),
            "4|5");
    }

    [TestMethod]
    public void OracleModel()
    {
        using var context = Open(Ora);
        Exec(context, "CREATE TABLE sales (region varchar(5), product varchar(5), yr int, amount int)");
        Exec(context, "INSERT INTO sales VALUES ('n','pen',2001,10),('n','pen',2002,20),('s','pen',2001,5),('s','pen',2002,7)");

        AssertRows(
            Read(context, "SELECT region, yr, s FROM sales MODEL PARTITION BY (region) DIMENSION BY (product, yr) MEASURES (amount AS s) RULES (s['pen', 2003] = s['pen', 2002] + s['pen', 2001], s['all', 2003] = SUM(s)[ANY, 2003]) ORDER BY region, yr, product"),
            "n|2001|10", "n|2002|20", "n|2003|30", "n|2003|30", "s|2001|5", "s|2002|7", "s|2003|12", "s|2003|12");
        AssertRows(
            Read(context, "SELECT region, yr, s FROM sales MODEL RETURN UPDATED ROWS PARTITION BY (region) DIMENSION BY (yr) MEASURES (amount s) RULES UPDATE (s[yr > 2001] = s[CV()] * 10) ORDER BY region"),
            "n|2002|200", "s|2002|70");
        Fails(context, "SELECT * FROM sales MODEL DIMENSION BY (region, yr) MEASURES (amount) RULES AUTOMATIC ORDER (amount['n', 2001] = 1)", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void OracleFlashback_NeedsHistory()
    {
        using var context = OpenStaff(Ora);

        Fails(context, "SELECT * FROM emp AS OF TIMESTAMP SYSTIMESTAMP - INTERVAL '1' HOUR", RelationalInMemoryErrorCode.NotSupported);
        Fails(context, "SELECT * FROM emp AS OF SCN 12345", RelationalInMemoryErrorCode.NotSupported);
        Fails(context, "SELECT * FROM emp VERSIONS BETWEEN SCN MINVALUE AND MAXVALUE", RelationalInMemoryErrorCode.NotSupported);
    }

    [TestMethod]
    public void SqliteJsonEachAndTree_MatchSqlite()
    {
        using var context = OpenEngine();
        using var sqlite = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        sqlite.Open();
        const string Doc = "'{\"a\":[1,2.5,true,null],\"b\":{\"c\":\"x\"}}'";
        foreach (var sql in new[]
        {
            $"SELECT key, value, type, atom, fullkey, path FROM json_each({Doc})",
            $"SELECT key, value, type, fullkey FROM json_each({Doc}, '$.a')",
            $"SELECT key, value, type, atom, fullkey, path FROM json_tree({Doc})",
            "SELECT key, value, type, fullkey FROM json_each('5')",
            $"SELECT count(*) FROM json_each({Doc}, '$.missing')",
        })
        {
            using var command = sqlite.CreateCommand();
            command.CommandText = sql;
            CollectionAssert.AreEqual(ReadAll(command).Select(Render).ToList(), Read(context, sql).Select(Render).ToList(), sql);
        }

        Exec(context, "CREATE TABLE t (id int, tags text)");
        Exec(context, "INSERT INTO t VALUES (1, '[\"x\",\"y\"]'), (2, '[\"z\"]')");
        AssertRows(Read(context, "SELECT id FROM t WHERE EXISTS (SELECT 1 FROM json_each(t.tags) WHERE value = 'y')"), "1");
        AssertRows(Read(context, "SELECT t.id, j.value FROM t, json_each(t.tags) j ORDER BY 1, 2"), "1|x", "1|y", "2|z");
    }

    [TestMethod]
    public void SqliteIndexedBy()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE TABLE t (id int, v int)");
        Exec(context, "CREATE INDEX ix ON t (v)");
        Exec(context, "INSERT INTO t VALUES (1, 2)");

        AssertRows(Read(context, "SELECT id FROM t INDEXED BY ix WHERE v = 2"), "1");
        AssertRows(Read(context, "SELECT id FROM t NOT INDEXED WHERE v = 2"), "1");
        Exec(context, "UPDATE t INDEXED BY ix SET v = 3 WHERE v = 2");
        Exec(context, "DELETE FROM t NOT INDEXED WHERE v = 9");
        Fails(context, "SELECT * FROM t INDEXED BY nothing", RelationalInMemoryErrorCode.NotFound);
        Fails(context, "DELETE FROM t INDEXED BY nothing", RelationalInMemoryErrorCode.NotFound);
    }
}
