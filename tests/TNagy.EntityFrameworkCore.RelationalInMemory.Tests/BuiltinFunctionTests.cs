using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>The built-in functions that only some dialects have. Expected values are the ones the named database documents.</summary>
[TestClass]
public class BuiltinFunctionTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility Ms = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility My = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility Ora = RelationalInMemoryCompatibility.Oracle;

    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory($"{DatabaseName}-{dialect}", true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    /// <summary>Each line is an expression (or the rest of a SELECT), then =>, then the rendered rows separated by ;.</summary>
    private void Check(RelationalInMemoryCompatibility dialect, params string[] cases)
    {
        using var context = Open(dialect);
        foreach (var line in cases)
        {
            var split = line.LastIndexOf(" => ", StringComparison.Ordinal);
            var actual = string.Join(";", Read(context, "SELECT " + line[..split]).Select(Render));
            Assert.AreEqual(line[(split + 4)..], actual, line);
        }
    }

    [TestMethod]
    public void PostgreSql_StringsAndNumbers() => Check(Pg,
        "initcap('hello wORLD') => Hello World",
        "translate('12345', '143', 'ax') => a2x5",
        "btrim('xxaxx', 'x') => a",
        "ascii('A') => 65",
        "chr(233) => é",
        "starts_with('abc', 'ab') => 1",
        "to_hex(-1) => ffffffff",
        "quote_ident('Foo bar') => \"Foo bar\"",
        "quote_literal('O''Re') => 'O''Re'",
        "initcap(NULL) => NULL",
        "num_nulls(1, NULL, 2) => 1",
        "num_nonnulls(1, NULL, 2) => 2",
        "width_bucket(5.35, 0.024, 10.06, 5) => 3",
        "div(9, 4) => 2",
        "gcd(1071, 462) => 21",
        "lcm(1071, 462) => 23562",
        "factorial(5) => 120",
        "cbrt(27) => 3",
        "trunc(42.4382, 2) => 42.43",
        "trunc(8.2, 1) => 8.2",
        "trunc(-42.8) => -42",
        "log(100) => 2",
        "log(2, 64) => 6",
        "degrees(pi()) => 180",
        "atan2(0, 1) => 0",
        "pg_typeof(1) => integer",
        "current_setting('search_path') => \"$user\", public",
        "point(1, 2) => (1,2)");

    [TestMethod]
    public void PostgreSql_DatesAndArrays() => Check(Pg,
        "make_date(2024, 2, 29) => 2024-02-29",
        "make_timestamp(2024, 1, 2, 3, 4, 5.5) => 2024-01-02 03:04:05.5000000",
        "DATE '2024-01-01' + make_interval(days => 1) => 2024-01-02",
        "to_timestamp(1700000000) => 2023-11-14 22:13:20.0000000",
        "date_bin('15 minutes', '2024-01-01 10:44:00', '2024-01-01 00:00:00') => 2024-01-01 10:30:00.0000000",
        "date_bin(INTERVAL '1 hour', '2024-01-01 10:44:00', '2024-01-01 00:00:00') => 2024-01-01 10:00:00.0000000",
        "array_append(ARRAY[1,2], 3) => {1,2,3}",
        "array_prepend(0, ARRAY[1]) => {0,1}",
        "array_cat(ARRAY[1], ARRAY[2]) => {1,2}",
        "array_position(ARRAY['a','b'], 'b') => 2",
        "array_position(ARRAY['a'], 'z') => NULL",
        "array_remove(ARRAY[1,2,1], 1) => {2}",
        "array_replace(ARRAY[1,2], 2, 9) => {1,9}",
        "array_to_string(ARRAY[1,NULL,3], ',', '*') => 1,*,3",
        "string_to_array('a,b', ',') => {\"a\",\"b\"}",
        "regexp_matches('foobar', 'o(b)(a)') => {\"b\",\"a\"}",
        "* FROM regexp_matches('a1a2', 'a[0-9]', 'g') => {\"a1\"};{\"a2\"}");

    [TestMethod]
    public void PostgreSql_Json() => Check(Pg,
        "to_json(ARRAY[1,2]) => [1,2]",
        "row_to_json(row(1, 'a')) => {\"f1\":1,\"f2\":\"a\"}",
        "json_array_length('[1,2,3]') => 3",
        "jsonb_typeof('{}') => object",
        "jsonb_set('{\"a\":{\"b\":1}}', '{a,b}', '2') => {\"a\":{\"b\":2}}",
        "jsonb_set('{\"a\":1}', '{c}', '2', false) => {\"a\":1}",
        "jsonb_insert('[1,2]', '{1}', '9') => [1,9,2]",
        "jsonb_path_query_array('{\"a\":[1,2]}', '$.a[*]') => [1,2]",
        "jsonb_path_exists('{\"a\":1}', '$.b') => 0",
        "jsonb_extract_path_text('{\"a\":{\"b\":\"x\"}}', 'a', 'b') => x",
        "jsonb_strip_nulls('{\"a\":null,\"b\":1}') => {\"b\":1}",
        "* FROM jsonb_path_query('[1,2]', '$[*]') => 1;2");

    [TestMethod]
    public void PostgreSql_RowToJsonOfATable_AndRegressionAggregates()
    {
        using var context = Open(Pg);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, name text)");
        Exec(context, "INSERT INTO t VALUES (1, 'a'), (2, 'b'), (3, NULL)");
        AssertRows(Read(context, "SELECT row_to_json(t) FROM t WHERE id = 1"), "{\"id\":1,\"name\":\"a\"}");
        AssertRows(Read(context, "SELECT regr_slope(id * 2, id), regr_intercept(id * 2, id), regr_count(id, id), regr_r2(id * 2, id) FROM t"), "2|0|3|1");
    }

    [TestMethod]
    public void PostgreSql_Setval()
    {
        using var context = Open(Pg);
        Exec(context, "CREATE SEQUENCE s");
        AssertRows(Read(context, "SELECT setval('s', 10), nextval('s')"), "10|11");
        AssertRows(Read(context, "SELECT setval('s', 20, false), nextval('s')"), "20|20");
    }

    [TestMethod]
    public void SqlServer_Functions() => Check(Ms,
        "DATENAME(month, '2024-03-05') => March",
        "DATENAME(dw, '2024-03-05') => Tuesday",
        "DATETRUNC(month, '2024-03-05') => 2024-03-01",
        "DATETRUNC(week, '2024-03-05') => 2024-03-03",
        "DATE_BUCKET(month, 3, '2024-08-05') => 2024-07-01",
        "PARSE('1.234,5' AS decimal(10,2) USING 'de-DE') => 1234.5",
        "TRY_PARSE('abc' AS int) => NULL",
        "DATETIME2FROMPARTS(2024, 1, 2, 3, 4, 5, 123, 3) => 2024-01-02 03:04:05.1230000",
        "SWITCHOFFSET('2024-01-01 10:00:00 +00:00', '+02:00') => 2024-01-01 12:00:00.0000000 +02:00",
        "ISDATE('2024-13-01') => 0",
        "QUOTENAME('a]b') => [a]]b]",
        "REPLICATE('ab', 3) => ababab",
        "STR(123.45, 6, 1) =>  123.5",
        "SOUNDEX('Ashcraft') => A261",
        "DIFFERENCE('Green', 'Greene') => 4",
        "UNICODE('é') => 233",
        "NCHAR(233) => é",
        "TRANSLATE('2*[3+4]', '[]', '()') => 2*(3+4)",
        "CHECKSUM(1) => 1",
        "CAST(DECOMPRESS(COMPRESS('hello')) AS varchar(max)) => hello",
        "ISNUMERIC('$1,000.5') => 1",
        "SCHEMA_NAME() => dbo",
        "LOG(8, 2) => 3",
        "SQUARE(3) => 9",
        "STRING_ESCAPE('a\"b', 'json') => a\\\"b",
        "JSON_PATH_EXISTS('{\"a\":1}', '$.a') => 1",
        "geometry::STGeomFromText('POINT(1 2)', 0) => POINT(1 2)",
        "VARP(x), VAR(x), APPROX_COUNT_DISTINCT(x) FROM (VALUES (1), (2), (2)) t(x) => 0.2222222222222222|0.3333333333333333|2");

    [TestMethod]
    public void SqlServer_TransactionCountErrorAndIdentity()
    {
        using var context = Open(Ms);
        Exec(context, "CREATE TABLE ic (id int IDENTITY(1,1) PRIMARY KEY, v int)");
        Exec(context, "INSERT INTO ic (v) VALUES (1), (2)");
        AssertRows(Read(context, "SELECT IDENT_CURRENT('ic'), @@TRANCOUNT"), "2|0");
        Exec(context, "BEGIN TRANSACTION");
        AssertRows(Read(context, "SELECT @@TRANCOUNT"), "1");
        Exec(context, "COMMIT");
        ExpectEngineError(context, "SELECT * FROM nosuch");
        AssertRows(Read(context, "SELECT @@ERROR"), "208");
        AssertRows(Read(context, "SELECT @@ERROR"), "0");
    }

    [TestMethod]
    public void MySql_Functions() => Check(My,
        "IF(1 > 2, 'a', 'b') => b",
        "ELT(2, 'a', 'b') => b",
        "FIELD('b', 'a', 'B') => 2",
        "FIND_IN_SET('b', 'a,b,c') => 2",
        "SUBSTRING_INDEX('a.b.c', '.', -2) => b.c",
        "DATE_FORMAT('2024-03-05 14:07:09', '%W %D %M %Y %h:%i %p') => Tuesday 5th March 2024 02:07 PM",
        "STR_TO_DATE('05,3,2024', '%d,%m,%Y') => 2024-03-05",
        "STR_TO_DATE('zz', '%Y') => NULL",
        "UNIX_TIMESTAMP('2024-01-01 00:00:00') => 1704067200",
        "FROM_UNIXTIME(0) => 1970-01-01 00:00:00",
        "INET_ATON('10.0.5.9') => 167773449",
        "INET_NTOA(167773449) => 10.0.5.9",
        "SHA1('abc') => a9993e364706816aba3e25717850c26c9cd0d89d",
        "CRC32('MySQL') => 3259397556",
        "CONV(-17, 10, -18) => -H",
        "WEEK('2008-02-20') => 7",
        "WEEK('2008-12-31', 1) => 53",
        "YEARWEEK('1987-01-01') => 198652",
        "HEX(255) => FF",
        "CAST(UNHEX('616263') AS CHAR) => abc",
        "TRUNCATE(1.999, 1) => 1.9",
        "TRUNCATE(122, -2) => 100",
        "BIT_COUNT(29) => 4",
        "SOUNDEX('Quadratically') => Q36324",
        "TO_DAYS('2007-10-07') => 733321",
        "SLEEP(0) => 0");

    [TestMethod]
    public void MySql_NamedLocksAreHeldByOneConnection()
    {
        using var first = Open(My);
        using var second = Open(My);
        AssertRows(Read(first, "SELECT GET_LOCK('a', 0)"), "1");
        AssertRows(Read(second, "SELECT GET_LOCK('a', 0), RELEASE_LOCK('a'), IS_FREE_LOCK('a')"), "0|0|0");
        AssertRows(Read(first, "SELECT RELEASE_LOCK('a'), RELEASE_LOCK('a')"), "1|NULL");
        AssertRows(Read(second, "SELECT GET_LOCK('a', 0)"), "1");
    }

    [TestMethod]
    public void MySql_RowCount()
    {
        using var context = Open(My);
        Exec(context, "CREATE TABLE rc (a int)");
        Exec(context, "INSERT INTO rc VALUES (1), (2), (3)");
        AssertRows(Read(context, "SELECT ROW_COUNT()"), "3");
        AssertRows(Read(context, "SELECT ROW_COUNT()"), "-1");
    }

    [TestMethod]
    public void Oracle_Functions() => Check(Ora,
        "MONTHS_BETWEEN(DATE '1995-02-02', DATE '1995-01-01') FROM dual => 1.032258064516129",
        "NEXT_DAY(DATE '2009-10-15', 'TUESDAY') FROM dual => 2009-10-20",
        "LAST_DAY(DATE '2024-02-03') FROM dual => 2024-02-29",
        "TRUNC(DATE '2024-05-17', 'MONTH') FROM dual => 2024-05-01",
        "TRUNC(15.79, 1) FROM dual => 15.7",
        "DATE '2024-01-31' + NUMTOYMINTERVAL(1, 'MONTH') FROM dual => 2024-02-29",
        "RAWTOHEX(HEXTORAW('AB12')) FROM dual => AB12",
        "BITAND(6, 3) FROM dual => 2",
        "REMAINDER(11, 4) FROM dual => -1",
        "CASE WHEN LNNVL(1 = NULL) THEN 'y' ELSE 'n' END FROM dual => y",
        "WM_CONCAT(x) FROM (SELECT 1 x FROM dual UNION ALL SELECT 2 FROM dual) => 1,2",
        "SYS_CONTEXT('USERENV', 'SESSION_USER') FROM dual => postgres",
        "TRANSLATE('abc', 'abc', '') FROM dual => NULL");

    [TestMethod]
    public void Sqlite_Functions_MatchSqlite()
    {
        foreach (var query in new[]
        {
            "SELECT json_group_array(x) FROM (SELECT 1 x UNION ALL SELECT NULL)",
            "SELECT json_group_object(x, x * 2) FROM (SELECT 'a' x UNION ALL SELECT 'b')",
            "SELECT timediff('2023-02-15', '2023-01-01'), octet_length('é'), log(100), trunc(-1.7)",
        })
        {
            AssertMatchesSqlite([], query);
        }

        Check(Sqlite, "soundex('Tymczak') => T522", "soundex(NULL) => ?000");
    }

    [TestMethod]
    public void AFunctionIsUnknownOutsideItsDialects()
    {
        foreach (var (dialect, sql) in new[]
        {
            (Pg, "DATENAME(month, '2024-01-01')"), (My, "initcap('a')"), (Ms, "gcd(1, 2)"), (Sqlite, "STDEV(1)"),
            (RelationalInMemoryCompatibility.Db2, "IF(1, 2, 3)"),
        })
        {
            using var context = Open(dialect);
            Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ExpectEngineError(context, "SELECT " + sql).Code, sql);
        }
    }
}
