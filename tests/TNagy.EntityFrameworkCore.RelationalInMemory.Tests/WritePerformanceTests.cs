using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>
/// Guards the cost of writes. A write must not copy the table it changes, or a batch of inserts becomes quadratic.
/// The time bound is generous: the batch takes about a second, and the quadratic version took over a minute.
/// </summary>
[TestClass]
public class WritePerformanceTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void BulkInsertInOneTransaction_StaysNearLinear()
    {
        using var context = new TestDbContext(SqliteOptionsFor(DatabaseName));
        var connection = context.Database.GetDbConnection();
        connection.Open();

        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE \"Bulk\" (\"Id\" INTEGER PRIMARY KEY AUTOINCREMENT, \"Name\" TEXT NOT NULL, \"Value\" INTEGER NOT NULL)";
            create.ExecuteNonQuery();
        }

        const int count = 20000;
        var stopwatch = Stopwatch.StartNew();
        using (var transaction = connection.BeginTransaction())
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO \"Bulk\" (\"Name\", \"Value\") VALUES (@name, @value)";
            var name = insert.CreateParameter();
            name.ParameterName = "@name";
            insert.Parameters.Add(name);
            var value = insert.CreateParameter();
            value.ParameterName = "@value";
            insert.Parameters.Add(value);

            for (var i = 0; i < count; i++)
            {
                name.Value = "row " + i;
                value.Value = i;
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        stopwatch.Stop();

        using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM \"Bulk\"";
            Assert.AreEqual((long)count, Convert.ToInt64(check.ExecuteScalar()));
        }

        Assert.IsTrue(
            stopwatch.Elapsed < TimeSpan.FromSeconds(15),
            $"Inserting {count} rows in one transaction took {stopwatch.Elapsed.TotalSeconds:0.0} seconds.");
    }
}
