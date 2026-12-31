using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// <c>int[]</c>, <c>long[]</c>, <c>short[]</c> and <c>double[]</c> properties are stored as PostgreSQL array literals.
/// They must write, read back by value, and be filtered with <c>Contains</c> (dotnet/efcore#35619, #11926).
/// </summary>
[TestClass]
public class PrimitiveArrayTests : RelationalInMemoryTestBase
{
    private sealed class Sample
    {
        public int Id { get; set; }
        public int[] Ints { get; set; } = [];
        public long[] Longs { get; set; } = [];
        public short[] Shorts { get; set; } = [];
        public double[] Doubles { get; set; } = [];
    }

    private sealed class SampleContext(DbContextOptions<SampleContext> options) : DbContext(options)
    {
        public DbSet<Sample> Samples => Set<Sample>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Sample>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Ints).IsRequired();
                entity.Property(e => e.Longs).IsRequired();
                entity.Property(e => e.Shorts).IsRequired();
                entity.Property(e => e.Doubles).IsRequired();
            });
        }
    }

    private sealed class OptionalSample
    {
        public int Id { get; set; }
        public int[]? Ints { get; set; }
    }

    private sealed class OptionalSampleContext(DbContextOptions<OptionalSampleContext> options) : DbContext(options)
    {
        public DbSet<OptionalSample> Samples => Set<OptionalSample>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<OptionalSample>(entity => entity.HasKey(e => e.Id));
    }

    private OptionalSampleContext CreateOptionalContext()
    {
        var options = new DbContextOptionsBuilder<OptionalSampleContext>()
            .UseRelationalInMemory(DatabaseName, compatibility: RelationalInMemoryCompatibility.PostgreSql)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        var context = new OptionalSampleContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    private SampleContext CreateContext(RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql)
    {
        var options = new DbContextOptionsBuilder<SampleContext>()
            .UseRelationalInMemory(DatabaseName, compatibility: compatibility)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        var context = new SampleContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    private static Sample[] Rows() =>
    [
        new() { Id = 1, Ints = [1, 2, 3], Longs = [long.MaxValue, -5], Shorts = [7], Doubles = [0.1, -2.5e10] },
        new() { Id = 2, Ints = [], Longs = [], Shorts = [], Doubles = [] },
        new() { Id = 3, Ints = [int.MinValue, 10], Longs = [0], Shorts = [short.MinValue], Doubles = [double.Epsilon] },
    ];

    [TestMethod]
    public void PrimitiveArray_NullableColumn_RoundTripsAndFilters()
    {
        using (var writer = CreateOptionalContext())
        {
            writer.Samples.Add(new OptionalSample { Id = 1, Ints = [4, 5] });
            writer.Samples.Add(new OptionalSample { Id = 2, Ints = null });
            writer.SaveChanges();
        }

        using var reader = CreateOptionalContext();
        var loaded = reader.Samples.OrderBy(s => s.Id).ToList();
        CollectionAssert.AreEqual(new[] { 4, 5 }, loaded[0].Ints);
        Assert.IsNull(loaded[1].Ints);
        Assert.AreEqual(1, reader.Samples.Count(s => s.Ints!.Contains(5)));
    }

    [TestMethod]
    public void PrimitiveArrays_RoundTrip_ThroughSaveAndQuery()
    {
        using (var writer = CreateContext())
        {
            writer.Samples.AddRange(Rows());
            writer.SaveChanges();
        }

        using var reader = CreateContext();
        var loaded = reader.Samples.OrderBy(s => s.Id).ToList();

        Assert.AreEqual(3, loaded.Count);
        for (var i = 0; i < loaded.Count; i++)
        {
            CollectionAssert.AreEqual(Rows()[i].Ints, loaded[i].Ints, $"Ints row {i + 1}");
            CollectionAssert.AreEqual(Rows()[i].Longs, loaded[i].Longs, $"Longs row {i + 1}");
            CollectionAssert.AreEqual(Rows()[i].Shorts, loaded[i].Shorts, $"Shorts row {i + 1}");
            CollectionAssert.AreEqual(Rows()[i].Doubles, loaded[i].Doubles, $"Doubles row {i + 1}");
        }
    }

    [TestMethod]
    public void PrimitiveArray_ContainsOnColumn_FiltersRows()
    {
        using (var writer = CreateContext())
        {
            writer.Samples.AddRange(Rows());
            writer.SaveChanges();
        }

        using var reader = CreateContext();
        var withTen = reader.Samples.Where(s => s.Ints.Contains(10)).Select(s => s.Id).ToList();
        Assert.AreEqual(1, withTen.Count);
        Assert.AreEqual(3, withTen[0]);

        var withNine = reader.Samples.Count(s => s.Ints.Contains(9));
        Assert.AreEqual(0, withNine);
    }

    [TestMethod]
    public void PrimitiveArray_LocalAnyWithColumnContains_Translates()
    {
        using (var writer = CreateContext())
        {
            writer.Samples.AddRange(Rows());
            writer.SaveChanges();
        }

        // The shape of dotnet/efcore#35619: array1.Any(i => array2.Contains(i)), with array2 the column.
        using var reader = CreateContext();
        var wanted = new[] { 2, 99 };
        var ids = reader.Samples.Where(s => wanted.Any(w => s.Ints.Contains(w))).Select(s => s.Id).ToList();

        CollectionAssert.AreEqual(new[] { 1 }, ids);
    }

    [TestMethod]
    public void PrimitiveArray_Doubles_ContainsCompareByValue()
    {
        using (var writer = CreateContext())
        {
            writer.Samples.AddRange(Rows());
            writer.SaveChanges();
        }

        using var reader = CreateContext();
        Assert.AreEqual(1, reader.Samples.Count(s => s.Doubles.Contains(0.1)));
        Assert.AreEqual(0, reader.Samples.Count(s => s.Doubles.Contains(0.2)));
    }

    [TestMethod]
    public void PrimitiveArray_RoundTrips_InOtherDialects()
    {
        // Only PostgreSQL has an array type; the other dialects keep the same literal in a text column.
        using (var writer = CreateContext(RelationalInMemoryCompatibility.SqlServer))
        {
            writer.Samples.AddRange(Rows());
            writer.SaveChanges();
        }

        using var reader = CreateContext(RelationalInMemoryCompatibility.SqlServer);
        var loaded = reader.Samples.OrderBy(s => s.Id).ToList();
        CollectionAssert.AreEqual(Rows()[0].Ints, loaded[0].Ints);
        CollectionAssert.AreEqual(Rows()[2].Longs, loaded[2].Longs);
    }
}
