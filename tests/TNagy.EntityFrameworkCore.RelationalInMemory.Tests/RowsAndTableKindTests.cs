using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Triggers that skip rows, set-returning functions, age(), append-only tables and FTS5.</summary>
[TestClass]
public class RowsAndTableKindTests : SqlFeatureTestBase
{
    private TestDbContext Open(RelationalInMemoryCompatibility dialect)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    [TestMethod]
    public void BeforeTrigger_ReturningNull_SkipsTheRow()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(context, "CREATE TABLE s (id int primary key)");
        Exec(context, "CREATE FUNCTION odd() RETURNS trigger AS $$ BEGIN IF NEW.id % 2 = 0 THEN RETURN NULL; END IF; RETURN NEW; END $$ LANGUAGE plpgsql");
        Exec(context, "CREATE TRIGGER tr BEFORE INSERT ON s FOR EACH ROW EXECUTE FUNCTION odd()");

        Assert.AreEqual(2, context.Database.ExecuteSqlRaw("INSERT INTO s VALUES (1), (2), (3)"));
        AssertRows(Read(context, "SELECT id FROM s ORDER BY id"), "1", "3");

        Exec(context, "CREATE FUNCTION keep() RETURNS trigger AS $$ BEGIN RETURN NULL; END $$ LANGUAGE plpgsql");
        Exec(context, "CREATE TRIGGER nodelete BEFORE DELETE ON s FOR EACH ROW EXECUTE FUNCTION keep()");
        Assert.AreEqual(0, context.Database.ExecuteSqlRaw("DELETE FROM s"));
        AssertRows(Read(context, "SELECT COUNT(*) FROM s"), "2");
    }

    [TestMethod]
    public void SetReturningFunctions_AndAge()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Exec(context, "CREATE TABLE t (id int primary key, name text)");
        Exec(context, "INSERT INTO t VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        Exec(context, "CREATE FUNCTION above(x int) RETURNS TABLE(id int, name text) AS $$ SELECT id, name FROM t WHERE id > x $$ LANGUAGE sql");
        Exec(context, "CREATE FUNCTION upto(x int) RETURNS SETOF int AS $$ BEGIN FOR i IN 1..x LOOP RETURN NEXT i; END LOOP; END $$ LANGUAGE plpgsql");
        Exec(context, "CREATE FUNCTION pairs() RETURNS TABLE(k int, v text) AS $$ BEGIN RETURN QUERY SELECT id, name FROM t WHERE id = 1; k := 9; v := 'z'; RETURN NEXT; END $$ LANGUAGE plpgsql");

        AssertRows(Read(context, "SELECT a.name FROM above(1) AS a ORDER BY a.id"), "b", "c");
        AssertRows(Read(context, "SELECT SUM(upto) FROM upto(4)"), "10");
        AssertRows(Read(context, "SELECT age(timestamp '2026-03-05', timestamp '2025-01-01')"), "1 year 2 mons 4 days");
    }

    [TestMethod]
    public void AppendOnlyAndFts5Tables()
    {
        using var sqlServer = Open(RelationalInMemoryCompatibility.SqlServer);
        Exec(sqlServer, "CREATE TABLE ledger (id int primary key, n int) WITH (LEDGER = ON (APPEND_ONLY = ON))");
        Exec(sqlServer, "INSERT INTO ledger VALUES (1, 1)");
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ExpectEngineError(sqlServer, "UPDATE ledger SET n = 2").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ExpectEngineError(sqlServer, "DELETE FROM ledger").Code);
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ExpectEngineError(sqlServer, "TRUNCATE TABLE ledger").Code);

        Exec(sqlServer, "DROP TABLE ledger");
        using var sqlite = Open(RelationalInMemoryCompatibility.Sqlite);
        Exec(sqlite, "CREATE VIRTUAL TABLE docs USING fts5(title, body, tokenize = 'porter')");
        Exec(sqlite, "INSERT INTO docs VALUES ('Fox', 'the quick brown fox'), ('Dog', 'a lazy dog')");
        AssertRows(Read(sqlite, "SELECT title FROM docs WHERE docs MATCH 'quick fox'"), "Fox");
        AssertRows(Read(sqlite, "SELECT title FROM docs WHERE docs MATCH 'fox OR dog' ORDER BY title"), "Dog", "Fox");
    }
}
