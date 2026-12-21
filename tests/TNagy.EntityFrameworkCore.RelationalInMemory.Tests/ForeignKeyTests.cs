using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class ForeignKeyTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void ForeignKeys_AreEnforcedByDefault()
    {
        using var context = CreateContext();

        Assert.AreEqual(1L, ReadPragma(context, "foreign_keys"));
    }

    [TestMethod]
    public void ForeignKeys_AreEnforced_OnEveryNewConnection()
    {
        using (var first = CreateContext())
        {
            first.Database.OpenConnection();
            first.Database.CloseConnection();
        }

        using var second = CreateContext();
        second.Database.OpenConnection();
        second.Database.CloseConnection();
        second.Database.OpenConnection();

        Assert.AreEqual(1L, ReadPragma(second, "foreign_keys"));
    }

    [TestMethod]
    public void ForeignKeys_AreOff_WhenDisabled()
    {
        using var context = CreateContext(enforceForeignKeys: false);

        Assert.AreEqual(0L, ReadPragma(context, "foreign_keys"));
    }

    [TestMethod]
    public void InsertingDependent_WithMissingPrincipal_Throws()
    {
        using var context = CreateContext();
        context.Orders.Add(new Order { CustomerId = 999 });

        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(SqliteConstraintForeignKey, SqliteExtendedErrorCode(exception));
        StringAssert.Contains(exception.InnerException!.Message, "FOREIGN KEY constraint failed");
    }

    [TestMethod]
    public void UpdatingForeignKey_ToMissingPrincipal_Throws()
    {
        using var context = CreateContext();
        SeedCustomerWithOrder(context);

        var order = context.Orders.Single();
        order.CustomerId = 4242;

        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(SqliteConstraintForeignKey, SqliteExtendedErrorCode(exception));
    }

    [TestMethod]
    public void DeletingPrincipal_WithRestrictedDependents_Throws()
    {
        using var context = CreateContext();
        SeedCustomerWithOrder(context);

        // Raw SQL bypasses EF's change tracker so the database itself enforces RESTRICT.
        var exception = Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() =>
            context.Database.ExecuteSqlRaw("DELETE FROM Customers"));

        // SQLITE_CONSTRAINT (19) is the primary code for a statement-level foreign key failure.
        Assert.AreEqual(19, exception.SqliteErrorCode);
        StringAssert.Contains(exception.Message, "FOREIGN KEY constraint failed");
        Assert.AreEqual(1, context.Orders.Count(), "the failed delete must not remove the dependent");
    }

    [TestMethod]
    public void DeletingAncestor_CascadesToDependents()
    {
        using var context = CreateContext();
        var product = new Product { Sku = "SKU-1", Price = 100 };
        var customer = new Customer { Name = "Bob" };
        var order = new Order { Customer = customer };
        order.Lines.Add(new OrderLine { Product = product, Quantity = 2 });
        order.Lines.Add(new OrderLine { Product = product, Quantity = 1 });
        context.AddRange(product, customer, order);
        context.SaveChanges();

        // OrderLine -> Order is cascade; deleting the order must remove its lines.
        context.Orders.Remove(order);
        context.SaveChanges();

        Assert.AreEqual(0, context.OrderLines.Count());
        Assert.AreEqual(1, context.Products.Count(), "products are not owned by the order");
    }

    [TestMethod]
    public void DeletingOptionalPrincipal_SetsDependentForeignKeyToNull()
    {
        using var context = CreateContext();
        var product = new Product { Sku = "SKU-2", Price = 50 };
        var customer = new Customer { Name = "Carol" };
        var order = new Order { Customer = customer };
        order.Lines.Add(new OrderLine { Product = product, Quantity = 3 });
        context.AddRange(product, customer, order);
        context.SaveChanges();

        context.Products.Remove(product);
        context.SaveChanges();

        var line = context.OrderLines.Single();
        Assert.IsNull(line.ProductId);
        Assert.AreEqual(1, context.OrderLines.Count());
    }

    [TestMethod]
    public void OrphanRows_CanBeInserted_WhenForeignKeysAreDisabled()
    {
        using (var context = CreateContext(enforceForeignKeys: false))
        {
            context.Orders.Add(new Order { CustomerId = 777 });
            context.SaveChanges();
        }

        using var verifier = CreateContext(enforceForeignKeys: false);
        Assert.AreEqual(1, verifier.Orders.Count());
    }

    [TestMethod]
    public void ForeignKeyViolation_RollsBackWholeSaveChanges()
    {
        using var context = CreateContext();
        context.Customers.Add(new Customer { Name = "Dave" });
        context.Orders.Add(new Order { CustomerId = 999 });

        Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        using var verifier = CreateContext();
        Assert.AreEqual(0, verifier.Customers.Count(), "a failed SaveChanges must not leave partial writes");
    }

    [TestMethod]
    public void ForeignKeyMetadata_IsCreatedInSchema()
    {
        using var context = CreateContext();

        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_foreign_key_list('OrderLines')";
        context.Database.OpenConnection();

        Assert.AreEqual(2L, command.ExecuteScalar());
    }

    private static long ReadPragma(TestDbContext context, string pragma)
    {
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();

        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {pragma}";
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
