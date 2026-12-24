using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Globalization;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// The rules of the dialects added after the first six. DuckDB is compared with a live DuckDB database. The H2 and HSQLDB
/// expectations were recorded from real H2 2.3.232 and HSQLDB 2.7.4 servers, with the statements of each test. Firebird,
/// Redshift and Snowflake have no server available to the tests: their rules follow their documentation and are not
/// verified against a server.
/// </summary>
[TestClass]
public class DialectConformanceTests : RelationalInMemoryTestBase
{
    private const RelationalInMemoryCompatibility DuckDb = RelationalInMemoryCompatibility.DuckDb;
    private const RelationalInMemoryCompatibility H2 = RelationalInMemoryCompatibility.H2;
    private const RelationalInMemoryCompatibility HsqlDb = RelationalInMemoryCompatibility.HsqlDb;
    private const RelationalInMemoryCompatibility Derby = RelationalInMemoryCompatibility.Derby;
    private const RelationalInMemoryCompatibility Redshift = RelationalInMemoryCompatibility.Redshift;
    private const RelationalInMemoryCompatibility Snowflake = RelationalInMemoryCompatibility.Snowflake;

    private TestDbContext ContextFor(RelationalInMemoryCompatibility compatibility, bool enforceForeignKeys = true)
    {
        var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, enforceForeignKeys, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.OpenConnection();
        return context;
    }

    /// <summary>Formats a value for comparison. A boolean is written as 1 or 0, which is how the engine reads every boolean.</summary>
    private static string Cell(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL",
    };

    private static List<string> Rows(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            var values = new List<string>();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                values.Add(Cell(reader.IsDBNull(i) ? null : reader.GetValue(i)));
            }

            rows.Add(string.Join("|", values));
        }

        return rows;
    }

    private static void Run(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static RelationalInMemoryException EngineError(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            for (var current = exception; current is not null; current = current.InnerException)
            {
                if (current is RelationalInMemoryException engine)
                {
                    return engine;
                }
            }

            throw;
        }

        Assert.Fail("Expected the statement to fail.");
        throw new InvalidOperationException();
    }

    private static void CreateItems(DbContext context)
    {
        Run(context, "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name VARCHAR NOT NULL, Price INTEGER, Note VARCHAR)");
        Run(context, "INSERT INTO Items (Id, Name, Price, Note) VALUES (1, 'pen', 3, 'blue'), (2, 'cup', 7, NULL), (3, 'ink', 3, 'black'), (4, 'box', 12, NULL)");
    }

    [TestMethod]
    public void DuckDb_Emulation_MatchesRealDuckDbResults()
    {
        // The reference is a live DuckDB database. The same statements run on both, and the rows must match.
        var queries = new[]
        {
            "SELECT Name FROM Items ORDER BY Note, Name",
            "SELECT Name FROM Items ORDER BY Note DESC, Name",
            "SELECT Name FROM Items ORDER BY Id LIMIT 2 OFFSET 1",
            "SELECT Price, COUNT(*) FROM Items GROUP BY Price ORDER BY Price",
            "SELECT 7 / 2, CAST(2.5 AS INTEGER), CAST(-1.5 AS INTEGER)",
            "SELECT 'abc' = 'abc  ', 'a' = 'A', 'x' LIKE 'X'",
            "SELECT 1 / 0",
            "SELECT SUBSTRING('abc', 0, 2)",
        };

        using var reference = new DuckDBConnection("Data Source=:memory:");
        reference.Open();
        using (var create = reference.CreateCommand())
        {
            create.CommandText = "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name VARCHAR NOT NULL, Price INTEGER, Note VARCHAR)";
            create.ExecuteNonQuery();
            create.CommandText = "INSERT INTO Items (Id, Name, Price, Note) VALUES (1, 'pen', 3, 'blue'), (2, 'cup', 7, NULL), (3, 'ink', 3, 'black'), (4, 'box', 12, NULL)";
            create.ExecuteNonQuery();
        }

        using var emulator = ContextFor(DuckDb);
        CreateItems(emulator);

        foreach (var sql in queries)
        {
            using var command = reference.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var expected = new List<string>();
            while (reader.Read())
            {
                var values = new List<string>();
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    values.Add(Cell(reader.IsDBNull(i) ? null : reader.GetValue(i)));
                }

                expected.Add(string.Join("|", values));
            }

            CollectionAssert.AreEqual(expected, Rows(emulator, sql), sql);
        }
    }

    [TestMethod]
    public void DuckDb_DivisionByZero_IsInfinity_AndNullsSortLastInBothDirections()
    {
        using var context = ContextFor(DuckDb);
        CreateItems(context);

        CollectionAssert.AreEqual(new[] { "Infinity" }, Rows(context, "SELECT 1 / 0"));
        CollectionAssert.AreEqual(new[] { "box", "cup" }, Rows(context, "SELECT Name FROM Items WHERE Note IS NULL ORDER BY Note, Name"));
        CollectionAssert.AreEqual(new[] { "pen", "ink", "box", "cup" }, Rows(context, "SELECT Name FROM Items ORDER BY Note DESC, Name"));
    }

    [TestMethod]
    public void H2_Emulation_MatchesRecordedH2Results()
    {
        // Recorded from H2 2.3.232 in its default mode.
        using var context = ContextFor(H2);
        CreateItems(context);

        Run(context, "CREATE TABLE Words (V VARCHAR(5))");
        Run(context, "INSERT INTO Words (V) VALUES ('x'), (NULL)");
        CollectionAssert.AreEqual(new[] { "NULL", "x" }, Rows(context, "SELECT V FROM Words ORDER BY V"));
        CollectionAssert.AreEqual(new[] { "0|0" }, Rows(context, "SELECT 'abc' = 'abc  ', 'a' = 'A'"));
        CollectionAssert.AreEqual(new[] { "2|3|-2" }, Rows(context, "SELECT CAST(1.5 AS INTEGER), CAST(2.5 AS INTEGER), CAST(-1.5 AS INTEGER)"));
        CollectionAssert.AreEqual(new[] { "3" }, Rows(context, "SELECT 7 / 2"));
        CollectionAssert.AreEqual(new[] { "ab|NULL" }, Rows(context, "SELECT CONCAT('a', NULL, 'b'), 'a' || NULL"));
        CollectionAssert.AreEqual(new[] { "ab" }, Rows(context, "SELECT SUBSTRING('abc', 0, 2)"));
        CollectionAssert.AreEqual(new[] { "1|0" }, Rows(context, "SELECT TRUE, FALSE"));
    }

    [TestMethod]
    public void H2_Errors_CarryTheH2ErrorCodes()
    {
        using var context = ContextFor(H2);
        Run(context, "CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");
        Run(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id), Qty INTEGER CHECK (Qty > 0), Name VARCHAR(3) NOT NULL)");
        Run(context, "INSERT INTO Parents (Id) VALUES (1)");

        var duplicate = EngineError(() => Run(context, "INSERT INTO Parents (Id) VALUES (1)"));
        Assert.AreEqual((23505, "23505"), (duplicate.ErrorCode, duplicate.SqlState));

        var orphan = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (1, 99, 1, 'a')"));
        Assert.AreEqual((23506, "23506"), (orphan.ErrorCode, orphan.SqlState));

        var notNull = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (2, 1, 1, NULL)"));
        Assert.AreEqual((23502, "23502"), (notNull.ErrorCode, notNull.SqlState));

        var check = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (3, 1, -1, 'a')"));
        Assert.AreEqual((23513, "23513"), (check.ErrorCode, check.SqlState));

        var tooLong = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (4, 1, 1, 'abcd')"));
        Assert.AreEqual((22001, "22001"), (tooLong.ErrorCode, tooLong.SqlState));

        var missing = EngineError(() => Run(context, "SELECT * FROM NoSuchTable"));
        Assert.AreEqual((42102, "42S02"), (missing.ErrorCode, missing.SqlState));
    }

    [TestMethod]
    public void HsqlDb_Emulation_MatchesRecordedHsqlDbResults()
    {
        // Recorded from HSQLDB 2.7.4. HSQLDB needs a FROM clause for a row-less SELECT, so the recording used FROM (VALUES(0)).
        using var context = ContextFor(HsqlDb);
        CreateItems(context);

        Run(context, "CREATE TABLE Words (V VARCHAR(5))");
        Run(context, "INSERT INTO Words (V) VALUES ('x'), (NULL)");
        CollectionAssert.AreEqual(new[] { "NULL", "x" }, Rows(context, "SELECT V FROM Words ORDER BY V"));
        CollectionAssert.AreEqual(new[] { "1|0" }, Rows(context, "SELECT 'abc' = 'abc  ', 'a' = 'A'"));
        CollectionAssert.AreEqual(new[] { "1|2|-1" }, Rows(context, "SELECT CAST(1.5 AS INTEGER), CAST(2.5 AS INTEGER), CAST(-1.5 AS INTEGER)"));
        CollectionAssert.AreEqual(new[] { "3" }, Rows(context, "SELECT 7 / 2"));
        CollectionAssert.AreEqual(new[] { "NULL|NULL" }, Rows(context, "SELECT CONCAT('a', NULL, 'b'), 'a' || NULL"));
        CollectionAssert.AreEqual(new[] { "a" }, Rows(context, "SELECT SUBSTRING('abc', 0, 2)"));
    }

    [TestMethod]
    public void HsqlDb_Errors_CarryTheHsqlDbErrorCodes()
    {
        using var context = ContextFor(HsqlDb);
        Run(context, "CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");
        Run(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id), Qty INTEGER CHECK (Qty > 0), Name VARCHAR(3) NOT NULL)");
        Run(context, "INSERT INTO Parents (Id) VALUES (1)");

        var duplicate = EngineError(() => Run(context, "INSERT INTO Parents (Id) VALUES (1)"));
        Assert.AreEqual((-104, "23505"), (duplicate.ErrorCode, duplicate.SqlState));

        var orphan = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (1, 99, 1, 'a')"));
        Assert.AreEqual((-177, "23503"), (orphan.ErrorCode, orphan.SqlState));

        var notNull = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (2, 1, 1, NULL)"));
        Assert.AreEqual((-10, "23502"), (notNull.ErrorCode, notNull.SqlState));

        var check = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (3, 1, -1, 'a')"));
        Assert.AreEqual((-157, "23513"), (check.ErrorCode, check.SqlState));

        var tooLong = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (4, 1, 1, 'abcd')"));
        Assert.AreEqual((3401, "22001"), (tooLong.ErrorCode, tooLong.SqlState));

        var missing = EngineError(() => Run(context, "SELECT * FROM NoSuchTable"));
        Assert.AreEqual((-5501, "42501"), (missing.ErrorCode, missing.SqlState));
    }

    [TestMethod]
    [DataRow(Redshift)]
    [DataRow(Snowflake)]
    [DataRow(RelationalInMemoryCompatibility.Doris)]
    public void KeysAndChecks_AreDeclared_ButNotEnforced(RelationalInMemoryCompatibility compatibility)
    {
        // Redshift and Snowflake accept these statements and do not reject duplicate keys, orphan rows or broken checks.
        using var context = ContextFor(compatibility);
        Run(context, "CREATE TABLE Parents (Id INTEGER PRIMARY KEY, Code VARCHAR(10) UNIQUE)");
        Run(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id), Qty INTEGER CHECK (Qty > 0), Name VARCHAR(10) NOT NULL)");

        Run(context, "INSERT INTO Parents (Id, Code) VALUES (1, 'a')");
        Run(context, "INSERT INTO Parents (Id, Code) VALUES (1, 'b')");
        Run(context, "INSERT INTO Parents (Id, Code) VALUES (2, 'a')");
        Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (1, 99, -5, 'x')");

        CollectionAssert.AreEqual(new[] { "3" }, Rows(context, "SELECT COUNT(*) FROM Parents"));
        CollectionAssert.AreEqual(new[] { "1" }, Rows(context, "SELECT COUNT(*) FROM Children"));

        // A deleted parent leaves its children behind, as the database does not enforce the foreign key.
        Run(context, "DELETE FROM Parents WHERE Id = 1");
        CollectionAssert.AreEqual(new[] { "1" }, Rows(context, "SELECT COUNT(*) FROM Children"));

        // NOT NULL is enforced in both dialects.
        var notNull = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (2, 1, 1, NULL)"));
        Assert.AreEqual(RelationalInMemoryErrorCode.NotNullViolation, notNull.Code);
    }

    [TestMethod]
    public void Firebird_Rules_FollowTheDocumentedDialect()
    {
        // Not verified against a Firebird server. The rules follow Firebird 3.0 and later: BOOLEAN, TRUE and FALSE, FETCH FIRST and NULLs first.
        using var context = ContextFor(RelationalInMemoryCompatibility.Firebird);
        Run(context, "CREATE TABLE Samples (Id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, Value VARCHAR(5), Flag BOOLEAN)");
        Run(context, "INSERT INTO Samples (Value, Flag) VALUES ('b', TRUE), (NULL, FALSE), ('a', FALSE)");

        CollectionAssert.AreEqual(new[] { "NULL", "a", "b" }, Rows(context, "SELECT Value FROM Samples ORDER BY Value"));
        CollectionAssert.AreEqual(new[] { "1", "2", "3" }, Rows(context, "SELECT Id FROM Samples ORDER BY Id"));
        CollectionAssert.AreEqual(new[] { "a" }, Rows(context, "SELECT Value FROM Samples WHERE Value IS NOT NULL ORDER BY Value OFFSET 0 ROWS FETCH FIRST 1 ROWS ONLY"));
    }

    [TestMethod]
    public void Derby_Emulation_MatchesRecordedDerbyResults()
    {
        // Recorded from Apache Derby 10.17.1.0 (embedded) with the statements of each assertion.
        using var context = ContextFor(Derby);
        CreateItems(context);

        CollectionAssert.AreEqual(new[] { "ink", "pen", "box", "cup" }, Rows(context, "SELECT Name FROM Items ORDER BY Note, Name"));
        CollectionAssert.AreEqual(new[] { "box", "cup", "pen", "ink" }, Rows(context, "SELECT Name FROM Items ORDER BY Note DESC, Name"));
        CollectionAssert.AreEqual(new[] { "2", "3" }, Rows(context, "SELECT Id FROM Items ORDER BY Id OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY"));
        CollectionAssert.AreEqual(new[] { "1|0" }, Rows(context, "SELECT 'abc' = 'abc  ', 'a' = 'A'"));
        CollectionAssert.AreEqual(new[] { "3|2|-1" }, Rows(context, "SELECT 7 / 2, CAST(2.5 AS INTEGER), CAST(-1.5 AS INTEGER)"));
        CollectionAssert.AreEqual(new[] { "NULL" }, Rows(context, "SELECT 'a' || CAST(NULL AS VARCHAR(2))"));
        CollectionAssert.AreEqual(new[] { "1|0" }, Rows(context, "SELECT TRUE, FALSE"));
    }

    [TestMethod]
    public void Derby_Errors_CarryTheDerbySqlStates()
    {
        using var context = ContextFor(Derby);
        Run(context, "CREATE TABLE Parents (Id INTEGER PRIMARY KEY)");
        Run(context, "CREATE TABLE Children (Id INTEGER PRIMARY KEY, ParentId INTEGER REFERENCES Parents (Id), Qty INTEGER CHECK (Qty > 0), Name VARCHAR(3) NOT NULL)");
        Run(context, "INSERT INTO Parents (Id) VALUES (1)");

        var duplicate = EngineError(() => Run(context, "INSERT INTO Parents (Id) VALUES (1)"));
        Assert.AreEqual((30000, "23505"), (duplicate.ErrorCode, duplicate.SqlState));

        var orphan = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (1, 99, 1, 'a')"));
        Assert.AreEqual((30000, "23503"), (orphan.ErrorCode, orphan.SqlState));

        var notNull = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (2, 1, 1, NULL)"));
        Assert.AreEqual((30000, "23502"), (notNull.ErrorCode, notNull.SqlState));

        var check = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (3, 1, -1, 'a')"));
        Assert.AreEqual((30000, "23513"), (check.ErrorCode, check.SqlState));

        var tooLong = EngineError(() => Run(context, "INSERT INTO Children (Id, ParentId, Qty, Name) VALUES (4, 1, 1, 'abcd')"));
        Assert.AreEqual((30000, "22001"), (tooLong.ErrorCode, tooLong.SqlState));

        var missing = EngineError(() => Run(context, "SELECT * FROM NoSuchTable"));
        Assert.AreEqual((30000, "42X05"), (missing.ErrorCode, missing.SqlState));
    }
}
