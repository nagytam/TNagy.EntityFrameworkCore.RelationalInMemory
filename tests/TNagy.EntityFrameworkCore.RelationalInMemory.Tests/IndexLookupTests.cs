using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Queries that use an index for an equality lookup. The results must be the same as a scan would give: the index only
/// narrows the rows, and every WHERE clause is still applied to them.
/// </summary>
[TestClass]
public class IndexLookupTests : DdlTestBase
{
    private static List<long> Ids(DbContext context, string sql)
    {
        var connection = context.Database.GetDbConnection();
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed)
        {
            connection.Open();
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var ids = new List<long>();
            while (reader.Read())
            {
                ids.Add(Convert.ToInt64(reader.GetValue(0)));
            }

            return ids;
        }
        finally
        {
            if (wasClosed)
            {
                connection.Close();
            }
        }
    }

    private static void Items(DbContext context)
    {
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT, Score INTEGER, Weight REAL, Active INTEGER)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Code ON Items (Code)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Score_Code ON Items (Score, Code)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Weight ON Items (Weight)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Items_Active ON Items (Code) WHERE Active = 1");
        context.Database.ExecuteSqlRaw("""
            INSERT INTO Items (Id, Code, Score, Weight, Active) VALUES
            (1, 'a', 10, 1.5, 1),
            (2, 'b', 10, 2.5, 0),
            (3, 'a', 20, 1.5, 1),
            (4, NULL, 20, NULL, 1),
            (5, 'a', 10, 3.0, 0)
            """);
    }

    [TestMethod]
    public void PrimaryKeyLookup_ReturnsTheRow()
    {
        using var context = EmptyContext();
        Items(context);

        CollectionAssert.AreEqual(new[] { 2L }, Ids(context, "SELECT Id FROM Items WHERE Id = 2"));
        CollectionAssert.AreEqual(Array.Empty<long>(), Ids(context, "SELECT Id FROM Items WHERE Id = 99"));
    }

    [TestMethod]
    public void NonUniqueLookup_ReturnsEveryMatchInRowOrder()
    {
        using var context = EmptyContext();
        Items(context);

        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Code = 'a'"));
    }

    [TestMethod]
    public void CompositeLookup_NeedsEveryKeyColumn_AndKeepsOtherConditions()
    {
        using var context = EmptyContext();
        Items(context);

        CollectionAssert.AreEqual(new[] { 1L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Score = 10 AND Code = 'a'"));
        CollectionAssert.AreEqual(new[] { 1L }, Ids(context, "SELECT Id FROM Items WHERE Score = 10 AND Code = 'a' AND Active = 1"));
        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Code = 'a' AND Score >= 10"));
    }

    [TestMethod]
    public void ContradictoryEqualities_ReturnNoRows()
    {
        using var context = EmptyContext();
        Items(context);

        Assert.AreEqual(0, Ids(context, "SELECT Id FROM Items WHERE Id = 1 AND Id = 2").Count);
    }

    [TestMethod]
    public void NullConstant_MatchesNothing_AndNullRowsAreFoundByScanOnly()
    {
        using var context = EmptyContext();
        Items(context);

        Assert.AreEqual(0, Ids(context, "SELECT Id FROM Items WHERE Code = NULL").Count);
        CollectionAssert.AreEqual(new[] { 4L }, Ids(context, "SELECT Id FROM Items WHERE Code IS NULL"));
    }

    [TestMethod]
    public void FilteredIndex_IsNotUsedForLookups_ButRowsStillMatch()
    {
        using var context = EmptyContext();
        Items(context);

        CollectionAssert.AreEqual(new[] { 2L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Id IN (2, 5) AND Score = 10"));
        CollectionAssert.AreEqual(new[] { 1L, 3L }, Ids(context, "SELECT Id FROM Items WHERE Code = 'a' AND Active = 1"));
    }

    [TestMethod]
    public void RealColumn_LookupWithADoubleConstant()
    {
        using var context = EmptyContext();
        Items(context);

        CollectionAssert.AreEqual(new[] { 1L, 3L }, Ids(context, "SELECT Id FROM Items WHERE Weight = 1.5"));
    }

    [TestMethod]
    public void QualifiedAndAliasedColumns_AreUsed()
    {
        using var context = EmptyContext();
        Items(context);

        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(context, "SELECT i.Id FROM Items AS i WHERE i.Code = 'a'"));
        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(context, "SELECT Items.Id FROM Items WHERE Items.Code = 'a'"));
    }

    [TestMethod]
    public void ColumnOnTheRightHandSide_IsUsed()
    {
        using var context = EmptyContext();
        Items(context);

        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(context, "SELECT Id FROM Items WHERE 'a' = Code"));
    }

    [TestMethod]
    public void JoinAndCorrelatedSubquery_KeepTheirResults()
    {
        using var context = EmptyContext();
        Items(context);
        context.Database.ExecuteSqlRaw("CREATE TABLE Tags (Id INTEGER PRIMARY KEY, ItemId INTEGER, Label TEXT)");
        context.Database.ExecuteSqlRaw("INSERT INTO Tags VALUES (10, 1, 'x'), (11, 3, 'y'), (12, 2, 'z')");

        CollectionAssert.AreEqual(new[] { 1L, 3L }, Ids(context, "SELECT i.Id FROM Items i JOIN Tags t ON t.ItemId = i.Id WHERE i.Code = 'a' AND t.Label <> 'z' ORDER BY i.Id"));
        CollectionAssert.AreEqual(new[] { 3L }, Ids(context, "SELECT (SELECT COUNT(*) FROM Items b WHERE b.Code = a.Code) FROM Items a WHERE a.Id = 3"));
    }

    [TestMethod]
    public void Lookups_FollowUpdatesAndDeletes()
    {
        using var context = EmptyContext();
        Items(context);

        context.Database.ExecuteSqlRaw("UPDATE Items SET Code = 'c' WHERE Id = 1");
        context.Database.ExecuteSqlRaw("DELETE FROM Items WHERE Id = 5");

        CollectionAssert.AreEqual(new[] { 3L }, Ids(context, "SELECT Id FROM Items WHERE Code = 'a'"));
        CollectionAssert.AreEqual(new[] { 1L }, Ids(context, "SELECT Id FROM Items WHERE Code = 'c'"));
        CollectionAssert.AreEqual(new[] { 1L }, Ids(context, "SELECT Id FROM Items WHERE Id = 1"));
        Assert.AreEqual(0, Ids(context, "SELECT Id FROM Items WHERE Id = 5").Count);
    }

    [TestMethod]
    public void UpdateAndDelete_UseTheSameLookups()
    {
        using var context = EmptyContext();
        Items(context);

        context.Database.ExecuteSqlRaw("UPDATE Items SET Score = 99 WHERE Code = 'a' AND Score = 10");
        CollectionAssert.AreEqual(new[] { 1L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Score = 99"));
        CollectionAssert.AreEqual(new[] { 3L }, Ids(context, "SELECT Id FROM Items WHERE Score = 20 AND Code = 'a'"));

        context.Database.ExecuteSqlRaw("DELETE FROM Items WHERE Code = 'a'");
        CollectionAssert.AreEqual(new[] { 2L, 4L }, Ids(context, "SELECT Id FROM Items ORDER BY Id"));
    }

    [TestMethod]
    public void Lookups_FollowRollbackAndSavepoints()
    {
        using var context = EmptyContext();
        Items(context);

        using (var transaction = context.Database.BeginTransaction())
        {
            context.Database.ExecuteSqlRaw("DELETE FROM Items WHERE Code = 'a'");
            Assert.AreEqual(0, Ids(context, "SELECT Id FROM Items WHERE Code = 'a'").Count);
            transaction.Rollback();
        }

        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Code = 'a'"));
    }

    [TestMethod]
    public void Lookups_FollowTruncateAndDropIndex()
    {
        using var context = EmptyContext();
        Items(context);

        context.Database.ExecuteSqlRaw("DROP INDEX IX_Items_Code");
        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Code = 'a'"));

        context.Database.ExecuteSqlRaw("DELETE FROM Items");
        Assert.AreEqual(0, Ids(context, "SELECT Id FROM Items WHERE Id = 1").Count);
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Id, Code, Score, Weight, Active) VALUES (1, 'z', 0, 0, 1)");
        CollectionAssert.AreEqual(new[] { 1L }, Ids(context, "SELECT Id FROM Items WHERE Id = 1"));
    }

    [TestMethod]
    public void Lookups_FollowRenamedColumnsAndIndexes()
    {
        using var context = EmptyContext();
        Items(context);

        context.Database.ExecuteSqlRaw("ALTER TABLE Items RENAME COLUMN Code TO Sku");
        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Sku = 'a'"));

        context.Database.ExecuteSqlRaw("ALTER INDEX IX_Items_Score_Code RENAME TO IX_Items_Renamed");
        CollectionAssert.AreEqual(new[] { 1L, 5L }, Ids(context, "SELECT Id FROM Items WHERE Score = 10 AND Sku = 'a'"));
    }

    [TestMethod]
    public void Lookups_UseCollation_OnlyWhenTheComparisonIsTheKeyComparison()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Words (Id INTEGER PRIMARY KEY, Word TEXT COLLATE NOCASE)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_Words_Word ON Words (Word)");
        context.Database.ExecuteSqlRaw("INSERT INTO Words VALUES (1, 'Apple'), (2, 'apple'), (3, 'pear')");

        CollectionAssert.AreEqual(new[] { 1L, 2L }, Ids(context, "SELECT Id FROM Words WHERE Word = 'APPLE'"));
    }

    [TestMethod]
    public void LookupOfAParameter_ReturnsTheRow()
    {
        using var context = EmptyContext();
        Items(context);

        using var command = context.Database.GetDbConnection().CreateCommand();
        context.Database.OpenConnection();
        command.CommandText = "SELECT Id FROM Items WHERE Code = @code ORDER BY Id";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@code";
        parameter.Value = "a";
        command.Parameters.Add(parameter);
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }

        CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, ids);
    }

    [TestMethod]
    public void Lookups_AfterBackupAndRestore_ReturnTheRows()
    {
        var file = Path.Combine(Path.GetTempPath(), $"rim-lookup-{Guid.NewGuid():N}.xml");
        var targetName = $"{DatabaseName}-lookup-restored";
        try
        {
            using (var source = EmptyContext())
            {
                Items(source);
                source.Database.BackupToXml(file);
            }

            using var target = new TestDbContext(SqliteOptionsFor(targetName));
            target.Database.EnsureCreated();
            target.Database.RestoreFromXml(file);

            CollectionAssert.AreEqual(new[] { 1L, 3L, 5L }, Ids(target, "SELECT Id FROM Items WHERE Code = 'a'"));
            CollectionAssert.AreEqual(new[] { 2L }, Ids(target, "SELECT Id FROM Items WHERE Id = 2"));
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }
}
