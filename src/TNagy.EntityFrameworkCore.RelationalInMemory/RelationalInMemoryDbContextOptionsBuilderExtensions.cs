using Microsoft.EntityFrameworkCore.Infrastructure;
using TNagy.EntityFrameworkCore.RelationalInMemory;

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
