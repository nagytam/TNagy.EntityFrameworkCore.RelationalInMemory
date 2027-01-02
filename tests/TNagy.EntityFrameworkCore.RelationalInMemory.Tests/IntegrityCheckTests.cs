using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>PRAGMA integrity_check reads the stored rows, so these tests build rows that break a constraint directly.</summary>
[TestClass]
public class IntegrityCheckTests
{
    private static TableData Table(bool notNullValue) =>
        new(new TableDef(
            "t",
            [new ColumnDef("id", ColumnAffinity.Integer, NotNull: true, Autoincrement: false),
             new ColumnDef("v", ColumnAffinity.Integer, NotNull: notNullValue, Autoincrement: false)],
            ["id"],
            [],
            [],
            []));

    [TestMethod]
    public void IntegrityProblems_ReportsNothingForAConsistentTable()
    {
        var table = Table(notNullValue: true);
        table.Insert([1L, 10L]);
        table.Insert([2L, 20L]);

        CollectionAssert.AreEqual(new List<string>(), table.IntegrityProblems());
    }

    [TestMethod]
    public void IntegrityProblems_ReportsNullInANotNullColumn()
    {
        var table = Table(notNullValue: true);
        table.Insert([1L, null]);

        var problems = table.IntegrityProblems();
        Assert.IsTrue(problems.Any(p => p.StartsWith("NULL value in t.v", StringComparison.Ordinal)), string.Join("; ", problems));
    }
}
