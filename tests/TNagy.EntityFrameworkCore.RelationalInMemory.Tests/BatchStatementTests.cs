using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public sealed class BatchStatementTests : SqlFeatureTestBase
{
    private const RelationalInMemoryCompatibility Pg = RelationalInMemoryCompatibility.PostgreSql;
    private const RelationalInMemoryCompatibility MySql = RelationalInMemoryCompatibility.MySql;
    private const RelationalInMemoryCompatibility SqlServer = RelationalInMemoryCompatibility.SqlServer;

    private TestDbContext Open(
        RelationalInMemoryCompatibility dialect,
        Action<DbContextOptionsBuilder>? configure = null)
    {
        var builder = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName, true, dialect).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        configure?.Invoke(builder);
        var context = new TestDbContext(builder.Options);
        context.Database.OpenConnection();
        return context;
    }

    /// <summary>Every result set of the command, each as its rendered rows.</summary>
    private static (List<string[]> Sets, int Affected) ReadSets(DbContext context, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        using var reader = command.ExecuteReader();
        var sets = new List<string[]>();
        do
        {
            var rows = new List<string>();
            while (reader.Read())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(string.Join("|", values));
            }

            if (reader.FieldCount > 0)
            {
                sets.Add([.. rows]);
            }
        }
        while (reader.NextResult());

        Assert.IsFalse(reader.Read());
        return (sets, reader.RecordsAffected);
    }

    private static void AssertSets(List<string[]> actual, params string[] expected) =>
        CollectionAssert.AreEqual(expected, actual.Select(s => string.Join(";", s)).ToArray());

    [TestMethod]
    [DataRow(Pg)]
    [DataRow(SqlServer)]
    [DataRow(MySql)]
    [DataRow(RelationalInMemoryCompatibility.Sqlite)]
    public void SeveralStatements_ReturnEveryResultSet(RelationalInMemoryCompatibility dialect)
    {
        using var context = Open(dialect);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, s varchar(20)); INSERT INTO t VALUES (1, 'a');");

        var (sets, affected) = ReadSets(context, "SELECT 1; SELECT 2;; INSERT INTO t VALUES (2, 'b'), (3, 'c'); -- x\n SELECT s FROM t ORDER BY id; UPDATE t SET s = 'z' WHERE id = @id", ("@id", 1));

        AssertSets(sets, "1", "2", "a;b;c");
        Assert.AreEqual(3, affected);
        AssertRows(Read(context, "SELECT s FROM t WHERE id = 1"), "z");
    }

    [TestMethod]
    public void ExecuteNonQueryAndScalar_TotalTheRowsAndReadTheFirstSet()
    {
        using var context = Open(Pg);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY)");
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "INSERT INTO t VALUES (1), (2); DELETE FROM t WHERE id = 1";
        Assert.AreEqual(3, command.ExecuteNonQuery());
        command.CommandText = "INSERT INTO t VALUES (5); SELECT count(*) FROM t; SELECT 9";
        Assert.AreEqual(2L, command.ExecuteScalar());
    }

    [TestMethod]
    [DataRow("DECLARE @x int = 1; SET @x = 2; SELECT @x")]
    [DataRow("DECLARE @x int = 1 SET @x = 2 SELECT @x")]
    [DataRow("DECLARE @x int\nSET @x = 2\nSELECT @x")]
    [DataRow("SET NOCOUNT ON DECLARE @x int = 2 SELECT @x")]
    [DataRow("DECLARE @x int = 1, @y int SET @y = @x + 1 IF @y = 2 SELECT @y")]
    public void TransactSql_VariablesAreSharedWithOrWithoutSemicolons(string sql)
    {
        using var context = Open(SqlServer);
        AssertSets(ReadSets(context, sql).Sets, "2");
    }

    [TestMethod]
    public void TransactSql_BatchWithoutSemicolons()
    {
        using var context = Open(SqlServer);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY, s nvarchar(20))\nINSERT INTO t VALUES (1, 'a')\nINSERT INTO t VALUES (2, 'b')");
        var (sets, affected) = ReadSets(context, "DECLARE @n int SELECT @n = COUNT(*) FROM t\nSELECT s FROM t\nUPDATE t SET s = 'c' SELECT @n AS n RETURN SELECT 7");
        Assert.AreEqual(2, affected);
        AssertSets(sets, "a;b", "2");
    }

    [TestMethod]
    public void OutputParameter_TakesTheValueTheBatchAssigned()
    {
        using var context = Open(SqlServer);
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "DECLARE @a int = 40; SET @total = @a + 2";
        var total = command.CreateParameter();
        total.ParameterName = "@total";
        total.Direction = System.Data.ParameterDirection.Output;
        command.Parameters.Add(total);
        command.ExecuteNonQuery();
        Assert.AreEqual(42L, total.Value);
    }

    [TestMethod]
    public void MySql_UserVariables()
    {
        using var context = Open(MySql);
        AssertSets(ReadSets(context, "SET @x = 2; SELECT @x + 1").Sets, "3");
    }

    [TestMethod]
    [DataRow(Pg, 0)]
    [DataRow(SqlServer, 1)]
    [DataRow(MySql, 1)]
    public void FailingStatement_PostgreSqlUndoesTheBatch_OthersKeepTheEarlierOnes(RelationalInMemoryCompatibility dialect, int kept)
    {
        using var context = Open(dialect);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY)");
        Assert.AreEqual(
            RelationalInMemoryErrorCode.PrimaryKeyViolation,
            ExpectEngineError(context, "INSERT INTO t VALUES (1); INSERT INTO t VALUES (1); INSERT INTO t VALUES (2)").Code);
        Assert.AreEqual(kept, Read(context, "SELECT * FROM t").Count);
    }

    [TestMethod]
    public void Transactions_InsideAndAroundABatch()
    {
        using var context = Open(SqlServer);
        Exec(context, "CREATE TABLE t (id int PRIMARY KEY)");
        Exec(context, "BEGIN TRAN INSERT INTO t VALUES (1) ROLLBACK TRAN");
        Exec(context, "BEGIN TRANSACTION; INSERT INTO t VALUES (2); COMMIT;");
        using (var transaction = context.Database.BeginTransaction())
        {
            Exec(context, "INSERT INTO t VALUES (3); INSERT INTO t VALUES (4)");
            transaction.Rollback();
        }

        AssertRows(Read(context, "SELECT id FROM t"), "2");
    }

    [TestMethod]
    public void SyntaxError_LeavesNothingDone()
    {
        using var context = Open(SqlServer);
        Exec(context, "CREATE TABLE t (id int)");
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, ExpectEngineError(context, "INSERT INTO t VALUES (1); SELEC 1").Code);
        Assert.AreEqual(0, Read(context, "SELECT * FROM t").Count);
    }

    [TestMethod]
    [DataRow(RelationalInMemoryCompatibility.Oracle)]
    [DataRow(RelationalInMemoryCompatibility.Db2)]
    public void DialectsWithoutBatches_RefuseASecondStatement(RelationalInMemoryCompatibility dialect)
    {
        using var context = Open(dialect);
        Assert.AreEqual(RelationalInMemoryErrorCode.SyntaxError, ExpectEngineError(context, "SELECT 1 FROM dual; SELECT 2 FROM dual").Code);
    }

    [TestMethod]
    public void TransactSql_ProcedureMustBeAlone()
    {
        using var context = Open(SqlServer);
        Assert.AreEqual(RelationalInMemoryErrorCode.NotSupported, ExpectEngineError(context, "CREATE PROCEDURE p AS SELECT 1; SELECT 2").Code);
    }

    [TestMethod]
    public void LaterStatement_SeesATypeAnEarlierOneMade()
    {
        using var context = Open(Pg);
        AssertSets(ReadSets(context, "CREATE DOMAIN positive AS int CHECK (VALUE > 0); CREATE TABLE t (a positive); INSERT INTO t VALUES (3); SELECT a FROM t").Sets, "3");
    }

    [TestMethod]
    [DataRow(SqlServer, "int IDENTITY(1,1)", "SCOPE_IDENTITY()")]
    [DataRow(MySql, "int AUTO_INCREMENT", "LAST_INSERT_ID()")]
    public void GeneratedKey_IsReadInTheSameBatch(RelationalInMemoryCompatibility dialect, string identity, string function)
    {
        using var context = Open(dialect);
        Exec(context, $"CREATE TABLE t (id {identity} PRIMARY KEY, s varchar(5))");
        AssertSets(ReadSets(context, $"INSERT INTO t (s) VALUES ('a'); SELECT {function}").Sets, "1");
    }

    [TestMethod]
    public void Batch_IsOneStatementForRecorderFaultsAndRowLimit()
    {
        var recorder = new StatementRecorder();
        FaultInjector? faults = null;
        ExcessiveStatementCheck? check = null;
        using var context = Open(Pg, o =>
        {
            o.RecordStatements(recorder).InjectFaults(f => faults = f)
                .CheckExcessiveStatements(maxRowsPerStatement: 2, mode: StatementCheckMode.Record);
            check = o.Options.FindExtension<RelationalInMemoryOptionsExtension>()!.StatementCheck;
        });

        ReadSets(context, "SELECT 1; SELECT 2; SELECT 3");

        Assert.AreEqual(1, recorder.Count);
        Assert.AreEqual(3, recorder.Statements[0].RowCount);
        Assert.AreEqual(1, faults!.StatementsSeen);
        Assert.AreEqual(3, check!.Violations.Single().Observed);
    }

    [TestMethod]
    [DataRow(Pg, "SELECT 1; DELETE FROM t")]
    [DataRow(SqlServer, "SELECT 1 DELETE FROM t")]
    [DataRow(SqlServer, "DECLARE @x int = 1; DELETE FROM t")]
    public void ReadOnlyDatabase_RefusesABatchThatWrites(RelationalInMemoryCompatibility dialect, string sql)
    {
        ReadOnlySimulation? simulation = null;
        using var context = Open(dialect, o =>
        {
            o.SimulateReadOnly(readOnly: false);
            simulation = o.Options.FindExtension<RelationalInMemoryOptionsExtension>()!.ReadOnly;
        });
        Exec(context, "CREATE TABLE t (id int)");
        Exec(context, "INSERT INTO t VALUES (1)");
        simulation!.Enable();

        Assert.AreEqual(RelationalInMemoryErrorCode.ReadOnly, ExpectEngineError(context, sql).Code);
        AssertSets(ReadSets(context, "DECLARE @x int = 1; SELECT @x; SELECT COUNT(*) FROM t").Sets, "1", "1");
    }
}
