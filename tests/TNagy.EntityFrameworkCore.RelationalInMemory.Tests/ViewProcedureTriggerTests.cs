using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Views: named queries expanded in FROM, with OR REPLACE and DROP.</summary>
[TestClass]
public class ViewTests : SqlFeatureTestBase
{
    private static void Setup(DbContext context)
    {
        Exec(context, "CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
        Exec(context, "INSERT INTO people (id, name, age) VALUES (1, 'Ann', 34), (2, 'Bob', 17), (3, 'Cy', 52)");
    }

    [TestMethod]
    public void View_SelectsFromTheDefiningQuery()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE VIEW adults AS SELECT id, name FROM people WHERE age >= 18");
        AssertRows(Read(context, "SELECT name FROM adults ORDER BY id"), "Ann", "Cy");
    }

    [TestMethod]
    public void View_ReflectsLaterChangesToItsTables()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE VIEW adults AS SELECT name FROM people WHERE age >= 18");
        Exec(context, "INSERT INTO people (id, name, age) VALUES (4, 'Dee', 40)");
        AssertRowsUnordered(Read(context, "SELECT name FROM adults"), "Ann", "Cy", "Dee");
    }

    [TestMethod]
    public void View_ColumnListRenamesTheColumns()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE VIEW named (who, years) AS SELECT name, age FROM people");
        AssertRows(Read(context, "SELECT years FROM named WHERE who = 'Bob'"), "17");
    }

    [TestMethod]
    public void View_CanBeJoinedAndUsedByAnotherView()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE VIEW adults AS SELECT id, name FROM people WHERE age >= 18");
        Exec(context, "CREATE VIEW adult_names AS SELECT name FROM adults");
        AssertRows(Read(context, "SELECT a.name FROM adult_names a JOIN people p ON p.name = a.name WHERE p.age > 40"), "Cy");
    }

    [TestMethod]
    public void CreateView_WithoutOrReplaceRejectsAnExistingView()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE VIEW v AS SELECT name FROM people");
        var error = ExpectEngineError(context, "CREATE VIEW v AS SELECT id FROM people");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void CreateOrReplaceView_ChangesTheDefinition()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE VIEW v AS SELECT name FROM people");
        Exec(context, "CREATE OR REPLACE VIEW v AS SELECT age FROM people WHERE id = 1");
        AssertRows(Read(context, "SELECT * FROM v"), "34");
    }

    [TestMethod]
    public void DropView_RemovesItAndIfExistsIsQuiet()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE VIEW v AS SELECT name FROM people");
        Exec(context, "DROP VIEW v");
        Exec(context, "DROP VIEW IF EXISTS v");
        var error = ExpectEngineError(context, "SELECT * FROM v");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, error.Code);
    }

    [TestMethod]
    public void CreateView_RejectsAColumnListOfTheWrongLength()
    {
        using var context = OpenEngine();
        Setup(context);
        var error = ExpectEngineError(context, "CREATE VIEW v (only_one) AS SELECT id, name FROM people");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void CreateView_CannotShareANameWithATable()
    {
        using var context = OpenEngine();
        Setup(context);
        var error = ExpectEngineError(context, "CREATE VIEW people AS SELECT 1");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }
}

/// <summary>Stored procedures: EXEC and CALL with positional, named and default arguments.</summary>
[TestClass]
public class ProcedureTests : SqlFeatureTestBase
{
    private static void Setup(DbContext context)
    {
        Exec(context, "CREATE TABLE items (id INTEGER PRIMARY KEY, label TEXT, qty INTEGER)");
    }

    [TestMethod]
    public void Procedure_RunsItsBodyWithPositionalArguments()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE PROCEDURE add_item (@id INTEGER, @label TEXT) AS BEGIN INSERT INTO items (id, label, qty) VALUES (@id, @label, 1); END");
        Exec(context, "EXEC add_item 1, 'pen'");
        Exec(context, "CALL add_item(2, 'cup')");
        AssertRows(Read(context, "SELECT label FROM items ORDER BY id"), "pen", "cup");
    }

    [TestMethod]
    public void Procedure_NamedArgumentsAndDefaults()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE PROCEDURE add_item (@id INTEGER, @label TEXT, @qty INTEGER = 5) AS INSERT INTO items (id, label, qty) VALUES (@id, @label, @qty)");
        Exec(context, "EXEC add_item @label = 'box', @id = 7");
        AssertRows(Read(context, "SELECT id, label, qty FROM items"), "7|box|5");
    }

    [TestMethod]
    public void Procedure_ReturnsItsLastResultSet()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3), (2, 'cup', 9)");
        Exec(context, "CREATE PROCEDURE big (@min INTEGER) AS BEGIN UPDATE items SET qty = qty + 1 WHERE qty >= @min; SELECT label FROM items WHERE qty >= @min ORDER BY id; END");
        AssertRows(Read(context, "EXEC big 5"), "cup");
    }

    [TestMethod]
    public void Procedure_MissingArgumentWithoutDefaultIsAnError()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE PROCEDURE add_item (@id INTEGER, @label TEXT) AS INSERT INTO items (id, label, qty) VALUES (@id, @label, 1)");
        var error = ExpectEngineError(context, "EXEC add_item 1");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }

    [TestMethod]
    public void Procedure_UnknownNameIsNotFound()
    {
        using var context = OpenEngine();
        var error = ExpectEngineError(context, "EXEC nothing_here");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotFound, error.Code);
    }

    [TestMethod]
    public void Procedure_CallingItselfStopsAtTheNestingLimit()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE PROCEDURE loop_forever AS EXEC loop_forever");
        var error = ExpectEngineError(context, "EXEC loop_forever");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }

    [TestMethod]
    public void Procedure_DeclaredOutputParameterIsNotSupported()
    {
        using var context = OpenEngine();
        var error = ExpectEngineError(context, "CREATE PROCEDURE p (@x INTEGER OUTPUT) AS SELECT 1");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }
}

/// <summary>Row-level triggers: BEFORE and AFTER, with NEW and OLD, WHEN conditions and DROP.</summary>
[TestClass]
public class TriggerTests : SqlFeatureTestBase
{
    private static void Setup(DbContext context)
    {
        Exec(context, "CREATE TABLE items (id INTEGER PRIMARY KEY, label TEXT, qty INTEGER)");
        Exec(context, "CREATE TABLE audit (seq INTEGER PRIMARY KEY AUTOINCREMENT, action TEXT, item INTEGER, detail TEXT)");
    }

    [TestMethod]
    public void AfterInsert_ReadsNewValues()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE TRIGGER trg_ins AFTER INSERT ON items BEGIN INSERT INTO audit (action, item, detail) VALUES ('insert', NEW.id, NEW.label); END");
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3)");
        AssertRows(Read(context, "SELECT action, item, detail FROM audit"), "insert|1|pen");
    }

    [TestMethod]
    public void AfterUpdate_ReadsOldAndNewValues()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3)");
        Exec(context, "CREATE TRIGGER trg_upd AFTER UPDATE ON items BEGIN INSERT INTO audit (action, item, detail) VALUES ('update', NEW.id, CAST(OLD.qty AS TEXT) || '->' || CAST(NEW.qty AS TEXT)); END");
        Exec(context, "UPDATE items SET qty = 8 WHERE id = 1");
        AssertRows(Read(context, "SELECT detail FROM audit"), "3->8");
    }

    [TestMethod]
    public void AfterDelete_ReadsOldValues()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3)");
        Exec(context, "CREATE TRIGGER trg_del AFTER DELETE ON items BEGIN INSERT INTO audit (action, item, detail) VALUES ('delete', OLD.id, OLD.label); END");
        Exec(context, "DELETE FROM items WHERE id = 1");
        AssertRows(Read(context, "SELECT action, item, detail FROM audit"), "delete|1|pen");
    }

    [TestMethod]
    public void WhenCondition_DecidesWhetherTheBodyRuns()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE TRIGGER trg_big AFTER INSERT ON items WHEN (NEW.qty > 10) BEGIN INSERT INTO audit (action, item, detail) VALUES ('big', NEW.id, NULL); END");
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3), (2, 'crate', 50)");
        AssertRows(Read(context, "SELECT action, item FROM audit"), "big|2");
    }

    [TestMethod]
    public void BeforeInsert_RunsBeforeTheRowIsWritten()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE TRIGGER trg_before BEFORE INSERT ON items BEGIN INSERT INTO audit (action, item, detail) VALUES ('before', NEW.id, (SELECT COUNT(*) FROM items)); END");
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3)");
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (2, 'cup', 2)");
        AssertRows(Read(context, "SELECT item, detail FROM audit ORDER BY seq"), "1|0", "2|1");
    }

    [TestMethod]
    public void DropTrigger_StopsItFiring()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE TRIGGER trg AFTER INSERT ON items BEGIN INSERT INTO audit (action, item, detail) VALUES ('x', NEW.id, NULL); END");
        Exec(context, "DROP TRIGGER trg");
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3)");
        AssertRows(Read(context, "SELECT COUNT(*) FROM audit"), "0");
    }

    [TestMethod]
    public void DropTable_RemovesItsTriggers()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE TRIGGER trg AFTER INSERT ON items BEGIN INSERT INTO audit (action, item, detail) VALUES ('x', NEW.id, NULL); END");
        Exec(context, "DROP TABLE items");
        Exec(context, "CREATE TABLE items (id INTEGER PRIMARY KEY, label TEXT, qty INTEGER)");
        Exec(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3)");
        AssertRows(Read(context, "SELECT COUNT(*) FROM audit"), "0");
    }

    [TestMethod]
    public void InsteadOfTrigger_IsNotSupported()
    {
        using var context = OpenEngine();
        Setup(context);
        var error = ExpectEngineError(context, "CREATE TRIGGER trg INSTEAD OF INSERT ON items BEGIN SELECT 1; END");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }

    [TestMethod]
    public void RecursiveTrigger_StopsAtTheNestingLimit()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE TRIGGER trg AFTER INSERT ON items BEGIN INSERT INTO items (id, label, qty) VALUES (NEW.id + 1, 'again', 0); END");
        var error = ExpectEngineError(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3)");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, error.Code);
    }

    [TestMethod]
    public void OldIsNotAvailableOnInsert()
    {
        using var context = OpenEngine();
        Setup(context);
        Exec(context, "CREATE TRIGGER trg AFTER INSERT ON items BEGIN INSERT INTO audit (action, item, detail) VALUES ('x', OLD.id, NULL); END");
        var error = ExpectEngineError(context, "INSERT INTO items (id, label, qty) VALUES (1, 'pen', 3)");
        Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
    }
}

/// <summary>A backup keeps views, procedures and triggers, and a restore recreates them.</summary>
[TestClass]
public class ObjectBackupTests : SqlFeatureTestBase
{
    [TestMethod]
    public void Backup_RestoresViewsProceduresAndTriggers()
    {
        var file = Path.Combine(Path.GetTempPath(), $"rim-objects-{Guid.NewGuid():N}.xml");
        try
        {
            using (var source = OpenEngine())
            {
                Exec(source, "CREATE TABLE items (id INTEGER PRIMARY KEY, label TEXT)");
                Exec(source, "CREATE TABLE audit (seq INTEGER PRIMARY KEY AUTOINCREMENT, item INTEGER)");
                Exec(source, "CREATE VIEW labels AS SELECT label FROM items");
                Exec(source, "CREATE PROCEDURE add_item (@id INTEGER, @label TEXT) AS INSERT INTO items (id, label) VALUES (@id, @label)");
                Exec(source, "CREATE TRIGGER trg AFTER INSERT ON items BEGIN INSERT INTO audit (item) VALUES (NEW.id); END");
                source.Database.BackupToXml(file);
            }

            using var target = OpenEngine(DatabaseName + "-restored");
            target.Database.EnsureCreated();
            target.Database.RestoreFromXml(file);

            Exec(target, "EXEC add_item 4, 'lamp'");
            AssertRows(Read(target, "SELECT label FROM labels"), "lamp");
            AssertRows(Read(target, "SELECT item FROM audit"), "4");
        }
        finally
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }
}
