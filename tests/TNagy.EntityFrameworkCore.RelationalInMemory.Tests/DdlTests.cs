using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Shared helpers for DDL tests. Each test starts from an empty database with no model tables.</summary>
public abstract class DdlTestBase : RelationalInMemoryTestBase
{
    protected TestDbContext EmptyContext(bool enforceForeignKeys = true) =>
        new(SqliteOptionsFor(DatabaseName, enforceForeignKeys));

    /// <summary>Runs the statement and returns the engine error code it failed with, or null when it succeeded.</summary>
    protected static RelationalInMemoryErrorCode? FailureOf(DbContext context, string sql)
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

    protected static object? Scalar(DbContext context, string sql)
    {
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    protected static long Count(DbContext context, string table) =>
        (long)Scalar(context, $"SELECT COUNT(*) FROM {table}")!;
}

[TestClass]
public class DdlCompatibilityTests : DdlTestBase
{
    private string _file = string.Empty;

    [TestInitialize]
    public void InitializeFile() => _file = Path.Combine(Path.GetTempPath(), $"rim-ddl-{Guid.NewGuid():N}.xml");

    [TestCleanup]
    public void DeleteFile()
    {
        if (File.Exists(_file))
        {
            File.Delete(_file);
        }
    }

    [TestMethod]
    public void CreateTable_IfNotExists_KeepsExistingTableAndRows()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Name) VALUES ('kept')");

        context.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS Items (Id INTEGER PRIMARY KEY, Other TEXT)");

        var columns = PragmaRows(context, "table_info", "Items").Select(r => (string)r["name"]!).ToList();
        CollectionAssert.AreEqual(new[] { "Id", "Name" }, columns);
        Assert.AreEqual(1L, Count(context, "Items"));
    }

    [TestMethod]
    public void CreateIndex_IfNotExists_IsNoOp_WhenIndexExists()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");
        context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IX_Items_Code ON Items (Code)");

        context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_Items_Code ON Items (Code)");

        var indexes = PragmaRows(context, "index_list", "Items");
        Assert.AreEqual(1, indexes.Count);
        Assert.AreEqual("IX_Items_Code", indexes[0]["name"]);
    }

    [TestMethod]
    public void DropIndex_RemovesIndexFromSchema_AndItsUniqueRule()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Code TEXT)");
        context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IX_Items_Code ON Items (Code)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Code) VALUES ('a')");
        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "INSERT INTO Items (Code) VALUES ('a')"));

        context.Database.ExecuteSqlRaw("DROP INDEX IX_Items_Code");

        Assert.AreEqual(0, PragmaRows(context, "index_list", "Items").Count);
        Assert.IsNull(FailureOf(context, "INSERT INTO Items (Code) VALUES ('a')"));
        Assert.AreEqual(2L, Count(context, "Items"));
    }

    [TestMethod]
    public void DropIndex_IfExists_IsNoOp_WhenMissing()
    {
        using var context = EmptyContext();

        context.Database.ExecuteSqlRaw("DROP INDEX IF EXISTS Nothing_Here");
    }

    [TestMethod]
    public void EfStyleColumnConstraints_NamedPrimaryKey_WithAutoincrement_GeneratesIds()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw(
            """CREATE TABLE "Blogs" ("Id" INTEGER NOT NULL CONSTRAINT "PK_Blogs" PRIMARY KEY AUTOINCREMENT, "Title" TEXT NOT NULL)""");

        context.Database.ExecuteSqlRaw("""INSERT INTO "Blogs" ("Title") VALUES ('first')""");
        context.Database.ExecuteSqlRaw("""INSERT INTO "Blogs" ("Title") VALUES ('second')""");

        Assert.AreEqual(2L, Scalar(context, """SELECT MAX("Id") FROM "Blogs" """));
        var pk = PragmaRows(context, "table_info", "Blogs").Single(r => (long)r["pk"]! == 1L);
        Assert.AreEqual("Id", pk["name"]);
    }

    [TestMethod]
    public void ColumnLevelUnique_IsEnforced_AndListedAsUniqueIndex()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Users (Id INTEGER PRIMARY KEY, Email TEXT NOT NULL UNIQUE)");
        context.Database.ExecuteSqlRaw("INSERT INTO Users (Email) VALUES ('a@example.com')");

        Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(context, "INSERT INTO Users (Email) VALUES ('a@example.com')"));

        var indexes = PragmaRows(context, "index_list", "Users");
        Assert.AreEqual(1, indexes.Count);
        Assert.AreEqual(1L, indexes[0]["unique"]);
    }

    [TestMethod]
    public void ColumnLevelReferences_IsEnforced_AndKeepsOnDeleteAction()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");
        context.Database.ExecuteSqlRaw("CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id) ON DELETE CASCADE)");

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, FailureOf(context, "INSERT INTO Children (ParentId) VALUES (99)"));

        var fk = PragmaRows(context, "foreign_key_list", "Children").Single();
        Assert.AreEqual("Parents", fk["table"]);
        Assert.AreEqual("CASCADE", fk["on_delete"]);
    }

    [TestMethod]
    public void ReferencesWithoutColumnList_ResolvesToPrincipalPrimaryKey()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Code TEXT PRIMARY KEY)");
        context.Database.ExecuteSqlRaw("CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentCode TEXT REFERENCES Parents)");

        var fk = PragmaRows(context, "foreign_key_list", "Children").Single();
        Assert.AreEqual("Code", fk["to"]);
    }

    [TestMethod]
    public void ParameterizedTypeNames_AreAccepted_WithTheirAffinity()
    {
        using var context = EmptyContext();

        context.Database.ExecuteSqlRaw("CREATE TABLE Prices (Id INTEGER PRIMARY KEY, Code VARCHAR(20) NOT NULL, Amount DECIMAL(10, 2))");

        var columns = PragmaRows(context, "table_info", "Prices");
        Assert.AreEqual("TEXT", columns[1]["type"]);
        Assert.AreEqual(1L, columns[1]["notnull"]);
        Assert.AreEqual(3, columns.Count, "DECIMAL(10, 2) must parse as one column");
    }

    [TestMethod]
    public void IntegerPrimaryKey_GeneratesIds_WhenValueIsOmitted()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Name) VALUES ('a')");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Name) VALUES ('b')");

        Assert.AreEqual(2L, Scalar(context, "SELECT MAX(Id) FROM Items"));
    }

    [TestMethod]
    public void IntegerPrimaryKey_DeclaredAsTableConstraint_GeneratesIds()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER, Name TEXT, PRIMARY KEY (Id))");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Name) VALUES ('a')");

        Assert.AreEqual(1L, Scalar(context, "SELECT MAX(Id) FROM Items"));
    }

    [TestMethod]
    public void NamedTableConstraints_KeepTheirNames_InSchema()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw(
            """CREATE TABLE Pairs (Id INTEGER PRIMARY KEY, A TEXT, B TEXT, CONSTRAINT "UQ_Pair" UNIQUE (A, B))""");

        var indexes = PragmaRows(context, "index_list", "Pairs");
        Assert.AreEqual("UQ_Pair", indexes.Single()["name"]);
    }

    [TestMethod]
    public void NamedCheckConstraint_KeepsItsName_InBackup_AndStillEnforces()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("""CREATE TABLE People (Id INTEGER PRIMARY KEY, Age INTEGER, CONSTRAINT "Ck_Age" CHECK (Age >= 0))""");

        context.Database.BackupToXml(_file);

        Assert.IsTrue(File.ReadAllText(_file).Contains("\"Ck_Age\"", StringComparison.Ordinal));
        Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, FailureOf(context, "INSERT INTO People (Age) VALUES (-1)"));
    }

    [TestMethod]
    public void DropTable_OfUnreferencedTable_Succeeds()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");
        context.Database.ExecuteSqlRaw("CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id))");

        context.Database.ExecuteSqlRaw("DROP TABLE Children");
        context.Database.ExecuteSqlRaw("DROP TABLE Parents");

        Assert.IsNull(FailureOf(context, "CREATE TABLE Parents (Id INTEGER PRIMARY KEY)"));
    }

    [TestMethod]
    public void DropTable_OfReferencedTable_SucceedsOnceReferencingRowsAreGone()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");
        context.Database.ExecuteSqlRaw("CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id))");
        context.Database.ExecuteSqlRaw("INSERT INTO Parents (Id) VALUES (1)");
        context.Database.ExecuteSqlRaw("INSERT INTO Children (ParentId) VALUES (1)");

        context.Database.ExecuteSqlRaw("DELETE FROM Children");
        context.Database.ExecuteSqlRaw("DROP TABLE Parents");

        Assert.AreEqual(0L, Count(context, "Children"));
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "DROP TABLE Parents"));
    }

    [TestMethod]
    public void DropTable_OfReferencedTable_IsAllowed_WhenForeignKeysAreOff()
    {
        using var context = EmptyContext(enforceForeignKeys: false);
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");
        context.Database.ExecuteSqlRaw("CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id))");
        context.Database.ExecuteSqlRaw("INSERT INTO Parents (Id) VALUES (1)");
        context.Database.ExecuteSqlRaw("INSERT INTO Children (ParentId) VALUES (1)");

        context.Database.ExecuteSqlRaw("DROP TABLE Parents");

        Assert.AreEqual(1L, Count(context, "Children"));
    }

    [TestMethod]
    public void SchemaRoundTrip_RestoresEveryDeclaredForm()
    {
        const string sourceName = "ddl-roundtrip-source";
        var targetName = $"{DatabaseName}-restored";
        try
        {
            using var sourceCheck = new TestDbContext(SqliteOptionsFor(sourceName));
            using (var source = new TestDbContext(SqliteOptionsFor(sourceName)))
            {
                source.Database.ExecuteSqlRaw(
                    """
                    CREATE TABLE "Orders" (
                        "Id" INTEGER NOT NULL CONSTRAINT "PK_Orders" PRIMARY KEY AUTOINCREMENT,
                        "Code" VARCHAR(16) NOT NULL UNIQUE,
                        "Total" REAL,
                        CONSTRAINT "Ck_Total" CHECK ("Total" IS NULL OR "Total" >= 0)
                    )
                    """);
                source.Database.ExecuteSqlRaw(
                    """
                    CREATE TABLE "Lines" (
                        "OrderId" INTEGER NOT NULL,
                        "Line" INTEGER NOT NULL,
                        "Note" TEXT,
                        PRIMARY KEY ("OrderId", "Line"),
                        CONSTRAINT "FK_Lines_Orders" FOREIGN KEY ("OrderId") REFERENCES "Orders" ("Id") ON DELETE CASCADE
                    )
                    """);
                source.Database.ExecuteSqlRaw("""CREATE TABLE "Tags" ("Id" INTEGER PRIMARY KEY, "OrderId" INTEGER REFERENCES "Orders" ("Id") ON DELETE SET NULL, "Label" TEXT)""");
                source.Database.ExecuteSqlRaw("""CREATE INDEX "IX_Lines_Note" ON "Lines" ("Note") WHERE "Note" IS NOT NULL""");
                source.Database.ExecuteSqlRaw("""CREATE UNIQUE INDEX "UX_Tags_Label" ON "Tags" ("Label")""");
                source.Database.BackupToXml(_file);
            }

            using var target = new TestDbContext(SqliteOptionsFor(targetName));
            target.Database.RestoreFromXml(_file);

            foreach (var table in new[] { "Orders", "Lines", "Tags" })
            {
                CollectionAssert.AreEqual(
                    PragmaRows(sourceCheck, "table_info", table).Select(Flatten).ToList(),
                    PragmaRows(target, "table_info", table).Select(Flatten).ToList(),
                    $"table_info of {table}");
                CollectionAssert.AreEqual(
                    PragmaRows(sourceCheck, "foreign_key_list", table).Select(Flatten).ToList(),
                    PragmaRows(target, "foreign_key_list", table).Select(Flatten).ToList(),
                    $"foreign_key_list of {table}");
                CollectionAssert.AreEqual(
                    PragmaRows(sourceCheck, "index_list", table).Select(Flatten).ToList(),
                    PragmaRows(target, "index_list", table).Select(Flatten).ToList(),
                    $"index_list of {table}");
            }

            // The restored schema enforces what the source declared.
            Assert.AreEqual(RelationalInMemoryErrorCode.CheckViolation, FailureOf(target, """INSERT INTO "Orders" ("Code", "Total") VALUES ('x', -5)"""));
            target.Database.ExecuteSqlRaw("""INSERT INTO "Orders" ("Code") VALUES ('x')""");
            Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(target, """INSERT INTO "Orders" ("Code") VALUES ('x')"""));
            Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, FailureOf(target, """INSERT INTO "Lines" ("OrderId", "Line") VALUES (42, 1)"""));
            target.Database.ExecuteSqlRaw("""INSERT INTO "Tags" ("Label") VALUES ('a')""");
            Assert.AreEqual(RelationalInMemoryErrorCode.UniqueViolation, FailureOf(target, """INSERT INTO "Tags" ("Label") VALUES ('a')"""));
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(sourceName);
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    private static string Flatten(Dictionary<string, object?> row) =>
        string.Join("|", row.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => $"{kv.Key}={kv.Value}"));
}

[TestClass]
public class DdlErrorTests : DdlTestBase
{
    [TestMethod]
    public void CreateTable_DuplicateName_IsRejected_AndLeavesTheExistingTable()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT)");
        context.Database.ExecuteSqlRaw("INSERT INTO Items (Name) VALUES ('kept')");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "CREATE TABLE Items (Id INTEGER PRIMARY KEY)"));

        Assert.AreEqual(1L, Count(context, "Items"));
        Assert.AreEqual(2, PragmaRows(context, "table_info", "Items").Count);
    }

    [TestMethod]
    public void CreateTable_DuplicateColumn_IsSyntaxError()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, FailureOf(context, "CREATE TABLE T (Id INTEGER, id TEXT)"));
    }

    [TestMethod]
    public void CreateTable_TwoPrimaryKeys_IsSyntaxError_AndNoTableIsCreated()
    {
        using var context = EmptyContext();

        Assert.AreEqual(
            RelationalInMemoryErrorCode.SyntaxError,
            FailureOf(context, "CREATE TABLE T (Id INTEGER PRIMARY KEY, Other INTEGER, PRIMARY KEY (Other))"));

        Assert.IsNull(FailureOf(context, "CREATE TABLE T (Id INTEGER)"), "a rejected definition must not leave a table behind");
    }

    [TestMethod]
    public void CreateTable_PrimaryKeyOnUnknownColumn_IsNotFound()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "CREATE TABLE T (Id INTEGER, PRIMARY KEY (Missing))"));
    }

    [TestMethod]
    public void CreateTable_UniqueConstraintOnUnknownColumn_IsNotFound()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "CREATE TABLE T (Id INTEGER, UNIQUE (Missing))"));
    }

    [TestMethod]
    public void CreateTable_ForeignKeyFromUnknownColumn_IsNotFound()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");

        Assert.AreEqual(
            RelationalInMemoryErrorCode.NotFound,
            FailureOf(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, FOREIGN KEY (Missing) REFERENCES Parents (Id))"));
    }

    [TestMethod]
    public void CreateTable_ForeignKeyColumnCountMismatch_IsInvalidValue()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (A INTEGER, B INTEGER, PRIMARY KEY (A, B))");

        Assert.AreEqual(
            RelationalInMemoryErrorCode.InvalidValue,
            FailureOf(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, PA INTEGER, FOREIGN KEY (PA) REFERENCES Parents (A, B))"));
    }

    [TestMethod]
    public void CreateTable_ForeignKeyToUnknownPrincipalColumn_IsNotFound()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");

        Assert.AreEqual(
            RelationalInMemoryErrorCode.NotFound,
            FailureOf(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Code))"));
    }

    [TestMethod]
    public void CreateTable_ReferencesWithoutColumnList_ToMissingTable_IsNotFound()
    {
        using var context = EmptyContext();

        Assert.AreEqual(
            RelationalInMemoryErrorCode.NotFound,
            FailureOf(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Nowhere)"));
    }

    [TestMethod]
    public void CreateTable_ReferencesWithoutColumnList_ToTableWithoutKey_IsInvalidValue()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Name TEXT)");

        Assert.AreEqual(
            RelationalInMemoryErrorCode.InvalidValue,
            FailureOf(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentName TEXT REFERENCES Parents)"));
    }

    [TestMethod]
    public void CreateTable_IndexNameAlreadyUsedByAnotherTable_IsRejected()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE A (Id INTEGER PRIMARY KEY, X TEXT, CONSTRAINT \"IX_Shared\" UNIQUE (X))");

        Assert.AreEqual(
            RelationalInMemoryErrorCode.NotSupported,
            FailureOf(context, "CREATE TABLE B (Id INTEGER PRIMARY KEY, Y TEXT, CONSTRAINT \"IX_Shared\" UNIQUE (Y))"));
    }

    [TestMethod]
    public void CreateTable_UnterminatedTypeArguments_IsSyntaxError()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, FailureOf(context, "CREATE TABLE T (Id INTEGER, Code VARCHAR(20"));
    }

    [TestMethod]
    public void CreateTable_ConstraintNameWithoutAConstraint_IsSyntaxError()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, FailureOf(context, "CREATE TABLE T (Id INTEGER, CONSTRAINT \"x\" FOO)"));
    }

    [TestMethod]
    public void CreateTable_DefaultValue_IsAccepted_AndAppliedOnInsert()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY, Qty INTEGER DEFAULT 1)");

        context.Database.ExecuteSqlRaw("INSERT INTO T (Id) VALUES (1)");

        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT Qty FROM T WHERE Id = 1";
        Assert.AreEqual(1L, Convert.ToInt64(command.ExecuteScalar()));
    }

    [TestMethod]
    public void CreateTable_Unbalanced_IsSyntaxError()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, FailureOf(context, "CREATE TABLE T (Id INTEGER PRIMARY KEY"));
    }

    [TestMethod]
    public void CreateTable_TemporaryOrVirtual_IsNotSupported()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "CREATE TEMP TABLE T (Id INTEGER)"));
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "CREATE VIRTUAL TABLE T USING fts5(x)"));
    }

    [TestMethod]
    public void CreateView_AndTrigger_NeedTheirTargets()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "CREATE TRIGGER G AFTER INSERT ON T BEGIN SELECT 1; END"));
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "CREATE TRIGGER G INSTEAD OF INSERT ON T BEGIN SELECT 1; END"));
    }

    [TestMethod]
    public void AlterTable_UnknownAction_IsRejected()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY)");

        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, FailureOf(context, "ALTER TABLE T FROBNICATE Extra"));
    }

    [TestMethod]
    public void CreateIndex_DuplicateName_IsRejected()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY, A TEXT, B TEXT)");
        context.Database.ExecuteSqlRaw("CREATE INDEX IX_T ON T (A)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "CREATE INDEX IX_T ON T (B)"));
    }

    [TestMethod]
    public void CreateIndex_NameOfAnExistingTable_IsRejected()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY, A TEXT)");
        context.Database.ExecuteSqlRaw("CREATE TABLE U (Id INTEGER PRIMARY KEY, A TEXT)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "CREATE INDEX U ON T (A)"));
    }

    [TestMethod]
    public void CreateIndex_IfNotExists_CanBeRepeated()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY, A TEXT)");

        Assert.IsNull(FailureOf(context, "CREATE INDEX IF NOT EXISTS IX_T ON T (A)"));
        Assert.IsNull(FailureOf(context, "CREATE INDEX IF NOT EXISTS IX_T ON T (A)"));
    }

    [TestMethod]
    public void CreateIndex_OnMissingTable_IsNotFound()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "CREATE INDEX IX_Missing ON Nowhere (A)"));
    }

    [TestMethod]
    public void CreateIndex_OnMissingColumn_IsNotFound()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY, A TEXT)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "CREATE INDEX IX_T ON T (Missing)"));
    }

    [TestMethod]
    public void DropTable_Missing_IsNotFound_AndIfExistsIsNoOp()
    {
        using var context = EmptyContext();

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "DROP TABLE Nowhere"));
        Assert.IsNull(FailureOf(context, "DROP TABLE IF EXISTS Nowhere"));
    }

    [TestMethod]
    public void DropIndex_Missing_IsNotFound()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY, A TEXT)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, FailureOf(context, "DROP INDEX Nowhere"));
    }

    [TestMethod]
    public void DropTable_ReferencedByRows_IsForeignKeyViolation_AndTableRemains()
    {
        using var context = EmptyContext();
        context.Database.ExecuteSqlRaw("CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");
        context.Database.ExecuteSqlRaw("CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id) ON DELETE CASCADE)");
        context.Database.ExecuteSqlRaw("INSERT INTO Parents (Id) VALUES (1)");
        context.Database.ExecuteSqlRaw("INSERT INTO Children (ParentId) VALUES (1)");

        Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, FailureOf(context, "DROP TABLE Parents"));

        Assert.AreEqual(1L, Count(context, "Parents"));
        Assert.AreEqual(1L, Count(context, "Children"));
    }

    [TestMethod]
    public void Schema_Failures_RollBackWithTheTransaction()
    {
        using var context = EmptyContext();
        context.Database.OpenConnection();
        using var transaction = context.Database.BeginTransaction();
        context.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY)");

        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, FailureOf(context, "CREATE TABLE T (Id INTEGER PRIMARY KEY)"));

        transaction.Rollback();
        Assert.IsNull(FailureOf(context, "CREATE TABLE T (Id INTEGER PRIMARY KEY)"));
    }
}
