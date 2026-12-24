using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Tests of the failure dump and the parse tree dump.</summary>
[TestClass]
public class DiagnosticsTests : RelationalInMemoryTestBase
{
    [TestMethod]
    public void DumpParseTree_ShowsStatementStructure()
    {
        var tree = RelationalInMemoryDiagnostics.DumpParseTree("SELECT \"Name\" FROM \"Customers\" WHERE \"Id\" = @id");

        StringAssert.Contains(tree, "SelectStmt");
        StringAssert.Contains(tree, "ColumnRef");
        StringAssert.Contains(tree, "Column: \"Name\"");
        StringAssert.Contains(tree, "BinaryOp");
        StringAssert.Contains(tree, "Op: \"=\"");
        StringAssert.Contains(tree, "Name: \"id\"");
    }

    [TestMethod]
    public void DumpParseTree_IsIndented()
    {
        var lines = RelationalInMemoryDiagnostics.DumpParseTree("SELECT 1 + 2 FROM \"Customers\"")
            .Split('\n');

        Assert.AreEqual("SelectStmt", lines[0].Trim());
        Assert.IsTrue(lines.Skip(1).All(line => line.StartsWith("  ", StringComparison.Ordinal)), "child nodes are not indented");
    }

    [TestMethod]
    public void DumpParseTree_InvalidSql_RaisesTheEngineError()
    {
        Assert.ThrowsExactly<RelationalInMemoryException>(() => RelationalInMemoryDiagnostics.DumpParseTree("SELECT FROM WHERE (("));
    }

    [TestMethod]
    public void DumpExpressionTree_ShowsOperatorStructure()
    {
        var tree = RelationalInMemoryDiagnostics.DumpExpressionTree("1 + 2 * 3");

        StringAssert.Contains(tree, "Op: \"+\"");
        StringAssert.Contains(tree, "Op: \"*\"");
        Assert.IsTrue(tree.IndexOf("Op: \"+\"", StringComparison.Ordinal) < tree.IndexOf("Op: \"*\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void DumpFailure_DescribesRecordedStatementsAndFaults()
    {
        CreateContext().Dispose();
        var recorder = new StatementRecorder();
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .InjectFaults(f => f.FailAt(1, RelationalInMemoryErrorCode.Deadlock))
            .RecordStatements(recorder)
            .Options;
        using var context = new TestDbContext(options);

        _ = context.Customers.ToList();
        try
        {
            _ = context.Customers.ToList();
        }
        catch (Exception)
        {
            // The fault is what this test wants; the dump describes it.
        }

        var dump = RelationalInMemoryDiagnostics.DumpFailure(context);

        StringAssert.Contains(dump, $"Database: {DatabaseName}");
        StringAssert.Contains(dump, "total: 2, failed: 1");
        StringAssert.Contains(dump, "Deadlock at statement #2");
        StringAssert.Contains(dump, "error Deadlock");
        StringAssert.Contains(dump, "FROM \"Customers\"");
    }

    [TestMethod]
    public void DumpFailure_ShowsTheWriterLockHolder()
    {
        CreateContext().Dispose();
        using var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

        using var transaction = context.Database.BeginTransaction();
        context.Customers.Add(new Customer { Id = 1, Name = "Ada" });
        context.SaveChanges();

        var dump = RelationalInMemoryDiagnostics.DumpFailure(context);

        StringAssert.Contains(dump, "writer lock: held");
        StringAssert.Contains(dump, "holds writer lock");
    }

    [TestMethod]
    public void DumpFailure_SaysWhatIsNotConfigured()
    {
        CreateContext().Dispose();
        using var context = new TestDbContext(OptionsFor(DatabaseName));

        var dump = RelationalInMemoryDiagnostics.DumpFailure(context);

        StringAssert.Contains(dump, "not recorded");
        StringAssert.Contains(dump, "none configured");
        StringAssert.Contains(dump, "not checked");
    }

    [TestMethod]
    public void DumpFailure_UnnamedDatabase_HasNoLockState()
    {
        using var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory().ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        context.Database.EnsureCreated();

        var dump = RelationalInMemoryDiagnostics.DumpFailure(context);

        StringAssert.Contains(dump, "(unnamed)");
        StringAssert.Contains(dump, "not available: the database is unnamed");
    }

    [TestMethod]
    public void DumpFailure_ContextWithoutRelationalInMemory_IsRejected()
    {
        using var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseInMemoryDatabase(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

        Assert.ThrowsExactly<InvalidOperationException>(() => RelationalInMemoryDiagnostics.DumpFailure(context));
    }
}
