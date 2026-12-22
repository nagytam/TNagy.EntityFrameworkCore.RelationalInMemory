using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>JSON_MODIFY, the MySQL JSON_SET family, ISJSON, JSON_EXTRACT, JSON_LENGTH, JSON_KEYS, JSON_CONTAINS, JSON_MERGE_PATCH and OPENJSON.</summary>
[TestClass]
public class JsonFunctionTests : SqlFeatureTestBase
{
    private static string Scalar(DbContext context, string expression) => Render(Read(context, "SELECT " + expression)[0]);

    [TestMethod]
    public void IsJson_RecognisesValidText()
    {
        using var context = OpenEngine();
        Assert.AreEqual("1", Scalar(context, "ISJSON('{\"a\":1}')"));
        Assert.AreEqual("0", Scalar(context, "ISJSON('{a:1}')"));
    }

    [TestMethod]
    public void JsonModify_SetsAMemberAndRemovesOnNull()
    {
        using var context = OpenEngine();
        Assert.AreEqual("{\"a\":\"x\",\"b\":2}", Scalar(context, "JSON_MODIFY('{\"a\":1,\"b\":2}', '$.a', 'x')"));
        Assert.AreEqual("{\"b\":2}", Scalar(context, "JSON_MODIFY('{\"a\":1,\"b\":2}', '$.a', NULL)"));
    }

    [TestMethod]
    public void JsonSetInsertReplace_OnlyWriteWhereTheirRuleAllows()
    {
        using var context = OpenEngine();
        Assert.AreEqual("{\"a\":5,\"c\":3}", Scalar(context, "JSON_SET('{\"a\":1}', '$.a', 5, '$.c', 3)"));
        Assert.AreEqual("{\"a\":1,\"c\":3}", Scalar(context, "JSON_INSERT('{\"a\":1}', '$.a', 5, '$.c', 3)"));
        Assert.AreEqual("{\"a\":5}", Scalar(context, "JSON_REPLACE('{\"a\":1}', '$.a', 5, '$.c', 3)"));
    }

    [TestMethod]
    public void JsonSet_ReplacesAnArrayElement()
    {
        using var context = OpenEngine();
        Assert.AreEqual("[1,9,3]", Scalar(context, "JSON_SET('[1,2,3]', '$[1]', 9)"));
    }

    [TestMethod]
    public void JsonRemove_DeletesMembersAndElements()
    {
        using var context = OpenEngine();
        Assert.AreEqual("{\"b\":2}", Scalar(context, "JSON_REMOVE('{\"a\":1,\"b\":2}', '$.a')"));
        Assert.AreEqual("[1,3]", Scalar(context, "JSON_REMOVE('[1,2,3]', '$[1]')"));
    }

    [TestMethod]
    public void JsonExtract_ReturnsJsonText()
    {
        using var context = OpenEngine();
        // SQLite returns the SQL value of a scalar: the text itself, without the JSON quotes.
        Assert.AreEqual("x", Scalar(context, "JSON_EXTRACT('{\"a\":\"x\"}', '$.a')"));
        Assert.AreEqual("[1,\"x\"]", Scalar(context, "JSON_EXTRACT('{\"a\":1,\"b\":\"x\"}', '$.a', '$.b')"));
    }

    [TestMethod]
    public void JsonLengthAndKeys_InspectTheDocument()
    {
        using var context = OpenEngine();
        Assert.AreEqual("3", Scalar(context, "JSON_LENGTH('[1,2,3]')"));
        Assert.AreEqual("2", Scalar(context, "JSON_LENGTH('{\"a\":1,\"b\":{}}')"));
        Assert.AreEqual("[\"a\",\"b\"]", Scalar(context, "JSON_KEYS('{\"a\":1,\"b\":{}}')"));
    }

    [TestMethod]
    public void JsonContains_MatchesASubDocument()
    {
        using var context = OpenEngine();
        Assert.AreEqual("1", Scalar(context, "JSON_CONTAINS('{\"a\":1,\"b\":2}', '{\"b\":2}')"));
        Assert.AreEqual("0", Scalar(context, "JSON_CONTAINS('{\"a\":1}', '{\"b\":2}')"));
    }

    [TestMethod]
    public void JsonMergePatch_FollowsRfc7396()
    {
        using var context = OpenEngine();
        Assert.AreEqual("{\"a\":1,\"c\":3}", Scalar(context, "JSON_MERGE_PATCH('{\"a\":1,\"b\":2}', '{\"b\":null,\"c\":3}')"));
    }

    [TestMethod]
    public void OpenJson_WithoutAListReturnsKeyValueAndType()
    {
        using var context = OpenEngine();
        AssertRows(
            Read(context, "SELECT key, value, type FROM OPENJSON('{\"a\":1,\"b\":\"x\"}') ORDER BY key"),
            "a|1|2",
            "b|x|1");
    }

    [TestMethod]
    public void OpenJson_WithAListTypesEachColumn()
    {
        using var context = OpenEngine();
        AssertRows(
            Read(context, "SELECT id, name FROM OPENJSON('[{\"id\":2,\"name\":\"b\"},{\"id\":1,\"name\":\"a\"}]') WITH (id INTEGER, name TEXT) ORDER BY id"),
            "1|a",
            "2|b");
    }

    [TestMethod]
    public void OpenJson_WithAPathReadsThatMember()
    {
        using var context = OpenEngine();
        AssertRows(
            Read(context, "SELECT v FROM OPENJSON('{\"items\":[{\"v\":7}]}', '$.items') WITH (v INTEGER)"),
            "7");
    }
}
