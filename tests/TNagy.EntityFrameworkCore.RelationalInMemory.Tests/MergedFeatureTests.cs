using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Features that only work when separately added ones work together.</summary>
[TestClass]
public class MergedFeatureTests
{
    [TestMethod]
    public void TableVariable_LivesForTheWholeCommand()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);

        Assert.AreEqual(2, Count(context, "DECLARE @t TABLE (a int); INSERT INTO @t VALUES (1), (2); SELECT COUNT(*) FROM @t"));
        Assert.AreEqual(1, Count(context, "DECLARE @t TABLE (a int) INSERT INTO @t VALUES (1) SELECT COUNT(*) FROM @t"));
    }

    [TestMethod]
    public void TransactSqlCursor_NeedsNoSemicolons()
    {
        using var context = Open(RelationalInMemoryCompatibility.SqlServer);

        Run(context, "CREATE TABLE t (id int)");
        Run(context, "DECLARE c CURSOR FOR SELECT id FROM t OPEN c FETCH NEXT FROM c CLOSE c DEALLOCATE c");
    }

    [TestMethod]
    public void PostgreSqlCursor_InATransactionBegunByTheSameCommand()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);

        Run(context, "CREATE TABLE t (id int)");
        Run(context, "BEGIN; DECLARE c CURSOR FOR SELECT id FROM t; FETCH ALL FROM c; COMMIT");
    }

    [TestMethod]
    public void RestrictedRole_CannotReadHierarchies()
    {
        using var context = Open(RelationalInMemoryCompatibility.PostgreSql);
        Run(context, "CREATE TABLE p (id int) PARTITION BY RANGE (id)");
        Run(context, "CREATE TABLE base (id int)");
        Run(context, "CREATE TABLE child (extra int) INHERITS (base)");
        Run(context, "CREATE ROLE r");
        Run(context, "SET ROLE r");

        foreach (var table in new[] { "p", "base" })
        {
            var error = Assert.ThrowsExactly<RelationalInMemoryException>(() => Run(context, $"SELECT * FROM {table}"));
            Assert.AreEqual(RelationalInMemoryErrorCode.PermissionDenied, error.Code);
        }
    }

    private static Context Open(RelationalInMemoryCompatibility compatibility)
    {
        var context = new Context(compatibility);
        context.Database.OpenConnection();
        return context;
    }

    private static void Run(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static int Count(DbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class Context(RelationalInMemoryCompatibility compatibility) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseRelationalInMemory(Guid.NewGuid().ToString(), true, compatibility)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    }
}
