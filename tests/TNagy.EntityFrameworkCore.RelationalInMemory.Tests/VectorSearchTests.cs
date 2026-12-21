using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>VECTOR_SEARCH: the exact nearest-neighbour table function, with metrics, a distance column and NULL vectors.</summary>
[TestClass]
public class VectorSearchTests : SqlFeatureTestBase
{
    private static void Setup(DbContext context)
    {
        foreach (var statement in new[]
        {
            "CREATE TABLE docs (id INTEGER PRIMARY KEY, title TEXT, emb VECTOR(2))",
            "INSERT INTO docs (id, title, emb) VALUES (1, 'far', '[10,10]'), (2, 'near', '[1,0]'), (3, 'mid', '[2,2]'), (4, 'unset', NULL)",
        })
        {
            Exec(context, statement);
        }
    }

    [TestMethod]
    public void VectorSearch_ReturnsTheNearestRowsInOrder()
    {
        using var context = OpenEngine();
        Setup(context);
        AssertRows(
            Read(context, "SELECT s.title FROM VECTOR_SEARCH(TABLE = docs AS d, COLUMN = emb, SIMILAR_TO = '[1,0]', METRIC = 'euclidean', TOP_N = 2) AS s ORDER BY s.distance"),
            "near", "mid");
    }

    [TestMethod]
    public void VectorSearch_AddsTheDistanceColumn()
    {
        using var context = OpenEngine();
        Setup(context);
        AssertRows(
            Read(context, "SELECT s.id, s.distance FROM VECTOR_SEARCH(TABLE = docs, COLUMN = emb, SIMILAR_TO = '[1,0]', METRIC = 'euclidean', TOP_N = 1) AS s"),
            "2|0");
    }

    [TestMethod]
    public void VectorSearch_CosineMetricIgnoresLength()
    {
        using var context = OpenEngine();
        Setup(context);
        // [10,10] points the same way as [1,1], so cosine distance is 0 for it, while [1,0] is 45 degrees off.
        AssertRows(
            Read(context, "SELECT s.title FROM VECTOR_SEARCH(TABLE = docs, COLUMN = emb, SIMILAR_TO = '[1,1]', METRIC = 'cosine', TOP_N = 2) AS s ORDER BY s.distance, s.title"),
            "far", "mid");
    }

    [TestMethod]
    public void VectorSearch_CanBeJoined()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE TABLE tags (doc_id INTEGER, tag TEXT)");
        Exec(context, "INSERT INTO tags (doc_id, tag) VALUES (2, 'hot'), (3, 'cold')");
        AssertRows(
            Read(context, "SELECT s.title, t.tag FROM VECTOR_SEARCH(TABLE = docs, COLUMN = emb, SIMILAR_TO = '[1,0]', METRIC = 'euclidean', TOP_N = 2) AS s JOIN tags t ON t.doc_id = s.id ORDER BY s.title"),
            "mid|cold",
            "near|hot");
    }

    [TestMethod]
    public void VectorSearch_UnknownMetricIsAnError()
    {
        using var context = OpenEngine();
        Setup(context);
        var error = ExpectEngineError(context, "SELECT s.id FROM VECTOR_SEARCH(TABLE = docs, COLUMN = emb, SIMILAR_TO = '[1,0]', METRIC = 'manhattan', TOP_N = 1) AS s");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }
}
