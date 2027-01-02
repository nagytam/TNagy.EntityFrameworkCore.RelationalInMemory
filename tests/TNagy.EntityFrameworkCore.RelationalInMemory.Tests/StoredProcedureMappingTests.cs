using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>EF Core stored procedure mapping: the insert, update, delete and generated-key procedures a context calls.</summary>
[TestClass]
public sealed class StoredProcedureMappingTests : RelationalInMemoryTestBase
{
    private sealed class Thing
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class MappedContext(DbContextOptions<MappedContext> options) : DbContext(options)
    {
        public DbSet<Thing> Things => Set<Thing>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Thing>(e =>
            {
                e.ToTable("things");
                e.HasKey(t => t.Id);
                e.Property(t => t.Id).ValueGeneratedNever();
                e.InsertUsingStoredProcedure("insert_thing", sp => sp.HasParameter(t => t.Id).HasParameter(t => t.Name));
                e.UpdateUsingStoredProcedure("update_thing", sp => sp.HasOriginalValueParameter(t => t.Id).HasParameter(t => t.Name));
                e.DeleteUsingStoredProcedure("delete_thing", sp => sp.HasOriginalValueParameter(t => t.Id));
            });
        }
    }

    private sealed class GeneratedKeyContext(DbContextOptions<GeneratedKeyContext> options) : DbContext(options)
    {
        public DbSet<Thing> Things => Set<Thing>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Thing>(e =>
            {
                e.ToTable("things");
                e.HasKey(t => t.Id);
                e.Property(t => t.Id).ValueGeneratedOnAdd();
                e.InsertUsingStoredProcedure("insert_thing", sp => sp.HasParameter(t => t.Name).HasResultColumn(t => t.Id));
            });
        }
    }

    private MappedContext Open(RelationalInMemoryCompatibility dialect)
    {
        var options = new DbContextOptionsBuilder<MappedContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var context = new MappedContext(options);
        context.Database.OpenConnection();
        return context;
    }

    private GeneratedKeyContext OpenGeneratedKey()
    {
        var options = new DbContextOptionsBuilder<GeneratedKeyContext>()
            .UseRelationalInMemory(DatabaseName, true, RelationalInMemoryCompatibility.SqlServer)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var context = new GeneratedKeyContext(options);
        context.Database.OpenConnection();
        return context;
    }

    private static object? ScalarOf(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Exec(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [TestMethod]
    public void Mapped_InsertUpdateAndDelete_RunTheProcedures_OnSqlServer()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);
        Exec(context, "CREATE TABLE things (id INT PRIMARY KEY, name NVARCHAR(100))");
        Exec(context, "CREATE PROCEDURE insert_thing @id INT, @name NVARCHAR(100) AS BEGIN INSERT INTO things (id, name) VALUES (@id, @name) END");
        Exec(context, "CREATE PROCEDURE update_thing @id INT, @name NVARCHAR(100) AS BEGIN UPDATE things SET name = @name WHERE id = @id END");
        Exec(context, "CREATE PROCEDURE delete_thing @id INT AS BEGIN DELETE FROM things WHERE id = @id END");

        context.Things.Add(new Thing { Id = 1, Name = "one" });
        context.Things.Add(new Thing { Id = 2, Name = "two" });
        context.SaveChanges();
        context.Things.Single(t => t.Id == 1).Name = "uno";
        context.SaveChanges();
        context.Things.Remove(context.Things.Single(t => t.Id == 2));
        context.SaveChanges();

        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT id, name FROM things ORDER BY id";
        using var reader = command.ExecuteReader();
        Assert.IsTrue(reader.Read());
        Assert.AreEqual(1, reader.GetInt32(0));
        Assert.AreEqual("uno", reader.GetString(1));
        Assert.IsFalse(reader.Read());
    }

    private sealed class RowsAffectedContext(DbContextOptions<RowsAffectedContext> options) : DbContext(options)
    {
        public DbSet<Thing> Things => Set<Thing>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Thing>(e =>
            {
                e.ToTable("things");
                e.HasKey(t => t.Id);
                e.Property(t => t.Id).ValueGeneratedNever();
                e.UpdateUsingStoredProcedure("update_thing", sp => sp.HasOriginalValueParameter(t => t.Id).HasParameter(t => t.Name).HasRowsAffectedReturnValue());
            });
        }
    }

    private RowsAffectedContext OpenRowsAffected()
    {
        var options = new DbContextOptionsBuilder<RowsAffectedContext>()
            .UseRelationalInMemory(DatabaseName, true, RelationalInMemoryCompatibility.SqlServer)
                        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
        var context = new RowsAffectedContext(options);
        context.Database.OpenConnection();
        return context;
    }

    [TestMethod]
    public void Mapped_Update_ReportsRowsAffected_SoAConflictIsDetected_OnSqlServer()
    {
        using var context = OpenRowsAffected();
        Exec(context, "CREATE TABLE things (id INT PRIMARY KEY, name NVARCHAR(100))");
        Exec(context, "INSERT INTO things (id, name) VALUES (1, 'one'), (2, 'two')");
        Exec(context, "CREATE PROCEDURE update_thing @id INT, @name NVARCHAR(100) AS BEGIN UPDATE things SET name = @name WHERE id = @id; RETURN @@ROWCOUNT; END");

        var first = context.Things.Single(t => t.Id == 1);
        var second = context.Things.Single(t => t.Id == 2);
        first.Name = "uno";
        second.Name = "dos";
        context.SaveChanges();

        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT name FROM things ORDER BY id";
        using var reader = command.ExecuteReader();
        Assert.IsTrue(reader.Read());
        Assert.AreEqual("uno", reader.GetString(0));
        Assert.IsTrue(reader.Read());
        Assert.AreEqual("dos", reader.GetString(0));
    }

    [TestMethod]
    public void Mapped_Update_OfAMissingRow_RaisesAConcurrencyConflict_OnSqlServer()
    {
        using var context = OpenRowsAffected();
        Exec(context, "CREATE TABLE things (id INT PRIMARY KEY, name NVARCHAR(100))");
        Exec(context, "CREATE PROCEDURE update_thing @id INT, @name NVARCHAR(100) AS BEGIN UPDATE things SET name = @name WHERE id = @id; RETURN @@ROWCOUNT; END");

        var gone = new Thing { Id = 99, Name = "x" };
        context.Things.Attach(gone);
        gone.Name = "y";
        try
        {
            context.SaveChanges();
            Assert.Fail("Expected a concurrency conflict.");
        }
        catch (DbUpdateConcurrencyException)
        {
        }
    }

    [TestMethod]
    public void ExecReturnValue_StoresTheProcedureReturnInTheVariable_OnSqlServer()
    {
        using var context = OpenRowsAffected();
        Exec(context, "CREATE TABLE things (id INT PRIMARY KEY, name NVARCHAR(100))");
        Exec(context, "INSERT INTO things (id, name) VALUES (1, 'one')");
        Exec(context, "CREATE PROCEDURE update_thing @id INT, @name NVARCHAR(100) AS BEGIN UPDATE things SET name = @name WHERE id = @id; RETURN @@ROWCOUNT; END");

        var first = ScalarOf(context, "DECLARE @r INT; EXEC @r = update_thing 1, 'uno'; SELECT @r");
        var second = ScalarOf(context, "DECLARE @r INT; EXEC @r = update_thing 7, 'x'; SELECT @r");
        System.IO.File.WriteAllText("/tmp/claude-1000/s/718797902117/scratchpad/ret.txt", $"first={first} ({first?.GetType().Name}) second={second} ({second?.GetType().Name})");
        Assert.AreEqual(1L, Convert.ToInt64(first));
        Assert.AreEqual(0L, Convert.ToInt64(second));
    }

    [TestMethod]
    public void Mapped_Insert_RunsTheProcedure_OnPostgreSql()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(context, "CREATE TABLE things (id INTEGER PRIMARY KEY, name TEXT)");
        Exec(context, "CREATE PROCEDURE insert_thing(id integer, name text) LANGUAGE SQL AS $$ INSERT INTO things (id, name) VALUES (id, name) $$");

        context.Things.Add(new Thing { Id = 1, Name = "one" });
        context.SaveChanges();

        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT name FROM things";
        Assert.AreEqual("one", command.ExecuteScalar());
    }

    [TestMethod]
    public void Mapped_Insert_ReturnsTheGeneratedKeyFromTheResultSet_OnSqlServer()
    {
        using var context = OpenGeneratedKey();
        Exec(context, "CREATE TABLE things (id INT IDENTITY(1,1) PRIMARY KEY, name NVARCHAR(100))");
        Exec(context, "CREATE PROCEDURE insert_thing @name NVARCHAR(100) AS BEGIN INSERT INTO things (name) VALUES (@name); SELECT SCOPE_IDENTITY() AS id; END");

        var thing = new Thing { Name = "gen" };
        context.Things.Add(thing);
        context.SaveChanges();
        Assert.AreEqual(1, thing.Id);
    }
}
