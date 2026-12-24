using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// SQLite behaviour the engine reproduces in <c>Sqlite</c> mode: typeof, hex, printf, the REAL text form, date
/// functions, column affinity, the rowid alias, RANGE frames, GROUP BY ordinals and sqlite_master. Expected values are
/// what SQLite itself returns.
/// </summary>
[TestClass]
public class SqliteConformanceTests : RelationalInMemoryTestBase
{
    private const RelationalInMemoryCompatibility Sqlite = RelationalInMemoryCompatibility.Sqlite;

    private TestDbContext Open()
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, Sqlite).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    private static object? Scalar(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    private static void Run(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<object?[]> Rows(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    [TestMethod]
    [DataRow("typeof(1.0)", "real")]
    [DataRow("typeof(1)", "integer")]
    [DataRow("typeof('1')", "text")]
    [DataRow("typeof(x'00')", "blob")]
    [DataRow("typeof(NULL)", "null")]
    public void Typeof_NamesTheStorageClass(string expression, string expected)
    {
        using var context = Open();
        Assert.AreEqual(expected, Scalar(context, "SELECT " + expression));
    }

    [TestMethod]
    public void Hex_OfText_IsTheHexOfItsUtf8Bytes()
    {
        using var context = Open();
        Assert.AreEqual("4142", Scalar(context, "SELECT hex('AB')"));
    }

    [TestMethod]
    [DataRow("printf('%d', '42abc')", "42")]
    [DataRow("printf('%d', 3.99)", "3")]
    [DataRow("printf('%.3f', 2)", "2.000")]
    [DataRow("printf('%5.2e', 0.000123)", "1.23e-04")]
    [DataRow("printf('%X', 3054)", "BEE")]
    public void Printf_FormatsAsSqlite(string expression, string expected)
    {
        using var context = Open();
        Assert.AreEqual(expected, Scalar(context, "SELECT " + expression)?.ToString());
    }

    [TestMethod]
    [DataRow("CAST(1e15 AS TEXT)", "1000000000000000.0")]
    [DataRow("CAST(1e17 AS TEXT)", "1.0e+17")]
    [DataRow("CAST(0.1 AS TEXT)", "0.1")]
    [DataRow("CAST(0.000012345 AS TEXT)", "1.2345e-05")]
    [DataRow("CAST(-0.0 AS TEXT)", "0.0")]
    [DataRow("CAST(1.0e-5 AS TEXT)", "1.0e-05")]
    public void RealText_UsesSqliteShortestForm(string expression, string expected)
    {
        using var context = Open();
        Assert.AreEqual(expected, Scalar(context, "SELECT " + expression)?.ToString());
    }

    [TestMethod]
    public void Modulo_ByZero_IsNull()
    {
        using var context = Open();
        Assert.IsNull(Scalar(context, "SELECT 7 % 0"));
    }

    [TestMethod]
    public void Json_TypeOfAnArray_IsArray()
    {
        using var context = Open();
        Assert.AreEqual("array", Scalar(context, "SELECT json_type('[1,2]')"));
    }

    [TestMethod]
    public void Date_AddsADay_AcrossALeapDay()
    {
        using var context = Open();
        Assert.AreEqual("2024-02-29", Scalar(context, "SELECT date('2024-02-28', '+1 day')"));
    }

    [TestMethod]
    public void Affinity_IntegerColumn_StoresTextThatIsNotANumberAsText()
    {
        using var context = Open();
        Run(context, "CREATE TABLE affinity_t (a INTEGER, b TEXT)");
        Run(context, "INSERT INTO affinity_t VALUES ('abc', 5)");
        var row = Rows(context, "SELECT typeof(a), typeof(b) FROM affinity_t").Single();
        Assert.AreEqual("text", row[0]);
        Assert.AreEqual("text", row[1]);
    }

    [TestMethod]
    public void Affinity_IntegerColumn_KeepsAWholeRealAsInteger()
    {
        using var context = Open();
        Run(context, "CREATE TABLE affinity_r (a INTEGER)");
        Run(context, "INSERT INTO affinity_r VALUES (3.0)");
        Assert.AreEqual("integer", Scalar(context, "SELECT typeof(a) FROM affinity_r"));
    }

    [TestMethod]
    public void Rowid_IsTheIntegerPrimaryKey()
    {
        using var context = Open();
        Run(context, "CREATE TABLE rowid_t (id INTEGER PRIMARY KEY, n TEXT)");
        Run(context, "INSERT INTO rowid_t (id, n) VALUES (42, 'x')");
        Assert.AreEqual(42L, Convert.ToInt64(Scalar(context, "SELECT rowid FROM rowid_t")));
    }

    [TestMethod]
    public void SqliteMaster_ListsTheTable()
    {
        using var context = Open();
        Run(context, "CREATE TABLE master_t (id INTEGER PRIMARY KEY)");
        Assert.AreEqual("master_t", Scalar(context, "SELECT name FROM sqlite_master WHERE type = 'table' AND name = 'master_t'"));
    }

    [TestMethod]
    public void GroupBy_Ordinal_GroupsByTheSelectItem()
    {
        using var context = Open();
        Run(context, "CREATE TABLE grp_t (k TEXT, v INTEGER)");
        Run(context, "INSERT INTO grp_t VALUES ('a', 1), ('a', 2), ('b', 5)");
        var rows = Rows(context, "SELECT k, SUM(v) FROM grp_t GROUP BY 1 ORDER BY 1");
        Assert.AreEqual(2, rows.Count);
        Assert.AreEqual("a", rows[0][0]);
        Assert.AreEqual(3L, Convert.ToInt64(rows[0][1]));
    }

    [TestMethod]
    public void RangeFrame_WithOffset_SumsTheValuesWithinTheDistance()
    {
        using var context = Open();
        Run(context, "CREATE TABLE range_t (id INTEGER PRIMARY KEY, v INTEGER)");
        Run(context, "INSERT INTO range_t VALUES (1, 1), (2, 2), (3, 4)");
        var sums = Rows(context,
            "SELECT SUM(v) OVER (ORDER BY v RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) FROM range_t ORDER BY id")
            .Select(r => Convert.ToInt64(r[0]))
            .ToList();
        CollectionAssert.AreEqual(new List<long> { 1, 3, 4 }, sums);
    }
}
