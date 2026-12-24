using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Variables and control flow, OUTPUT, and INSTEAD OF, statement-level and row-changing triggers.</summary>
[TestClass]
public class ProceduralFeatureTests : SqlFeatureTestBase
{
    private TestDbContext Open(RelationalInMemoryCompatibility dialect = RelationalInMemoryCompatibility.SqlServer)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        Exec(context, "CREATE TABLE t (id int primary key, name varchar(20), n int)");
        Exec(context, "CREATE TABLE log (id int identity primary key, what varchar(50))");
        return context;
    }

    [TestMethod]
    public void Output_ReturnsTheInsertedAndDeletedRows()
    {
        using var context = Open();
        AssertRows(Read(context, "INSERT INTO t OUTPUT inserted.id, inserted.name VALUES (1, 'a', 1)"), "1|a");
        AssertRows(Read(context, "UPDATE t SET name = 'b' OUTPUT deleted.name, inserted.name WHERE id = 1"), "a|b");
        AssertRows(
            Read(context, "MERGE INTO t USING (SELECT 1 AS k UNION ALL SELECT 2) s ON t.id = s.k "
                + "WHEN MATCHED THEN UPDATE SET n = 9 WHEN NOT MATCHED THEN INSERT (id, name, n) VALUES (s.k, 'new', 0) "
                + "OUTPUT $action, inserted.id"),
            "UPDATE|1",
            "INSERT|2");
        AssertRows(Read(context, "DELETE FROM t OUTPUT deleted.id WHERE id = 2"), "2");
    }

    [TestMethod]
    public void Procedures_HaveVariables_ControlFlow_AndOutputParameters()
    {
        using var context = Open();
        Exec(context, "CREATE PROCEDURE fill @count int, @total int OUTPUT AS BEGIN "
            + "DECLARE @i int = 0; SET @total = 0; "
            + "WHILE @i < 100 BEGIN SET @i = @i + 1; IF @i > @count BREAK; "
            + "INSERT INTO t VALUES (@i, 'x', @i); SET @total = @total + @i; END; "
            + "SELECT @total = SUM(n) FROM t; "
            + "IF @total > 5 INSERT INTO log (what) VALUES ('big') ELSE INSERT INTO log (what) VALUES ('small'); "
            + "END");

        var connection = context.Database.GetDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "EXEC fill 4, @sum OUTPUT";
        var sum = command.CreateParameter();
        sum.ParameterName = "@sum";
        sum.Direction = ParameterDirection.Output;
        command.Parameters.Add(sum);
        command.ExecuteNonQuery();

        Assert.AreEqual(10L, sum.Value);
        AssertRows(Read(context, "SELECT what FROM log"), "big");
    }

    [TestMethod]
    public void RaisedErrors_UndoTheStatement()
    {
        using var context = Open();
        Exec(context, "CREATE PROCEDURE boom AS BEGIN INSERT INTO t VALUES (1, 'a', 1); THROW 50000, 'no', 1; END");

        var error = ExpectEngineError(context, "EXEC boom");

        StringAssert.Contains(error.Message, "no");
        AssertRows(Read(context, "SELECT COUNT(*) FROM t"), "0");
    }

    [TestMethod]
    public void StatementTriggers_ReadInsertedAndDeleted()
    {
        using var context = Open();
        Exec(context, "CREATE TRIGGER audit ON t AFTER INSERT, UPDATE AS BEGIN "
            + "INSERT INTO log (what) SELECT CONCAT(name, ':', (SELECT COUNT(*) FROM deleted)) FROM inserted; END");

        Exec(context, "INSERT INTO t VALUES (1, 'a', 1), (2, 'b', 2)");
        Exec(context, "UPDATE t SET n = 0 WHERE id = 2");

        AssertRows(Read(context, "SELECT what FROM log ORDER BY id"), "a:0", "b:0", "b:1");
    }

    [TestMethod]
    public void InsteadOfTriggers_MakeAViewWritable()
    {
        using var context = Open(RelationalInMemoryCompatibility.Sqlite);
        Exec(context, "CREATE VIEW v AS SELECT id, name FROM t");
        Exec(context, "CREATE TRIGGER vi INSTEAD OF INSERT ON v BEGIN INSERT INTO t VALUES (NEW.id, upper(NEW.name), 0); END");
        Exec(context, "CREATE TRIGGER vd INSTEAD OF DELETE ON v BEGIN UPDATE t SET n = -1 WHERE id = OLD.id; END");

        Exec(context, "INSERT INTO v VALUES (1, 'a')");
        Exec(context, "DELETE FROM v WHERE id = 1");

        AssertRows(Read(context, "SELECT id, name, n FROM t"), "1|A|-1");
    }

    [TestMethod]
    public void BeforeTriggers_CanChangeTheNewRow()
    {
        using var context = Open(RelationalInMemoryCompatibility.MySql);
        Exec(context, "CREATE TRIGGER clean BEFORE INSERT ON t FOR EACH ROW SET NEW.name = UPPER(NEW.name)");
        Exec(context, "CREATE TRIGGER positive BEFORE UPDATE ON t FOR EACH ROW BEGIN "
            + "IF NEW.n < 0 SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'negative'; END");

        Exec(context, "INSERT INTO t VALUES (1, 'a', 1)");
        StringAssert.Contains(ExpectEngineError(context, "UPDATE t SET n = -5").Message, "negative");

        AssertRows(Read(context, "SELECT name, n FROM t"), "A|1");
    }
}
