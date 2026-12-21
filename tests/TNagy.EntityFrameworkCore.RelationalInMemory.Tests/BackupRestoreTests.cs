using System.Text;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

[TestClass]
public class BackupRestoreTests : RelationalInMemoryTestBase
{
    private string _file = string.Empty;

    [TestInitialize]
    public void InitializeFile() => _file = Path.Combine(Path.GetTempPath(), $"rim-backup-{Guid.NewGuid():N}.xml");

    [TestCleanup]
    public void DeleteFile()
    {
        if (File.Exists(_file))
        {
            File.Delete(_file);
        }
    }

    [TestMethod]
    public void RoundTrip_RestoresEveryRowAndValue_IntoAnotherDatabase()
    {
        using (var source = CreateContext())
        {
            SeedRichData(source);
            source.Database.BackupToXml(_file);
        }

        var targetName = $"{DatabaseName}-restored";
        try
        {
            using var target = new TestDbContext(OptionsFor(targetName));
            target.Database.EnsureCreated();
            target.Database.RestoreFromXml(_file);

            Assert.AreEqual(2, target.Customers.Count());
            Assert.AreEqual(2, target.Orders.Count());
            Assert.AreEqual(3, target.OrderLines.Count());
            Assert.AreEqual(2, target.Products.Count());

            var names = target.Customers.OrderBy(c => c.Id).Select(c => c.Name).ToList();
            CollectionAssert.AreEqual(new[] { "O'Brien <Ann> & \"Q\"", "line one\r\nline two" }, names);
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    [TestMethod]
    public void RoundTrip_PreservesControlCharactersAndCarriageReturns()
    {
        var targetName = $"{DatabaseName}-ctl";
        try
        {
            using (var source = CreateContext())
            {
                source.Customers.Add(new Customer { Name = "ctrl\u0001char\u0007" });
                source.Customers.Add(new Customer { Name = "cr\rlf\nend" });
                source.SaveChanges();
                source.Database.BackupToXml(_file);
            }

            using var target = new TestDbContext(OptionsFor(targetName));
            target.Database.EnsureCreated();
            target.Database.RestoreFromXml(_file);

            var names = target.Customers.OrderBy(c => c.Id).Select(c => c.Name).ToList();
            CollectionAssert.AreEqual(new[] { "ctrl\u0001char\u0007", "cr\rlf\nend" }, names);
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    [TestMethod]
    public void Restore_ReplacesExistingRows()
    {
        using (var source = CreateContext())
        {
            source.Customers.Add(new Customer { Name = "kept" });
            source.SaveChanges();
            source.Database.BackupToXml(_file);
        }

        using var target = CreateContext();
        target.Customers.AddRange(new Customer { Name = "extra one" }, new Customer { Name = "extra two" });
        target.SaveChanges();

        target.Database.RestoreFromXml(_file);

        Assert.AreEqual("kept", target.Customers.Single().Name);
    }

    [TestMethod]
    public void Restore_IntoEmptyDatabase_CreatesTheSchemaFromTheFile()
    {
        using (var source = CreateContext())
        {
            SeedRichData(source);
            source.Database.BackupToXml(_file);
        }

        var targetName = $"{DatabaseName}-empty";
        try
        {
            using var target = new TestDbContext(OptionsFor(targetName));
            target.Database.RestoreFromXml(_file);

            using var command = target.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('Customers','Orders','OrderLines','Products')";
            target.Database.OpenConnection();
            Assert.AreEqual(4L, command.ExecuteScalar());
            Assert.AreEqual(2, target.Customers.Count());
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    [TestMethod]
    public void Backup_IncludesIndicesAndTheirDefinitions()
    {
        using (var source = CreateContext())
        {
            source.Database.BackupToXml(_file);
        }

        var document = XDocument.Load(_file);
        var indexNames = document.Descendants("Object")
            .Where(o => (string?)o.Attribute("type") == "index")
            .Select(o => (string?)o.Attribute("name"))
            .ToList();

        CollectionAssert.Contains(indexNames, "IX_Products_Sku");
    }

    [TestMethod]
    public void Backup_IsWellFormedXml_WithVersionAndDatabaseName()
    {
        using (var source = CreateContext())
        {
            source.Customers.Add(new Customer { Name = "x" });
            source.SaveChanges();
            source.Database.BackupToXml(_file);
        }

        var root = XDocument.Load(_file).Root!;

        Assert.AreEqual("RelationalInMemoryBackup", root.Name.LocalName);
        Assert.AreEqual("1", (string?)root.Attribute("version"));
        Assert.AreEqual(DatabaseName, (string?)root.Attribute("database"));
        Assert.AreEqual(1, root.Descendants("Row").Count(r => r.Parent!.Attribute("name")!.Value == "Customers"));
    }

    [TestMethod]
    public void Backup_OfEmptyDatabase_RestoresToEmpty()
    {
        using (var source = CreateContext())
        {
            source.Database.BackupToXml(_file);
        }

        using var target = CreateContext();
        target.Customers.Add(new Customer { Name = "to be removed" });
        target.SaveChanges();

        target.Database.RestoreFromXml(_file);

        Assert.AreEqual(0, target.Customers.Count());
    }

    [TestMethod]
    public void Backup_AndRestore_WorkWithStreams()
    {
        using var buffer = new MemoryStream();
        using (var source = CreateContext())
        {
            source.Customers.Add(new Customer { Name = "via stream" });
            source.SaveChanges();
            source.Database.BackupToXml(buffer);
        }

        buffer.Position = 0;
        using var target = CreateContext();
        target.Database.RestoreFromXml(buffer);

        Assert.AreEqual("via stream", target.Customers.Single().Name);
    }

    [TestMethod]
    public void Blobs_AndUserTables_RoundTrip()
    {
        using (var source = CreateContext())
        {
            source.Database.ExecuteSqlRaw("CREATE TABLE Attachments (Id INTEGER PRIMARY KEY, Data BLOB NOT NULL, Note TEXT)");
            source.Database.ExecuteSqlRaw("INSERT INTO Attachments (Id, Data, Note) VALUES (1, X'00FF10AB', 'bin')");
            source.Database.ExecuteSqlRaw("INSERT INTO Attachments (Id, Data, Note) VALUES (2, X'01', NULL)");
            source.Database.BackupToXml(_file);
        }

        var targetName = $"{DatabaseName}-blob";
        try
        {
            using var target = new TestDbContext(OptionsFor(targetName));
            target.Database.RestoreFromXml(_file);

            using var command = target.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT Data, Note FROM Attachments WHERE Id = 1";
            target.Database.OpenConnection();
            using var reader = command.ExecuteReader();
            Assert.IsTrue(reader.Read());
            CollectionAssert.AreEqual(new byte[] { 0x00, 0xFF, 0x10, 0xAB }, (byte[])reader[0]);
            Assert.AreEqual("bin", reader.GetString(1));
            reader.Close();

            command.CommandText = "SELECT Note FROM Attachments WHERE Id = 2";
            Assert.IsTrue(command.ExecuteScalar() is DBNull);
        }
        finally
        {
            RelationalInMemoryDatabase.Drop(targetName);
        }
    }

    [TestMethod]
    public void Restore_WithForeignKeyViolation_RollsBackAndLeavesDataUnchanged()
    {
        File.WriteAllText(_file, """
            <RelationalInMemoryBackup version="1">
              <Schema />
              <Table name="Orders">
                <Row>
                  <Column name="Id" type="integer">1</Column>
                  <Column name="CustomerId" type="integer">999</Column>
                </Row>
              </Table>
            </RelationalInMemoryBackup>
            """);

        using var target = CreateContext();
        target.Customers.Add(new Customer { Name = "survivor" });
        target.SaveChanges();

        var ex = Assert.ThrowsExactly<InvalidDataException>(() => target.Database.RestoreFromXml(_file));

        StringAssert.Contains(ex.Message, "foreign key");
        Assert.AreEqual("survivor", target.Customers.Single().Name, "the failed restore must not touch existing rows");
    }

    [TestMethod]
    public void Restore_KeepsForeignKeysEnforced_Afterwards()
    {
        using (var source = CreateContext())
        {
            source.Customers.Add(new Customer { Name = "c" });
            source.SaveChanges();
            source.Database.BackupToXml(_file);
        }

        using var target = CreateContext();
        target.Database.RestoreFromXml(_file);

        Assert.AreEqual(1L, ScalarPragma(target, "foreign_keys"));
        target.Orders.Add(new Order { CustomerId = 4040 });
        Assert.ThrowsExactly<DbUpdateException>(() => target.SaveChanges());
    }

    [TestMethod]
    public void Restore_RejectsAnUnsupportedVersion()
    {
        File.WriteAllText(_file, "<RelationalInMemoryBackup version=\"2\"><Schema /></RelationalInMemoryBackup>");

        using var target = CreateContext();
        var ex = Assert.ThrowsExactly<InvalidDataException>(() => target.Database.RestoreFromXml(_file));

        StringAssert.Contains(ex.Message, "version");
    }

    [TestMethod]
    public void Restore_RejectsAFileThatIsNotABackup()
    {
        File.WriteAllText(_file, "<Something />");

        using var target = CreateContext();
        Assert.ThrowsExactly<InvalidDataException>(() => target.Database.RestoreFromXml(_file));
    }

    [TestMethod]
    public void Restore_InsideAnOpenTransaction_IsRejected()
    {
        File.WriteAllText(_file, "<RelationalInMemoryBackup version=\"1\"><Schema /></RelationalInMemoryBackup>");

        using var target = CreateContext();
        using var tx = target.Database.BeginTransaction();

        Assert.ThrowsExactly<InvalidOperationException>(() => target.Database.RestoreFromXml(_file));
    }

    [TestMethod]
    public void Backup_InsideAnOpenTransaction_SeesUncommittedRows()
    {
        using var context = CreateContext();
        using var tx = context.Database.BeginTransaction();
        context.Customers.Add(new Customer { Name = "in flight" });
        context.SaveChanges();

        using var buffer = new MemoryStream();
        context.Database.BackupToXml(buffer);
        tx.Rollback();

        buffer.Position = 0;
        var document = XDocument.Load(buffer);
        Assert.IsTrue(document.Descendants("Column").Any(c => (string?)c.Value == "in flight"));
    }

    [TestMethod]
    public void Backup_LeavesTheConnectionClosed_WhenItOpenedIt()
    {
        using var context = CreateContext();
        context.Database.CloseConnection();

        context.Database.BackupToXml(_file);

        Assert.AreEqual(System.Data.ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    private static void SeedRichData(TestDbContext context)
    {
        var customerA = new Customer { Name = "O'Brien <Ann> & \"Q\"" };
        var customerB = new Customer { Name = "line one\r\nline two" };
        context.Customers.AddRange(customerA, customerB);
        context.SaveChanges();

        var orderA = new Order { CustomerId = customerA.Id };
        var orderB = new Order { CustomerId = customerB.Id };
        context.Orders.AddRange(orderA, orderB);
        context.SaveChanges();

        var productA = new Product { Sku = "SKU-A", Price = 100 };
        var productB = new Product { Sku = "SKU-B", Price = 0 };
        context.Products.AddRange(productA, productB);
        context.SaveChanges();

        context.OrderLines.AddRange(
            new OrderLine { OrderId = orderA.Id, ProductId = productA.Id, Quantity = 2 },
            new OrderLine { OrderId = orderA.Id, ProductId = null, Quantity = 1 },
            new OrderLine { OrderId = orderB.Id, ProductId = productB.Id, Quantity = 5 });
        context.SaveChanges();
    }

    private static long ScalarPragma(DbContext context, string pragma)
    {
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {pragma}";
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
