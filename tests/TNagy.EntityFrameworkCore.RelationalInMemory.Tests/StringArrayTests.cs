using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// A <c>string[]</c> property is stored as a PostgreSQL text array and must read back as the same array. Values
/// with commas, quotes, backslashes, empty strings and null elements must survive the round trip.
/// </summary>
[TestClass]
public class StringArrayTests : RelationalInMemoryTestBase
{
    private sealed class Product
    {
        public int Id { get; set; }
        public string[] Codes { get; set; } = [];
    }

    private sealed class ProductContext(DbContextOptions<ProductContext> options) : DbContext(options)
    {
        public DbSet<Product> Products => Set<Product>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Product>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Codes).IsRequired();
            });
        }
    }

    private ProductContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ProductContext>()
            .UseRelationalInMemory(DatabaseName, compatibility: RelationalInMemoryCompatibility.PostgreSql)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        var context = new ProductContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    [TestMethod]
    public void StringArray_RoundTrips_ThroughSaveAndQuery()
    {
        string[][] values =
        [
            ["code1", "code2"],
            ["a,b", "say \"hi\"", @"back\slash"],
            [""],
            [],
            ["x", null!, "NULL"],
        ];

        using (var writer = CreateContext())
        {
            for (var i = 0; i < values.Length; i++)
            {
                writer.Products.Add(new Product { Id = i + 1, Codes = values[i] });
            }

            writer.SaveChanges();
        }

        using var reader = CreateContext();
        var loaded = reader.Products.OrderBy(p => p.Id).ToList();

        Assert.AreEqual(values.Length, loaded.Count);
        for (var i = 0; i < values.Length; i++)
        {
            CollectionAssert.AreEqual(values[i], loaded[i].Codes, $"row {i + 1}");
        }
    }

    [TestMethod]
    public void StringArray_WrittenByTheEngine_ReadsBack()
    {
        using var context = CreateContext();
        // A plain command, not ExecuteSqlRaw: its braces would be read as format placeholders.
        using (var command = context.Database.GetDbConnection().CreateCommand())
        {
            context.Database.OpenConnection();
            command.CommandText = @"INSERT INTO ""Products"" (""Id"", ""Codes"") VALUES (1, '{code1,x}'), (2, '{""a,b"",NULL}')";
            command.ExecuteNonQuery();
        }

        context.ChangeTracker.Clear();
        var loaded = context.Products.OrderBy(p => p.Id).ToList();

        CollectionAssert.AreEqual(new[] { "code1", "x" }, loaded[0].Codes);
        CollectionAssert.AreEqual(new string[] { "a,b", null! }, loaded[1].Codes);
    }

    [TestMethod]
    public void StringArray_StoredValue_WorksWithPostgreSqlArrayOverlap()
    {
        using (var writer = CreateContext())
        {
            writer.Products.Add(new Product { Id = 1, Codes = ["code1", "x"] });
            writer.Products.Add(new Product { Id = 2, Codes = ["code3"] });
            writer.Products.Add(new Product { Id = 3, Codes = ["code2"] });
            writer.SaveChanges();
        }

        using var context = CreateContext();
        var ids = context.Database
            .SqlQueryRaw<int>(@"SELECT ""Id"" AS ""Value"" FROM ""Products"" WHERE ARRAY['code1','code2']::text[] && ""Codes"" ORDER BY ""Id""")
            .ToList();

        CollectionAssert.AreEqual(new[] { 1, 3 }, ids);
    }

    [TestMethod]
    public void Contains_OverArrayColumn_FilterOnTheServer()
    {
        using (var writer = CreateContext())
        {
            writer.Products.Add(new Product { Id = 1, Codes = ["code1", "x"] });
            writer.Products.Add(new Product { Id = 2, Codes = ["code3"] });
            writer.Products.Add(new Product { Id = 3, Codes = [] });
            writer.SaveChanges();
        }

        using var context = CreateContext();
        var ids = context.Products.Where(p => p.Codes.Contains("code3")).Select(p => p.Id).ToList();

        CollectionAssert.AreEqual(new[] { 2 }, ids);
    }

    [TestMethod]
    public void Any_OfParameterArray_ContainsInArrayColumn_FilterOnTheServer()
    {
        using (var writer = CreateContext())
        {
            writer.Products.Add(new Product { Id = 1, Codes = ["code1", "x"] });
            writer.Products.Add(new Product { Id = 2, Codes = ["code3"] });
            writer.Products.Add(new Product { Id = 3, Codes = ["code2"] });
            writer.SaveChanges();
        }

        using var context = CreateContext();
        string[] wanted = ["code1", "code2"];
        var ids = context.Products.Where(p => wanted.Any(c => p.Codes.Contains(c))).OrderBy(p => p.Id).Select(p => p.Id).ToList();

        CollectionAssert.AreEqual(new[] { 1, 3 }, ids);
    }

    [TestMethod]
    public void Any_OfParameterArray_WithNoMatch_ReturnsNothing()
    {
        using (var writer = CreateContext())
        {
            writer.Products.Add(new Product { Id = 1, Codes = ["code1"] });
            writer.Products.Add(new Product { Id = 2, Codes = [] });
            writer.SaveChanges();
        }

        using var context = CreateContext();
        string[] wanted = ["nothing"];

        Assert.AreEqual(0, context.Products.Count(p => wanted.Any(c => p.Codes.Contains(c))));
    }
}
