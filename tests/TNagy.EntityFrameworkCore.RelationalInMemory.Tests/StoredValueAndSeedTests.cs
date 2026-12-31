using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Binary values are stored as copies, and HasData rows are inserted when the tables are created.</summary>
[TestClass]
public class StoredValueAndSeedTests : RelationalInMemoryTestBase
{
    public sealed class Blob
    {
        public int Id { get; set; }
        public byte[] Data { get; set; } = [];
    }

    public sealed class Region
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class BlobContext(DbContextOptions<BlobContext> options) : DbContext(options)
    {
        public DbSet<Blob> Blobs => Set<Blob>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Blob>(e => e.HasKey(b => b.Id));
    }

    private sealed class SeededContext(DbContextOptions<SeededContext> options) : DbContext(options)
    {
        public DbSet<Region> Regions => Set<Region>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Region>(e =>
            {
                e.HasKey(r => r.Id);
                e.HasData(new Region { Id = 1, Name = "North" }, new Region { Id = 2, Name = "South" });
            });
    }

    private DbContextOptions<T> Options<T>(string name) where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseRelationalInMemory(name).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;

    [TestMethod]
    public void CallerChangingItsArrayAfterSave_DoesNotChangeTheStoredValue()
    {
        using var context = new BlobContext(Options<BlobContext>(DatabaseName));
        context.Database.EnsureCreated();
        var data = new byte[] { 1, 2, 3 };
        context.Blobs.Add(new Blob { Id = 1, Data = data });
        context.SaveChanges();

        data[0] = 99;
        context.ChangeTracker.Clear();

        Assert.AreEqual(1, context.Blobs.Single().Data[0]);
    }

    [TestMethod]
    public void HasData_IsInsertedByEnsureCreated()
    {
        using var context = new SeededContext(Options<SeededContext>(DatabaseName));

        context.Database.EnsureCreated();

        CollectionAssert.AreEqual(new[] { "North", "South" }, context.Regions.OrderBy(r => r.Id).Select(r => r.Name).ToArray());
    }

    [TestMethod]
    public void HasData_IsNotInsertedAgainByASecondEnsureCreated()
    {
        using var context = new SeededContext(Options<SeededContext>(DatabaseName));
        context.Database.EnsureCreated();

        context.Database.EnsureCreated();

        Assert.AreEqual(2, context.Regions.Count());
    }
}
