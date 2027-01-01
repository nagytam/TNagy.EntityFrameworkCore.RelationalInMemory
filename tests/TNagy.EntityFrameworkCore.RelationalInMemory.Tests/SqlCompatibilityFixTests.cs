using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Scalar-function and comparison rules that differ between the emulated databases: ROUND with a negative count, numbers
/// compared with text, Oracle's MOD, REPLACE and INSTR, PostgreSQL's LIKE escape and SUBSTRING start, LEFT and RIGHT with
/// a negative length, and SQL Server's DATALENGTH. Each expected value is the result of the real database it emulates.
/// </summary>
[TestClass]
public class SqlCompatibilityFixTests : RelationalInMemoryTestBase
{
    private const RelationalInMemoryCompatibility PostgreSql = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility Oracle = RelationalInMemoryCompatibility.Oracle;
    private const RelationalInMemoryCompatibility Sqlite = RelationalInMemoryCompatibility.Sqlite;

    private TestDbContext Open(RelationalInMemoryCompatibility compatibility)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    /// <summary>Evaluates one expression and returns its value as text, or "NULL". Oracle needs its one-row table.</summary>
    private static string Scalar(DbContext context, RelationalInMemoryCompatibility compatibility, string expression)
    {
        var sql = compatibility == Oracle ? $"SELECT {expression} FROM DUAL" : $"SELECT {expression}";
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        reader.Read();
        return reader.IsDBNull(0) ? "NULL" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!;
    }

    private static RelationalInMemoryErrorCode? ErrorOf(DbContext context, RelationalInMemoryCompatibility compatibility, string expression)
    {
        try
        {
            Scalar(context, compatibility, expression);
            return null;
        }
        catch (Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is RelationalInMemoryException engine)
                {
                    return engine.Code;
                }
            }

            throw;
        }
    }

    [TestMethod]
    [DataRow(PostgreSql, "120")]
    [DataRow(MySql, "120")]
    [DataRow(SqlServer, "120")]
    [DataRow(Oracle, "120")]
    [DataRow(Sqlite, "120")]
    public void Round_WithNegativeCount_RoundsToTens(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, "ROUND(123.456, -1)"));
    }

    [TestMethod]
    [DataRow(PostgreSql, "-1300")]
    [DataRow(MySql, "-1300")]
    [DataRow(Oracle, "-1300")]
    public void Round_WithNegativeCountOnAnInteger_RoundsHalfAwayFromZero(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, "ROUND(-1250, -2)"));
    }

    [TestMethod]
    [DataRow(PostgreSql, "0")]
    [DataRow(MySql, "0")]
    [DataRow(SqlServer, "0")]
    [DataRow(Oracle, "0")]
    [DataRow(Sqlite, "1")]
    public void Comparison_NumberWithText_ReadsTheTextAsANumberExceptInSqlite(RelationalInMemoryCompatibility compatibility, string expected)
    {
        // 10 is not less than '9' as numbers. SQLite orders any number before any text, so the comparison is true there.
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, "10 < '9'"));
    }

    [TestMethod]
    [DataRow(PostgreSql, "0")]
    [DataRow(MySql, "0")]
    [DataRow(SqlServer, "0")]
    [DataRow(Oracle, "0")]
    [DataRow(Sqlite, "1")]
    public void Comparison_TextWithNumber_ReadsTheTextAsANumberExceptInSqlite(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, "'2' > 10"));
    }

    [TestMethod]
    public void Comparison_NumberWithNonNumericText_IsAnErrorInStrictDialects()
    {
        using var context = Open(SqlServer);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ErrorOf(context, SqlServer, "10 < 'abc'"));
    }

    [TestMethod]
    public void Mod_ByZeroInOracle_ReturnsTheDividend()
    {
        using var context = Open(Oracle);
        Assert.AreEqual("10", Scalar(context, Oracle, "MOD(10, 0)"));
    }

    [TestMethod]
    public void Mod_ByZeroInMySql_IsNull()
    {
        using var context = Open(MySql);
        Assert.AreEqual("NULL", Scalar(context, MySql, "MOD(10, 0)"));
    }

    [TestMethod]
    public void Mod_ByZeroInSqlServer_IsAnError()
    {
        using var context = Open(SqlServer);
        Assert.IsNotNull(ErrorOf(context, SqlServer, "MOD(10, 0)"));
    }

    [TestMethod]
    public void Replace_WithEmptySearchInOracle_ReturnsTheTextUnchanged()
    {
        // In Oracle an empty string is NULL, and REPLACE with a NULL search returns the text.
        using var context = Open(Oracle);
        Assert.AreEqual("aaa", Scalar(context, Oracle, "REPLACE('aaa', '', 'x')"));
    }

    [TestMethod]
    public void Replace_WithOmittedReplacementInOracle_RemovesTheMatches()
    {
        using var context = Open(Oracle);
        Assert.AreEqual("ac", Scalar(context, Oracle, "REPLACE('abcb', 'b')"));
    }

    [TestMethod]
    [DataRow(MySql, "aaa")]
    [DataRow(PostgreSql, "aaa")]
    [DataRow(SqlServer, "aaa")]
    [DataRow(Sqlite, "aaa")]
    public void Replace_WithEmptySearchElsewhere_ReturnsTheTextUnchanged(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, "REPLACE('aaa', '', 'x')"));
    }

    [TestMethod]
    public void Instr_OracleWithPositionAndOccurrence_FollowsOracleRules()
    {
        using var context = Open(Oracle);
        Assert.AreEqual("6", Scalar(context, Oracle, "INSTR('abcabc', 'c', 4)"));
        Assert.AreEqual("6", Scalar(context, Oracle, "INSTR('abcabc', 'c', 1, 2)"));
        Assert.AreEqual("6", Scalar(context, Oracle, "INSTR('abcabc', 'c', -1)"));
        Assert.AreEqual("3", Scalar(context, Oracle, "INSTR('abcabc', 'c', -1, 2)"));
        Assert.AreEqual("0", Scalar(context, Oracle, "INSTR('abcabc', 'x')"));
    }

    [TestMethod]
    public void Like_PostgreSqlEscapesWithBackslashByDefault()
    {
        using var context = Open(PostgreSql);
        Assert.AreEqual("1", Scalar(context, PostgreSql, @"'a_c' LIKE 'a\_c'"));
        Assert.AreEqual("0", Scalar(context, PostgreSql, @"'abc' LIKE 'a\_c'"));
    }

    [TestMethod]
    public void Like_PostgreSqlWithExplicitEscape_UsesThatEscape()
    {
        using var context = Open(PostgreSql);
        Assert.AreEqual("1", Scalar(context, PostgreSql, "'a_c' LIKE 'a!_c' ESCAPE '!'"));
        Assert.AreEqual("0", Scalar(context, PostgreSql, "'abc' LIKE 'a!_c' ESCAPE '!'"));
    }

    [TestMethod]
    public void Substring_PostgreSqlWithNegativeStart_CountsFromTheBeginning()
    {
        // PostgreSQL treats a start before the text as a position before the first character, not as a count from the end.
        using var context = Open(PostgreSql);
        Assert.AreEqual("abc", Scalar(context, PostgreSql, "SUBSTRING('abc', -1)"));
        Assert.AreEqual("a", Scalar(context, PostgreSql, "SUBSTRING('abc', -1, 3)"));
    }

    [TestMethod]
    [DataRow(MySql, "bc")]
    [DataRow(SqlServer, "bc")]
    [DataRow(Sqlite, "bc")]
    [DataRow(Oracle, "bc")]
    public void Substring_WithNegativeStartElsewhere_CountsFromTheEnd(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, "SUBSTRING('abc', -2)"));
    }

    [TestMethod]
    public void Right_MySqlWithNegativeLength_IsEmpty()
    {
        using var context = Open(MySql);
        Assert.AreEqual(string.Empty, Scalar(context, MySql, "RIGHT('abc', -1)"));
        Assert.AreEqual(string.Empty, Scalar(context, MySql, "LEFT('abc', -1)"));
    }

    [TestMethod]
    public void Left_SqlServerWithNegativeLength_IsAnError()
    {
        using var context = Open(SqlServer);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ErrorOf(context, SqlServer, "LEFT('abc', -1)"));
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ErrorOf(context, SqlServer, "RIGHT('abc', -1)"));
    }

    [TestMethod]
    public void Right_PostgreSqlWithNegativeLength_DropsTheFirstCharacters()
    {
        using var context = Open(PostgreSql);
        Assert.AreEqual("bc", Scalar(context, PostgreSql, "RIGHT('abc', -1)"));
    }

    [TestMethod]
    [DataRow(PostgreSql, "CAST('1.5' AS INTEGER)")]
    [DataRow(PostgreSql, "CAST('1e3' AS INTEGER)")]
    [DataRow(SqlServer, "CAST('1.5' AS INT)")]
    public void Cast_StrictDialectsRejectAFractionalTextLiteralAsAnInteger(RelationalInMemoryCompatibility compatibility, string expression)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ErrorOf(context, compatibility, expression));
    }

    [TestMethod]
    [DataRow(Oracle, "2", "INTEGER")]
    [DataRow(MySql, "2", "SIGNED")]
    public void Cast_LenientDialectsRoundAFractionalTextLiteral(RelationalInMemoryCompatibility compatibility, string expected, string target)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, $"CAST('1.5' AS {target})"));
    }

    [TestMethod]
    public void Cast_MySqlHasNoIntegerTarget_SoIntegerIsASyntaxError()
    {
        using var context = Open(MySql);
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, ErrorOf(context, MySql, "CAST(1 AS INTEGER)"));
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, ErrorOf(context, MySql, "CAST(1 AS INT)"));
    }

    [TestMethod]
    public void Cast_MySqlSignedAndUnsigned_AreIntegers()
    {
        using var context = Open(MySql);
        Assert.AreEqual("-3", Scalar(context, MySql, "CAST('-3' AS SIGNED)"));
        Assert.AreEqual("9000000000", Scalar(context, MySql, "CAST(9000000000 AS UNSIGNED INTEGER)"));
    }

    [TestMethod]
    [DataRow(PostgreSql, "CAST('2024-13-40' AS DATE)")]
    [DataRow(PostgreSql, "CAST('abc' AS DATE)")]
    [DataRow(SqlServer, "CAST('abc' AS DATE)")]
    [DataRow(Oracle, "CAST('abc' AS DATE)")]
    public void Cast_StrictDialectsRejectTextThatIsNotADate(RelationalInMemoryCompatibility compatibility, string expression)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ErrorOf(context, compatibility, expression));
    }

    [TestMethod]
    public void Cast_PostgreSqlDateText_IsKept()
    {
        using var context = Open(PostgreSql);
        Assert.AreEqual("2024-02-29", Scalar(context, PostgreSql, "CAST('2024-02-29' AS DATE)"));
    }

    [TestMethod]
    [DataRow(PostgreSql, "0.3")]
    [DataRow(MySql, "0.3")]
    [DataRow(SqlServer, "0.3")]
    [DataRow(Oracle, "0.3")]
    [DataRow(Sqlite, "0.30000000000000004")]
    public void DecimalLiterals_AreExactOutsideSqlite(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, "0.1 + 0.2"));
    }

    [TestMethod]
    [DataRow(PostgreSql, "1")]
    [DataRow(MySql, "1")]
    [DataRow(SqlServer, "1")]
    [DataRow(Oracle, "1")]
    [DataRow(Sqlite, "0")]
    public void DecimalLiterals_EqualTheirDecimalSum(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, "0.1 + 0.2 = 0.3"));
    }

    [TestMethod]
    public void IntegerDivision_StaysIntegerNextToADecimalLiteral()
    {
        // 1 / 3 is integer division in PostgreSQL and SQL Server, so the product is 0 and not 1.
        using var context = Open(PostgreSql);
        Assert.AreEqual("0", Scalar(context, PostgreSql, "1 / 3 * 3.0"));
    }

    [TestMethod]
    public void Greatest_IsUnknownInSqlite()
    {
        using var context = Open(Sqlite);
        Assert.IsNotNull(ErrorOf(context, Sqlite, "GREATEST(1, 2)"));
    }

    [TestMethod]
    [DataRow(SqlServer, "LEN('abc ')", "3")]
    [DataRow(PostgreSql, "SPLIT_PART('a,b', ',', 2)", "b")]
    [DataRow(MySql, "LOCATE('l', 'hello')", "3")]
    [DataRow(Oracle, "INSTR('hello', 'l')", "3")]
    public void Function_IsAvailableInItsOwnDialects(RelationalInMemoryCompatibility compatibility, string expression, string expected)
    {
        using var context = Open(compatibility);
        Assert.AreEqual(expected, Scalar(context, compatibility, expression));
    }

    [TestMethod]
    [DataRow(PostgreSql, "LEN('abc')")]
    [DataRow(PostgreSql, "CHARINDEX('l', 'hello')")]
    [DataRow(PostgreSql, "INSTR('hello', 'l')")]
    [DataRow(SqlServer, "LENGTH('abc')")]
    [DataRow(SqlServer, "INSTR('hello', 'l')")]
    [DataRow(MySql, "SPLIT_PART('a,b', ',', 2)")]
    [DataRow(Oracle, "LEN('abc')")]
    [DataRow(Sqlite, "CHARINDEX('l', 'hello')")]
    public void Function_IsUnknownOutsideItsDialects(RelationalInMemoryCompatibility compatibility, string expression)
    {
        using var context = Open(compatibility);
        Assert.IsNotNull(ErrorOf(context, compatibility, expression));
    }

    [TestMethod]
    public void DataLength_SqlServer_CountsBytes()
    {
        using var context = Open(SqlServer);
        Assert.AreEqual("3", Scalar(context, SqlServer, "DATALENGTH('abc')"));
    }
}
