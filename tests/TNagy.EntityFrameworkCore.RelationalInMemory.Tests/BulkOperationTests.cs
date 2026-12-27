using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>BulkInsert, BulkUpdate and BulkDelete on a DbContext.</summary>
[TestClass]
public class BulkOperationTests : RelationalInMemoryTestBase
{
    private static List<Product> NewProducts(int count, int firstPrice = 1) =>
        Enumerable.Range(0, count).Select(i => new Product { Sku = $"SKU-{i}", Price = firstPrice + i }).ToList();

    [TestMethod]
    public void BulkInsert_InsertsEveryRow_AcrossSeveralStatements()
    {
        using var context = CreateContext();
        // Two columns per row (Sku, Price) and the chunk limit forces several statements.
        var inserted = context.BulkInsert(NewProducts(2500));

        Assert.AreEqual(2500, inserted);
        Assert.AreEqual(2500, context.Products.Count());
        Assert.AreEqual(2500, context.Products.Count(p => p.Price >= 1));
    }

    [TestMethod]
    public void BulkInsert_KeepsExplicitKeys_AndGeneratesTheMissingOnes()
    {
        using var context = CreateContext();
        var rows = new List<Product>
        {
            new() { Id = 100, Sku = "explicit", Price = 5 },
            new() { Sku = "generated", Price = 6 },
        };

        Assert.AreEqual(2, context.BulkInsert(rows));

        Assert.AreEqual(1, context.Products.Count(p => p.Id == 100 && p.Sku == "explicit"));
        Assert.AreEqual(1, context.Products.Count(p => p.Sku == "generated"));
    }

    [TestMethod]
    public void BulkInsert_OfNothing_ReturnsZero()
    {
        using var context = CreateContext();
        Assert.AreEqual(0, context.BulkInsert(Array.Empty<Product>()));
    }

    [TestMethod]
    public void BulkInsert_WithAFailingRow_InsertsNothing()
    {
        using var context = CreateContext();
        var rows = NewProducts(10);
        rows[7].Price = -1; // violates the check constraint on Price

        try
        {
            context.BulkInsert(rows);
            Assert.Fail("The check constraint should have rejected the batch.");
        }
        catch (Exception)
        {
        }

        Assert.AreEqual(0, context.Products.Count());
    }

    [TestMethod]
    public void BulkInsert_InsideAnAmbientTransaction_IsRolledBackWithIt()
    {
        using var context = CreateContext();
        using var transaction = context.Database.BeginTransaction();

        context.BulkInsert(NewProducts(50));
        Assert.AreEqual(50, context.Products.Count());

        transaction.Rollback();
        Assert.AreEqual(0, context.Products.Count());
    }

    [TestMethod]
    public void BulkUpdate_SetsEachRowToItsOwnValue()
    {
        using var context = CreateContext();
        context.Products.AddRange(NewProducts(1200));
        context.SaveChanges();
        var products = context.Products.AsNoTracking().OrderBy(p => p.Id).ToList();

        foreach (var product in products)
        {
            product.Price += 1000;
        }

        var updated = context.BulkUpdate(products);

        Assert.AreEqual(1200, updated);
        var prices = context.Products.AsNoTracking().OrderBy(p => p.Id).Select(p => p.Price).ToList();
        CollectionAssert.AreEqual(products.Select(p => p.Price).ToList(), prices);
        Assert.AreEqual(1001, prices[0]);
    }

    [TestMethod]
    public void BulkUpdate_LeavesRowsOutsideTheListUntouched()
    {
        using var context = CreateContext();
        context.Products.AddRange(NewProducts(5));
        context.SaveChanges();
        var first = context.Products.AsNoTracking().OrderBy(p => p.Id).First();
        var changed = new Product { Id = first.Id, Sku = first.Sku, Price = 999 };

        Assert.AreEqual(1, context.BulkUpdate(new[] { changed }));

        Assert.AreEqual(999, context.Products.AsNoTracking().Single(p => p.Id == first.Id).Price);
        Assert.AreEqual(4, context.Products.Count(p => p.Price <= 5));
    }

    [TestMethod]
    public void BulkUpdate_MissingKeys_UpdateNothing()
    {
        using var context = CreateContext();
        Assert.AreEqual(0, context.BulkUpdate(new[] { new Product { Id = 42, Sku = "ghost", Price = 1 } }));
        Assert.AreEqual(0, context.Products.Count());
    }

    [TestMethod]
    public void BulkDelete_RemovesOnlyTheListedRows()
    {
        using var context = CreateContext();
        context.Products.AddRange(NewProducts(3000));
        context.SaveChanges();
        var all = context.Products.AsNoTracking().OrderBy(p => p.Id).ToList();
        var toDelete = all.Where((_, index) => index % 2 == 0).ToList();

        var deleted = context.BulkDelete(toDelete);

        Assert.AreEqual(toDelete.Count, deleted);
        Assert.AreEqual(all.Count - toDelete.Count, context.Products.Count());
        var remainingIds = context.Products.AsNoTracking().Select(p => p.Id).ToHashSet();
        Assert.IsFalse(toDelete.Any(p => remainingIds.Contains(p.Id)));
    }

}
