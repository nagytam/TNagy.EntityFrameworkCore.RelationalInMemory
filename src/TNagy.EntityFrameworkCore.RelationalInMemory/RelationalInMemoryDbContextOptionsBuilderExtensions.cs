using Microsoft.EntityFrameworkCore.Infrastructure;
using TNagy.EntityFrameworkCore.RelationalInMemory;
using TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Extension methods that configure a <see cref="DbContext"/> to use the RelationalInMemory provider.
/// </summary>
public static class RelationalInMemoryDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Uses a named, shared, in-memory relational database with full relational integrity:
    /// foreign keys, unique and check constraints, NOT NULL, indexes and transactions.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="databaseName">
    /// The database name. Contexts that use the same name share one database. When omitted, a new
    /// unique database is created for this options instance.
    /// </param>
    /// <param name="enforceForeignKeys">
    /// Whether foreign key constraints are enforced. Defaults to <see langword="true"/>.
    /// </param>
    /// <param name="compatibility">
    /// The database whose SQL dialect, data types and rules are emulated. Defaults to
    /// <see cref="RelationalInMemoryCompatibility.PostgreSql"/>. See the README for what each value changes.
    /// </param>
    public static DbContextOptionsBuilder UseRelationalInMemory(
        this DbContextOptionsBuilder optionsBuilder,
        string? databaseName = null,
        bool enforceForeignKeys = true,
        RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        if (databaseName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        }

        var extension = new RelationalInMemoryOptionsExtension(databaseName, enforceForeignKeys, compatibility);
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension);

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="UseRelationalInMemory(DbContextOptionsBuilder, string?, bool, RelationalInMemoryCompatibility)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> UseRelationalInMemory<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        string? databaseName = null,
        bool enforceForeignKeys = true,
        RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseRelationalInMemory(
            (DbContextOptionsBuilder)optionsBuilder, databaseName, enforceForeignKeys, compatibility);

    /// <summary>
    /// Simulates a busy database by adding latency to the statements and commits of the context.
    /// Call it after <c>UseRelationalInMemory()</c>. Calling it again replaces the earlier simulation.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="queryDelay">The delay added to each read statement.</param>
    /// <param name="writeDelay">The delay added to each write statement, including DDL.</param>
    /// <param name="commitDelay">The delay added to each transaction commit.</param>
    /// <param name="jitter">The relative random variation of each delay, from 0 to 1.</param>
    /// <param name="seed">The seed of the jitter, for repeatable delays.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A delay is negative, or the jitter is outside 0 to 1.</exception>
    /// <seealso cref="BusyDatabaseSimulation"/>
    public static DbContextOptionsBuilder SimulateBusyDatabase(
        this DbContextOptionsBuilder optionsBuilder,
        TimeSpan queryDelay = default,
        TimeSpan writeDelay = default,
        TimeSpan commitDelay = default,
        double jitter = 0,
        int? seed = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before SimulateBusyDatabase().");
        var simulation = new BusyDatabaseSimulation(queryDelay, writeDelay, commitDelay, jitter, seed);
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithBusyDatabase(simulation));

        return optionsBuilder;
    }

    /// <summary>
    /// Simulates a full disk: writes and commits fail with a <see cref="RelationalInMemoryErrorCode.DiskFull"/> error.
    /// Call it after <c>UseRelationalInMemory()</c>. The simulation is reachable afterwards as
    /// <c>options.FindExtension&lt;RelationalInMemoryOptionsExtension&gt;().DiskFull</c>, where <c>Fill()</c> and <c>Free()</c> change the disk state.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="writesBeforeFull">How many writes succeed before the disk fills. Null means it fills only when <c>Fill()</c> is called.</param>
    /// <param name="full">Whether the disk starts full.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    /// <seealso cref="DiskFullSimulation"/>
    public static DbContextOptionsBuilder SimulateDiskFull(
        this DbContextOptionsBuilder optionsBuilder,
        int? writesBeforeFull = null,
        bool full = false)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before SimulateDiskFull().");
        var simulation = new DiskFullSimulation(writesBeforeFull, full);
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithDiskFull(simulation));

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="SimulateDiskFull(DbContextOptionsBuilder, int?, bool)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> SimulateDiskFull<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        int? writesBeforeFull = null,
        bool full = false)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)SimulateDiskFull((DbContextOptionsBuilder)optionsBuilder, writesBeforeFull, full);

    /// <summary>
    /// Simulates a read-only database: every statement that writes, including DDL, fails with a
    /// <see cref="RelationalInMemoryErrorCode.ReadOnly"/> error, and reads keep working.
    /// Call it after <c>UseRelationalInMemory()</c>. The simulation is reachable afterwards as
    /// <c>options.FindExtension&lt;RelationalInMemoryOptionsExtension&gt;().ReadOnly</c>, where <c>Enable()</c> and <c>Disable()</c> change the state.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="readOnly">Whether the database starts read-only. Defaults to true.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    /// <seealso cref="ReadOnlySimulation"/>
    public static DbContextOptionsBuilder SimulateReadOnly(
        this DbContextOptionsBuilder optionsBuilder,
        bool readOnly = true)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before SimulateReadOnly().");
        var simulation = new ReadOnlySimulation(readOnly);
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithReadOnly(simulation));

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="SimulateReadOnly(DbContextOptionsBuilder, bool)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> SimulateReadOnly<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        bool readOnly = true)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)SimulateReadOnly((DbContextOptionsBuilder)optionsBuilder, readOnly);

    /// <summary>
    /// Simulates a server that accepts only <paramref name="maxConnections"/> connections at once. Opening a connection
    /// beyond the limit fails with a <see cref="RelationalInMemoryErrorCode.TooManyConnections"/> error. A connection
    /// frees its place when it closes, or when it is lost.
    /// Call it after <c>UseRelationalInMemory()</c>. The limit is reachable afterwards as
    /// <c>options.FindExtension&lt;RelationalInMemoryOptionsExtension&gt;().ConnectionLimit</c>, which reports the open count.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="maxConnections">How many connections may be open at once. Zero refuses every connection.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConnections"/> is negative.</exception>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    /// <seealso cref="ConnectionLimit"/>
    public static DbContextOptionsBuilder SimulateConnectionLimit(
        this DbContextOptionsBuilder optionsBuilder,
        int maxConnections)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before SimulateConnectionLimit().");
        var limit = new ConnectionLimit(maxConnections);
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithConnectionLimit(limit));

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="SimulateConnectionLimit(DbContextOptionsBuilder, int)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> SimulateConnectionLimit<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        int maxConnections)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)SimulateConnectionLimit((DbContextOptionsBuilder)optionsBuilder, maxConnections);

    /// <summary>
    /// Checks the statements of the context for excessive database activity: too many statements in a time window,
    /// the same statement repeated (an N+1 query), too many rows from one statement, or a statement that takes too long.
    /// Call it after <c>UseRelationalInMemory()</c>. Calling it again replaces the earlier check. The check is reachable
    /// afterwards as <c>options.FindExtension&lt;RelationalInMemoryOptionsExtension&gt;().StatementCheck</c>.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="maxStatements">The most statements allowed in one window. Null means no limit.</param>
    /// <param name="window">The length of the sliding window. Defaults to one minute.</param>
    /// <param name="maxRepeatedStatements">The most times one SQL text may run in one window. Null means no limit.</param>
    /// <param name="maxRowsPerStatement">The most rows one statement may return or affect. Null means no limit.</param>
    /// <param name="maxStatementDuration">The longest one statement may take, including simulated delays. Null means no limit.</param>
    /// <param name="mode">Throw on a violation (the default), or only record it.</param>
    /// <param name="timeProvider">The clock for the window. Defaults to the system clock.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit or the window is out of range.</exception>
    /// <seealso cref="ExcessiveStatementCheck"/>
    public static DbContextOptionsBuilder CheckExcessiveStatements(
        this DbContextOptionsBuilder optionsBuilder,
        int? maxStatements = null,
        TimeSpan? window = null,
        int? maxRepeatedStatements = null,
        int? maxRowsPerStatement = null,
        TimeSpan? maxStatementDuration = null,
        StatementCheckMode mode = StatementCheckMode.Throw,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before CheckExcessiveStatements().");
        var check = new ExcessiveStatementCheck(
            maxStatements, window, maxRepeatedStatements, maxRowsPerStatement, maxStatementDuration, mode, timeProvider);
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithStatementCheck(check));

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="CheckExcessiveStatements(DbContextOptionsBuilder, int?, TimeSpan?, int?, int?, TimeSpan?, StatementCheckMode, TimeProvider?)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> CheckExcessiveStatements<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        int? maxStatements = null,
        TimeSpan? window = null,
        int? maxRepeatedStatements = null,
        int? maxRowsPerStatement = null,
        TimeSpan? maxStatementDuration = null,
        StatementCheckMode mode = StatementCheckMode.Throw,
        TimeProvider? timeProvider = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)CheckExcessiveStatements(
            (DbContextOptionsBuilder)optionsBuilder, maxStatements, window, maxRepeatedStatements,
            maxRowsPerStatement, maxStatementDuration, mode, timeProvider);

    /// <summary>
    /// Reads the SQL time functions (CURRENT_TIMESTAMP, GETDATE(), NOW() and the rest) from the given clock, so a test can fix
    /// or advance the time. Call it after <c>UseRelationalInMemory()</c>. Calling it again replaces the earlier clock.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="clock">The clock. Use a fake time provider (such as Microsoft.Extensions.Time.Testing.FakeTimeProvider) or your own.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    public static DbContextOptionsBuilder SimulateClock(this DbContextOptionsBuilder optionsBuilder, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(clock);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before SimulateClock().");
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithClock(clock));

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="SimulateClock(DbContextOptionsBuilder, TimeProvider)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> SimulateClock<TContext>(this DbContextOptionsBuilder<TContext> optionsBuilder, TimeProvider clock)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)SimulateClock((DbContextOptionsBuilder)optionsBuilder, clock);

    /// <summary>
    /// Makes chosen statements or commits fail. The rules are added to a <see cref="FaultInjector"/> that the configure
    /// action receives, and that stays reachable afterwards as <c>options.FindExtension&lt;RelationalInMemoryOptionsExtension&gt;().Faults</c>.
    /// Call it after <c>UseRelationalInMemory()</c>. Calling it again replaces the earlier injector.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="configure">Adds the fault rules, for example <c>f => f.FailNext(RelationalInMemoryErrorCode.Deadlock)</c>.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    /// <seealso cref="FaultInjector"/>
    public static DbContextOptionsBuilder InjectFaults(this DbContextOptionsBuilder optionsBuilder, Action<FaultInjector> configure)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(configure);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before InjectFaults().");
        var injector = new FaultInjector();
        configure(injector);
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithFaults(injector));

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="InjectFaults(DbContextOptionsBuilder, Action{FaultInjector})"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> InjectFaults<TContext>(this DbContextOptionsBuilder<TContext> optionsBuilder, Action<FaultInjector> configure)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)InjectFaults((DbContextOptionsBuilder)optionsBuilder, configure);

    /// <summary>
    /// Records every statement the context sends, with its parameters, row count and error, in a <see cref="StatementRecorder"/>.
    /// Call it after <c>UseRelationalInMemory()</c>. The recorder is reachable afterwards as
    /// <c>options.FindExtension&lt;RelationalInMemoryOptionsExtension&gt;().Recorder</c>.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="recorder">The recorder to add to. A new one is created when omitted.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    public static DbContextOptionsBuilder RecordStatements(this DbContextOptionsBuilder optionsBuilder, StatementRecorder? recorder = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before RecordStatements().");
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithRecorder(recorder ?? new StatementRecorder()));

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="RecordStatements(DbContextOptionsBuilder, StatementRecorder?)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> RecordStatements<TContext>(this DbContextOptionsBuilder<TContext> optionsBuilder, StatementRecorder? recorder = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)RecordStatements((DbContextOptionsBuilder)optionsBuilder, recorder);

    /// <summary>
    /// Measures the bytes the context sends to and receives from the database, and the current speed in megabytes per
    /// second, in a <see cref="TransferMeter"/>. Call it after <c>UseRelationalInMemory()</c>. The meter is reachable
    /// afterwards as <c>options.FindExtension&lt;RelationalInMemoryOptionsExtension&gt;().Meter</c>.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="meter">The meter to add to. A meter with a one-second window is created when omitted.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    public static DbContextOptionsBuilder MeasureTransfer(this DbContextOptionsBuilder optionsBuilder, TransferMeter? meter = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before MeasureTransfer().");
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension.WithMeter(meter ?? new TransferMeter()));

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="MeasureTransfer(DbContextOptionsBuilder, TransferMeter?)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> MeasureTransfer<TContext>(this DbContextOptionsBuilder<TContext> optionsBuilder, TransferMeter? meter = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)MeasureTransfer((DbContextOptionsBuilder)optionsBuilder, meter);

    /// <summary>
    /// Retries transient failures (deadlocks, lost connections and write conflicts) of <c>SaveChanges</c> and of the
    /// context's operations, as <c>EnableRetryOnFailure</c> does for the SQL Server provider. Call it after
    /// <c>UseRelationalInMemory()</c>. Other errors are raised at once.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="maxRetryCount">The number of retries after the first attempt.</param>
    /// <param name="maxRetryDelay">The longest delay before a retry. Defaults to five seconds.</param>
    /// <exception cref="InvalidOperationException"><c>UseRelationalInMemory()</c> was not called first.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The retry count is negative, or the delay is negative.</exception>
    public static DbContextOptionsBuilder RetryTransientFailures(
        this DbContextOptionsBuilder optionsBuilder,
        int maxRetryCount = 3,
        TimeSpan? maxRetryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetryCount);

        var delay = maxRetryDelay ?? TimeSpan.FromSeconds(5);
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetryDelay), "The delay cannot be negative.");
        }

        var extension = optionsBuilder.Options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("Call UseRelationalInMemory() before RetryTransientFailures().");
        var updated = (RelationalInMemoryOptionsExtension)extension
            .WithExecutionStrategyFactory(dependencies => new RelationalInMemoryExecutionStrategy(dependencies, maxRetryCount, delay));
        updated = updated.WithRetryPolicy(new RetryPolicy(maxRetryCount, delay));
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(updated);

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="RetryTransientFailures(DbContextOptionsBuilder, int, TimeSpan?)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> RetryTransientFailures<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        int maxRetryCount = 3,
        TimeSpan? maxRetryDelay = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)RetryTransientFailures((DbContextOptionsBuilder)optionsBuilder, maxRetryCount, maxRetryDelay);

    /// <summary>
    /// Generic overload of <see cref="SimulateBusyDatabase(DbContextOptionsBuilder, TimeSpan, TimeSpan, TimeSpan, double, int?)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> SimulateBusyDatabase<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        TimeSpan queryDelay = default,
        TimeSpan writeDelay = default,
        TimeSpan commitDelay = default,
        double jitter = 0,
        int? seed = null)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)SimulateBusyDatabase(
            (DbContextOptionsBuilder)optionsBuilder, queryDelay, writeDelay, commitDelay, jitter, seed);
}
