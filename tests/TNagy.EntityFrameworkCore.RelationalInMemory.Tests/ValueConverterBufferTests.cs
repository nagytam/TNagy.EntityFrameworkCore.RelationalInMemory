using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// A binary value converter that changes the array it receives, as a converter written in place does.
/// The provider must hand out a copy, so that the stored value is the same on every read.
/// </summary>
[TestClass]
public class ValueConverterBufferTests : RelationalInMemoryTestBase
{
    private static readonly Guid Id = Guid.Parse("2965109F-B866-4B41-A600-AF570AC1E4C7");

    private static byte[] Rotate(byte[] bytes)
    {
        Swap(bytes, 0, 3);
        Swap(bytes, 1, 2);
        Swap(bytes, 4, 5);
        Swap(bytes, 6, 7);
        return bytes;
    }

    private static void Swap(byte[] bytes, int a, int b) => (bytes[a], bytes[b]) = (bytes[b], bytes[a]);

    public sealed class Todo
    {
        public Guid Id { get; set; }
    }

    private sealed class TodoContext(DbContextOptions<TodoContext> options) : DbContext(options)
    {
        public DbSet<Todo> Todos => Set<Todo>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Todo>(e =>
            {
                e.HasKey(t => t.Id);
                // Rotate writes the bytes it is given and changes them in place when it reads them.
                e.Property(t => t.Id).HasConversion(g => Rotate(g.ToByteArray()), b => new Guid(Rotate(b)));
            });
    }

    private TodoContext Create()
    {
        var context = new TodoContext(new DbContextOptionsBuilder<TodoContext>().UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
        context.Database.EnsureCreated();
        return context;
    }

    [TestMethod]
    public void InPlaceConverter_ReadsTheSameValueOnEveryRead()
    {
        using var context = Create();
        context.Todos.Add(new Todo { Id = Id });
        context.SaveChanges();
        context.ChangeTracker.Clear();

        for (var i = 0; i < 3; i++)
        {
            var todo = context.Todos.ToArray().Single();
            Assert.AreEqual(Id, todo.Id, $"read {i + 1}");
        }
    }
}
