using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data;
using System.Data.Common;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TNagy.EntityFrameworkCore.RelationalInMemory.Tests.Model;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Tests;

/// <summary>Tests of the transfer meter: bytes sent and received, and the current speed in megabytes per second.</summary>
[TestClass]
public class TransferMeterTests : RelationalInMemoryTestBase
{
    /// <summary>A clock the test moves by hand.</summary>
    private sealed class TransferClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 14, 9, 26, 53, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static DbCommand Command(DbContext context, string sql)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            connection.Open();
        }

        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private static DbContextOptions<TestDbContext> MeteredOptions(string databaseName, TransferMeter meter) =>
        new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(databaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .MeasureTransfer(meter)
            .Options;

    [TestMethod]
    public void Meter_CountsOutgoingSqlTextAndParameters()
    {
        var meter = new TransferMeter();
        using var context = new TestDbContext(MeteredOptions(DatabaseName, meter));
        context.Database.EnsureCreated();
        var sentBefore = meter.BytesSent;

        const string sql = "SELECT @p";
        var command = Command(context, sql);
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@p";
        parameter.Value = "abcdefghij";
        command.Parameters.Add(parameter);
        command.ExecuteScalar();

        Assert.AreEqual(sentBefore + Encoding.UTF8.GetByteCount(sql) + 10, meter.BytesSent);
    }

    [TestMethod]
    public void Meter_CountsIncomingRowValues()
    {
        var meter = new TransferMeter();
        using var context = new TestDbContext(MeteredOptions(DatabaseName, meter));
        context.Database.EnsureCreated();
        var receivedBefore = meter.BytesReceived;

        // "héllo" is six bytes in UTF-8.
        var value = Command(context, "SELECT 'héllo'").ExecuteScalar();

        Assert.AreEqual("héllo", value);
        Assert.AreEqual(receivedBefore + 6, meter.BytesReceived);
    }

    [TestMethod]
    public void Meter_CountsOutgoingBytesOfAFailedStatementButNoIncomingBytes()
    {
        var meter = new TransferMeter();
        using var context = new TestDbContext(MeteredOptions(DatabaseName, meter));
        context.Database.EnsureCreated();
        var sentBefore = meter.BytesSent;
        var receivedBefore = meter.BytesReceived;

        const string sql = "SELECT * FROM no_such_table";
        Assert.ThrowsExactly<RelationalInMemoryException>(() => Command(context, sql).ExecuteNonQuery());

        Assert.AreEqual(sentBefore + Encoding.UTF8.GetByteCount(sql), meter.BytesSent);
        Assert.AreEqual(receivedBefore, meter.BytesReceived);
    }

    [TestMethod]
    public void Meter_ReportsCurrentSpeedOverItsWindow()
    {
        var clock = new TransferClock();
        var meter = new TransferMeter(TimeSpan.FromSeconds(1), clock);
        using var context = new TestDbContext(MeteredOptions(DatabaseName, meter));
        context.Database.EnsureCreated();
        meter.Reset();

        // A two-million-character parameter is about two megabytes sent in one statement.
        var command = Command(context, "SELECT @p");
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@p";
        parameter.Value = new string('x', 2_000_000);
        command.Parameters.Add(parameter);
        command.ExecuteScalar();

        // The statement echoes the parameter back, so the same two megabytes come in as well.
        Assert.AreEqual(2.0, meter.OutgoingMegabytesPerSecond, 0.01);
        Assert.AreEqual(2.0, meter.IncomingMegabytesPerSecond, 0.01);
        Assert.AreEqual(4.0, meter.TotalMegabytesPerSecond, 0.01);

        // The statement leaves the window after one second, so the speed falls back to zero.
        clock.Now = clock.Now.AddSeconds(1);
        Assert.AreEqual(0.0, meter.OutgoingMegabytesPerSecond, 0.0001);
        Assert.AreEqual(0.0, meter.IncomingMegabytesPerSecond, 0.0001);
        Assert.AreEqual(2_000_000 + Encoding.UTF8.GetByteCount("SELECT @p"), meter.BytesSent);
        Assert.AreEqual(2_000_000, meter.BytesReceived);
    }

    [TestMethod]
    public void Meter_ResetClearsTotalsAndWindow()
    {
        var clock = new TransferClock();
        var meter = new TransferMeter(timeProvider: clock);
        using var context = new TestDbContext(MeteredOptions(DatabaseName, meter));
        context.Database.EnsureCreated();
        Command(context, "SELECT 'abc'").ExecuteScalar();
        Assert.IsTrue(meter.BytesReceived > 0);

        meter.Reset();

        Assert.AreEqual(0, meter.BytesSent);
        Assert.AreEqual(0, meter.BytesReceived);
        Assert.AreEqual(0.0, meter.TotalMegabytesPerSecond, 0.0001);
    }

    [TestMethod]
    public void Meter_IsSharedByContextsFromTheSameOptions()
    {
        var meter = new TransferMeter();
        var options = MeteredOptions(DatabaseName, meter);
        using (var first = new TestDbContext(options))
        {
            first.Database.EnsureCreated();
        }

        using var second = new TestDbContext(options);
        var before = meter.BytesSent;
        Command(second, "SELECT 'shared'").ExecuteScalar();

        Assert.IsTrue(meter.BytesSent > before);
        Assert.AreSame(meter, options.FindExtension<RelationalInMemoryOptionsExtension>()!.Meter);
    }

    [TestMethod]
    public void Meter_IsOffUnlessRequested()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>().UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;

        Assert.IsNull(options.FindExtension<RelationalInMemoryOptionsExtension>()!.Meter);
    }

    [TestMethod]
    public void MeasureTransfer_WithoutMeter_CreatesOneWithADefaultWindow()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseRelationalInMemory(DatabaseName).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .MeasureTransfer()
            .Options;

        var meter = options.FindExtension<RelationalInMemoryOptionsExtension>()!.Meter!;
        Assert.AreEqual(TimeSpan.FromSeconds(1), meter.Window);
    }

    [TestMethod]
    public void MeasureTransfer_BeforeUseRelationalInMemory_Throws()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<TestDbContext>().MeasureTransfer());
    }

    [TestMethod]
    public void TransferMeter_RejectsANonPositiveWindow()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TransferMeter(TimeSpan.Zero));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new TransferMeter(TimeSpan.FromSeconds(-1)));
    }
}
