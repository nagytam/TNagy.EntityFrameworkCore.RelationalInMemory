using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Statement-level semantics: foreign keys and column defaults as SQLite and the EF path apply them.
/// </summary>
[TestClass]
public class StatementSemanticsTests : RelationalInMemoryTestBase
{
    private sealed class RawContext(DbContextOptions<RawContext> options) : DbContext(options)
    {
    }

    private sealed class Item
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Quantity { get; set; }
    }

    private sealed class ItemsContext(DbContextOptions<ItemsContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired();
                entity.Property(e => e.Quantity).IsRequired().HasDefaultValue(5);
            });
        }
    }

    private RawContext RawSqlite() =>
        new(new DbContextOptionsBuilder<RawContext>()
            .UseRelationalInMemory(DatabaseName, true, RelationalInMemoryCompatibility.Sqlite).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);

    private static ItemsContext Items(string name) =>
        new(new DbContextOptionsBuilder<ItemsContext>().UseRelationalInMemory(name).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);

    private static void Exec(DbContext context, string sql)
    {
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(DbContext context, string sql)
    {
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static RelationalInMemoryErrorCode? FailureOf(DbContext context, string sql)
    {
        try
        {
            Exec(context, sql);
            return null;
        }
        catch (Exception exception)
        {
            return ErrorCodeOf(exception);
        }
    }

    [TestMethod]
    public void SelfReferencingRow_InsertedWithItsOwnKey_IsAccepted()
    {
        using var context = RawSqlite();
        Exec(context, "CREATE TABLE e (id INTEGER PRIMARY KEY, mgr INTEGER REFERENCES e (id))");

        Exec(context, "INSERT INTO e (id, mgr) VALUES (1, 1)");

        Assert.AreEqual(1L, Convert.ToInt64(Scalar(context, "SELECT mgr FROM e WHERE id = 1")));
    }

    [TestMethod]
    public void MultiRowInsert_RowMayReferenceALaterRowOfTheSameStatement()
    {
        using var context = RawSqlite();
        Exec(context, "CREATE TABLE e (id INTEGER PRIMARY KEY, mgr INTEGER REFERENCES e (id))");

        Exec(context, "INSERT INTO e (id, mgr) VALUES (2, 1), (1, NULL)");

        Assert.AreEqual(2L, Convert.ToInt64(Scalar(context, "SELECT COUNT(*) FROM e")));
    }

    [TestMethod]
    public void MultiRowInsert_ForeignKeyStillMissingAtStatementEnd_RollsBackTheWholeStatement()
    {
        using var context = RawSqlite();
        Exec(context, "CREATE TABLE e (id INTEGER PRIMARY KEY, mgr INTEGER REFERENCES e (id))");

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, FailureOf(context, "INSERT INTO e (id, mgr) VALUES (1, NULL), (2, 9)"));
        Assert.AreEqual(0L, Convert.ToInt64(Scalar(context, "SELECT COUNT(*) FROM e")));
    }

    [TestMethod]
    public void NoAction_DeleteOfWholeHierarchyInOneStatement_IsAccepted()
    {
        using var context = RawSqlite();
        Exec(context, "CREATE TABLE e (id INTEGER PRIMARY KEY, mgr INTEGER REFERENCES e (id))");
        Exec(context, "INSERT INTO e (id, mgr) VALUES (1, NULL), (2, 1)");

        Exec(context, "DELETE FROM e");

        Assert.AreEqual(0L, Convert.ToInt64(Scalar(context, "SELECT COUNT(*) FROM e")));
    }

    [TestMethod]
    public void NoAction_DeleteOfPrincipalWithDependentLeft_IsStillRejectedAtStatementEnd()
    {
        using var context = RawSqlite();
        Exec(context, "CREATE TABLE e (id INTEGER PRIMARY KEY, mgr INTEGER REFERENCES e (id))");
        Exec(context, "INSERT INTO e (id, mgr) VALUES (1, NULL), (2, 1)");

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, FailureOf(context, "DELETE FROM e WHERE id = 1"));
        Assert.AreEqual(2L, Convert.ToInt64(Scalar(context, "SELECT COUNT(*) FROM e")));
    }

    [TestMethod]
    public void IntegerColumn_AcceptsAWholeDouble()
    {
        using var context = RawSqlite();
        Exec(context, "CREATE TABLE n (id INTEGER PRIMARY KEY, v INTEGER)");

        Exec(context, "INSERT INTO n (id, v) VALUES (1, 2.0)");

        Assert.AreEqual(2L, Convert.ToInt64(Scalar(context, "SELECT v FROM n WHERE id = 1")));
    }

    [TestMethod]
    public void IntegerColumn_KeepsAFractionalValueAsReal_LikeSqlite()
    {
        using var context = RawSqlite();
        Exec(context, "CREATE TABLE n (id INTEGER PRIMARY KEY, v INTEGER)");

        // INTEGER affinity stores a value that is not a whole number as REAL; nothing is rounded or rejected.
        Exec(context, "INSERT INTO n (id, v) VALUES (1, 1.7), (2, 3.0), (3, '42'), (4, 'abc')");
        Assert.AreEqual("real|integer|integer|text", Scalar(context, "SELECT typeof(v) FROM n WHERE id = 1") + "|" + Scalar(context, "SELECT typeof(v) FROM n WHERE id = 2") + "|" + Scalar(context, "SELECT typeof(v) FROM n WHERE id = 3") + "|" + Scalar(context, "SELECT typeof(v) FROM n WHERE id = 4"));
        Assert.AreEqual(3L, Convert.ToInt64(Scalar(context, "SELECT v FROM n WHERE id = 2")));
    }

    [TestMethod]
    public void DefaultClause_IsAppliedWhenTheColumnIsOmitted_AndNotWhenNullIsGiven()
    {
        using var context = RawSqlite();
        Exec(context, "CREATE TABLE d (id INTEGER PRIMARY KEY, n INTEGER NOT NULL DEFAULT (2 + 3), s TEXT DEFAULT 'x')");

        Exec(context, "INSERT INTO d (id) VALUES (1)");
        Exec(context, "INSERT INTO d (id, s) VALUES (2, NULL)");

        Assert.AreEqual(5L, Convert.ToInt64(Scalar(context, "SELECT n FROM d WHERE id = 1")));
        Assert.AreEqual("x", Scalar(context, "SELECT s FROM d WHERE id = 1"));
        Assert.AreEqual(DBNull.Value, Scalar(context, "SELECT s FROM d WHERE id = 2"));
    }

    [TestMethod]
    public void EfDefault_SurvivesBackupAndRestore()
    {
        var target = $"{DatabaseName}-restored";
        try
        {
            using var stream = new MemoryStream();
            using (var source = Items(DatabaseName))
            {
                source.Database.EnsureCreated();
                source.Database.BackupToXml(stream);
            }

            stream.Position = 0;
            using var restored = Items(target);
            restored.Database.RestoreFromXml(stream);

            Exec(restored, "INSERT INTO \"Items\" (\"Id\", \"Name\") VALUES (1, 'a')");
            Assert.AreEqual(5L, Convert.ToInt64(Scalar(restored, "SELECT \"Quantity\" FROM \"Items\" WHERE \"Id\" = 1")));
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(target);
        }
    }
}
