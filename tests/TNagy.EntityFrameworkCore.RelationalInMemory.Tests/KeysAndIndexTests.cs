using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Shared helpers for tests that use the keys model (<see cref="KeysDbContext"/>).</summary>
public abstract class KeysTestBase : RelationalInMemoryTestBase
{
    protected KeysDbContext CreateKeysContext(string? databaseName = null)
    {
        var options = new DbContextOptionsBuilder<KeysDbContext>()
            .UseRelationalInMemory(databaseName ?? DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        var context = new KeysDbContext(options);
        context.Database.EnsureCreated();
        return context;
    }
}

[TestClass]
public class PrimaryKeyTests : KeysTestBase
{
    [TestMethod]
    public void CompositePrimaryKey_IsDeclaredOnBothColumns()
    {
        using var context = CreateKeysContext();

        var rows = PragmaRows(context, "table_info", "Shelves")
            .Where(r => (long)r["pk"]! > 0)
            .OrderBy(r => (long)r["pk"]!)
            .Select(r => (string)r["name"]!)
            .ToList();

        CollectionAssert.AreEqual(new[] { "WarehouseCode", "ShelfNumber" }, rows);
    }

    [TestMethod]
    public void CompositePrimaryKey_RejectsDuplicateAcrossContexts()
    {
        using (var first = CreateKeysContext())
        {
            first.Shelves.Add(new Shelf { WarehouseCode = "A", ShelfNumber = 1 });
            first.SaveChanges();
        }

        using var second = CreateKeysContext();
        second.Shelves.Add(new Shelf { WarehouseCode = "A", ShelfNumber = 1 });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => second.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void CompositePrimaryKey_AllowsSameFirstColumn_WithDifferentSecond()
    {
        using var context = CreateKeysContext();
        context.Shelves.AddRange(
            new Shelf { WarehouseCode = "A", ShelfNumber = 1 },
            new Shelf { WarehouseCode = "A", ShelfNumber = 2 });

        context.SaveChanges();

        Assert.AreEqual(2, context.Shelves.Count());
    }

    [TestMethod]
    public void StringPrimaryKey_RejectsDuplicate()
    {
        using (var seed = CreateKeysContext())
        {
            seed.Regions.Add(new Region { Code = "EU", Name = "Europe" });
            seed.SaveChanges();
        }

        // A separate context, so the identity map does not reject the key before the engine sees it.
        using var context = CreateKeysContext();
        context.Regions.Add(new Region { Code = "EU", Name = "Europe again" });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void IntegerPrimaryKey_IsGenerated_AndNotReusedAfterDelete()
    {
        // EF maps an integer key to INTEGER PRIMARY KEY AUTOINCREMENT, so a deleted id is never handed out again.
        long deletedId;
        using (var context = CreateKeysContext())
        {
            var first = new Employee { Email = "a@example.com", IsActive = true };
            var second = new Employee { Email = "b@example.com", IsActive = true };
            context.Employees.AddRange(first, second);
            context.SaveChanges();

            deletedId = second.Id;
            context.Employees.Remove(second);
            context.SaveChanges();
        }

        using var next = CreateKeysContext();
        var third = new Employee { Email = "c@example.com", IsActive = true };
        next.Employees.Add(third);
        next.SaveChanges();

        Assert.IsGreaterThan(deletedId, third.Id);
    }

    [TestMethod]
    public void IntegerPrimaryKey_IsDeclaredAsAutoincrement()
    {
        using var context = CreateKeysContext();

        // Ids are not reused after the newest row is deleted: the counter outlives the row, as AUTOINCREMENT does.
        context.Employees.Add(new Employee { Email = "a@example.com", IsActive = true });
        context.SaveChanges();
        var first = context.Employees.Single().Id;
        context.Employees.Remove(context.Employees.Single());
        context.SaveChanges();

        context.Employees.Add(new Employee { Email = "b@example.com", IsActive = true });
        context.SaveChanges();

        Assert.IsGreaterThan(first, context.Employees.Single().Id);
    }

    [TestMethod]
    public void RawInsert_WithDuplicateIntegerKey_IsRejected()
    {
        using var context = CreateKeysContext();
        context.Employees.Add(new Employee { Email = "x@example.com", IsActive = true });
        context.SaveChanges();
        var id = context.Employees.Single().Id;

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() => context.Database.ExecuteSqlRaw(
            "INSERT INTO Employees (Id, Email, IsActive) VALUES ({0}, 'y@example.com', 1)", id));

        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, exception.Code);
    }

    [TestMethod]
    public void RawUpdate_OfCompositeKey_ToExistingKey_IsRejected()
    {
        using var context = CreateKeysContext();
        context.Shelves.AddRange(
            new Shelf { WarehouseCode = "A", ShelfNumber = 1 },
            new Shelf { WarehouseCode = "A", ShelfNumber = 2 });
        context.SaveChanges();

        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() => context.Database.ExecuteSqlRaw(
            "UPDATE Shelves SET ShelfNumber = 1 WHERE ShelfNumber = 2"));

        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, exception.Code);
    }
}

[TestClass]
public class IndexTests : KeysTestBase
{
    [TestMethod]
    public void NonUniqueIndex_IsCreatedInSchema()
    {
        using var context = CreateKeysContext();

        var rows = PragmaRows(context, "index_list", "Tickets")
            .Where(r => (string)r["name"]! == "IX_Tickets_Status" && (long)r["unique"]! == 0)
            .Select(r => (string)r["name"]!)
            .ToList();

        CollectionAssert.AreEqual(new[] { "IX_Tickets_Status" }, rows);
    }

    [TestMethod]
    public void NonUniqueIndex_AllowsDuplicateValues()
    {
        using var context = CreateKeysContext();
        context.Regions.Add(new Region { Code = "EU", Name = "Europe" });
        context.SaveChanges();

        context.Tickets.AddRange(
            new Ticket { Status = "open", RegionName = "Europe" },
            new Ticket { Status = "open", RegionName = "Europe" });

        context.SaveChanges();

        Assert.AreEqual(2, context.Tickets.Count(t => t.Status == "open"));
    }

    [TestMethod]
    public void CompositeUniqueIndex_RejectsDuplicateTuple_ButAllowsPartialMatch()
    {
        using var context = CreateKeysContext();
        context.Shelves.AddRange(
            new Shelf { WarehouseCode = "A", ShelfNumber = 1 },
            new Shelf { WarehouseCode = "A", ShelfNumber = 2 });
        context.SaveChanges();
        context.Bins.Add(new Bin { ShelfWarehouseCode = "A", ShelfNumber = 1, Label = "top" });
        context.SaveChanges();

        // Same label on another shelf is a different tuple, so it is accepted.
        context.Bins.Add(new Bin { ShelfWarehouseCode = "A", ShelfNumber = 2, Label = "top" });
        context.SaveChanges();

        // Same shelf and label repeats the full tuple, so it is rejected.
        context.Bins.Add(new Bin { ShelfWarehouseCode = "A", ShelfNumber = 1, Label = "top" });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void FilteredIndex_IsPartialInSchema()
    {
        using var context = CreateKeysContext();

        var rows = PragmaRows(context, "index_list", "Employees")
            .Where(r => (string)r["name"]! == "IX_Employees_Email" && (long)r["partial"]! == 1)
            .Select(r => (string)r["name"]!)
            .ToList();

        CollectionAssert.AreEqual(new[] { "IX_Employees_Email" }, rows);
    }

    [TestMethod]
    public void FilteredUniqueIndex_AllowsDuplicates_WhileRowsAreInactive()
    {
        using var context = CreateKeysContext();
        context.Employees.AddRange(
            new Employee { Email = "dup@example.com", IsActive = false },
            new Employee { Email = "dup@example.com", IsActive = false });

        context.SaveChanges();

        Assert.AreEqual(2, context.Employees.Count(e => e.Email == "dup@example.com"));
    }

    [TestMethod]
    public void FilteredUniqueIndex_RejectsDuplicateActiveRows()
    {
        using var context = CreateKeysContext();
        context.Employees.Add(new Employee { Email = "dup@example.com", IsActive = true });
        context.SaveChanges();

        context.Employees.Add(new Employee { Email = "dup@example.com", IsActive = true });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void FilteredUniqueIndex_IsEnforcedWhenAnInactiveRowIsActivated()
    {
        using var context = CreateKeysContext();
        context.Employees.AddRange(
            new Employee { Email = "dup@example.com", IsActive = true },
            new Employee { Email = "dup@example.com", IsActive = false });
        context.SaveChanges();

        context.Employees.Single(e => !e.IsActive).IsActive = true;
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ErrorCodeOf(exception));
    }
}

[TestClass]
public class ForeignKeyShapeTests : KeysTestBase
{
    [TestMethod]
    public void CompositeForeignKey_RejectsMissingPrincipal()
    {
        using var context = CreateKeysContext();

        context.Bins.Add(new Bin { ShelfWarehouseCode = "A", ShelfNumber = 99, Label = "orphan" });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void CompositeForeignKey_RejectsPairThatDoesNotExist_EvenWhenEachColumnDoes()
    {
        using var context = CreateKeysContext();
        context.Shelves.AddRange(
            new Shelf { WarehouseCode = "A", ShelfNumber = 1 },
            new Shelf { WarehouseCode = "B", ShelfNumber = 2 });
        context.SaveChanges();

        // "A" exists and "2" exists, but the pair (A, 2) does not.
        context.Bins.Add(new Bin { ShelfWarehouseCode = "A", ShelfNumber = 2, Label = "mismatch" });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void CompositeForeignKey_CascadeDelete_RemovesDependents()
    {
        using (var seed = CreateKeysContext())
        {
            seed.Shelves.Add(new Shelf { WarehouseCode = "A", ShelfNumber = 1 });
            seed.SaveChanges();
            seed.Bins.AddRange(
                new Bin { ShelfWarehouseCode = "A", ShelfNumber = 1, Label = "one" },
                new Bin { ShelfWarehouseCode = "A", ShelfNumber = 1, Label = "two" });
            seed.SaveChanges();
        }

        using (var context = CreateKeysContext())
        {
            context.Shelves.Remove(context.Shelves.Single());
            context.SaveChanges();
        }

        using var verifier = CreateKeysContext();
        Assert.AreEqual(0, verifier.Bins.Count());
    }

    [TestMethod]
    public void ForeignKeyToAlternateKey_AcceptsKnownName()
    {
        using var context = CreateKeysContext();
        context.Regions.Add(new Region { Code = "EU", Name = "Europe" });
        context.SaveChanges();

        context.Tickets.Add(new Ticket { Status = "open", RegionName = "Europe" });
        context.SaveChanges();

        Assert.AreEqual(1, context.Tickets.Count());
    }

    [TestMethod]
    public void ForeignKeyToAlternateKey_RejectsUnknownName()
    {
        using var context = CreateKeysContext();
        context.Tickets.Add(new Ticket { Status = "open", RegionName = "Mars" });

        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void ForeignKeyToAlternateKey_RejectsRenamingReferencedName()
    {
        using (var seed = CreateKeysContext())
        {
            seed.Regions.Add(new Region { Code = "EU", Name = "Europe" });
            seed.SaveChanges();
            seed.Tickets.Add(new Ticket { Status = "open", RegionName = "Europe" });
            seed.SaveChanges();
        }

        // EF refuses to change a key property in its tracker, so the rule is checked at the database with raw SQL.
        using var context = CreateKeysContext();
        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() => context.Database.ExecuteSqlRaw(
            "UPDATE Regions SET Name = 'European Union' WHERE Code = 'EU'"));

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, exception.Code);
    }

    [TestMethod]
    public void AlternateKey_IsUnique()
    {
        using (var seed = CreateKeysContext())
        {
            seed.Regions.Add(new Region { Code = "EU", Name = "Europe" });
            seed.SaveChanges();
        }

        using var context = CreateKeysContext();
        context.Regions.Add(new Region { Code = "EU2", Name = "Europe" });
        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void SelfReferencingForeignKey_RejectsMissingManager()
    {
        using var context = CreateKeysContext();
        context.Employees.Add(new Employee { Email = "e@example.com", IsActive = true, ManagerId = 999 });

        var exception = Assert.ThrowsExactly<DbUpdateException>(() => context.SaveChanges());

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(exception));
    }

    [TestMethod]
    public void SelfReferencingForeignKey_DeletingManager_SetsReportsToNull()
    {
        int reportId;
        using (var seed = CreateKeysContext())
        {
            var manager = new Employee { Email = "boss@example.com", IsActive = true };
            seed.Employees.Add(manager);
            seed.SaveChanges();

            var report = new Employee { Email = "report@example.com", IsActive = true, ManagerId = manager.Id };
            seed.Employees.Add(report);
            seed.SaveChanges();
            reportId = report.Id;

            seed.Employees.Remove(manager);
            seed.SaveChanges();
        }

        using var verifier = CreateKeysContext();
        Assert.IsNull(verifier.Employees.Single(e => e.Id == reportId).ManagerId);
    }

    [TestMethod]
    public void ForeignKeyMetadata_DescribesCompositeAndAlternateKeyTargets()
    {
        using var context = CreateKeysContext();

        var binsFk = PragmaRows(context, "foreign_key_list", "Bins")
            .Select(r => (string)r["from"]!)
            .OrderBy(column => column, StringComparer.Ordinal)
            .ToList();
        var ticketsFk = PragmaRows(context, "foreign_key_list", "Tickets")
            .Select(r => (string)r["to"]!)
            .ToList();

        CollectionAssert.AreEqual(new[] { "ShelfNumber", "ShelfWarehouseCode" }, binsFk);
        CollectionAssert.AreEqual(new[] { "Name" }, ticketsFk);
    }
}
