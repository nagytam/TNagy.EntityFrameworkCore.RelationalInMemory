using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Scalar functions of the common dialects: math, string, date and time, regular expressions and SQL/JSON. The results are
/// the ones the documented function gives in the named dialect; SQLite has most of these names in another form, so the
/// expected values are written out rather than compared with SQLite.
/// </summary>
[TestClass]
public class ScalarFunctionTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;

    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    private object? Value(string expression, RelationalInMemoryCompatibility dialect = Pg)
    {
        using var context = Open(dialect);
        return Read(context, "SELECT " + expression)[0][0];
    }

    private RelationalInMemoryException Fails(string expression, RelationalInMemoryCompatibility dialect = Pg)
    {
        using var context = Open(dialect);
        return ExpectEngineError(context, "SELECT " + expression);
    }

    // ---- math ----

    [TestMethod]
    public void Ceil_AndFloor_OfFraction_ReturnDouble()
    {
        Assert.AreEqual(2.0, Value("CEIL(1.2)"));
        Assert.AreEqual(-2.0, Value("FLOOR(-1.5)"));
        Assert.AreEqual(2.0, Value("CEILING(1.2)"));
    }

    [TestMethod]
    public void Ceil_OfInteger_StaysInteger() => Assert.AreEqual(7L, Value("CEIL(7)"));

    [TestMethod]
    public void Power_Sqrt_Exp_Ln()
    {
        Assert.AreEqual(1024.0, Value("POWER(2, 10)"));
        Assert.AreEqual(3.0, Value("SQRT(9)"));
        Assert.AreEqual(Math.Exp(1), Value("EXP(1)"));
        Assert.AreEqual(Math.Log(10), Value("LN(10)"));
    }

    [TestMethod]
    public void Sqrt_OfNegative_IsInvalid()
    {
        var error = Fails("SQRT(-1)");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void Sign_KeepsIntegerType() => Assert.AreEqual(-1L, Value("SIGN(-4)"));

    [TestMethod]
    public void Mod_OfIntegers_IsTheRemainder() => Assert.AreEqual(1L, Value("MOD(7, 3)"));

    [TestMethod]
    public void Mod_ByZero_IsAnErrorInPostgreSql()
    {
        var error = Fails("MOD(7, 0)");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void Mod_ByZero_IsNullInMySql() => Assert.IsNull(Value("MOD(7, 0)", MySql));

    [TestMethod]
    public void Greatest_AndLeast_CompareAllArguments()
    {
        Assert.AreEqual(5L, Value("GREATEST(1, 5, 3)"));
        Assert.AreEqual(1L, Value("LEAST(1, 5, 3)"));
    }

    [TestMethod]
    public void Greatest_IgnoresNullInPostgreSql_ButIsNullInSqlServer()
    {
        Assert.AreEqual(1L, Value("GREATEST(1, NULL)", Pg));
        Assert.IsNull(Value("GREATEST(1, NULL)", SqlServer));
    }

    // ---- string ----

    [TestMethod]
    public void Concat_SkipsNull_ExceptInMySql()
    {
        Assert.AreEqual("ab", Value("CONCAT('a', NULL, 'b')", Pg));
        Assert.IsNull(Value("CONCAT('a', NULL, 'b')", MySql));
    }

    [TestMethod]
    public void ConcatWs_SkipsNullArguments() => Assert.AreEqual("a-b", Value("CONCAT_WS('-', 'a', NULL, 'b')"));

    [TestMethod]
    public void Lpad_Rpad_PadAndTruncate()
    {
        Assert.AreEqual("xyxab", Value("LPAD('ab', 5, 'xy')"));
        Assert.AreEqual("ab   ", Value("RPAD('ab', 5)"));
        Assert.AreEqual("ab", Value("RPAD('abc', 2)"));
    }

    [TestMethod]
    public void Left_AndRight_TakeCharacters()
    {
        Assert.AreEqual("he", Value("LEFT('hello', 2)"));
        Assert.AreEqual("llo", Value("RIGHT('hello', 3)"));
        Assert.AreEqual("hel", Value("LEFT('hello', -2)"));
    }

    [TestMethod]
    public void Reverse_ReversesCharacters() => Assert.AreEqual("cba", Value("REVERSE('abc')"));

    [TestMethod]
    public void Charindex_IsOneBasedAndZeroWhenAbsent()
    {
        Assert.AreEqual(4L, Value("CHARINDEX('lo', 'hello')", SqlServer));
        Assert.AreEqual(0L, Value("CHARINDEX('z', 'hello')", SqlServer));
        Assert.AreEqual(4L, Value("LOCATE('lo', 'hello')", MySql));
    }

    [TestMethod]
    public void SplitPart_PicksAField_AndCountsNegativeFromTheEnd()
    {
        Assert.AreEqual("b", Value("SPLIT_PART('a.b.c', '.', 2)"));
        Assert.AreEqual("c", Value("SPLIT_PART('a.b.c', '.', -1)"));
        Assert.AreEqual(string.Empty, Value("SPLIT_PART('a.b.c', '.', 9)"));
    }

    [TestMethod]
    public void Repeat_RepeatsText() => Assert.AreEqual("ababab", Value("REPEAT('ab', 3)", MySql));

    [TestMethod]
    public void Len_IgnoresTrailingSpaces_InSqlServer() => Assert.AreEqual(3L, Value("LEN('abc   ')", SqlServer));

    [TestMethod]
    public void Nvl_AndNvl2_SelectByNull()
    {
        // NVL is an Oracle function (and of a few others), so the test runs in Oracle mode.
        Assert.AreEqual("x", Value("NVL(NULL, 'x')", RelationalInMemoryCompatibility.Oracle));
        Assert.AreEqual("b", Value("NVL2(NULL, 'a', 'b')"));
        Assert.AreEqual("a", Value("NVL2('z', 'a', 'b')"));
    }

    // ---- date and time ----

    [TestMethod]
    public void DateAdd_Days_CrossesAMonth() => Assert.AreEqual("2024-02-02", Value("DATEADD(day, 3, '2024-01-30')", SqlServer));

    [TestMethod]
    public void DateAdd_Months_ClampsToTheEndOfTheMonth() => Assert.AreEqual("2024-02-29", Value("DATEADD(month, 1, '2024-01-31')", SqlServer));

    [TestMethod]
    public void DateAdd_Hours_GivesATimestamp() =>
        Assert.AreEqual("2024-01-01 02:00:00.0000000", Value("DATEADD(hour, 2, '2024-01-01')", SqlServer));

    [TestMethod]
    public void DateDiff_CountsBoundaries_NotElapsedTime()
    {
        // One day apart, but a year boundary lies between them.
        Assert.AreEqual(1L, Value("DATEDIFF(year, '2020-12-31', '2021-01-01')", SqlServer));
        Assert.AreEqual(60L, Value("DATEDIFF(day, '2024-01-01', '2024-03-01')", SqlServer));
    }

    [TestMethod]
    public void DateDiff_Week_CountsSundayBoundaries() =>
        // 2024-01-01 is a Monday; 2024-01-08 is the next Monday, after one Sunday boundary.
        Assert.AreEqual(1L, Value("DATEDIFF(week, '2024-01-01', '2024-01-08')", SqlServer));

    [TestMethod]
    public void DatePart_ReadsFields()
    {
        Assert.AreEqual(2024L, Value("DATEPART(year, '2024-03-15')", SqlServer));
        Assert.AreEqual(1L, Value("DATEPART(weekday, '2024-01-07')", SqlServer));
        Assert.AreEqual(0L, Value("DATE_PART('dow', '2024-01-07')"));
    }

    [TestMethod]
    public void Extract_ReadsTheStandardField() => Assert.AreEqual(3L, Value("EXTRACT(MONTH FROM '2024-03-15')"));

    [TestMethod]
    public void DateTrunc_TruncatesToTheUnit()
    {
        Assert.AreEqual("2024-03-01 00:00:00.0000000", Value("DATE_TRUNC('month', '2024-03-15 10:20:30')"));
        Assert.AreEqual("2024-01-01 00:00:00.0000000", Value("DATE_TRUNC('quarter', '2024-03-15 10:20:30')"));
        Assert.AreEqual("2024-03-15 10:00:00.0000000", Value("DATE_TRUNC('hour', '2024-03-15 10:20:30')"));
    }

    [TestMethod]
    public void CurrentTimestamp_And_CurrentDate_AreTextInTheStoredFormat()
    {
        Assert.AreEqual(27, ((string)Value("CURRENT_TIMESTAMP")!).Length);
        Assert.AreEqual(10, ((string)Value("CURRENT_DATE")!).Length);
        Assert.AreEqual(27, ((string)Value("NOW()")!).Length);
    }

    [TestMethod]
    public void Eomonth_ReturnsTheLastDay() => Assert.AreEqual("2024-02-29", Value("EOMONTH('2024-02-10')", SqlServer));

    // ---- regular expressions ----

    [TestMethod]
    public void RegexpLike_MatchesAPattern()
    {
        Assert.AreEqual(1L, Value("REGEXP_LIKE('abc123', '[0-9]+')"));
        Assert.AreEqual(0L, Value("REGEXP_LIKE('abc', '^[0-9]')"));
    }

    [TestMethod]
    public void RegexpLike_IgnoresCase_OnlyWhereTextComparisonDoes()
    {
        Assert.AreEqual(1L, Value("REGEXP_LIKE('ABC', 'abc')", SqlServer));
        Assert.AreEqual(0L, Value("REGEXP_LIKE('ABC', 'abc')", Pg));
        Assert.AreEqual(1L, Value("REGEXP_LIKE('ABC', 'abc', 'i')", Pg));
    }

    [TestMethod]
    public void RegexpReplace_ReplacesAllMatches_ExceptPostgreSqlFirstOnly()
    {
        Assert.AreEqual("a#b#c#", Value("REGEXP_REPLACE('a1b22c333', '[0-9]+', '#')", SqlServer));
        Assert.AreEqual("a#b22c333", Value("REGEXP_REPLACE('a1b22c333', '[0-9]+', '#')", Pg));
        Assert.AreEqual("a#b#c#", Value("REGEXP_REPLACE('a1b22c333', '[0-9]+', '#', 'g')", Pg));
    }

    [TestMethod]
    public void RegexpReplace_BackReferences_ArePostgreSqlStyle() =>
        Assert.AreEqual("Smith, John", Value("REGEXP_REPLACE('John Smith', '(\\w+) (\\w+)', '\\2, \\1')", Pg));

    [TestMethod]
    public void RegexpSubstr_ReturnsTheNthOccurrence() => Assert.AreEqual("345", Value("REGEXP_SUBSTR('x12y345', '[0-9]+', 1, 2)", SqlServer));

    [TestMethod]
    public void RegexpInstr_And_RegexpCount()
    {
        Assert.AreEqual(4L, Value("REGEXP_INSTR('abc123', '[0-9]')", SqlServer));
        Assert.AreEqual(3L, Value("REGEXP_COUNT('a1b2c3', '[0-9]')", SqlServer));
    }

    [TestMethod]
    public void RegexpLike_WithPosixClass() => Assert.AreEqual(1L, Value("REGEXP_LIKE('x7', '[[:digit:]]')", Pg));

    // ---- SQL/JSON ----

    [TestMethod]
    public void JsonValue_ReadsAScalar_AndIsNullForAnObject()
    {
        const string doc = "'{\"a\":{\"b\":[10,\"x\"]}}'";
        Assert.AreEqual("10", Value($"JSON_VALUE({doc}, '$.a.b[0]')"));
        Assert.AreEqual("x", Value($"JSON_VALUE({doc}, '$.a.b[1]')"));
        Assert.IsNull(Value($"JSON_VALUE({doc}, '$.a')"));
        Assert.IsNull(Value($"JSON_VALUE({doc}, '$.missing')"));
    }

    [TestMethod]
    public void JsonValue_ReadsAQuotedMember() => Assert.AreEqual("3", Value("JSON_VALUE('{\"a b\":3}', '$.\"a b\"')"));

    [TestMethod]
    public void JsonQuery_ReturnsAnObjectOrArray()
    {
        const string doc = "'{\"a\":{\"b\":[10,\"x\"]}}'";
        Assert.AreEqual("{\"b\":[10,\"x\"]}", Value($"JSON_QUERY({doc}, '$.a')"));
        Assert.IsNull(Value($"JSON_QUERY({doc}, '$.a.b[1]')"));
    }

    [TestMethod]
    public void JsonExists_TestsThePath()
    {
        Assert.AreEqual(1L, Value("JSON_EXISTS('{\"a\":1}', '$.a')"));
        Assert.AreEqual(0L, Value("JSON_EXISTS('{\"a\":1}', '$.b')"));
    }

    [TestMethod]
    public void JsonObject_And_JsonArray_BuildDocuments()
    {
        Assert.AreEqual("{\"k\":\"v\",\"n\":5}", Value("JSON_OBJECT('k', 'v', 'n', 5)", MySql));
        Assert.AreEqual("[1,\"a\",null]", Value("JSON_ARRAY(1, 'a', NULL)", MySql));
    }

    [TestMethod]
    public void JsonPath_ThatDoesNotStartWithDollar_IsInvalid()
    {
        var error = Fails("JSON_VALUE('{}', 'a')");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void CurrentTimestamp_AsAColumnDefault_FillsInsertedRows()
    {
        using var context = Open(Pg);
        Exec(context, "CREATE TABLE stamped (id INTEGER PRIMARY KEY, at TEXT DEFAULT CURRENT_TIMESTAMP)");
        Exec(context, "INSERT INTO stamped (id) VALUES (1)");
        var value = Read(context, "SELECT at FROM stamped")[0][0];
        Assert.AreEqual(27, ((string)value!).Length);
    }
}
