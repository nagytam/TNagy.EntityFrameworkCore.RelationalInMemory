using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Tests of the emulated dialects: SQL text, paging, identity, NULL and text rules, errors and types.</summary>
[TestClass]
public class CompatibilityTests : RelationalInMemoryTestBase
{
    private const RelationalInMemoryCompatibility Sqlite = RelationalInMemoryCompatibility.Sqlite;

    private static readonly RelationalInMemoryCompatibility[] AllDialects = Enum.GetValues<RelationalInMemoryCompatibility>();

    private TestDbContext ContextFor(RelationalInMemoryCompatibility compatibility, string? database = null)
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(database ?? DatabaseName, true, compatibility).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        var context = new TestDbContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    private static List<object?> Scalars(DbContext context, string sql)
    {
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<object?>();
        while (reader.Read())
        {
            values.Add(reader.IsDBNull(0) ? null : reader.GetValue(0));
        }

        return values;
    }

    private static Exception? FailureOf(DbContext context, string sql)
    {
        try
        {
            context.Database.ExecuteSqlRaw(sql);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static RelationalInMemoryException EngineError(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is RelationalInMemoryException engine)
            {
                return engine;
            }
        }

        Assert.Fail($"Expected a RelationalInMemoryException but got {exception}.");
        throw new InvalidOperationException();
    }

    /// <summary>
    /// Runs the entity workflow in every value of the enum, so a dialect added to the enum is covered without a new DataRow.
    /// A failure names the dialect.
    /// </summary>
    [TestMethod]
    public void AllDialects_RunTheSameEntityWorkflow()
    {
        foreach (var compatibility in AllDialects)
        {
            try
            {
                EveryDialect_RunsTheSameEntityWorkflow(compatibility);
            }
            catch (Exception exception)
            {
                throw new AssertFailedException($"{compatibility}: {exception.Message}", exception);
            }
        }
    }

    /// <summary>Round-trips a backup in every value of the enum. A failure names the dialect.</summary>
    [TestMethod]
    public void AllDialects_RoundTripBackups()
    {
        foreach (var compatibility in AllDialects)
        {
            try
            {
                Backup_RoundTrips_InEveryDialect(compatibility);
            }
            catch (Exception exception)
            {
                throw new AssertFailedException($"{compatibility}: {exception.Message}", exception);
            }
        }
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql)]
    [DataRow(RelationalInMemoryCompatibility.SqlServer)]
    [DataRow(RelationalInMemoryCompatibility.MySql)]
    [DataRow(RelationalInMemoryCompatibility.MariaDb)]
    [DataRow(RelationalInMemoryCompatibility.Oracle)]
    [DataRow(RelationalInMemoryCompatibility.Db2)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite)]
    [DataRow(RelationalInMemoryCompatibility.Firebird)]
    [DataRow(RelationalInMemoryCompatibility.DuckDb)]
    [DataRow(RelationalInMemoryCompatibility.H2)]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb)]
    [DataRow(RelationalInMemoryCompatibility.Redshift)]
    [DataRow(RelationalInMemoryCompatibility.Snowflake)]
    [DataRow(RelationalInMemoryCompatibility.Derby)]
    [DataRow(RelationalInMemoryCompatibility.CockroachDb)]
    [DataRow(RelationalInMemoryCompatibility.TiDb)]
    [DataRow(RelationalInMemoryCompatibility.SapHana)]
    [DataRow(RelationalInMemoryCompatibility.Teradata)]
    [DataRow(RelationalInMemoryCompatibility.Informix)]
    [DataRow(RelationalInMemoryCompatibility.Databricks)]
    [DataRow(RelationalInMemoryCompatibility.AzureSynapse)]
    [DataRow(RelationalInMemoryCompatibility.Sybase)]
    [DataRow(RelationalInMemoryCompatibility.Ingres)]
    [DataRow(RelationalInMemoryCompatibility.Doris)]
    public void EveryDialect_RunsTheSameEntityWorkflow(RelationalInMemoryCompatibility compatibility)
    {
        using var context = ContextFor(compatibility, $"{DatabaseName}-{compatibility}");
        var customer = new Customer { Name = "Alice" };
        context.Customers.Add(customer);
        context.SaveChanges();
        context.Orders.Add(new Order { CustomerId = customer.Id });
        context.SaveChanges();
        context.Orders.Single().Lines.Add(new OrderLine { Quantity = 2 });
        context.SaveChanges();

        Assert.IsTrue(customer.Id > 0, "identity values are generated");
        Assert.AreEqual("Alice", context.Customers.Include(c => c.Orders).Single().Name);

        // The order references the customer with ON DELETE RESTRICT, so the raw delete is rejected where keys are enforced.
        // Redshift, Snowflake, Databricks, Azure Synapse and Doris declare the foreign key without enforcing it, so the delete goes through there.
        var failure = FailureOf(context, "DELETE FROM Customers");
        if (compatibility is RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.Snowflake
            or RelationalInMemoryCompatibility.Databricks or RelationalInMemoryCompatibility.AzureSynapse
            or RelationalInMemoryCompatibility.Doris)
        {
            Assert.IsNull(failure, "the foreign key is declared but not enforced");
        }
        else
        {
            Assert.AreEqual(RelationalInMemoryErrorCode.ForeignKeyViolation, EngineError(failure).Code);
        }
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql, @"LIMIT @p\d*\s+OFFSET @p\d*", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.SqlServer, @"OFFSET @p\d* ROWS\s+FETCH NEXT @p\d* ROWS ONLY", "[Customers]")]
    [DataRow(RelationalInMemoryCompatibility.MySql, @"LIMIT @p\d*\s+OFFSET @p\d*", "`Customers`")]
    [DataRow(RelationalInMemoryCompatibility.MariaDb, @"LIMIT @p\d*\s+OFFSET @p\d*", "`Customers`")]
    [DataRow(RelationalInMemoryCompatibility.Oracle, @"OFFSET [@:]p\d* ROWS\s+FETCH NEXT [@:]p\d* ROWS ONLY", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.Db2, @"OFFSET @p\d* ROWS\s+FETCH FIRST @p\d* ROWS ONLY", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.Sqlite, @"LIMIT @p\d*\s+OFFSET @p\d*", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.Firebird, @"OFFSET @p\d* ROWS\s+FETCH FIRST @p\d* ROWS ONLY", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.DuckDb, @"LIMIT @p\d*\s+OFFSET @p\d*", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.H2, @"LIMIT @p\d*\s+OFFSET @p\d*", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb, @"LIMIT @p\d*\s+OFFSET @p\d*", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.Redshift, @"LIMIT @p\d*\s+OFFSET @p\d*", "\"Customers\"")]
    [DataRow(RelationalInMemoryCompatibility.Snowflake, @"LIMIT @p\d*\s+OFFSET @p\d*", "\"Customers\"")]
    public void Paging_And_Identifiers_UseTheDialectSyntax(RelationalInMemoryCompatibility compatibility, string paging, string quotedTable)
    {
        using var context = ContextFor(compatibility);
        var sql = context.Customers.OrderBy(c => c.Id).Skip(1).Take(2).ToQueryString();

        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(sql, paging), sql);
        StringAssert.Contains(sql, quotedTable, sql);
    }

    [TestMethod]
    public void Paging_Works_InEveryDialect()
    {
        foreach (var compatibility in AllDialects)
        {
            using var context = ContextFor(compatibility, $"{DatabaseName}-{compatibility}");
            context.Customers.AddRange(Enumerable.Range(1, 5).Select(i => new Customer { Name = $"C{i}" }));
            context.SaveChanges();

            var names = context.Customers.OrderBy(c => c.Id).Skip(1).Take(2).Select(c => c.Name).ToList();

            CollectionAssert.AreEqual(new[] { "C2", "C3" }, names, compatibility.ToString());
        }
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql, 0)]
    [DataRow(RelationalInMemoryCompatibility.SqlServer, 1)]
    [DataRow(RelationalInMemoryCompatibility.MySql, 1)]
    [DataRow(RelationalInMemoryCompatibility.MariaDb, 1)]
    [DataRow(RelationalInMemoryCompatibility.Oracle, 0)]
    [DataRow(RelationalInMemoryCompatibility.Db2, 0)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite, 1)]
    [DataRow(RelationalInMemoryCompatibility.Firebird, 1)]
    [DataRow(RelationalInMemoryCompatibility.DuckDb, 0)]
    [DataRow(RelationalInMemoryCompatibility.H2, 1)]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb, 1)]
    [DataRow(RelationalInMemoryCompatibility.Redshift, 0)]
    [DataRow(RelationalInMemoryCompatibility.Snowflake, 0)]
    public void NullsSort_FirstOrLast_AsTheDialect(RelationalInMemoryCompatibility compatibility, int nullFirst)
    {
        using var context = ContextFor(compatibility);
        context.Database.ExecuteSqlRaw("CREATE TABLE Samples (Value INTEGER)");
        context.Database.ExecuteSqlRaw("INSERT INTO Samples (Value) VALUES (2), (NULL), (1)");

        var values = Scalars(context, "SELECT Value FROM Samples ORDER BY Value");

        // nullFirst is 1 when NULL sorts before the other values, which is index 0 in the result.
        Assert.AreEqual(nullFirst == 1, values[0] is null);
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql, 0)]
    [DataRow(RelationalInMemoryCompatibility.SqlServer, 1)]
    [DataRow(RelationalInMemoryCompatibility.MySql, 1)]
    [DataRow(RelationalInMemoryCompatibility.MariaDb, 1)]
    [DataRow(RelationalInMemoryCompatibility.Oracle, 0)]
    [DataRow(RelationalInMemoryCompatibility.Db2, 0)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite, 0)]
    [DataRow(RelationalInMemoryCompatibility.Firebird, 0)]
    [DataRow(RelationalInMemoryCompatibility.DuckDb, 0)]
    [DataRow(RelationalInMemoryCompatibility.H2, 0)]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb, 0)]
    [DataRow(RelationalInMemoryCompatibility.Redshift, 0)]
    [DataRow(RelationalInMemoryCompatibility.Snowflake, 0)]
    public void TextEquality_IgnoresCase_OnlyInSqlServerAndMySqlFamily(RelationalInMemoryCompatibility compatibility, long expected)
    {
        using var context = ContextFor(compatibility);
        context.Database.ExecuteSqlRaw("CREATE TABLE Words (Name VARCHAR(20))");
        context.Database.ExecuteSqlRaw("INSERT INTO Words (Name) VALUES ('ABC')");

        var count = Scalars(context, "SELECT COUNT(*) FROM Words WHERE Name = 'abc'").Single();

        Assert.AreEqual(expected, Convert.ToInt64(count));
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.Oracle, 1)]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql, 0)]
    [DataRow(RelationalInMemoryCompatibility.SqlServer, 0)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite, 0)]
    [DataRow(RelationalInMemoryCompatibility.Firebird, 0)]
    [DataRow(RelationalInMemoryCompatibility.DuckDb, 0)]
    [DataRow(RelationalInMemoryCompatibility.H2, 0)]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb, 0)]
    [DataRow(RelationalInMemoryCompatibility.Redshift, 0)]
    [DataRow(RelationalInMemoryCompatibility.Snowflake, 0)]
    public void EmptyString_IsNull_OnlyInOracle(RelationalInMemoryCompatibility compatibility, long nulls)
    {
        using var context = ContextFor(compatibility);
        context.Database.ExecuteSqlRaw("CREATE TABLE Notes (Body VARCHAR(20))");
        context.Database.ExecuteSqlRaw("INSERT INTO Notes (Body) VALUES ('')");

        Assert.AreEqual(nulls, Convert.ToInt64(Scalars(context, "SELECT COUNT(*) FROM Notes WHERE Body IS NULL").Single()));
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.SqlServer, true)]
    [DataRow(RelationalInMemoryCompatibility.MySql, true)]
    [DataRow(RelationalInMemoryCompatibility.Oracle, true)]
    [DataRow(RelationalInMemoryCompatibility.Db2, true)]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql, true)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite, false)]
    [DataRow(RelationalInMemoryCompatibility.Firebird, true)]
    [DataRow(RelationalInMemoryCompatibility.DuckDb, false)]
    [DataRow(RelationalInMemoryCompatibility.H2, true)]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb, true)]
    [DataRow(RelationalInMemoryCompatibility.Redshift, true)]
    [DataRow(RelationalInMemoryCompatibility.Snowflake, true)]
    public void SizedText_RejectsLongerValues_ExceptInSqlite(RelationalInMemoryCompatibility compatibility, bool enforced)
    {
        using var context = ContextFor(compatibility);
        context.Database.ExecuteSqlRaw("CREATE TABLE Codes (Code VARCHAR(3))");

        var failure = FailureOf(context, "INSERT INTO Codes (Code) VALUES ('abcd')");

        if (enforced)
        {
            Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, EngineError(failure).Code);
        }
        else
        {
            Assert.IsNull(failure);
        }
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.MySql, true)]
    [DataRow(RelationalInMemoryCompatibility.MariaDb, true)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite, true)]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql, false)]
    [DataRow(RelationalInMemoryCompatibility.SqlServer, false)]
    [DataRow(RelationalInMemoryCompatibility.Oracle, false)]
    [DataRow(RelationalInMemoryCompatibility.Firebird, false)]
    [DataRow(RelationalInMemoryCompatibility.H2, false)]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb, false)]
    [DataRow(RelationalInMemoryCompatibility.Redshift, false)]
    [DataRow(RelationalInMemoryCompatibility.Snowflake, false)]
    public void DivideByZero_IsNull_InTheMySqlFamilyAndSqlite_OtherwiseAnError(RelationalInMemoryCompatibility compatibility, bool isNull)
    {
        using var context = ContextFor(compatibility);

        if (isNull)
        {
            Assert.IsNull(Scalars(context, "SELECT 1 / 0").Single());
        }
        else
        {
            var error = EngineError(FailureOf(context, "SELECT 1 / 0"));
            Assert.AreEqual(RelationalInMemoryErrorCode.InvalidValue, error.Code);
        }
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.SqlServer, "CREATE TABLE T (Id int IDENTITY(1,1) PRIMARY KEY, Name varchar(10))")]
    [DataRow(RelationalInMemoryCompatibility.MySql, "CREATE TABLE T (Id int AUTO_INCREMENT PRIMARY KEY, Name varchar(10))")]
    [DataRow(RelationalInMemoryCompatibility.MariaDb, "CREATE TABLE T (Id int AUTO_INCREMENT PRIMARY KEY, Name varchar(10))")]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql, "CREATE TABLE T (Id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, Name text)")]
    [DataRow(RelationalInMemoryCompatibility.Oracle, "CREATE TABLE T (Id NUMBER(10) GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, Name VARCHAR2(10))")]
    [DataRow(RelationalInMemoryCompatibility.Db2, "CREATE TABLE T (Id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, Name VARCHAR(10))")]
    [DataRow(RelationalInMemoryCompatibility.Sqlite, "CREATE TABLE T (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT)")]
    [DataRow(RelationalInMemoryCompatibility.Firebird, "CREATE TABLE T (Id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, Name VARCHAR(10))")]
    [DataRow(RelationalInMemoryCompatibility.DuckDb, "CREATE TABLE T (Id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, Name VARCHAR(10))")]
    [DataRow(RelationalInMemoryCompatibility.H2, "CREATE TABLE T (Id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, Name VARCHAR(10))")]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb, "CREATE TABLE T (Id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, Name VARCHAR(10))")]
    [DataRow(RelationalInMemoryCompatibility.Redshift, "CREATE TABLE T (Id INTEGER IDENTITY(1, 1) PRIMARY KEY, Name VARCHAR(10))")]
    [DataRow(RelationalInMemoryCompatibility.Snowflake, "CREATE TABLE T (Id INTEGER AUTOINCREMENT PRIMARY KEY, Name VARCHAR(10))")]
    public void IdentityColumns_GenerateValues_WithTheDialectSyntax(RelationalInMemoryCompatibility compatibility, string ddl)
    {
        using var context = ContextFor(compatibility);
        context.Database.ExecuteSqlRaw(ddl);
        context.Database.ExecuteSqlRaw("INSERT INTO T (Name) VALUES ('a')");
        context.Database.ExecuteSqlRaw("INSERT INTO T (Name) VALUES ('b')");

        var ids = Scalars(context, "SELECT Id FROM T ORDER BY Id").Select(Convert.ToInt64).ToList();

        CollectionAssert.AreEqual(new long[] { 1, 2 }, ids);
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.SqlServer, 2627, "23000")]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql, 23505, "23505")]
    [DataRow(RelationalInMemoryCompatibility.MySql, 1062, "23000")]
    [DataRow(RelationalInMemoryCompatibility.MariaDb, 1062, "23000")]
    [DataRow(RelationalInMemoryCompatibility.Oracle, 1, "23000")]
    [DataRow(RelationalInMemoryCompatibility.Db2, -803, "23505")]
    [DataRow(RelationalInMemoryCompatibility.Sqlite, 1555, "23000")]
    [DataRow(RelationalInMemoryCompatibility.Firebird, 335544665, "23000")]
    [DataRow(RelationalInMemoryCompatibility.DuckDb, 23505, "23505")]
    [DataRow(RelationalInMemoryCompatibility.H2, 23505, "23505")]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb, -104, "23505")]
    public void DuplicateKey_ReportsTheDialectErrorNumber(RelationalInMemoryCompatibility compatibility, int nativeNumber, string sqlState)
    {
        using var context = ContextFor(compatibility);
        context.Database.ExecuteSqlRaw("CREATE TABLE Keys1 (Id INTEGER PRIMARY KEY)");
        context.Database.ExecuteSqlRaw("INSERT INTO Keys1 (Id) VALUES (1)");

        var error = EngineError(FailureOf(context, "INSERT INTO Keys1 (Id) VALUES (1)"));

        Assert.AreEqual(RelationalInMemoryErrorCode.PrimaryKeyViolation, error.Code);
        Assert.AreEqual(nativeNumber, error.ErrorCode);
        Assert.AreEqual(sqlState, error.SqlState);
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.PostgreSql)]
    [DataRow(RelationalInMemoryCompatibility.SqlServer)]
    [DataRow(RelationalInMemoryCompatibility.MySql)]
    [DataRow(RelationalInMemoryCompatibility.MariaDb)]
    [DataRow(RelationalInMemoryCompatibility.Oracle)]
    [DataRow(RelationalInMemoryCompatibility.Db2)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite)]
    [DataRow(RelationalInMemoryCompatibility.Firebird)]
    [DataRow(RelationalInMemoryCompatibility.DuckDb)]
    [DataRow(RelationalInMemoryCompatibility.H2)]
    [DataRow(RelationalInMemoryCompatibility.HsqlDb)]
    [DataRow(RelationalInMemoryCompatibility.Redshift)]
    [DataRow(RelationalInMemoryCompatibility.Snowflake)]
    [DataRow(RelationalInMemoryCompatibility.Derby)]
    [DataRow(RelationalInMemoryCompatibility.CockroachDb)]
    [DataRow(RelationalInMemoryCompatibility.TiDb)]
    [DataRow(RelationalInMemoryCompatibility.SapHana)]
    [DataRow(RelationalInMemoryCompatibility.Teradata)]
    [DataRow(RelationalInMemoryCompatibility.Informix)]
    [DataRow(RelationalInMemoryCompatibility.Databricks)]
    [DataRow(RelationalInMemoryCompatibility.AzureSynapse)]
    [DataRow(RelationalInMemoryCompatibility.Sybase)]
    [DataRow(RelationalInMemoryCompatibility.Ingres)]
    [DataRow(RelationalInMemoryCompatibility.Doris)]
    public void Backup_RoundTrips_InEveryDialect(RelationalInMemoryCompatibility compatibility)
    {
        var file = Path.Combine(Path.GetTempPath(), $"compat-{Guid.NewGuid():N}.xml");
        try
        {
            using (var source = ContextFor(compatibility, $"{DatabaseName}-source-{compatibility}"))
            {
                source.Customers.Add(new Customer { Name = "Backed up" });
                source.SaveChanges();
                source.Database.BackupToXml(file);
            }

            using var target = ContextFor(compatibility, $"{DatabaseName}-restored-{compatibility}");
            target.Database.RestoreFromXml(file);

            Assert.AreEqual("Backed up", target.Customers.Single().Name);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.MySql, "it's")]
    [DataRow(RelationalInMemoryCompatibility.MariaDb, "it's")]
    public void MySqlFamily_ReadsDoubleQuotedText_AndBackslashEscapes(RelationalInMemoryCompatibility compatibility, string expected)
    {
        using var context = ContextFor(compatibility);

        Assert.AreEqual(expected, Scalars(context, "SELECT 'it\\'s'").Single());
        Assert.AreEqual(expected, Scalars(context, "SELECT \"it's\"").Single());
    }

    [TestMethod]
    public void SqlServer_BracketIdentifiers_AndIdentityTable()
    {
        using var context = ContextFor(RelationalInMemoryCompatibility.SqlServer);
        context.Database.ExecuteSqlRaw("CREATE TABLE [Things] ([Id] int IDENTITY(1,1) PRIMARY KEY, [Name] nvarchar(10))");
        context.Database.ExecuteSqlRaw("INSERT INTO [Things] ([Name]) VALUES (N'a'), ('b')");

        CollectionAssert.AreEqual(new List<object?> { "a", "b" }, Scalars(context, "SELECT [Name] FROM [Things] ORDER BY [Id]"));
    }

    [TestMethod]
    public void Sqlite_Emulation_MatchesRealSqliteResults()
    {
        // The reference is a real SQLite database. The same statements run on both, and the rows must match.
        var statements = new[]
        {
            "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Price INTEGER, Note TEXT)",
            "INSERT INTO Items (Name, Price, Note) VALUES ('pen', 3, 'blue'), ('cup', 7, NULL), ('ink', 3, 'black')",
            "INSERT INTO Items (Name, Price) VALUES ('box', 12)",
        };
        var queries = new[]
        {
            "SELECT Id, Name FROM Items ORDER BY Id",
            "SELECT Name FROM Items WHERE Price = 3 ORDER BY Name",
            "SELECT Name, Note FROM Items ORDER BY Note",
            "SELECT Name FROM Items ORDER BY Id LIMIT 2 OFFSET 1",
            "SELECT Price, COUNT(*) FROM Items GROUP BY Price ORDER BY Price",
            "SELECT Name FROM Items WHERE Note IS NULL ORDER BY Name",
            "SELECT 7 / 2, 1 / 0",
        };

        using var reference = new SqliteConnection("Data Source=:memory:");
        reference.Open();
        foreach (var statement in statements)
        {
            using var command = reference.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }

        using var context = ContextFor(Sqlite);
        foreach (var statement in statements)
        {
            context.Database.ExecuteSqlRaw(statement);
        }

        foreach (var query in queries)
        {
            Assert.AreEqual(Rows(reference, query), Rows(context, query), query);
        }
    }

    private static string Rows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        return Format(reader);
    }

    private static string Rows(DbContext context, string sql)
    {
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        return Format(reader);
    }

    private static string Format(System.Data.Common.DbDataReader reader)
    {
        var text = new StringBuilder();
        while (reader.Read())
        {
            for (var i = 0; i < reader.FieldCount; i++)
            {
                text.Append(reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append('|');
            }

            text.Append('\n');
        }

        return text.ToString();
    }
}
