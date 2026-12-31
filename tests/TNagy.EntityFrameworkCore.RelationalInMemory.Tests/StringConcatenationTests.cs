using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// EF Core writes a string concatenation as +. Each dialect must join the two strings in its own syntax: || for
/// PostgreSQL-style dialects, CONCAT for the MySQL family, + for SQL Server.
/// </summary>
[TestClass]
public class StringConcatenationTests
{
    public sealed class Person
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class PersonContext(DbContextOptions<PersonContext> options) : DbContext(options)
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Person>(e => e.HasKey(p => p.Id));
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql)]
    [DataRow(RelationalInMemoryCompatibility.MySql)]
    [DataRow(RelationalInMemoryCompatibility.MariaDb)]
    [DataRow(RelationalInMemoryCompatibility.SqlServer)]
    [DataRow(RelationalInMemoryCompatibility.Oracle)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite)]
    [DataRow(RelationalInMemoryCompatibility.Db2)]
    [DataRow(RelationalInMemoryCompatibility.DuckDb)]
    [DataRow(RelationalInMemoryCompatibility.Snowflake)]
    [DataRow(RelationalInMemoryCompatibility.TiDb)]
    [DataRow(RelationalInMemoryCompatibility.Doris)]
    public void StringConcatenation_JoinsTheStrings_InEveryDialect(RelationalInMemoryCompatibility compatibility)
    {
        var options = new DbContextOptionsBuilder<PersonContext>()
            .UseRelationalInMemory(Guid.NewGuid().ToString("N"), compatibility: compatibility)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        using var context = new PersonContext(options);
        context.Database.EnsureCreated();
        context.People.Add(new Person { Id = 7, Name = "Ann" });
        context.SaveChanges();

        var joined = context.People.Select(p => p.Id + ":" + p.Name).ToList();

        CollectionAssert.AreEqual(new[] { "7:Ann" }, joined);
    }

    [TestMethod]
    public void StringConcatenation_InPostgreSql_IsNotAnArithmeticAddition()
    {
        var options = new DbContextOptionsBuilder<PersonContext>()
            .UseRelationalInMemory(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        using var context = new PersonContext(options);
        context.Database.EnsureCreated();
        context.People.Add(new Person { Id = 1, Name = "Bob" });
        context.SaveChanges();

        var names = context.People.Select(p => p.Name + "!" + p.Name).ToList();

        CollectionAssert.AreEqual(new[] { "Bob!Bob" }, names);
    }
}
