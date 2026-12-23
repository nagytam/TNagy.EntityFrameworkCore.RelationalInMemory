using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Transactions and savepoints driven through the raw ADO.NET connection.</summary>
[TestClass]
public class ConnectionLifecycleTests : RelationalInMemoryTestBase
{
    private static long Scalar(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Exec(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [TestMethod]
    public void SavepointOutsideTransaction_RollbackToThenRelease_CommitsNothing()
    {
        using var context = CreateContext();
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();

        Exec(connection, "SAVEPOINT a");
        Exec(connection, "INSERT INTO \"Customers\" (\"Name\") VALUES ('x')");
        Exec(connection, "ROLLBACK TO a");
        Exec(connection, "RELEASE a");

        Assert.AreEqual(0L, Scalar(connection, "SELECT COUNT(*) FROM \"Customers\""));
    }

    [TestMethod]
    public void NestedSavepoints_RollbackToOuter_ThenCommit_KeepsOnlyWorkBeforeTheOuter()
    {
        using var context = CreateContext();
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();

        Exec(connection, "BEGIN");
        Exec(connection, "SAVEPOINT a");
        Exec(connection, "INSERT INTO \"Customers\" (\"Name\") VALUES ('x')");
        Exec(connection, "SAVEPOINT b");
        Exec(connection, "INSERT INTO \"Customers\" (\"Name\") VALUES ('y')");
        Exec(connection, "ROLLBACK TO a");
        Exec(connection, "RELEASE a");
        Exec(connection, "COMMIT");

        Assert.AreEqual(0L, Scalar(connection, "SELECT COUNT(*) FROM \"Customers\""));
    }

    [TestMethod]
    public void StaleTransaction_AfterReopen_CannotRollBackTheNewTransaction()
    {
        using var context = CreateContext();
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        var stale = connection.BeginTransaction();
        connection.Close();
        connection.Open();

        using var current = connection.BeginTransaction();
        Exec(connection, "INSERT INTO \"Customers\" (\"Name\") VALUES ('kept')");

        Assert.ThrowsExactly<InvalidOperationException>(() => stale.Rollback());

        current.Commit();
        Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT(*) FROM \"Customers\""));
    }

    [TestMethod]
    public void StaleTransaction_AfterReopen_CannotCommitTheNewTransaction()
    {
        using var context = CreateContext();
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        var stale = connection.BeginTransaction();
        connection.Close();
        connection.Open();

        using var current = connection.BeginTransaction();
        Exec(connection, "INSERT INTO \"Customers\" (\"Name\") VALUES ('pending')");

        Assert.ThrowsExactly<InvalidOperationException>(() => stale.Commit());

        // The new transaction is still open, so its write is not visible to another connection yet.
        using var other = CreateContext();
        Assert.AreEqual(0, other.Customers.Count());

        current.Rollback();
    }

    [TestMethod]
    public void StaleTransaction_Dispose_DoesNotRollBackTheNewTransaction()
    {
        using var context = CreateContext();
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        var stale = connection.BeginTransaction();
        connection.Close();
        connection.Open();

        using var current = connection.BeginTransaction();
        Exec(connection, "INSERT INTO \"Customers\" (\"Name\") VALUES ('kept')");

        stale.Dispose();

        current.Commit();
        Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT(*) FROM \"Customers\""));
    }

    [TestMethod]
    public void ManyDistinctRegexPatterns_StillMatchCorrectly()
    {
        using var context = CreateContext();
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();

        for (var i = 0; i < 1000; i++)
        {
            Scalar(connection, $"SELECT REGEXP_LIKE('a', 'z{i}')");
        }

        Assert.AreEqual(1L, Scalar(connection, "SELECT REGEXP_LIKE('abc', 'a.c')"));
        Assert.AreEqual(0L, Scalar(connection, "SELECT REGEXP_LIKE('abc', 'x')"));
    }
}
