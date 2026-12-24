using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// SQL operators evaluated by the engine, each checked as a SELECT of one expression. Dialect-specific behaviour is
/// checked per dialect; operators that only one dialect spells (ILIKE, GLOB, REGEXP, ~, SIMILAR TO, ::) are tested there.
/// </summary>
[TestClass]
public class OperatorTests : RelationalInMemoryTestBase
{
    private const RelationalInMemoryCompatibility PostgreSql = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility MariaDb = RelationalInMemoryCompatibility.MariaDb;
    private const RelationalInMemoryCompatibility Oracle = RelationalInMemoryCompatibility.Oracle;
    private const RelationalInMemoryCompatibility Db2 = RelationalInMemoryCompatibility.Db2;
    private const RelationalInMemoryCompatibility Sqlite = RelationalInMemoryCompatibility.Sqlite;

    private TestDbContext Open(RelationalInMemoryCompatibility compatibility)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    private static object? Scalar(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    /// <summary>Asserts the value of SELECT expression. A bool expects a truth value; a number is compared numerically.</summary>
    private void AssertValue(RelationalInMemoryCompatibility compatibility, string expression, object? expected)
    {
        using var context = Open(compatibility);
        var actual = Scalar(context, "SELECT " + expression);
        if (actual is DBNull)
        {
            actual = null;
        }

        if (expected is null)
        {
            Assert.IsNull(actual, expression);
        }
        else if (expected is bool b)
        {
            Assert.AreEqual(b, Truth(actual), expression);
        }
        else if (expected is string s)
        {
            Assert.AreEqual(s, Convert.ToString(actual), expression);
        }
        else
        {
            Assert.AreEqual(Convert.ToDouble(expected), Convert.ToDouble(actual), 1e-9, expression);
        }
    }

    private static bool? Truth(object? value) => value switch
    {
        null or DBNull => null,
        bool b => b,
        _ => Convert.ToInt64(value) != 0,
    };

    // ---- arithmetic ----

    [TestMethod]
    [DataRow(PostgreSql, 3)]
    [DataRow(SqlServer, 3)]
    [DataRow(Db2, 3)]
    [DataRow(Sqlite, 3)]
    [DataRow(MySql, 3.5)]
    [DataRow(MariaDb, 3.5)]
    [DataRow(Oracle, 3.5)]
    public void Division_OfIntegers_FollowsTheDialect(RelationalInMemoryCompatibility compatibility, double expected) =>
        AssertValue(compatibility, "7 / 2", expected);

    [TestMethod]
    [DataRow(PostgreSql, 1.5)]
    [DataRow(MySql, 1.5)]
    [DataRow(Oracle, 1.5)]
    public void Modulo_OfDoubles_KeepsTheFraction(RelationalInMemoryCompatibility compatibility, double expected) =>
        AssertValue(compatibility, "5.5 % 2", expected);

    [TestMethod]
    public void Modulo_InSqlite_TruncatesBothOperandsToIntegers() =>
        AssertValue(Sqlite, "5.5 % 2", 1.0);

    [TestMethod]
    [DataRow(MySql, 3)]
    [DataRow(MariaDb, 3)]
    [DataRow(PostgreSql, 3)]
    public void Div_IsIntegerDivision(RelationalInMemoryCompatibility compatibility, long expected) =>
        AssertValue(compatibility, "7 DIV 2", expected);

    [TestMethod]
    [DataRow(MySql, 1)]
    [DataRow(MariaDb, 1)]
    public void Mod_IsRemainder(RelationalInMemoryCompatibility compatibility, long expected) =>
        AssertValue(compatibility, "7 MOD 2", expected);

    [TestMethod]
    [DataRow(PostgreSql, 7)]
    [DataRow(SqlServer, 7)]
    public void Precedence_MultiplicationBindsTighterThanAddition(RelationalInMemoryCompatibility compatibility, long expected) =>
        AssertValue(compatibility, "1 + 2 * 3", expected);

    // ---- concatenation and bitwise ----

    [TestMethod]
    public void Concat_BindsLooserThanAddition_AsInPostgreSql()
    {
        // 'a' || (1 + 2), not ('a' || 1) + 2.
        AssertValue(PostgreSql, "'a' || 1 + 2", "a3");
    }

    [TestMethod]
    [DataRow(PostgreSql, "'a' || 'b'", "ab")]
    [DataRow(SqlServer, "'a' + 'b'", "ab")]
    [DataRow(Sqlite, "'a' || 'b'", "ab")]
    public void Concat_JoinsText(RelationalInMemoryCompatibility compatibility, string expression, string expected) =>
        AssertValue(compatibility, expression, expected);

    [TestMethod]
    [DataRow(MySql, "0 || 1", true)]
    [DataRow(MySql, "0 || 0", false)]
    [DataRow(MariaDb, "1 || 0", true)]
    public void Pipes_AreLogicalOr_InTheMySqlFamily(RelationalInMemoryCompatibility compatibility, string expression, bool expected) =>
        AssertValue(compatibility, expression, expected);

    [TestMethod]
    [DataRow("6 & 3", 2)]
    [DataRow("6 | 3", 7)]
    [DataRow("6 # 3", 5)]
    [DataRow("1 << 4", 16)]
    [DataRow("256 >> 4", 16)]
    [DataRow("~0", -1)]
    [DataRow("-256 >> 4", -16)]
    [DataRow("1 << 64", 0)]
    public void Bitwise_OnIntegers(string expression, long expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    public void Bitwise_NullPropagates()
    {
        AssertValue(PostgreSql, "NULL & 1", null);
        AssertValue(PostgreSql, "~NULL", null);
    }

    // ---- logic ----

    [TestMethod]
    [DataRow("1 XOR 1", false)]
    [DataRow("1 XOR 0", true)]
    [DataRow("0 XOR 0", false)]
    [DataRow("NULL XOR 1", null)]
    public void Xor_IsLogicalExclusiveOr(string expression, bool? expected) =>
        AssertValue(MySql, expression, expected);

    [TestMethod]
    [DataRow("!0", true)]
    [DataRow("!1", false)]
    [DataRow("!NULL", null)]
    public void Bang_IsLogicalNot(string expression, bool? expected) =>
        AssertValue(MySql, expression, expected);

    [TestMethod]
    [DataRow("NOT 1 = 2", true)]
    [DataRow("1 = 1 AND 2 = 2", true)]
    [DataRow("0 OR 1 = 1", true)]
    public void Not_And_Or_KeepTheirPrecedence(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    // ---- null-safe comparisons ----

    [TestMethod]
    [DataRow("NULL IS DISTINCT FROM NULL", false)]
    [DataRow("1 IS DISTINCT FROM NULL", true)]
    [DataRow("NULL IS DISTINCT FROM 1", true)]
    [DataRow("1 IS DISTINCT FROM 2", true)]
    [DataRow("1 IS DISTINCT FROM 1", false)]
    [DataRow("1 IS NOT DISTINCT FROM 1", true)]
    [DataRow("NULL IS NOT DISTINCT FROM NULL", true)]
    [DataRow("1 IS NOT DISTINCT FROM NULL", false)]
    public void IsDistinctFrom_TreatsNullAsAValue(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("NULL <=> NULL", true)]
    [DataRow("1 <=> NULL", false)]
    [DataRow("2 <=> 2", true)]
    public void NullSafeEqual_IsTheMySqlSpelling(string expression, bool expected) =>
        AssertValue(MySql, expression, expected);

    [TestMethod]
    [DataRow("NULL IS TRUE", false)]
    [DataRow("1 IS TRUE", true)]
    [DataRow("0 IS TRUE", false)]
    [DataRow("0 IS FALSE", true)]
    [DataRow("NULL IS FALSE", false)]
    [DataRow("NULL IS UNKNOWN", true)]
    [DataRow("1 IS UNKNOWN", false)]
    [DataRow("1 IS NOT UNKNOWN", true)]
    [DataRow("NULL IS NOT TRUE", true)]
    [DataRow("0 IS NOT FALSE", false)]
    public void IsTruthTests_NeverReturnNull(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("NULL ISNULL", true)]
    [DataRow("1 NOTNULL", true)]
    public void IsNullPostfix_IsThePostgreSqlSpelling(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    // ---- BETWEEN with three-valued logic ----

    [TestMethod]
    [DataRow("5 BETWEEN 1 AND 10", true)]
    [DataRow("5 BETWEEN 6 AND 10", false)]
    [DataRow("5 NOT BETWEEN 1 AND 10", false)]
    [DataRow("5 BETWEEN NULL AND 3", false)]
    [DataRow("5 NOT BETWEEN NULL AND 3", true)]
    [DataRow("5 BETWEEN NULL AND 10", null)]
    [DataRow("NULL BETWEEN 1 AND 2", null)]
    public void Between_FollowsThreeValuedLogic(string expression, bool? expected) =>
        AssertValue(PostgreSql, expression, expected);

    // ---- LIKE and friends ----

    [TestMethod]
    [DataRow(PostgreSql, false)]
    [DataRow(Oracle, false)]
    [DataRow(Db2, false)]
    [DataRow(SqlServer, true)]
    [DataRow(MySql, true)]
    [DataRow(MariaDb, true)]
    [DataRow(Sqlite, true)]
    public void Like_IsCaseSensitive_OnlyWhereTheDialectIs(RelationalInMemoryCompatibility compatibility, bool expected) =>
        AssertValue(compatibility, "'ABC' LIKE 'abc'", expected);

    [TestMethod]
    [DataRow(PostgreSql, true)]
    [DataRow(SqlServer, true)]
    [DataRow(Sqlite, true)]
    public void ILike_IgnoresCase(RelationalInMemoryCompatibility compatibility, bool expected) =>
        AssertValue(compatibility, "'ABC' ILIKE 'abc'", expected);

    [TestMethod]
    [DataRow("'a%' LIKE 'a!%' ESCAPE '!'", true)]
    [DataRow("'ab' LIKE 'a!%' ESCAPE '!'", false)]
    [DataRow("'abc' LIKE 'a_c'", true)]
    [DataRow("'abc' NOT LIKE 'a%'", false)]
    public void Like_SupportsWildcardsAndEscape(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("'abc' GLOB 'a*'", true)]
    [DataRow("'ABC' GLOB 'a*'", false)]
    [DataRow("'b' GLOB '[a-c]'", true)]
    [DataRow("'d' GLOB '[a-c]'", false)]
    [DataRow("'a?c' GLOB 'a?c'", true)]
    [DataRow("'xyz' NOT GLOB 'a*'", true)]
    public void Glob_IsCaseSensitiveWithStarAndQuestion(string expression, bool expected) =>
        AssertValue(Sqlite, expression, expected);

    [TestMethod]
    [DataRow("'hello' REGEXP '^h.l'", true)]
    [DataRow("'xhello' REGEXP '^h'", false)]
    [DataRow("'HELLO' REGEXP 'hel'", true)]
    [DataRow("'hello' RLIKE 'z'", false)]
    public void Regexp_SearchesCaseInsensitively_InTheMySqlFamily(string expression, bool expected) =>
        AssertValue(MySql, expression, expected);

    [TestMethod]
    [DataRow("'Hello' ~ 'ell'", true)]
    [DataRow("'Hello' ~ 'ELL'", false)]
    [DataRow("'Hello' ~* 'ELL'", true)]
    [DataRow("'Hello' !~ 'xyz'", true)]
    [DataRow("'Hello' !~* 'ell'", false)]
    public void PostgreSqlRegex_Operators(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("'abc' SIMILAR TO 'a(b|x)c'", true)]
    [DataRow("'abd' SIMILAR TO 'a%'", true)]
    [DataRow("'abc' SIMILAR TO 'ab'", false)]
    [DataRow("'abc' NOT SIMILAR TO 'ab'", true)]
    public void SimilarTo_IsAnchoredSqlRegex(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    public void InvalidRegex_IsAnInvalidValueError()
    {
        using var context = Open(PostgreSql);
        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() => Scalar(context, "SELECT 'a' ~ '('"));
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ex.Code);
    }

    // ---- quantified comparisons with a subquery ----

    [TestMethod]
    [DataRow("3 = ANY (SELECT x FROM nums)", true)]
    [DataRow("9 = ANY (SELECT x FROM nums)", false)]
    [DataRow("2 = SOME (SELECT x FROM nums)", true)]
    [DataRow("5 > ALL (SELECT x FROM nums)", true)]
    [DataRow("2 > ALL (SELECT x FROM nums)", false)]
    [DataRow("1 > ALL (SELECT x FROM nums WHERE x > 100)", true)]
    [DataRow("1 = ANY (SELECT x FROM nums WHERE x > 100)", false)]
    [DataRow("NULL = ANY (SELECT x FROM nums)", null)]
    public void AnyAndAll_OverASubquery(string expression, bool? expected)
    {
        using (var setup = Open(PostgreSql))
        {
            Scalar(setup, "CREATE TABLE nums (x INTEGER NOT NULL)");
            foreach (var value in new[] { 1, 2, 3 })
            {
                Scalar(setup, $"INSERT INTO nums (x) VALUES ({value})");
            }
        }

        AssertValue(PostgreSql, expression, expected);
    }

    // ---- casts ----

    [TestMethod]
    public void DoubleColonCast_IsThePostgreSqlSpelling()
    {
        AssertValue(PostgreSql, "'5'::INTEGER + 1", 6);
    }

    [TestMethod]
    [DataRow(PostgreSql)]
    [DataRow(SqlServer)]
    [DataRow(MySql)]
    public void Cast_AcceptsALengthArgument(RelationalInMemoryCompatibility compatibility) =>
        AssertValue(compatibility, "CAST('12' AS VARCHAR(10))", "12");
}
