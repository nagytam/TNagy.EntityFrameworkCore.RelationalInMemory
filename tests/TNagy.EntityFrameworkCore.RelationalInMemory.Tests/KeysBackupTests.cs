using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class KeysBackupTests : KeysTestBase
{
    private string _file = string.Empty;

    [TestInitialize]
    public void InitializeFile() => _file = Path.Combine(Path.GetTempPath(), $"rim-keys-{Guid.NewGuid():N}.xml");

    [TestCleanup]
    public void DeleteFile()
    {
        if (File.Exists(_file))
        {
            File.Delete(_file);
        }
    }

    [TestMethod]
    public void Backup_KeepsFilteredUniqueIndex_AndItsEnforcementAfterRestore()
    {
        using (var source = CreateKeysContext())
        {
            source.Employees.Add(new Employee { Email = "a@example.com", IsActive = true });
            source.SaveChanges();
            source.Database.BackupToXml(_file);
        }

        var targetName = $"{DatabaseName}-restored";
        try
        {
            using var target = CreateKeysContext(targetName);
            target.Database.RestoreFromXml(_file);

            var filtered = PragmaRows(target, "index_list", "Employees")
                .Where(r => (string)r["name"]! == "IX_Employees_Email" && (long)r["partial"]! == 1)
                .Select(r => (string)r["name"]!)
                .ToList();
            CollectionAssert.AreEqual(new[] { "IX_Employees_Email" }, filtered);

            target.Employees.Add(new Employee { Email = "a@example.com", IsActive = true });
            var exception = Assert.ThrowsExactly<DbUpdateException>(() => target.SaveChanges());

            Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, ErrorCodeOf(exception));
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    [TestMethod]
    public void Backup_KeepsCompositeForeignKeys_AndRejectsOrphansAfterRestore()
    {
        using (var source = CreateKeysContext())
        {
            source.Shelves.Add(new Shelf { WarehouseCode = "A", ShelfNumber = 1 });
            source.SaveChanges();
            source.Bins.Add(new Bin { ShelfWarehouseCode = "A", ShelfNumber = 1, Label = "top" });
            source.SaveChanges();
            source.Database.BackupToXml(_file);
        }

        var targetName = $"{DatabaseName}-restored";
        try
        {
            using var target = CreateKeysContext(targetName);
            target.Database.RestoreFromXml(_file);

            Assert.AreEqual(1, target.Bins.Count());

            target.Bins.Add(new Bin { ShelfWarehouseCode = "Z", ShelfNumber = 9, Label = "orphan" });
            var exception = Assert.ThrowsExactly<DbUpdateException>(() => target.SaveChanges());

            Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, ErrorCodeOf(exception));
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    [TestMethod]
    public void Restore_KeepsAutoincrementCounter_SoDeletedIdsAreNotReused()
    {
        // The highest id (3) was deleted before the backup. The restored counter must still be past it.
        using (var source = CreateKeysContext())
        {
            source.Employees.AddRange(
                new Employee { Email = "1@example.com", IsActive = true },
                new Employee { Email = "2@example.com", IsActive = true },
                new Employee { Email = "3@example.com", IsActive = true });
            source.SaveChanges();

            source.Employees.Remove(source.Employees.Single(e => e.Email == "3@example.com"));
            source.SaveChanges();
            source.Database.BackupToXml(_file);
        }

        var targetName = $"{DatabaseName}-restored";
        try
        {
            using var target = CreateKeysContext(targetName);
            target.Database.RestoreFromXml(_file);

            var next = new Employee { Email = "4@example.com", IsActive = true };
            target.Employees.Add(next);
            target.SaveChanges();

            Assert.IsGreaterThan(3, next.Id);
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }
}
