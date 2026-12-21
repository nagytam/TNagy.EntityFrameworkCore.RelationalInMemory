using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class AdvancedForeignKeyTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void OrphanRows_CreatedWithEnforcementOff_AreReportedBy_ForeignKeyCheck()
    {
        using (var context = CreateContext(enforceForeignKeys: false))
        {
            context.Orders.Add(new Order { CustomerId = 31337 });
            context.SaveChanges();
        }

        using var verifier = CreateContext(enforceForeignKeys: false);
        var violations = ForeignKeyCheck(verifier);

        Assert.AreEqual(1, violations.Count);
        Assert.AreEqual("Orders", violations[0].Table);
    }

    [TestMethod]
    public void ForeignKeyCheck_ReportsNothing_WhenDataIsConsistent()
    {
        using var context = CreateContext();
        SeedCustomerWithOrder(context);

        Assert.AreEqual(0, ForeignKeyCheck(context).Count);
    }

    [TestMethod]
    public void EnablingEnforcement_DoesNotRetroactivelyRejectExistingOrphans_ButRejectsNewOnes()
    {
        using (var context = CreateContext(enforceForeignKeys: false))
        {
            context.Orders.Add(new Order { CustomerId = 500 });
            context.SaveChanges();
        }

        using var enforced = CreateContext(enforceForeignKeys: true);
        Assert.AreEqual(1, enforced.Orders.Count(), "existing orphan rows are kept");

        enforced.Orders.Add(new Order { CustomerId = 501 });
        Assert.ThrowsExactly<DbUpdateException>(() => enforced.SaveChanges());
    }

    [TestMethod]
    public void ForeignKeyCheck_FindsOrphans_InsertedBypassingEf()
    {
        using var context = CreateContext();
        SeedCustomerWithOrder(context);

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("INSERT INTO OrderLines (OrderId, Quantity) VALUES (777, 1)"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, exception.Code);
        Assert.AreEqual(0, context.OrderLines.Count());
    }

    [TestMethod]
    public void ReassigningForeignKey_ToAnotherExistingPrincipal_Succeeds()
    {
        using var context = CreateContext();
        context.Customers.AddRange(new Customer { Name = "A" }, new Customer { Name = "B" });
        context.SaveChanges();
        var a = context.Customers.Single(c => c.Name == "A");
        var b = context.Customers.Single(c => c.Name == "B");
        context.Orders.Add(new Order { CustomerId = a.Id });
        context.SaveChanges();

        context.Orders.Single().CustomerId = b.Id;
        context.SaveChanges();

        Assert.AreEqual(b.Id, context.Orders.Single().CustomerId);
    }

    [TestMethod]
    public void ReassigningForeignKey_ToMissingPrincipal_ViaRawSql_IsRejected()
    {
        using var context = CreateContext();
        SeedCustomerWithOrder(context);

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("UPDATE Orders SET CustomerId = 88888"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, exception.Code);
        Assert.AreNotEqual(88888, context.Orders.Single().CustomerId, "the rejected update must not be applied");
    }

    [TestMethod]
    public void RequiredForeignKey_SetToNull_ViaRawSql_IsRejectedAsNotNull()
    {
        using var context = CreateContext();
        SeedCustomerWithOrder(context);

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("UPDATE Orders SET CustomerId = NULL"));

        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, exception.Code);
    }

    [TestMethod]
    public void OptionalForeignKey_SetToNull_IsAccepted()
    {
        using var context = CreateContext();
        var product = new Product { Sku = "OPT", Price = 1 };
        var customer = new Customer { Name = "opt" };
        var order = new Order { Customer = customer };
        order.Lines.Add(new OrderLine { Product = product, Quantity = 1 });
        context.AddRange(product, customer, order);
        context.SaveChanges();

        context.OrderLines.Single().ProductId = null;
        context.SaveChanges();

        Assert.IsNull(context.OrderLines.Single().ProductId);
    }

    [TestMethod]
    public void RemovingDependentsAndPrincipal_InOneTransaction_Succeeds_AndRollsBackAsAUnit()
    {
        using (var seed = CreateContext())
        {
            SeedCustomerWithOrder(seed, "unit");
        }

        using (var context = CreateContext())
        using (var tx = context.Database.BeginTransaction())
        {
            // Dependents first, then principal: valid order of operations.
            context.Orders.RemoveRange(context.Orders.ToList());
            context.SaveChanges();
            context.Customers.RemoveRange(context.Customers.ToList());
            context.SaveChanges();

            Assert.AreEqual(0, context.Customers.Count());
            tx.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(1, verifier.Customers.Count());
        Assert.AreEqual(1, verifier.Orders.Count());
    }

    [TestMethod]
    public void DeletingPrincipal_BeforeDependents_InsideTransaction_IsRejected()
    {
        using var context = CreateContext();
        SeedCustomerWithOrder(context);

        using var tx = context.Database.BeginTransaction();
        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() =>
            context.Database.ExecuteSqlRaw("DELETE FROM Customers"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, exception.Code);
        tx.Rollback();
        Assert.AreEqual(1, context.Customers.Count());
    }

    [TestMethod]
    public void Cascade_ThroughTwoLevels_IsRolledBack_WithTransaction()
    {
        using (var seed = CreateContext())
        {
            var product = new Product { Sku = "CASC", Price = 1 };
            var customer = new Customer { Name = "chain" };
            var order = new Order { Customer = customer };
            order.Lines.Add(new OrderLine { Product = product, Quantity = 1 });
            order.Lines.Add(new OrderLine { Product = product, Quantity = 2 });
            seed.AddRange(product, customer, order);
            seed.SaveChanges();
        }

        using (var context = CreateContext())
        using (var tx = context.Database.BeginTransaction())
        {
            context.Orders.Remove(context.Orders.Single());
            context.SaveChanges();
            Assert.AreEqual(0, context.OrderLines.Count());
            tx.Rollback();
        }

        using var verifier = CreateContext();
        Assert.AreEqual(2, verifier.OrderLines.Count());
    }

    [TestMethod]
    public void ForeignKeyEnforcement_SurvivesReopenedConnections_AfterTransaction()
    {
        using var context = CreateContext();
        using (var tx = context.Database.BeginTransaction())
        {
            context.Customers.Add(new Customer { Name = "reopen" });
            context.SaveChanges();
            tx.Commit();
        }

        context.Database.CloseConnection();
        context.Database.OpenConnection();

        Assert.AreEqual(1L, ScalarPragma(context, "foreign_keys"));
        Assert.ThrowsExactly<DbUpdateException>(() =>
        {
            context.Orders.Add(new Order { CustomerId = 6060 });
            context.SaveChanges();
        });
    }

    [TestMethod]
    public void ForeignKeyPragma_CannotBeDisabledInsideTransaction()
    {
        using var context = CreateContext();
        using var tx = context.Database.BeginTransaction();

        // PRAGMA foreign_keys is a no-op inside a transaction, so enforcement stays on.
        context.Database.ExecuteSqlRaw("PRAGMA foreign_keys = OFF");

        Assert.AreEqual(1L, ScalarPragma(context, "foreign_keys"));
        tx.Rollback();
    }

    [TestMethod]
    public void DeferredCheck_ViaForeignKeyCheckPragma_ReportsAllViolationsAtOnce()
    {
        using (var context = CreateContext(enforceForeignKeys: false))
        {
            context.Orders.AddRange(new Order { CustomerId = 1 }, new Order { CustomerId = 2 }, new Order { CustomerId = 3 });
            context.SaveChanges();
        }

        using var verifier = CreateContext(enforceForeignKeys: false);
        Assert.AreEqual(3, ForeignKeyCheck(verifier).Count);
    }

    private static List<(string Table, long RowId, string Parent)> ForeignKeyCheck(DbContext context)
    {
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();

        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_key_check";

        var result = new List<(string, long, string)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        }

        return result;
    }

    private static long ScalarPragma(DbContext context, string pragma)
    {
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {pragma}";
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
