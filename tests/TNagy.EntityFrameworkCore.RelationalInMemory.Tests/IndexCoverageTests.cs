using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class IndexCoverageTests : CoverageTestBase
{
    [TestMethod]
    public void UniqueIndex_IsCreatedInTheSchema()
    {
        using var context = CreateContext();

        var indexes = Pragma(context, "PRAGMA index_list('Accounts')");
        var index = indexes.Single(i => (string)i["name"] == "IX_Accounts_Code");
        Assert.AreEqual(1L, Convert.ToInt64(index["unique"]));
    }

    [TestMethod]
    public void NonUniqueIndex_IsCreatedInTheSchema()
    {
        using var context = CreateContext();

        var indexes = Pragma(context, "PRAGMA index_list('Seats')");
        Assert.IsTrue(indexes.Any(i => (string)i["name"] == "IX_Seats_Row" && Convert.ToInt64(i["unique"]) == 0));
    }

    [TestMethod]
    public void CompositeUniqueIndex_CoversBothColumns_InOrder()
    {
        using var context = CreateContext();

        var columns = Pragma(context, "PRAGMA index_info('IX_Seats_Row_Number')")
            .Select(c => (string)c["name"])
            .ToList();

        CollectionAssert.AreEqual(new[] { "Row", "Number" }, columns);
    }

    [TestMethod]
    public void CompositeUniqueIndex_RejectsDuplicateCombination()
    {
        using var context = CreateContext();
        context.Seats.Add(new Seat { Row = 1, Number = 7 });
        context.SaveChanges();

        context.Seats.Add(new Seat { Row = 1, Number = 7 });
        var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(2067, ExtendedCode(ex));
    }

    [TestMethod]
    public void CompositeUniqueIndex_AllowsSameColumnWithDifferentPartner()
    {
        using var context = CreateContext();
        context.Seats.AddRange(new Seat { Row = 1, Number = 7 }, new Seat { Row = 1, Number = 8 }, new Seat { Row = 2, Number = 7 });
        context.SaveChanges();

        Assert.AreEqual(3, context.Seats.Count());
    }

    [TestMethod]
    public void NullableUniqueIndex_AllowsMultipleNulls()
    {
        using var context = CreateContext();
        context.Students.AddRange(
            new Student { Name = "no email 1" },
            new Student { Name = "no email 2" });
        context.SaveChanges();

        Assert.AreEqual(2, context.Students.Count(s => s.Email == null));
    }

    [TestMethod]
    public void NullableUniqueIndex_RejectsDuplicateNonNullValues()
    {
        using var context = CreateContext();
        context.Students.Add(new Student { Name = "a", Email = "x@example.com" });
        context.SaveChanges();

        context.Students.Add(new Student { Name = "b", Email = "x@example.com" });
        var ex = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(2067, ExtendedCode(ex));
    }

    [TestMethod]
    public void IndexOnForeignKeyColumn_IsCreatedByDefault()
    {
        using var context = CreateContext();

        var indexes = Pragma(context, "PRAGMA index_list('Invoices')");
        Assert.IsTrue(indexes.Any(i => (string)i["name"] == "IX_Invoices_AccountCode"));
    }

    [TestMethod]
    public void IndexesCanBeQueriedAndOrdered_UsingTheIndexedColumn()
    {
        using var context = CreateContext();
        context.Seats.AddRange(
            new Seat { Row = 3, Number = 1 },
            new Seat { Row = 1, Number = 1 },
            new Seat { Row = 2, Number = 1 });
        context.SaveChanges();

        var rows = context.Seats.Where(s => s.Row >= 2).OrderBy(s => s.Row).Select(s => s.Row).ToList();

        CollectionAssert.AreEqual(new[] { 2, 3 }, rows);
    }

    [TestMethod]
    public void Index_IsDroppedWithTheDatabase()
    {
        using (var context = CreateContext())
        {
            Assert.IsTrue(context.Database.EnsureDeleted());
        }

        using var fresh = CreateContext();
        var indexes = Pragma(fresh, "PRAGMA index_list('Accounts')");
        Assert.IsTrue(indexes.Any(i => (string)i["name"] == "IX_Accounts_Code"), "recreated from the model");
    }

    [TestMethod]
    public void QueryPlan_UsesTheUniqueIndex_ForAlternateKeyLookup()
    {
        using var context = CreateContext();

        var plan = Pragma(context, "EXPLAIN QUERY PLAN SELECT \"Id\" FROM \"Accounts\" WHERE \"Code\" = 'X'");

        Assert.IsTrue(plan.Any(step => ((string)step["detail"]).Contains("IX_Accounts_Code")),
            string.Join(" | ", plan.Select(step => (string)step["detail"])));
    }

    [TestMethod]
    public void IntegrityCheck_IsOkAfterWrites()
    {
        using var context = CreateContext();
        context.Accounts.Add(new Account { Code = "IC-1" });
        context.SaveChanges();
        context.Invoices.Add(new Invoice { AccountCode = "IC-1" });
        context.SaveChanges();

        var result = Pragma(context, "PRAGMA integrity_check");

        Assert.AreEqual("ok", (string)result.Single()["integrity_check"]);
    }
}
