using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class UniqueConstraintTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void DuplicateUniqueKey_Throws()
    {
        using var context = CreateContext();
        context.Products.Add(new Product { Sku = "ABC", Price = 1 });
        context.SaveChanges();

        context.Products.Add(new Product { Sku = "ABC", Price = 2 });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void DuplicateUniqueKey_IsDetected_AcrossContexts()
    {
        using (var first = CreateContext())
        {
            first.Products.Add(new Product { Sku = "XYZ", Price = 1 });
            first.SaveChanges();
        }

        using var second = CreateContext();
        second.Products.Add(new Product { Sku = "XYZ", Price = 5 });

        Assert.ThrowsExactly<DbUpdateException>(() => second.SaveChanges());
    }

    [TestMethod]
    public void UpdatingUniqueKey_ToExistingValue_Throws()
    {
        using var context = CreateContext();
        context.Products.AddRange(new Product { Sku = "A" }, new Product { Sku = "B" });
        context.SaveChanges();

        context.Products.Single(p => p.Sku == "B").Sku = "A";
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void UpdatingRow_KeepingSameUniqueValue_Succeeds()
    {
        using var context = CreateContext();
        context.Products.Add(new Product { Sku = "KEEP", Price = 1 });
        context.SaveChanges();

        var product = context.Products.Single();
        product.Price = 99;
        context.SaveChanges();

        Assert.AreEqual(99, context.Products.Single().Price);
    }

    [TestMethod]
    public void DeletedUniqueKey_CanBeReused()
    {
        using var context = CreateContext();
        context.Products.Add(new Product { Sku = "REUSE" });
        context.SaveChanges();

        context.Products.Remove(context.Products.Single());
        context.SaveChanges();

        context.Products.Add(new Product { Sku = "REUSE" });
        context.SaveChanges();

        Assert.AreEqual(1, context.Products.Count());
    }
}

[TestClass]
public class NotNullConstraintTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void NullValue_InRequiredColumn_IsRejectedByTheDatabase()
    {
        using var context = CreateContext();

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("INSERT INTO Customers (Name) VALUES (NULL)"));

        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, exception.Code);
    }

    [TestMethod]
    public void RequiredProperty_SetToNull_FailsSaveChanges()
    {
        using var context = CreateContext();
        context.Customers.Add(new Customer { Name = null! });

        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());
    }

    [TestMethod]
    public void ValidRow_IsAccepted()
    {
        using var context = CreateContext();
        context.Customers.Add(new Customer { Name = "Eve" });
        context.SaveChanges();

        Assert.AreEqual("Eve", context.Customers.Single().Name);
    }
}

[TestClass]
public class CheckConstraintTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void NegativePrice_ViolatesCheckConstraint()
    {
        using var context = CreateContext();
        context.Products.Add(new Product { Sku = "NEG", Price = -1 });

        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void UpdatingPrice_ToNegative_ViolatesCheckConstraint()
    {
        using var context = CreateContext();
        context.Products.Add(new Product { Sku = "UPD", Price = 10 });
        context.SaveChanges();

        context.Products.Single().Price = -5;
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void ZeroPrice_IsAccepted()
    {
        using var context = CreateContext();
        context.Products.Add(new Product { Sku = "ZERO", Price = 0 });
        context.SaveChanges();

        Assert.AreEqual(1, context.Products.Count());
    }
}
