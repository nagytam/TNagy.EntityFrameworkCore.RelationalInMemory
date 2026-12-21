using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Window functions: ranking, offsets, frames and aggregates over OVER. Results are compared with SQLite.</summary>
[TestClass]
public class WindowFunctionTests : SqlFeatureTestBase
{
    private static readonly string[] Sales =
    [
        "CREATE TABLE sale (id INTEGER PRIMARY KEY, region TEXT, amount INTEGER)",
        "INSERT INTO sale (id, region, amount) VALUES (1, 'east', 10)",
        "INSERT INTO sale (id, region, amount) VALUES (2, 'east', 20)",
        "INSERT INTO sale (id, region, amount) VALUES (3, 'west', 20)",
        "INSERT INTO sale (id, region, amount) VALUES (4, 'west', NULL)",
        "INSERT INTO sale (id, region, amount) VALUES (5, 'east', 30)",
        "INSERT INTO sale (id, region, amount) VALUES (6, 'north', 5)",
    ];

    [TestMethod]
    public void RowNumber_NumbersTheRows() =>
        AssertMatchesSqlite(Sales, "SELECT id, ROW_NUMBER() OVER (ORDER BY id) FROM sale ORDER BY id", ordered: true);

    [TestMethod]
    public void RowNumber_RestartsInEachPartition() =>
        AssertMatchesSqlite(Sales, "SELECT id, ROW_NUMBER() OVER (PARTITION BY region ORDER BY id) FROM sale ORDER BY id", ordered: true);

    [TestMethod]
    public void Rank_AndDenseRank_ShareARankForPeers() =>
        AssertMatchesSqlite(Sales, "SELECT id, RANK() OVER (ORDER BY amount), DENSE_RANK() OVER (ORDER BY amount) FROM sale ORDER BY id", ordered: true);

    [TestMethod]
    public void PercentRank_AndCumeDist() =>
        AssertMatchesSqlite(Sales, "SELECT id, PERCENT_RANK() OVER (ORDER BY amount), CUME_DIST() OVER (ORDER BY amount) FROM sale ORDER BY id", ordered: true);

    [TestMethod]
    public void Ntile_SplitsIntoBuckets() =>
        AssertMatchesSqlite(Sales, "SELECT id, NTILE(4) OVER (ORDER BY id) FROM sale ORDER BY id", ordered: true);

    [TestMethod]
    public void RunningSum_WithRowsFrame() =>
        AssertMatchesSqlite(
            Sales,
            "SELECT id, SUM(amount) OVER (PARTITION BY region ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM sale ORDER BY id",
            ordered: true);

    [TestMethod]
    public void DefaultFrame_WithOrderBy_IncludesPeers()
    {
        // Rows 2 and 3 both have amount 20, so each includes both in its running total.
        AssertMatchesSqlite(Sales, "SELECT id, SUM(amount) OVER (ORDER BY amount) FROM sale ORDER BY id", ordered: true);
    }

    [TestMethod]
    public void DefaultFrame_WithoutOrderBy_IsWholePartition() =>
        AssertMatchesSqlite(Sales, "SELECT id, COUNT(*) OVER (), COUNT(amount) OVER (PARTITION BY region) FROM sale ORDER BY id", ordered: true);

    [TestMethod]
    public void SlidingFrame_ReadsNeighbours() =>
        AssertMatchesSqlite(
            Sales,
            "SELECT id, MAX(amount) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING), MIN(amount) OVER (ORDER BY id ROWS 2 PRECEDING) FROM sale ORDER BY id",
            ordered: true);

    [TestMethod]
    public void Lag_AndLead_WithOffsetAndDefault() =>
        AssertMatchesSqlite(Sales, "SELECT id, LAG(amount) OVER (ORDER BY id), LEAD(amount, 2, -1) OVER (ORDER BY id) FROM sale ORDER BY id", ordered: true);

    [TestMethod]
    public void FirstValue_AndLastValue_OverWholePartition() =>
        AssertMatchesSqlite(
            Sales,
            "SELECT id, FIRST_VALUE(amount) OVER (PARTITION BY region ORDER BY id), LAST_VALUE(amount) OVER (PARTITION BY region ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM sale ORDER BY id",
            ordered: true);

    [TestMethod]
    public void NthValue_ReadsTheNamedRowOfTheFrame() =>
        AssertMatchesSqlite(
            Sales,
            "SELECT id, NTH_VALUE(amount, 2) OVER (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM sale ORDER BY id",
            ordered: true);

    [TestMethod]
    public void Window_OverAGroupedQuery_RanksTheGroups()
    {
        AssertMatchesSqlite(
            Sales,
            "SELECT region, SUM(amount), RANK() OVER (ORDER BY SUM(amount) DESC) FROM sale GROUP BY region ORDER BY region",
            ordered: true);
    }

    [TestMethod]
    public void Window_CanBeUsedInOrderBy()
    {
        using var context = OpenEngine();
        foreach (var statement in Sales)
        {
            Exec(context, statement);
        }

        AssertRows(
            Read(context, "SELECT id FROM sale ORDER BY ROW_NUMBER() OVER (ORDER BY amount DESC, id), id"),
            "5", "2", "3", "1", "6", "4");
    }

    [TestMethod]
    public void Window_WithDistinctAggregate()
    {
        using var context = OpenEngine();
        foreach (var statement in Sales)
        {
            Exec(context, statement);
        }

        AssertRows(
            Read(context, "SELECT id, COUNT(DISTINCT amount) OVER () FROM sale WHERE id IN (1, 2, 3) ORDER BY id"),
            "1|2", "2|2", "3|2");
    }

    [TestMethod]
    public void Window_OnEmptyTable_ReturnsNoRows()
    {
        using var context = OpenEngine();
        Exec(context, "CREATE TABLE e (x INTEGER)");
        Assert.AreEqual(0, Read(context, "SELECT x, ROW_NUMBER() OVER (ORDER BY x) FROM e").Count);
    }

    [TestMethod]
    public void Window_TwoCallsWithTheSameOver_BothNumberTheRows()
    {
        using var context = OpenEngine();
        foreach (var statement in Sales)
        {
            Exec(context, statement);
        }

        AssertRows(
            Read(context, "SELECT id, ROW_NUMBER() OVER (ORDER BY id) AS n, ROW_NUMBER() OVER (ORDER BY id) + 0 FROM sale WHERE id <= 2 ORDER BY id"),
            "1|1|1", "2|2|2");
    }

    [TestMethod]
    public void Window_WithAnUnknownFunction_IsNotSupported()
    {
        using var context = OpenEngine();
        foreach (var statement in Sales)
        {
            Exec(context, statement);
        }

        var error = ExpectEngineError(context, "SELECT NOPE(amount) OVER (ORDER BY id) FROM sale");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }
}
