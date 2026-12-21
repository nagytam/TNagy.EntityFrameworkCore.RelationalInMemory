using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>XML construction (XMLELEMENT, XMLFOREST, XMLCONCAT), XMLPARSE and XPath queries, in both function and method forms.</summary>
[TestClass]
public class XmlFunctionTests : SqlFeatureTestBase
{
    private static string Scalar(DbContext context, string expression) => Render(Read(context, "SELECT " + expression)[0]);

    [TestMethod]
    public void XmlElement_BuildsAnElementWithAttributesAndContent()
    {
        using var context = OpenEngine();
        Assert.AreEqual(
            "<person id=\"7\"><name>Ada</name></person>",
            Scalar(context, "XMLELEMENT(NAME person, XMLATTRIBUTES(7 AS id), XMLELEMENT(NAME name, 'Ada'))"));
    }

    [TestMethod]
    public void XmlElement_EscapesTextAndKeepsMarkup()
    {
        using var context = OpenEngine();
        // Plain text is escaped; text that is markup is inserted as markup.
        Assert.AreEqual("<a>1 &lt; 2</a>", Scalar(context, "XMLELEMENT(NAME a, '1 < 2')"));
        Assert.AreEqual("<a><b /></a>", Scalar(context, "XMLELEMENT(NAME a, '<b/>')"));
    }

    [TestMethod]
    public void XmlForest_MakesOneElementPerNonNullValue()
    {
        using var context = OpenEngine();
        Assert.AreEqual("<x>1</x><y>b</y>", Scalar(context, "XMLFOREST(1 AS x, 'b' AS y, NULL AS z)"));
    }

    [TestMethod]
    public void XmlConcat_JoinsFragments()
    {
        using var context = OpenEngine();
        Assert.AreEqual("<a /><b />", Scalar(context, "XMLCONCAT('<a/>', '<b/>')"));
    }

    [TestMethod]
    public void XmlParse_RejectsMalformedXml()
    {
        using var context = OpenEngine();
        Assert.AreEqual("<a>x</a>", Scalar(context, "XMLPARSE(DOCUMENT '<a>x</a>')"));
        var error = ExpectEngineError(context, "SELECT XMLPARSE(DOCUMENT '<a>')");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void XPath_SelectsNodesAsAnArray()
    {
        using var context = OpenEngine();
        Assert.AreEqual(
            "{\"<b>1</b>\",\"<b>2</b>\"}",
            Scalar(context, "XPATH('/a/b', '<a><b>1</b><b>2</b></a>')"));
    }

    [TestMethod]
    public void XmlExists_AndQueryUsePassing()
    {
        using var context = OpenEngine();
        Assert.AreEqual("1", Scalar(context, "XMLEXISTS('/a/b' PASSING BY REF '<a><b/></a>')"));
        Assert.AreEqual("0", Scalar(context, "XMLEXISTS('/a/c' PASSING '<a><b/></a>')"));
        Assert.AreEqual("<b />", Scalar(context, "XMLQUERY('/a/b' PASSING '<a><b/></a>' RETURNING CONTENT)"));
    }

    [TestMethod]
    public void MethodForms_ValueQueryAndExistOnAColumn()
    {
        using var context = OpenEngine();
        Setup(context, [
            "CREATE TABLE doc (id INTEGER PRIMARY KEY, body TEXT)",
            "INSERT INTO doc (id, body) VALUES (1, '<order><total>42</total><note>rush</note></order>'), (2, '<order><total>7</total></order>')",
        ]);
        AssertRows(Read(context, "SELECT id FROM doc WHERE body.exist('/order/note') = 1"), "1");
        AssertRows(Read(context, "SELECT id, body.value('/order[1]/total', 'int') FROM doc ORDER BY id"), "1|42", "2|7");
        AssertRows(Read(context, "SELECT body.query('/order/note') FROM doc WHERE id = 1"), "<note>rush</note>");
    }

    private static void Setup(DbContext context, string[] statements)
    {
        foreach (var statement in statements)
        {
            Exec(context, statement);
        }
    }
}
