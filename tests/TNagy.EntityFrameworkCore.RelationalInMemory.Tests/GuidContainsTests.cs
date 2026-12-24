using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Captured collections in Contains, as EF Core writes an IN clause: one value, many values, none, and in a delete.</summary>
[TestClass]
public class GuidContainsTests : RelationalInMemoryTestBase
{
    public sealed class Poll
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    private sealed class PollsContext(DbContextOptions<PollsContext> options) : DbContext(options)
    {
        public DbSet<Poll> Polls => Set<Poll>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Poll>(e => e.HasKey(p => p.Id));
    }

    private PollsContext Create()
    {
        var context = new PollsContext(new DbContextOptionsBuilder<PollsContext>().UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        context.Database.EnsureCreated();
        return context;
    }

    [TestMethod]
    public void CapturedListOfGuid_WithOneValue_Translates()
    {
        using var context = Create();
        var first = new Poll { Id = Guid.NewGuid(), Title = "a" };
        context.Polls.AddRange(first, new Poll { Id = Guid.NewGuid(), Title = "b" });
        context.SaveChanges();
        var ids = new List<Guid> { first.Id };

        var found = context.Polls.AsNoTracking().Where(p => ids.Contains(p.Id)).ToList();

        Assert.AreEqual(1, found.Count);
        Assert.AreEqual(first.Id, found[0].Id);
    }

    [TestMethod]
    public void CapturedListOfGuid_WithManyValues_Translates()
    {
        using var context = Create();
        var a = new Poll { Id = Guid.NewGuid(), Title = "a" };
        var b = new Poll { Id = Guid.NewGuid(), Title = "b" };
        context.Polls.AddRange(a, b, new Poll { Id = Guid.NewGuid(), Title = "c" });
        context.SaveChanges();
        var ids = new List<Guid> { a.Id, b.Id };

        var found = context.Polls.Where(p => ids.Contains(p.Id)).Select(p => p.Title).OrderBy(t => t).ToList();

        CollectionAssert.AreEqual(new[] { "a", "b" }, found);
    }

    [TestMethod]
    public void CapturedListOfStrings_WithManyValues_Translates()
    {
        using var context = Create();
        context.Polls.Add(new Poll { Id = Guid.NewGuid(), Title = "a" });
        context.Polls.Add(new Poll { Id = Guid.NewGuid(), Title = "b" });
        context.Polls.Add(new Poll { Id = Guid.NewGuid(), Title = "c" });
        context.SaveChanges();
        var titles = new List<string> { "a", "c", "missing" };

        Assert.AreEqual(2, context.Polls.Count(p => titles.Contains(p.Title)));
    }

    [TestMethod]
    public void CapturedEmptyList_MatchesNothing()
    {
        using var context = Create();
        context.Polls.Add(new Poll { Id = Guid.NewGuid(), Title = "a" });
        context.SaveChanges();
        var none = new List<string>();

        Assert.AreEqual(0, context.Polls.Count(p => none.Contains(p.Title)));
    }

    [TestMethod]
    public void CapturedListOfGuid_InExecuteDelete_RemovesOnlyTheListedRows()
    {
        using var context = Create();
        var keep = new Poll { Id = Guid.NewGuid(), Title = "keep" };
        var drop1 = new Poll { Id = Guid.NewGuid(), Title = "drop1" };
        var drop2 = new Poll { Id = Guid.NewGuid(), Title = "drop2" };
        context.Polls.AddRange(keep, drop1, drop2);
        context.SaveChanges();
        var ids = new List<Guid> { drop1.Id, drop2.Id };

        var removed = context.Polls.Where(p => ids.Contains(p.Id)).ExecuteDelete();

        Assert.AreEqual(2, removed);
        Assert.AreEqual(keep.Id, context.Polls.Single().Id);
    }
}
