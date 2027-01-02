using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>PostgreSQL format(), expression index renaming and MySQL date functions.</summary>
[TestClass]
public sealed class BatchAreaFixTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;

    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        context.Database.OpenConnection();
        return context;
    }

    [TestMethod]
    [DataRow("format('%s-%s', 1, 2)", "1-2")]
    [DataRow("format('%2$s %1$s %%', 'a', 'b')", "b a %")]
    [DataRow("format('[%-4s][%4s]', 'a', 'b')", "[a   ][   b]")]
    [DataRow("format('%I %I %I', 'abc', 'Ab c', 'select')", "abc \"Ab c\" \"select\"")]
    [DataRow("format('%L %L %L[%s]', 'o''k', 5, NULL, NULL)", "'o''k' '5' NULL[]")]
    [DataRow("format('[%*s]', 5, 'a')", "[    a]")]
    [DataRow("format('[%*s]', -4, 'a')", "[a   ]")]
    [DataRow("format('[%-*s]', 4, 'a')", "[a   ]")]
    [DataRow("format('[%*2$s]', 'x', 3)", "[  x]")]
    [DataRow("format('[%*s]', NULL, 'a')", "[a]")]
    public void PostgreSql_Format(string expression, string expected)
    {
        using var context = Open(Pg);
        AssertRows(Read(context, "SELECT " + expression), expected);
    }

    [TestMethod]
    public void PostgreSql_Format_ReportsMissingArguments()
    {
        using var context = Open(Pg);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "SELECT format('%s %s', 1)").Code);
    }

    [TestMethod]
    public void PostgreSql_Format_WidthArgumentMustBeAnInteger()
    {
        using var context = Open(Pg);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ExpectEngineError(context, "SELECT format('%*s', 'x', 'a')").Code);
    }

    [TestMethod]
    public void Format_KeepsItsMeaningInOtherDialects()
    {
        using var sqlServer = Open(RelationalInMemoryCompatibility.SqlServer);
        AssertRows(Read(sqlServer, "SELECT FORMAT(1234.5, 'N2')"), "1,234.50");
        using var mySql = Open(MySql);
        AssertRows(Read(mySql, "SELECT FORMAT(1234.567, 1)"), "1,234.6");
    }

    [TestMethod]
    public void ExpressionIndex_CanBeRenamedAndDropped()
    {
        using var context = Open(Pg);
        Exec(context, "CREATE TABLE t (s text)");
        Exec(context, "CREATE UNIQUE INDEX i2 ON t (lower(s))");
        Exec(context, "ALTER INDEX i2 RENAME TO i4");

        ExpectEngineError(context, "ALTER INDEX i2 RENAME TO i5");
        ExpectEngineError(context, "CREATE INDEX i4 ON t (s)");
        Exec(context, "INSERT INTO t VALUES ('A')");
        ExpectEngineError(context, "INSERT INTO t VALUES ('a')");
        Exec(context, "DROP INDEX i4");
        Exec(context, "INSERT INTO t VALUES ('a')");
    }

    [TestMethod]
    [DataRow("DATEDIFF('2024-03-01 01:00:00', '2024-02-28 23:00:00')", "2")]
    [DataRow("DATEDIFF('2024-01-01', '2024-01-03')", "-2")]
    [DataRow("DATE_ADD('2024-01-31', INTERVAL 1 MONTH)", "2024-02-29")]
    [DataRow("DATE_SUB('2024-01-01', INTERVAL 1 DAY)", "2023-12-31")]
    [DataRow("DATE_ADD('2024-01-01', INTERVAL '2' DAY)", "2024-01-03")]
    [DataRow("ADDDATE('2024-01-01', 5)", "2024-01-06")]
    [DataRow("TIMESTAMPDIFF(DAY, '2024-01-01', '2024-01-03 12:00:00')", "2")]
    [DataRow("TIMESTAMPDIFF(MONTH, '2024-01-31', '2024-02-29')", "0")]
    [DataRow("TIMESTAMPDIFF(YEAR, '2024-03-01', '2022-03-01')", "-2")]
    [DataRow("TIMESTAMPADD(DAY, 1, '2024-01-01')", "2024-01-02")]
    public void MySql_DateFunctions(string expression, string expected)
    {
        using var context = Open(MySql);
        AssertRows(Read(context, "SELECT " + expression), expected);
    }

    [TestMethod]
    public void MySql_DateFunctions_ReadColumnsAndParameters()
    {
        using var context = Open(MySql);
        Exec(context, "CREATE TABLE t (a date, b date); INSERT INTO t VALUES ('2024-01-05', '2024-01-01')");
        AssertRows(Read(context, "SELECT DATEDIFF(a, b), DATE_ADD(a, INTERVAL 1 DAY) FROM t"), "4|2024-01-06");
        AssertRows(Read(context, "SET @n = 3; SELECT DATE_ADD(b, INTERVAL @n DAY) FROM t"), "2024-01-04");
    }
}
