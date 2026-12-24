using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Aggregates beyond the core five: FILTER, WITHIN GROUP (ordered-set), statistical and boolean aggregates, LISTAGG,
/// ARRAY_AGG and JSON_ARRAYAGG. Each result is the value the documented function gives for the rows of the test table.
/// </summary>
[TestClass]
public class AggregateFunctionTests : SqlFeatureTestBase
{
    private static readonly string[] Data =
    [
        "CREATE TABLE s (id INTEGER PRIMARY KEY, grp TEXT, v INTEGER)",
        "INSERT INTO s (id, grp, v) VALUES (1, 'a', 10), (2, 'a', 20), (3, 'a', NULL), (4, 'b', 5), (5, 'b', 7), (6, 'b', 7)",
    ];

    private object? Scalar(string sql)
    {
        using var context = OpenEngine();
        Exec(context, "DROP TABLE IF EXISTS s");
        Exec(context, Data[0]);
        Exec(context, Data[1]);
        return Read(context, sql)[0][0];
    }

    [TestMethod]
    public void Filter_CountsOnlyTheRowsThatMatch()
    {
        using var context = OpenEngine();
        Exec(context, Data[0]);
        Exec(context, Data[1]);
        AssertRows(
            Read(context, "SELECT grp, COUNT(*) FILTER (WHERE v > 8) FROM s GROUP BY grp ORDER BY grp"),
            "a|2",
            "b|0");
    }

    [TestMethod]
    public void Filter_AppliesToSum() => Assert.AreEqual(19L, Scalar("SELECT SUM(v) FILTER (WHERE grp = 'b') FROM s"));

    [TestMethod]
    public void Filter_OnANonAggregate_IsASyntaxError()
    {
        using var context = OpenEngine();
        Exec(context, Data[0]);
        var error = ExpectEngineError(context, "SELECT ABS(v) FILTER (WHERE v > 0) FROM s");
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, error.Code);
    }

    [TestMethod]
    public void Filter_WithOver_AggregatesOnlyTheMatchingRows()
    {
        using var context = OpenEngine();
        Exec(context, Data[0]);
        Exec(context, "INSERT INTO s (id, v) VALUES (101, 5), (102, -3)");

        Assert.AreEqual(
            Read(context, "SELECT SUM(v) FROM s WHERE v > 0")[0][0],
            Read(context, "SELECT SUM(v) FILTER (WHERE v > 0) OVER () FROM s")[0][0]);
    }

    [TestMethod]
    public void VarianceAndStddev_SampleAndPopulation()
    {
        // The 'b' group holds 5, 7 and 7: mean 19/3, sum of squared deviations 8/3.
        Assert.AreEqual(4.0 / 3, (double)Scalar("SELECT VAR_SAMP(v) FROM s WHERE grp = 'b'")!, 1e-9);
        Assert.AreEqual(8.0 / 9, (double)Scalar("SELECT VAR_POP(v) FROM s WHERE grp = 'b'")!, 1e-9);
        Assert.AreEqual(Math.Sqrt(4.0 / 3), (double)Scalar("SELECT STDDEV(v) FROM s WHERE grp = 'b'")!, 1e-9);
    }

    [TestMethod]
    public void SampleVariance_NeedsTwoValues()
    {
        Assert.IsNull(Scalar("SELECT VARIANCE(v) FROM s WHERE id = 1"));
        Assert.AreEqual(0.0, Scalar("SELECT VAR_POP(v) FROM s WHERE id = 1"));
    }

    [TestMethod]
    public void BoolAnd_AndBoolOr()
    {
        Assert.AreEqual(1L, Scalar("SELECT BOOL_AND(v > 0) FROM s WHERE grp = 'b'"));
        Assert.AreEqual(0L, Scalar("SELECT BOOL_AND(v > 6) FROM s WHERE grp = 'b'"));
        Assert.AreEqual(1L, Scalar("SELECT BOOL_OR(v > 6) FROM s WHERE grp = 'b'"));
        Assert.AreEqual(0L, Scalar("SELECT BOOL_OR(v > 100) FROM s WHERE grp = 'b'"));
    }

    [TestMethod]
    public void PercentileCont_InterpolatesBetweenValues() =>
        Assert.AreEqual(15.0, Scalar("SELECT PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY v) FROM s WHERE grp = 'a'"));

    [TestMethod]
    public void PercentileDisc_PicksAStoredValue() =>
        Assert.AreEqual(10L, Scalar("SELECT PERCENTILE_DISC(0.5) WITHIN GROUP (ORDER BY v) FROM s WHERE grp = 'a'"));

    [TestMethod]
    public void Mode_ReturnsTheMostFrequentValue() =>
        Assert.AreEqual(7L, Scalar("SELECT MODE() WITHIN GROUP (ORDER BY v) FROM s WHERE grp = 'b'"));

    [TestMethod]
    public void Percentile_OutOfRange_IsInvalid()
    {
        using var context = OpenEngine();
        Exec(context, Data[0]);
        Exec(context, Data[1]);
        var error = ExpectEngineError(context, "SELECT PERCENTILE_CONT(1.5) WITHIN GROUP (ORDER BY v) FROM s");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void Listagg_JoinsTheValues() =>
        Assert.AreEqual("5;7;7", Scalar("SELECT LISTAGG(v, ';') FROM s WHERE grp = 'b'"));

    [TestMethod]
    public void ArrayAgg_KeepsNulls() => Assert.AreEqual("{10,20,NULL}", Scalar("SELECT ARRAY_AGG(v) FROM s WHERE grp = 'a'"));

    [TestMethod]
    public void JsonArrayAgg_KeepsNulls() => Assert.AreEqual("[10,20,null]", Scalar("SELECT JSON_ARRAYAGG(v) FROM s WHERE grp = 'a'"));
}
