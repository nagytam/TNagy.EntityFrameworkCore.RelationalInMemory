using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Database column defaults: EF leaves a column out of an INSERT when its value is the CLR default, so the
/// database default must fill it in. A NOT NULL column with a default must not fail when the value is omitted.
/// </summary>
[TestClass]
public class ColumnDefaultTests : RelationalInMemoryTestBase
{
    private sealed class Flagged
    {
        public int Id { get; set; }
        public bool Archived { get; set; }
        public bool Active { get; set; }
        public int Quantity { get; set; }
        public string? Note { get; set; }
    }

    private sealed class DefaultsContext(DbContextOptions<DefaultsContext> options) : DbContext(options)
    {
        public DbSet<Flagged> Flags => Set<Flagged>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Flagged>(entity =>
            {
                entity.HasKey(e => e.Id);
                // The CLR default (false) is the database default: EF omits the column when the value is false.
                entity.Property(e => e.Archived).IsRequired().HasDefaultValue(false);
                // A non-CLR default: when the value is false the column is sent explicitly, and the default is not used.
                entity.Property(e => e.Active).IsRequired().HasDefaultValue(true);
                entity.Property(e => e.Quantity).IsRequired().HasDefaultValueSql("7");
                entity.Property(e => e.Note);
            });
        }
    }

    private DefaultsContext CreateDefaultsContext()
    {
        var options = new DbContextOptionsBuilder<DefaultsContext>().UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var context = new DefaultsContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    [TestMethod]
    public void Insert_WithClrDefaultBoolAndDatabaseDefault_AppliesTheDefault()
    {
        using (var writer = CreateDefaultsContext())
        {
            writer.Flags.Add(new Flagged { Archived = false, Active = true, Quantity = 1 });
            writer.SaveChanges();
        }

        using var reader = CreateDefaultsContext();
        Assert.IsFalse(reader.Flags.Single().Archived);
    }

    [TestMethod]
    public void Insert_OmittedColumnWithDefaultValueSql_TakesTheDefault()
    {
        using (var writer = CreateDefaultsContext())
        {
            // Quantity holds the CLR default (0), so EF leaves it out and the SQL default 7 applies.
            writer.Flags.Add(new Flagged { Active = true, Quantity = 0 });
            writer.SaveChanges();
        }

        using var reader = CreateDefaultsContext();
        Assert.AreEqual(7, reader.Flags.Single().Quantity);
    }

    [TestMethod]
    public void Insert_ExplicitValue_OverridesTheDefault()
    {
        using (var writer = CreateDefaultsContext())
        {
            writer.Flags.Add(new Flagged { Active = true, Quantity = 3 });
            writer.SaveChanges();
        }

        using var reader = CreateDefaultsContext();
        Assert.AreEqual(3, reader.Flags.Single().Quantity, "a value that is sent is stored, not replaced by the default 7");
    }

    [TestMethod]
    public void Insert_ColumnWithoutDefault_StaysNull()
    {
        using (var writer = CreateDefaultsContext())
        {
            writer.Flags.Add(new Flagged { Active = true, Quantity = 1 });
            writer.SaveChanges();
        }

        using var reader = CreateDefaultsContext();
        Assert.IsNull(reader.Flags.Single().Note);
    }

    [TestMethod]
    public void Insert_DefaultValuesStatement_TakesEveryDefault()
    {
        using var context = CreateDefaultsContext();
        context.Database.ExecuteSqlRaw("INSERT INTO \"Flags\" DEFAULT VALUES");

        var flag = context.Flags.Single();
        Assert.IsFalse(flag.Archived);
        Assert.IsTrue(flag.Active);
        Assert.AreEqual(7, flag.Quantity);
        Assert.IsNull(flag.Note);
    }
}
