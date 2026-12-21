using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Serializable transactions read one state from BEGIN and fail rather than lose an update.</summary>
[TestClass]
public class SerializableIsolationTests : RelationalInMemoryTestBase
{
    private static long Count(DbContext context, string table)
    {
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    [TestMethod]
    public void Serializable_ReadsAreRepeatable_WhenAnotherContextCommits()
    {
        using var setup = CreateContext();
        using var reader = CreateContext();
        using var writer = CreateContext();

        using var transaction = reader.Database.BeginTransaction(IsolationLevel.Serializable);
        var before = Count(reader, "Customers");

        writer.Customers.Add(new Customer { Name = "New" });
        writer.SaveChanges();

        Assert.AreEqual(before, Count(reader, "Customers"));
    }

    [TestMethod]
    public void Serializable_LostUpdate_IsRejected()
    {
        using var setup = CreateContext();
        setup.Customers.Add(new Customer { Name = "Ada" });
        setup.SaveChanges();

        using var first = CreateContext();
        using var second = CreateContext();

        using var transaction = first.Database.BeginTransaction(IsolationLevel.Serializable);
        var read = first.Customers.Single();

        second.Customers.Single().Name = "Grace";
        second.SaveChanges();

        read.Name = "Ada2";
        var exception = Assert.ThrowsExactly<RelationalInMemoryException>(() => first.SaveChanges());
        Assert.AreEqual(RelationalInMemoryErrorCode.WriteConflict, exception.Code);
    }

    [TestMethod]
    public void Serializable_Write_Succeeds_WhenNothingChangedSinceBegin()
    {
        using var context = CreateContext();

        using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
        context.Customers.Add(new Customer { Name = "Only" });
        context.SaveChanges();
        transaction.Commit();

        Assert.AreEqual(1L, Count(context, "Customers"));
    }

    [TestMethod]
    public void ReadCommitted_StillSeesCommitsMadeAfterBegin()
    {
        using var setup = CreateContext();
        using var reader = CreateContext();
        using var writer = CreateContext();

        using var transaction = reader.Database.BeginTransaction(IsolationLevel.ReadCommitted);
        var before = Count(reader, "Customers");

        writer.Customers.Add(new Customer { Name = "New" });
        writer.SaveChanges();

        Assert.AreEqual(before + 1, Count(reader, "Customers"));
    }
}
