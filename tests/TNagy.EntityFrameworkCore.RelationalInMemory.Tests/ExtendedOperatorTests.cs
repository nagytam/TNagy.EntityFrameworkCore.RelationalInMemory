using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// COLLATE, the PostgreSQL bitwise XOR, &amp;&amp;, the array and JSON operators, and OVERLAPS. Each expression is run
/// as a SELECT, so the value is the engine's own result.
/// </summary>
[TestClass]
public class ExtendedOperatorTests : RelationalInMemoryTestBase
{
    private const RelationalInMemoryCompatibility PostgreSql = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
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

    // ---- XOR and COLLATE ----

    [TestMethod]
    public void HashIsBitwiseXor_InPostgreSql() => AssertValue(PostgreSql, "6 # 3", 5);

    [TestMethod]
    [DataRow("'ABC' COLLATE NOCASE = 'abc'", true)]
    [DataRow("'ABC' COLLATE \"C\" = 'abc'", false)]
    [DataRow("'ABC' = 'abc' COLLATE \"POSIX\"", false)]
    [DataRow("NULL COLLATE NOCASE IS NULL", true)]
    public void Collate_ChangesTextComparison_InPostgreSql(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("'ABC' COLLATE utf8mb4_general_ci = 'abc'", true)]
    [DataRow("'ABC' COLLATE utf8mb4_bin = 'abc'", false)]
    [DataRow("'ABC' = 'abc'", true)]
    public void Collate_ChangesTextComparison_InTheMySqlFamily(string expression, bool expected) =>
        AssertValue(MySql, expression, expected);

    [TestMethod]
    [DataRow("'ABC' COLLATE Latin1_General_CI_AS = 'abc'", true)]
    [DataRow("'ABC' COLLATE Latin1_General_CS_AS = 'abc'", false)]
    public void Collate_ChangesTextComparison_InSqlServer(string expression, bool expected) =>
        AssertValue(SqlServer, expression, expected);

    [TestMethod]
    [DataRow("'ABC' COLLATE NOCASE IN ('abc')", true)]
    [DataRow("'ABC' IN ('abc')", false)]
    [DataRow("'ABC' COLLATE NOCASE BETWEEN 'abc' AND 'abd'", true)]
    public void Collate_AppliesToInAndBetween(string expression, bool expected) =>
        AssertValue(Sqlite, expression, expected);

    [TestMethod]
    public void Collate_AppliesToLike()
    {
        AssertValue(Sqlite, "'ABC' COLLATE NOCASE LIKE 'abc'", true);
        AssertValue(PostgreSql, "'ABC' LIKE 'abc'", false);
    }

    [TestMethod]
    public void ColumnCollate_IsUsedByComparisonsAndOrdering()
    {
        using var context = Open(Sqlite);
        Scalar(context, "CREATE TABLE people (id INTEGER NOT NULL, name TEXT COLLATE NOCASE)");
        Scalar(context, "INSERT INTO people (id, name) VALUES (1, 'B')");
        Scalar(context, "INSERT INTO people (id, name) VALUES (2, 'a')");

        Assert.AreEqual(1L, Convert.ToInt64(Scalar(context, "SELECT COUNT(*) FROM people WHERE name = 'b'")));
        Assert.AreEqual("a", Scalar(context, "SELECT name FROM people ORDER BY name LIMIT 1"));
    }

    [TestMethod]
    public void OrderBy_UsesACollateClause()
    {
        using var context = Open(Sqlite);
        Scalar(context, "CREATE TABLE words (w TEXT NOT NULL)");
        Scalar(context, "INSERT INTO words (w) VALUES ('B')");
        Scalar(context, "INSERT INTO words (w) VALUES ('a')");

        // Binary order puts 'B' first; NOCASE puts 'a' first.
        Assert.AreEqual("B", Scalar(context, "SELECT w FROM words ORDER BY w LIMIT 1"));
        Assert.AreEqual("a", Scalar(context, "SELECT w FROM words ORDER BY w COLLATE NOCASE LIMIT 1"));
    }

    // ---- && ----

    [TestMethod]
    [DataRow("ARRAY[1,2] && ARRAY[2,3]", true)]
    [DataRow("ARRAY[1] && ARRAY[3]", false)]
    [DataRow("'{1,2}'::integer[] && '{5}'::integer[]", false)]
    public void AmpersandAmpersand_IsArrayOverlap_InPostgreSql(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("1 && 0", false)]
    [DataRow("1 && 1", true)]
    public void AmpersandAmpersand_IsLogicalAnd_InTheMySqlFamily(string expression, bool expected) =>
        AssertValue(MySql, expression, expected);

    // ---- arrays ----

    [TestMethod]
    [DataRow("ARRAY[1,2,3][2]", 2)]
    [DataRow("ARRAY[1,2][1] = 1", true)]
    [DataRow("('{1,2}'::integer[])[2] = 2", true)]
    [DataRow("ARRAY['x y'][1] = 'x y'", true)]
    public void Subscript_IsOneBased(string expression, object expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    public void Subscript_OutOfRange_IsNull()
    {
        AssertValue(PostgreSql, "ARRAY[1,2][3]", null);
        AssertValue(PostgreSql, "ARRAY[1,2][0]", null);
    }

    [TestMethod]
    [DataRow("ARRAY[1,2,3] @> ARRAY[2]", true)]
    [DataRow("ARRAY[1] @> ARRAY[2]", false)]
    [DataRow("ARRAY[2] <@ ARRAY[1,2]", true)]
    [DataRow("'{1,2,3}'::integer[] @> '{2}'::integer[]", true)]
    [DataRow("ARRAY['a','b'] @> ARRAY['a']", true)]
    public void Containment_OnArrays(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("2 = ANY (ARRAY[1,2,3])", true)]
    [DataRow("5 = ANY ('{1,2}'::integer[])", false)]
    [DataRow("1 < ALL (ARRAY[2,3])", true)]
    [DataRow("2 = ANY (NULL::integer[])", null)]
    public void AnyAndAll_OverAnArray(string expression, bool? expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("(ARRAY[1,2] || 3) = ARRAY[1,2,3]", true)]
    [DataRow("(ARRAY[1] || ARRAY[2]) = ARRAY[1,2]", true)]
    [DataRow("(4 || ARRAY[1]) = ARRAY[4,1]", true)]
    public void Concatenation_JoinsArraysWhenAnOperandIsAnArray(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    public void ArrayColumn_StoresAndQueriesArrays()
    {
        using var context = Open(PostgreSql);
        Scalar(context, "CREATE TABLE tagged (id INTEGER NOT NULL, tags TEXT[])");
        Scalar(context, "INSERT INTO tagged (id, tags) VALUES (1, ARRAY['red','blue'])");
        Scalar(context, "INSERT INTO tagged (id, tags) VALUES (2, ARRAY['green'])");

        Assert.AreEqual(1L, Convert.ToInt64(Scalar(context, "SELECT COUNT(*) FROM tagged WHERE tags @> ARRAY['blue']")));
        Assert.AreEqual("red", Scalar(context, "SELECT tags[1] FROM tagged WHERE id = 1"));
    }

    // ---- JSON ----

    [TestMethod]
    [DataRow("'{\"a\":1,\"b\":\"x\"}' -> 'a'", "1")]
    [DataRow("'{\"a\":1,\"b\":\"x\"}' ->> 'b'", "x")]
    [DataRow("'{\"a\":1}' ->> 'a'", "1")]
    [DataRow("'{\"a\":{\"b\":[10,20]}}' -> 'a' -> 'b' ->> 1", "20")]
    [DataRow("'[10,20]' ->> -1", "20")]
    [DataRow("'{\"a\":{\"b\":1}}' #>> '{a,b}'", "1")]
    [DataRow("'{\"a\":{\"b\":1}}' #> '{a}'", "{\"b\":1}")]
    public void Arrows_ExtractElements(string expression, string expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("'{\"a\":1}' ->> 'missing'")]
    [DataRow("'{\"a\":null}' ->> 'a'")]
    public void Arrows_ReturnNullForMissingOrJsonNull(string expression) =>
        AssertValue(PostgreSql, expression, null);

    [TestMethod]
    [DataRow("'{\"a\":1,\"b\":2}' @> '{\"a\":1}'", true)]
    [DataRow("'{\"a\":1}' @> '{\"a\":1,\"b\":2}'", false)]
    [DataRow("'{\"a\":1}' <@ '{\"a\":1,\"b\":2}'", true)]
    [DataRow("'[1,2,3]' @> '[2]'", true)]
    [DataRow("'[1,2]' @> '2'", true)]
    public void JsonContainment(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    [DataRow("'{\"a\":1}' ? 'a'", true)]
    [DataRow("'{\"a\":1}' ? 'b'", false)]
    [DataRow("'[\"x\",\"y\"]' ? 'y'", true)]
    [DataRow("'{\"a\":1,\"b\":2}' ?| ARRAY['c','b']", true)]
    [DataRow("'{\"a\":1,\"b\":2}' ?& ARRAY['a','c']", false)]
    [DataRow("'{\"a\":1,\"b\":2}' ?& ARRAY['a','b']", true)]
    public void JsonKeyExistence(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    public void JsonCast_NormalisesTheText()
    {
        AssertValue(PostgreSql, "'{ \"a\" : 1 }'::jsonb ->> 'a'", "1");
        AssertValue(PostgreSql, "CAST('[1, 2]' AS JSON)", "[1,2]");
    }

    [TestMethod]
    public void JsonCast_RejectsMalformedText()
    {
        using var context = Open(PostgreSql);
        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() => Scalar(context, "SELECT '{bad'::jsonb ->> 'a'"));
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, ex.Code);
    }

    [TestMethod]
    public void JsonColumn_IsQueriedWithKeyExistence()
    {
        using var context = Open(PostgreSql);
        Scalar(context, "CREATE TABLE docs (id INTEGER NOT NULL, body JSONB)");
        Scalar(context, "INSERT INTO docs (id, body) VALUES (1, '{\"color\":\"red\"}')");
        Scalar(context, "INSERT INTO docs (id, body) VALUES (2, '{\"size\":3}')");

        Assert.AreEqual(1L, Convert.ToInt64(Scalar(context, "SELECT COUNT(*) FROM docs WHERE body ? 'color'")));
        Assert.AreEqual("3", Scalar(context, "SELECT body ->> 'size' FROM docs WHERE id = 2"));
    }

    [TestMethod]
    [DataRow("'{\"a\":{\"b\":2}}' -> '$.a.b'", "2")]
    [DataRow("'{\"a\":\"x\"}' -> '$.a'", "\"x\"")]
    [DataRow("'[1,2,3]' ->> '$[1]'", "2")]
    [DataRow("'{\"a e\":1}' ->> '$.\"a e\"'", "1")]
    public void MySqlJsonPaths_ExtractElements(string expression, string expected) =>
        AssertValue(MySql, expression, expected);

    [TestMethod]
    public void MySqlJsonPath_ToAnObject_ReturnsItsText()
    {
        AssertValue(MySql, "'{\"a\":{\"b\":2}}' ->> '$.a'", "{\"b\":2}");
        AssertValue(MySql, "'{\"a\":1}' ->> '$.missing'", null);
    }

    // ---- OVERLAPS ----

    [TestMethod]
    [DataRow("(1, 5) OVERLAPS (4, 8)", true)]
    [DataRow("(1, 3) OVERLAPS (3, 5)", false)]
    [DataRow("(1, 5) OVERLAPS (6, 8)", false)]
    [DataRow("(5, 1) OVERLAPS (4, 8)", true)]
    [DataRow("(1, 1) OVERLAPS (0, 2)", true)]
    [DataRow("(2, 2) OVERLAPS (3, 5)", false)]
    [DataRow("(2, 2) OVERLAPS (2, 2)", true)]
    [DataRow("(1, 5) OVERLAPS (4, 8) AND 1 = 1", true)]
    public void Overlaps_UsesHalfOpenPeriods(string expression, bool expected) =>
        AssertValue(PostgreSql, expression, expected);

    [TestMethod]
    public void Overlaps_WithANullBound_IsNull() =>
        AssertValue(PostgreSql, "(NULL, 5) OVERLAPS (1, 2)", null);

    [TestMethod]
    public void RowValue_OutsideOverlaps_IsNotSupported()
    {
        using var context = Open(PostgreSql);
        var ex = Assert.ThrowsExactly<RelationalInMemoryException>(() => Scalar(context, "SELECT (1, 2)"));
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ex.Code);
    }
}
