using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;
using TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Carries the RelationalInMemory configuration inside <see cref="Microsoft.EntityFrameworkCore.DbContextOptions"/>.
/// </summary>
public sealed class RelationalInMemoryOptionsExtension : RelationalOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    /// <summary>Creates the extension for a named database, or for an unnamed one when <paramref name="databaseName"/> is null.</summary>
    public RelationalInMemoryOptionsExtension(
        string? databaseName,
        bool enforceForeignKeys,
        RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql)
    {
        if (databaseName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        }

        DatabaseName = databaseName ?? $"relational-in-memory-{Guid.NewGuid():N}";
        EnforceForeignKeys = enforceForeignKeys;
        Compatibility = compatibility;
        Anonymous = databaseName is null ? new InMemoryDatabase(DatabaseName) : null;
    }

    private RelationalInMemoryOptionsExtension(RelationalInMemoryOptionsExtension copy)
        : base(copy)
    {
        DatabaseName = copy.DatabaseName;
        EnforceForeignKeys = copy.EnforceForeignKeys;
        Compatibility = copy.Compatibility;
        Anonymous = copy.Anonymous;
        BusyDatabase = copy.BusyDatabase;
        DiskFull = copy.DiskFull;
        StatementCheck = copy.StatementCheck;
        Clock = copy.Clock;
        Faults = copy.Faults;
        Recorder = copy.Recorder;
        Meter = copy.Meter;
        RetryPolicy = copy.RetryPolicy;
        ReadOnly = copy.ReadOnly;
        ConnectionLimit = copy.ConnectionLimit;
    }

    /// <summary>The name of the in-memory database.</summary>
    public string DatabaseName { get; }

    /// <summary>Whether foreign keys are enforced on every connection.</summary>
    public bool EnforceForeignKeys { get; }

    /// <summary>The database whose SQL dialect, types and rules the provider emulates.</summary>
    public RelationalInMemoryCompatibility Compatibility { get; }

    /// <summary>The latency added to statements and commits to simulate a busy database. Null when there is none.</summary>
    public BusyDatabaseSimulation? BusyDatabase { get; private set; }

    /// <summary>
    /// Returns a copy of these options that uses the given busy-database simulation. Pass null to remove it.
    /// </summary>
    internal RelationalInMemoryOptionsExtension WithBusyDatabase(BusyDatabaseSimulation? simulation)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.BusyDatabase = simulation;
        return copy;
    }

    /// <summary>The read-only simulation: writes fail while the database is read-only. Null when there is none.</summary>
    public ReadOnlySimulation? ReadOnly { get; private set; }

    /// <summary>Returns a copy of these options that uses the given read-only simulation. Pass null to remove it.</summary>
    internal RelationalInMemoryOptionsExtension WithReadOnly(ReadOnlySimulation? simulation)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.ReadOnly = simulation;
        return copy;
    }

    /// <summary>The limit on open connections: opening beyond it fails. Null when there is no limit.</summary>
    public ConnectionLimit? ConnectionLimit { get; private set; }

    /// <summary>Returns a copy of these options that uses the given connection limit. Pass null to remove it.</summary>
    internal RelationalInMemoryOptionsExtension WithConnectionLimit(ConnectionLimit? limit)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.ConnectionLimit = limit;
        return copy;
    }

    /// <summary>The full-disk simulation: writes and commits fail while the disk is full. Null when there is none.</summary>
    public DiskFullSimulation? DiskFull { get; private set; }

    /// <summary>Returns a copy of these options that uses the given full-disk simulation. Pass null to remove it.</summary>
    internal RelationalInMemoryOptionsExtension WithDiskFull(DiskFullSimulation? simulation)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.DiskFull = simulation;
        return copy;
    }

    /// <summary>The excessive-statement check: limits on statement counts, repeats, rows and duration. Null when there is none.</summary>
    public ExcessiveStatementCheck? StatementCheck { get; private set; }

    /// <summary>Returns a copy of these options that uses the given excessive-statement check. Pass null to remove it.</summary>
    internal RelationalInMemoryOptionsExtension WithStatementCheck(ExcessiveStatementCheck? check)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.StatementCheck = check;
        return copy;
    }

    /// <summary>The clock the SQL time functions read, such as CURRENT_TIMESTAMP and GETDATE(). Null for the system clock.</summary>
    public TimeProvider? Clock { get; private set; }

    /// <summary>Returns a copy of these options that reads SQL time from the given clock. Pass null to use the system clock.</summary>
    internal RelationalInMemoryOptionsExtension WithClock(TimeProvider? clock)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.Clock = clock;
        return copy;
    }

    /// <summary>The fault injector that makes chosen statements and commits fail. Null when there is none.</summary>
    public FaultInjector? Faults { get; private set; }

    /// <summary>Returns a copy of these options that uses the given fault injector. Pass null to remove it.</summary>
    internal RelationalInMemoryOptionsExtension WithFaults(FaultInjector? faults)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.Faults = faults;
        return copy;
    }

    /// <summary>The recorder that keeps every statement the context sends. Null when statements are not recorded.</summary>
    public StatementRecorder? Recorder { get; private set; }

    /// <summary>Returns a copy of these options that records statements in the given recorder. Pass null to stop recording.</summary>
    internal RelationalInMemoryOptionsExtension WithRecorder(StatementRecorder? recorder)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.Recorder = recorder;
        return copy;
    }

    /// <summary>The meter that counts the bytes sent and received, and the current speed. Null when transfers are not measured.</summary>
    public TransferMeter? Meter { get; private set; }

    /// <summary>Returns a copy of these options that measures transfers in the given meter. Pass null to stop measuring.</summary>
    internal RelationalInMemoryOptionsExtension WithMeter(TransferMeter? meter)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.Meter = meter;
        return copy;
    }

    /// <summary>How many times, and how long, a transient failure is retried. Null when transient failures are not retried.</summary>
    public RetryPolicy? RetryPolicy { get; private set; }

    /// <summary>Returns a copy of these options that retries transient failures with the given policy. Pass null to stop retrying.</summary>
    internal RelationalInMemoryOptionsExtension WithRetryPolicy(RetryPolicy? policy)
    {
        var copy = (RelationalInMemoryOptionsExtension)Clone();
        copy.RetryPolicy = policy;
        return copy;
    }

    /// <summary>The database of an unnamed configuration, owned by these options. Null for named databases.</summary>
    internal InMemoryDatabase? Anonymous { get; }

    /// <summary>The database this configuration uses.</summary>
    internal InMemoryDatabase Database => Anonymous ?? RelationalInMemoryDatabase.Acquire(DatabaseName);

    /// <inheritdoc />
    public override DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public override void ApplyServices(IServiceCollection services)
    {
        // The compatibility is a singleton: every provider service that depends on the dialect reads it from here.
        services.AddSingleton(typeof(RelationalInMemoryCompatibility), Compatibility);
        services.AddEntityFrameworkRelationalInMemory();
    }

    /// <inheritdoc />
    protected override RelationalOptionsExtension Clone() => new RelationalInMemoryOptionsExtension(this);

    private sealed class ExtensionInfo : RelationalExtensionInfo
    {
        public ExtensionInfo(IDbContextOptionsExtension extension)
            : base(extension)
        {
        }

        private new RelationalInMemoryOptionsExtension Extension => (RelationalInMemoryOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider => true;

        public override string LogFragment =>
            $"using RelationalInMemory database '{Extension.DatabaseName}' (compatibility: {Extension.Compatibility}, foreign keys: {(Extension.EnforceForeignKeys ? "on" : "off")}) ";

        // The database is not part of the cache key. Connections and the database creator are scoped services that
        // read the database from each context's options, so no singleton holds database state, and contexts on
        // different databases can share one service provider.
        // The compatibility is part of the key: the dialect-dependent services are built once per dialect.
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo info && info.Extension.Compatibility == Extension.Compatibility;

        public override int GetServiceProviderHashCode() => (int)Extension.Compatibility;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["RelationalInMemory:DatabaseName"] = Extension.DatabaseName;
            debugInfo["RelationalInMemory:EnforceForeignKeys"] = Extension.EnforceForeignKeys.ToString();
            debugInfo["RelationalInMemory:Compatibility"] = Extension.Compatibility.ToString();
            debugInfo["RelationalInMemory:BusyDatabase"] = Extension.BusyDatabase is null ? "off" : "on";
            debugInfo["RelationalInMemory:DiskFull"] = Extension.DiskFull is null ? "off" : "on";
            debugInfo["RelationalInMemory:ReadOnly"] = Extension.ReadOnly is null ? "off" : "on";
            debugInfo["RelationalInMemory:ConnectionLimit"] = Extension.ConnectionLimit is null ? "off" : "on";
            debugInfo["RelationalInMemory:StatementCheck"] = Extension.StatementCheck is null ? "off" : "on";
            debugInfo["RelationalInMemory:Clock"] = Extension.Clock is null ? "system" : "simulated";
            debugInfo["RelationalInMemory:Faults"] = Extension.Faults is null ? "off" : "on";
            debugInfo["RelationalInMemory:Recorder"] = Extension.Recorder is null ? "off" : "on";
            debugInfo["RelationalInMemory:TransferMeter"] = Extension.Meter is null ? "off" : "on";
            debugInfo["RelationalInMemory:RetryPolicy"] = Extension.RetryPolicy is null ? "off" : "on";
        }
    }
}
