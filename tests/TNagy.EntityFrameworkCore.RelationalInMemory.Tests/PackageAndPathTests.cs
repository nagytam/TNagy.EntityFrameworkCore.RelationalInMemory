using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Package variables, collection methods, English stemming and quantified graph paths.</summary>
[TestClass]
public class PackageAndPathTests : SqlFeatureTestBase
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
    public void PackageVariables_KeepTheirValuesForTheConnection()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(context, "CREATE PACKAGE BODY counter AS total NUMBER := 10; "
            + "PROCEDURE add_one IS BEGIN total := total + 1; END; FUNCTION current_total RETURN number IS BEGIN RETURN total; END; END counter;");
        Exec(context, "BEGIN counter.add_one; counter.add_one; END;");
        AssertRows(Read(context, "SELECT counter.current_total() FROM dual"), "12");

        using var other = Open(RelationalInMemoryCompatibility.Oracle);
        AssertRows(Read(other, "SELECT counter.current_total() FROM dual"), "10");
    }

    [TestMethod]
    public void Collections_CanBeExtendedChangedAndCleared()
    {
        using var context = Open(RelationalInMemoryCompatibility.Oracle);
        Exec(context, "CREATE TABLE t (a number, b number)");
        Exec(context, "DECLARE TYPE nums IS TABLE OF number; v nums := nums(1, 2); BEGIN v.EXTEND; v(3) := 7; v(1) := 5; "
            + "IF v.EXISTS(3) THEN INSERT INTO t VALUES (v.COUNT, v(1) + v(3)); END IF; v.TRIM(2); INSERT INTO t VALUES (v.COUNT, v(1)); "
            + "v.DELETE; INSERT INTO t VALUES (v.COUNT, 0); END;");
        AssertRows(Read(context, "SELECT a, b FROM t ORDER BY a"), "0|0", "1|5", "3|12");
    }

    [TestMethod]
    public void TextSearch_StemsEnglish_AndGraphPathsRepeat()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        AssertRows(Read(context, "SELECT to_tsvector('The dogs were running quickly') @@ to_tsquery('dog & run')"), "1");

        Exec(context, "CREATE TABLE n (id int primary key)");
        Exec(context, "CREATE TABLE e (id int primary key, a int, b int)");
        Exec(context, "INSERT INTO n VALUES (1), (2), (3), (4)");
        Exec(context, "INSERT INTO e VALUES (1, 1, 2), (2, 2, 3), (3, 3, 4), (4, 1, 3)");
        Exec(context, "CREATE PROPERTY GRAPH g VERTEX TABLES (n KEY (id)) EDGE TABLES (e KEY (id) SOURCE KEY (a) REFERENCES n (id) DESTINATION KEY (b) REFERENCES n (id))");

        AssertRows(Read(context, "SELECT t FROM GRAPH_TABLE (g MATCH (x)-[]->{2,3}(y) WHERE x.id = 1 COLUMNS (y.id AS t)) ORDER BY t"), "3", "4", "4");
        AssertRows(Read(context, "SELECT t FROM GRAPH_TABLE (g MATCH ANY SHORTEST (x)-[]->{1,3}(y) WHERE x.id = 1 COLUMNS (y.id AS t)) ORDER BY t"), "2", "3", "4");
    }
}
