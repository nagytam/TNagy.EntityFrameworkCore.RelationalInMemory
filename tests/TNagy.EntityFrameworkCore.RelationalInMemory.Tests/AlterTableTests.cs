using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>ALTER TABLE statements, run on the engine in the PostgreSQL dialect.</summary>
[TestClass]
public class AlterTableTests : SqlFeatureTestBase
{
    private TestDbContext Open()
    {
        var context = new TestDbContext(OptionsFor(DatabaseName));
        context.Database.OpenConnection();
        return context;
    }

    private static object?[] Single(DbContext context, string sql) => Read(context, sql).Single();

    /// <summary>The engine error the statement raises, or null when it succeeds.</summary>
    private static RelationalInMemoryErrorCode? FailureOf(DbContext context, string sql)
    {
        try
        {
            context.Database.ExecuteSqlRaw(sql);
            return null;
        }
        catch (Exception exception)
        {
            return ErrorCodeOf(exception);
        }
    }

    [TestMethod]
    public void AddColumn_ExistingRowsTakeTheDefault()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Name\" text NOT NULL)");
        Exec(context, "INSERT INTO \"T\" (\"Id\", \"Name\") VALUES (1, 'a')");

        Exec(context, "ALTER TABLE \"T\" ADD \"Score\" integer NOT NULL DEFAULT 7");

        Assert.AreEqual(7L, Single(context, "SELECT \"Score\" FROM \"T\"")[0]);
    }

    [TestMethod]
    public void AddColumn_NotNullWithoutDefault_FailsOnExistingRows()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY)");
        Exec(context, "INSERT INTO \"T\" (\"Id\") VALUES (1)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, FailureOf(context, "ALTER TABLE \"T\" ADD COLUMN \"Name\" text NOT NULL"));
    }

    [TestMethod]
    public void AddColumn_IfNotExists_IsIdempotent()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY)");

        Exec(context, "ALTER TABLE \"T\" ADD COLUMN IF NOT EXISTS \"Note\" text");
        Exec(context, "ALTER TABLE \"T\" ADD COLUMN IF NOT EXISTS \"Note\" text");

        Assert.IsNull(FailureOf(context, "SELECT \"Note\" FROM \"T\""));
    }

    [TestMethod]
    public void DropColumn_RemovesTheValues()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Old\" text)");
        Exec(context, "INSERT INTO \"T\" VALUES (1, 'gone')");

        Exec(context, "ALTER TABLE \"T\" DROP COLUMN \"Old\"");

        Assert.AreEqual(1L, Single(context, "SELECT COUNT(*) FROM \"T\"")[0]);
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "SELECT \"Old\" FROM \"T\""));
    }

    [TestMethod]
    public void DropColumn_DropsItsIndex_AsPostgreSqlDoes()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Code\" text)");
        Exec(context, "CREATE INDEX \"IX_Code\" ON \"T\" (\"Code\")");

        Exec(context, "ALTER TABLE \"T\" DROP COLUMN \"Code\"");

        // The name is free again.
        Exec(context, "CREATE INDEX \"IX_Code\" ON \"T\" (\"Id\")");
    }

    [TestMethod]
    public void RenameColumn_KeepsTheValuesAndUpdatesTheIndex()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Code\" text)");
        Exec(context, "CREATE UNIQUE INDEX \"UX\" ON \"T\" (\"Code\")");
        Exec(context, "INSERT INTO \"T\" VALUES (1, 'abc')");

        Exec(context, "ALTER TABLE \"T\" RENAME COLUMN \"Code\" TO \"Sku\"");

        Assert.AreEqual("abc", Single(context, "SELECT \"Sku\" FROM \"T\"")[0]);
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "INSERT INTO \"T\" VALUES (2, 'abc')"));
    }

    [TestMethod]
    public void RenameTable_UpdatesReferencingForeignKeys()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"Parent\" (\"Id\" integer PRIMARY KEY)");
        Exec(context, "CREATE TABLE \"Child\" (\"Id\" integer PRIMARY KEY, \"ParentId\" integer REFERENCES \"Parent\" (\"Id\"))");
        Exec(context, "INSERT INTO \"Parent\" VALUES (1)");

        Exec(context, "ALTER TABLE \"Parent\" RENAME TO \"Owner\"");
        Exec(context, "INSERT INTO \"Child\" VALUES (1, 1)");

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, FailureOf(context, "INSERT INTO \"Child\" VALUES (2, 99)"));
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "SELECT * FROM \"Parent\""));
    }

    [TestMethod]
    public void AlterColumn_SetAndDropNotNull()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Name\" text)");
        Exec(context, "INSERT INTO \"T\" VALUES (1, NULL)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, FailureOf(context, "ALTER TABLE \"T\" ALTER COLUMN \"Name\" SET NOT NULL"));

        Exec(context, "ALTER TABLE \"T\" ALTER COLUMN \"Name\" DROP NOT NULL");
        Exec(context, "INSERT INTO \"T\" VALUES (2, NULL)");
        Assert.AreEqual(2, Read(context, "SELECT * FROM \"T\"").Count);
    }

    [TestMethod]
    public void AlterColumn_SetAndDropDefault()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Qty\" integer)");

        Exec(context, "ALTER TABLE \"T\" ALTER COLUMN \"Qty\" SET DEFAULT 5");
        Exec(context, "INSERT INTO \"T\" (\"Id\") VALUES (1)");
        Exec(context, "ALTER TABLE \"T\" ALTER COLUMN \"Qty\" DROP DEFAULT");
        Exec(context, "INSERT INTO \"T\" (\"Id\") VALUES (2)");

        Assert.AreEqual(5L, Read(context, "SELECT \"Qty\" FROM \"T\" WHERE \"Id\" = 1").Single()[0]);
        Assert.IsNull(Read(context, "SELECT \"Qty\" FROM \"T\" WHERE \"Id\" = 2").Single()[0]);
    }

    [TestMethod]
    public void AlterColumn_TypeChange_ConvertsTheValues()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Amount\" text)");
        Exec(context, "INSERT INTO \"T\" VALUES (1, '42')");

        Exec(context, "ALTER TABLE \"T\" ALTER COLUMN \"Amount\" TYPE integer");

        Assert.AreEqual(42L, Single(context, "SELECT \"Amount\" FROM \"T\"")[0]);
    }

    [TestMethod]
    public void AddForeignKey_ExistingOrphans_AreRejected()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"P\" (\"Id\" integer PRIMARY KEY)");
        Exec(context, "CREATE TABLE \"C\" (\"Id\" integer PRIMARY KEY, \"PId\" integer)");
        Exec(context, "INSERT INTO \"C\" VALUES (1, 9)");

        Assert.AreEqual(
            RelationalInMemoryErrorCode.ForeignKeyViolation,
            FailureOf(context, "ALTER TABLE \"C\" ADD CONSTRAINT \"FK_C_P\" FOREIGN KEY (\"PId\") REFERENCES \"P\" (\"Id\")"));
    }

    [TestMethod]
    public void AddForeignKey_ThenDropConstraint_RemovesEnforcement()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"P\" (\"Id\" integer PRIMARY KEY)");
        Exec(context, "CREATE TABLE \"C\" (\"Id\" integer PRIMARY KEY, \"PId\" integer)");
        Exec(context, "ALTER TABLE \"C\" ADD CONSTRAINT \"FK_C_P\" FOREIGN KEY (\"PId\") REFERENCES \"P\" (\"Id\") ON DELETE CASCADE");
        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, FailureOf(context, "INSERT INTO \"C\" VALUES (1, 5)"));

        Exec(context, "ALTER TABLE \"C\" DROP CONSTRAINT \"FK_C_P\"");

        Exec(context, "INSERT INTO \"C\" VALUES (1, 5)");
        Assert.AreEqual(1, Read(context, "SELECT * FROM \"C\"").Count);
    }

    [TestMethod]
    public void AddUnique_DuplicateRows_AreRejected()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Code\" text)");
        Exec(context, "INSERT INTO \"T\" VALUES (1, 'x'), (2, 'x')");

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "ALTER TABLE \"T\" ADD CONSTRAINT \"UQ_Code\" UNIQUE (\"Code\")"));
    }

    [TestMethod]
    public void AddCheck_ViolatingRows_AreRejected_AndDropRemovesIt()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Price\" integer)");
        Exec(context, "INSERT INTO \"T\" VALUES (1, -5)");

        Assert.AreEqual(
            RelationalInMemoryErrorCode.CheckViolation,
            FailureOf(context, "ALTER TABLE \"T\" ADD CONSTRAINT \"CK_Price\" CHECK (\"Price\" >= 0)"));

        Exec(context, "DELETE FROM \"T\"");
        Exec(context, "ALTER TABLE \"T\" ADD CONSTRAINT \"CK_Price\" CHECK (\"Price\" >= 0)");
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, FailureOf(context, "INSERT INTO \"T\" VALUES (2, -1)"));

        Exec(context, "ALTER TABLE \"T\" DROP CONSTRAINT \"CK_Price\"");
        Exec(context, "INSERT INTO \"T\" VALUES (2, -1)");
        Assert.AreEqual(1, Read(context, "SELECT * FROM \"T\"").Count);
    }

    [TestMethod]
    public void DropIndex_WithOnTable_IsAccepted()
    {
        using var context = Open();
        Exec(context, "CREATE TABLE \"T\" (\"Id\" integer PRIMARY KEY, \"Code\" text)");
        Exec(context, "CREATE INDEX \"IX_Code\" ON \"T\" (\"Code\")");

        Exec(context, "DROP INDEX \"IX_Code\" ON \"T\"");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "DROP INDEX \"IX_Code\""));
    }

    [TestMethod]
    public void AlterTable_OnMissingTable_IsNotFound()
    {
        using var context = Open();

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "ALTER TABLE \"Missing\" ADD COLUMN \"X\" text"));
    }
}
