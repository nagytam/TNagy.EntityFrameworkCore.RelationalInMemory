using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Syntax that belongs to one dialect or a few: operators, keyword functions, hierarchies and data change tables.</summary>
[TestClass]
public class DialectSyntaxTests : SqlFeatureTestBase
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
    public void PostgreSql_Operators_Intervals_KeywordFunctions_AndWritableCtes()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(context, "CREATE TABLE t (id int primary key, n int, v vector(2), j jsonb, a int[])");
        Exec(context, "INSERT INTO t VALUES (1, 10, '[1,2]', '{\"k\":{\"z\":1}}', ARRAY[1,2,3]), (2, 20, '[2,2]', '{\"k\":2}', ARRAY[4])");

        AssertRows(Read(context, "SELECT id FROM t ORDER BY v <-> '[2,2]' LIMIT 1"), "2");
        AssertRows(Read(context, "SELECT j#>>'{k,z}', array_length(a, 1) FROM t WHERE (id, n) IN ((1, 10))"), "1|3");
        AssertRows(Read(context, "SELECT DATE '2024-01-01' + interval '1 day'"), "2024-01-02");
        AssertRows(Read(context, "SELECT substring('hello' from 2 for 3), position('l' in 'hello'), trim(both 'x' from 'xax')"), "ell|3|a");
        AssertRows(Read(context, "SELECT * FROM generate_series(5, 6) WITH ORDINALITY"), "5|1", "6|2");
        AssertRows(Read(context, "WITH gone AS (DELETE FROM t WHERE id = 2 RETURNING *) SELECT COUNT(*) FROM gone"), "1");
        AssertRows(Read(context, "SELECT COUNT(*) FROM t"), "1");
    }

    [TestMethod]
    public void MySql_EnumIgnoreSeparator_AndLimitedWrites()
    {
        using var context = Open(RelationalInMemoryCompatibility.MySql);
        Exec(context, "CREATE TABLE t (id int auto_increment primary key, s varchar(10), e enum('a','b'), d datetime on update current_timestamp) "
            + "ENGINE=InnoDB DEFAULT CHARSET=utf8mb4");
        Exec(context, "INSERT INTO t (s, e) VALUES ('q','a'), ('r','b'), ('s','b')");
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ExpectEngineError(context, "INSERT INTO t (s, e) VALUES ('q','z')").Code);
        Exec(context, "INSERT IGNORE INTO t (id, s) VALUES (1, 'dup')");

        AssertRows(Read(context, "SELECT GROUP_CONCAT(s ORDER BY s DESC SEPARATOR ';') FROM t"), "s;r;q");
        Exec(context, "UPDATE t SET s = 'z' ORDER BY id DESC LIMIT 1");
        Exec(context, "DELETE FROM t ORDER BY id LIMIT 1");
        AssertRows(Read(context, "SELECT id, s, d IS NULL FROM t ORDER BY id"), "2|r|1", "3|z|0");
    }

    [TestMethod]
    public void SqlServer_TryCatch_Identity_AndObjectId()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        Exec(context, "CREATE TABLE t (id int identity primary key, s varchar(10))");
        Exec(context, "INSERT INTO t (s) VALUES ('a')");
        AssertRows(Read(context, "SELECT SCOPE_IDENTITY(), @@ROWCOUNT, STUFF('abc', 2, 1, 'x'), PATINDEX('%b%', 'abc')"), "1|1|axc|2");

        AssertRows(
            Read(context, "BEGIN TRY INSERT INTO t (s) VALUES ('b'); THROW 50000, 'oops', 1; END TRY BEGIN CATCH SELECT ERROR_MESSAGE() END CATCH"),
            "oops");
        AssertRows(Read(context, "SELECT COUNT(*) FROM t"), "1");

        Exec(context, "IF OBJECT_ID('dbo.t') IS NOT NULL DROP TABLE t");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, ExpectEngineError(context, "SELECT * FROM t").Code);
    }

    [TestMethod]
    public void Oracle_InsertAll_ConnectBy_AndMinus()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(context, "CREATE TABLE t (id number primary key, parent number, s varchar2(10))");
        Exec(context, "INSERT ALL INTO t VALUES (1, NULL, 'a') INTO t VALUES (2, 1, 'b') SELECT * FROM dual");
        Exec(context, "INSERT INTO t VALUES (3, 2, 'c')");

        AssertRows(Read(context, "SELECT level, s FROM t START WITH parent IS NULL CONNECT BY PRIOR id = parent"), "1|a", "2|b", "3|c");
        AssertRows(Read(context, "SELECT id FROM t MINUS SELECT id FROM t WHERE id > 1"), "1");
    }

    [TestMethod]
    public void Db2_DataChangeTables()
    {
        using var context = Open(RelationalInMemoryCompatibility.Db2);
        Exec(context, "CREATE TABLE t (id int not null primary key, n int)");

        AssertRows(Read(context, "SELECT * FROM FINAL TABLE (INSERT INTO t VALUES (1, 2))"), "1|2");
        AssertRows(Read(context, "SELECT n FROM OLD TABLE (UPDATE t SET n = 3)"), "2");
        AssertRows(Read(context, "SELECT n FROM t"), "3");
    }

    [TestMethod]
    public void Qualify_StarExclude_AndGroupByAll()
    {
        using var context = Open(RelationalInMemoryCompatibility.Snowflake);
        Exec(context, "CREATE TABLE t (id int, n int)");
        Exec(context, "INSERT INTO t VALUES (1, 2), (1, 3), (2, 4)");

        AssertRows(Read(context, "SELECT * FROM t QUALIFY row_number() OVER (PARTITION BY id ORDER BY n DESC) = 1 ORDER BY id"), "1|3", "2|4");
        AssertRows(Read(context, "SELECT * EXCLUDE (n) FROM t ORDER BY id"), "1", "1", "2");
        AssertRows(Read(context, "SELECT id, SUM(n) FROM t GROUP BY ALL ORDER BY id"), "1|5", "2|4");
    }
}
