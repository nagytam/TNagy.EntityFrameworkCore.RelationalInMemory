using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Index features beyond plain create and drop: descending key columns, renames, and the EF Core metadata and migrations that express them.</summary>
[TestClass]
public class IndexSupportTests : DdlTestBase
{
    private string _file = string.Empty;

    [TestInitialize]
    public void InitializeFile() => _file = Path.Combine(Path.GetTempPath(), $"rim-index-{Guid.NewGuid():N}.xml");

    [TestCleanup]
    public void DeleteFile()
    {
        if (File.Exists(_file))
        {
            File.Delete(_file);
        }

        RelationalInMemoryDatabase.Drop(DescendingDatabase);
    }

    private static string IndexSql(DbContext context, string name) =>
        (string)Scalar(context, $"SELECT sql FROM sqlite_master WHERE type = 'index' AND name = '{name}'")!;

    // ---- descending key columns ----

    [TestMethod]
    public void CreateIndex_DescendingColumn_IsStoredWithItsOrder()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER)");

        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Rank ON Items (Code ASC, Score DESC)");

        var sql = IndexSql(context, "IX_Items_Rank");
        StringAssert.Contains(sql, "\"Score\" DESC");
        Assert.IsFalse(sql.Contains("\"Code\" DESC", StringComparison.Ordinal));
    }

    [TestMethod]
    public void CreateIndex_AscendingKeywordAlone_IsTheDefault()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");

        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Code ON Items (Code ASC)");

        Assert.IsFalse(IndexSql(context, "IX_Items_Code").Contains("DESC", StringComparison.Ordinal));
    }

    [TestMethod]
    public void DescendingIndex_KeepsItsUniqueRule()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER)");
        context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IX_Items_Score ON Items (Score DESC)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code, Score) VALUES ('a', 1)");

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "INSERT INTO Items (Code, Score) VALUES ('b', 1)"));
    }

    [TestMethod]
    public void DescendingIndex_SurvivesBackupAndRestore()
    {
        using (var source = EmptyContext())
        {
            source.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER)");
            source.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Rank ON Items (Code, Score DESC)");
            source.Database.BackupToXml(_file);
        }

        var targetName = $"{DatabaseName}-restored";
        try
        {
            using var target = new TestDbContext(SqliteOptionsFor(targetName));
            target.Database.EnsureCreated();
            target.Database.RestoreFromXml(_file);

            StringAssert.Contains(IndexSql(target, "IX_Items_Rank"), "\"Score\" DESC");
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    [TestMethod]
    public void EntityFrameworkModel_DescendingIndex_IsCreatedDescending()
    {
        using var context = new DescendingContext(DescendingOptions());

        context.Database.EnsureCreated();

        StringAssert.Contains(IndexSql(context, "IX_Items_Rank"), "\"Score\" DESC");
        Assert.IsFalse(IndexSql(context, "IX_Items_Rank").Contains("\"Code\" DESC", StringComparison.Ordinal));
    }

    [TestMethod]
    public void MigrationOperations_DescendingIndex_IsGeneratedWithDesc()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER)");
        var generator = context.GetInfrastructure().GetRequiredService<IMigrationsSqlGenerator>();

        var commands = generator.Generate([
            new CreateIndexOperation
            {
                Name = "IX_Items_Rank",
                Table = "Items",
                Columns = ["Code", "Score"],
                IsDescending = [false, true],
            },
        ]);
        foreach (var command in commands)
        {
            context.Database.ExecuteSqlRaw(command.CommandText);
        }

        StringAssert.Contains(IndexSql(context, "IX_Items_Rank"), "\"Score\" DESC");
    }

    // ---- renames ----

    [TestMethod]
    public void AlterIndexRenameTo_ChangesTheNameAndKeepsTheUniqueRule()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");
        context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IX_Items_Code ON Items (Code)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code) VALUES ('a')");

        context.Database.ExecuteSqlRaw("ALTER INDEX IX_Items_Code RENAME TO UX_Items_Code");

        var names = PragmaRows(context, "index_list", "Items").Select(r => (string)r["name"]!).ToList();
        CollectionAssert.AreEqual(new[] { "UX_Items_Code" }, names);
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "INSERT INTO Items (Code) VALUES ('a')"));
        Assert.AreEqual(1L, Count(context, "Items"));
    }

    [TestMethod]
    public void AlterTableRenameIndex_MySqlForm_ChangesTheName()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Code ON Items (Code)");

        context.Database.ExecuteSqlRaw("ALTER TABLE Items RENAME INDEX IX_Items_Code TO IX_Items_Renamed");

        var names = PragmaRows(context, "index_list", "Items").Select(r => (string)r["name"]!).ToList();
        CollectionAssert.AreEqual(new[] { "IX_Items_Renamed" }, names);
    }

    [TestMethod]
    public void AlterIndexRenameTo_KeepsTheDescendingOrder()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Rank ON Items (Code, Score DESC)");

        context.Database.ExecuteSqlRaw("ALTER INDEX IX_Items_Rank RENAME TO IX_Items_Order");

        StringAssert.Contains(IndexSql(context, "IX_Items_Order"), "\"Score\" DESC");
    }

    [TestMethod]
    public void AlterIndexRenameTo_MissingIndex_IsNotFound()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "ALTER INDEX IX_Missing RENAME TO IX_Other"));
    }

    [TestMethod]
    public void AlterIndexRenameTo_ExistingName_IsRejected_AndLeavesBothIndexes()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Name TEXT)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Code ON Items (Code)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Name ON Items (Name)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "ALTER INDEX IX_Items_Code RENAME TO IX_Items_Name"));

        var names = PragmaRows(context, "index_list", "Items").Select(r => (string)r["name"]!).OrderBy(n => n).ToList();
        CollectionAssert.AreEqual(new[] { "IX_Items_Code", "IX_Items_Name" }, names);
    }

    [TestMethod]
    public void AlterIndexRenameTo_NameOfATable_IsRejected()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");
        context.Database.ExecuteSqlRaw("CREATE TABLE Other (Id INTEGER PRIMARY KEY)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Code ON Items (Code)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "ALTER INDEX IX_Items_Code RENAME TO Other"));
    }

    [TestMethod]
    public void MigrationOperations_RenameIndex_IsGeneratedAndRuns()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Code ON Items (Code)");
        var generator = context.GetInfrastructure().GetRequiredService<IMigrationsSqlGenerator>();

        var commands = generator.Generate([
            new RenameIndexOperation { Name = "IX_Items_Code", Table = "Items", NewName = "IX_Items_Renamed" },
        ]);
        foreach (var command in commands)
        {
            context.Database.ExecuteSqlRaw(command.CommandText);
        }

        var names = PragmaRows(context, "index_list", "Items").Select(r => (string)r["name"]!).ToList();
        CollectionAssert.AreEqual(new[] { "IX_Items_Renamed" }, names);
    }

    // ---- MySQL index forms ----

    [TestMethod]
    public void CreateTable_InlineIndexAndUniqueKey_AreDeclaredWithTheTable()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER, INDEX IX_Score (Score DESC), UNIQUE KEY UX_Code (Code))");

        var indexes = PragmaRows(context, "index_list", "Items");
        CollectionAssert.AreEqual(new[] { "IX_Score", "UX_Code" }, indexes.Select(r => (string)r["name"]!).ToArray());
        Assert.AreEqual(0L, indexes[0]["unique"]);
        Assert.AreEqual(1L, indexes[1]["unique"]);
        StringAssert.Contains(IndexSql(context, "IX_Score"), "\"Score\" DESC");

        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code, Score) VALUES ('a', 1), ('b', 1)");
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "INSERT INTO Items (Code, Score) VALUES ('a', 2)"));
    }

    [TestMethod]
    public void CreateTable_KeyWithoutName_GetsADefaultNameAndIsNotUnique()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, KEY (Code))");

        Assert.AreEqual("IX_Items_Code", PragmaRows(context, "index_list", "Items").Single()["name"]);
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code) VALUES ('a'), ('a')");
        Assert.AreEqual(2L, Count(context, "Items"));
    }

    [TestMethod]
    public void AlterTableAddIndex_IsNotUnique_AndDuplicatesAreAllowed()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code) VALUES ('a'), ('a')");

        context.Database.ExecuteSqlRaw("ALTER TABLE Items ADD INDEX IX_Items_Code (Code)");
        context.Database.ExecuteSqlRaw("ALTER TABLE Items ADD KEY IX_Items_Id (Id DESC)");

        var indexes = PragmaRows(context, "index_list", "Items");
        CollectionAssert.AreEqual(new[] { "IX_Items_Code", "IX_Items_Id" }, indexes.Select(r => (string)r["name"]!).ToArray());
        Assert.AreEqual(0L, indexes[0]["unique"]);
        Assert.AreEqual(2L, Count(context, "Items"));
    }

    [TestMethod]
    public void AlterTableAddUniqueKey_ChecksExistingRows()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code) VALUES ('a'), ('a')");

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "ALTER TABLE Items ADD UNIQUE KEY UX_Items_Code (Code)"));
        Assert.AreEqual(0, PragmaRows(context, "index_list", "Items").Count);

        context.Database.ExecuteSqlRaw("DELETE FROM Items WHERE Id = 2");
        context.Database.ExecuteSqlRaw("ALTER TABLE Items ADD UNIQUE KEY UX_Items_Code (Code)");
        var index = PragmaRows(context, "index_list", "Items").Single();
        Assert.AreEqual("UX_Items_Code", index["name"]);
        Assert.AreEqual(1L, index["unique"]);
    }

    [TestMethod]
    public void AlterTableDropIndex_RemovesPlainAndUniqueIndexes()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Score ON Items (Score)");
        context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX UX_Items_Code ON Items (Code)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code, Score) VALUES ('a', 1)");

        context.Database.ExecuteSqlRaw("ALTER TABLE Items DROP INDEX IX_Items_Score");
        context.Database.ExecuteSqlRaw("ALTER TABLE Items DROP KEY UX_Items_Code");

        Assert.AreEqual(0, PragmaRows(context, "index_list", "Items").Count);
        Assert.IsNull(FailureOf(context, "INSERT INTO Items (Code, Score) VALUES ('a', 1)"));
    }

    [TestMethod]
    public void AlterTableDropIndex_MissingIndex_IsNotFound_UnlessIfExists()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "ALTER TABLE Items DROP INDEX IX_Missing"));
        context.Database.ExecuteSqlRaw("ALTER TABLE Items DROP INDEX IF EXISTS IX_Missing");
    }

    // ---- PostgreSQL and SQL Server index clauses ----

    [TestMethod]
    public void CreateIndex_UsingMethodAndConcurrently_AreAccepted()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER)");

        context.Database.ExecuteSqlRaw("CREATE INDEX CONCURRENTLY IF NOT EXISTS IX_Items_Code ON Items USING btree (Code)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Score ON Items (Score) USING BTREE");

        CollectionAssert.AreEqual(
            new[] { "IX_Items_Code", "IX_Items_Score" },
            PragmaRows(context, "index_list", "Items").Select(r => (string)r["name"]!).ToArray());
    }

    [TestMethod]
    public void CreateIndex_IncludeColumns_AreStoredAsNonKeyColumns()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER, Note TEXT)");
        context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX UX_Items_Code ON Items (Code) INCLUDE (Score, Note) WHERE Score IS NOT NULL");

        StringAssert.Contains(IndexSql(context, "UX_Items_Code"), "INCLUDE (\"Score\", \"Note\")");
        var columns = PragmaRows(context, "index_xinfo", "UX_Items_Code");
        CollectionAssert.AreEqual(new[] { "Code", "Score", "Note" }, columns.Select(r => (string)r["name"]!).ToArray());
        CollectionAssert.AreEqual(new[] { 1L, 0L, 0L }, columns.Select(r => (long)r["key"]!).ToArray());

        // INCLUDE columns do not take part in uniqueness.
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code, Score, Note) VALUES ('a', 1, 'x')");
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "INSERT INTO Items (Code, Score, Note) VALUES ('a', 2, 'y')"));
    }

    [TestMethod]
    public void CreateIndex_IncludeOfMissingColumn_IsNotFound()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "CREATE INDEX IX_Items_Code ON Items (Code) INCLUDE (Missing)"));
    }

    [TestMethod]
    public void IncludeColumn_IsKeptByRenameAndProtectedFromDrop()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Note TEXT)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Code ON Items (Code) INCLUDE (Note)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "ALTER TABLE Items DROP COLUMN Note"));
        context.Database.ExecuteSqlRaw("ALTER TABLE Items RENAME COLUMN Note TO Memo");

        var included = PragmaRows(context, "index_xinfo", "IX_Items_Code").Single(r => (long)r["key"]! == 0L);
        Assert.AreEqual("Memo", included["name"]);
        StringAssert.Contains(IndexSql(context, "IX_Items_Code"), "INCLUDE (\"Memo\")");
    }

    [TestMethod]
    public void IncludeColumns_SurviveBackupAndRestore()
    {
        using (var source = EmptyContext())
        {
            source.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Note TEXT)");
            source.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Code ON Items (Code DESC) INCLUDE (Note)");
            source.Database.BackupToXml(_file);
        }

        var targetName = $"{DatabaseName}-include-restored";
        try
        {
            using var target = new TestDbContext(SqliteOptionsFor(targetName));
            target.Database.EnsureCreated();
            target.Database.RestoreFromXml(_file);

            var columns = PragmaRows(target, "index_xinfo", "IX_Items_Code");
            CollectionAssert.AreEqual(new[] { "Code", "Note" }, columns.Select(r => (string)r["name"]!).ToArray());
            Assert.AreEqual(1L, columns[0]["desc"]);
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    // ---- index introspection ----

    [TestMethod]
    public void IndexInfo_ListsKeyColumnsInOrder_WithTheirSortOrder()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Rank ON Items (Score DESC, Code)");

        var keys = PragmaRows(context, "index_info", "IX_Items_Rank");
        CollectionAssert.AreEqual(new[] { "Score", "Code" }, keys.Select(r => (string)r["name"]!).ToArray());
        CollectionAssert.AreEqual(new[] { 0L, 1L }, keys.Select(r => (long)r["seqno"]!).ToArray());
        CollectionAssert.AreEqual(new[] { 2L, 1L }, keys.Select(r => (long)r["cid"]!).ToArray());

        var extended = PragmaRows(context, "index_xinfo", "IX_Items_Rank");
        CollectionAssert.AreEqual(new[] { 1L, 0L }, extended.Select(r => (long)r["desc"]!).ToArray());
        Assert.IsTrue(extended.All(r => (long)r["key"]! == 1L));
    }

    [TestMethod]
    public void IndexInfo_UnknownIndex_ReturnsNoRows()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");

        Assert.AreEqual(0, PragmaRows(context, "index_info", "IX_Missing").Count);
    }

    // ---- EF Core model ----

    private static DbContextOptions<DescendingContext> DescendingOptions() =>
        new DbContextOptionsBuilder<DescendingContext>()
            .UseRelationalInMemory(DescendingDatabase, true, RelationalInMemoryCompatibility.Sqlite).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

    private const string DescendingDatabase = "index-support-model";
}

/// <summary>A model with a composite index whose second column sorts descending.</summary>
public sealed class DescendingContext(DbContextOptions<DescendingContext> options) : DbContext(options)
{
    public DbSet<RankedItem> Items => Set<RankedItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<RankedItem>(entity =>
        {
            entity.HasIndex(i => new { i.Code, i.Score }, "IX_Items_Rank").IsDescending(false, true);
        });
}

public sealed class RankedItem
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public int Score { get; set; }
}
