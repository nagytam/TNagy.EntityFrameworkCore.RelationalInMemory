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
    /// foreign keys, unique and check constraints, NOT NULL and transactions.
    /// </summary>
    /// <param name="optionsBuilder">The options builder.</param>
    /// <param name="databaseName">
    /// The database name. Contexts that use the same name share one database. When omitted, a new
    /// unique database is created for this options instance.
    /// </param>
    /// <param name="enforceForeignKeys">
    /// Whether foreign key constraints are enforced. Defaults to <see langword="true"/>.
    /// </param>
    public static DbContextOptionsBuilder UseRelationalInMemory(
        this DbContextOptionsBuilder optionsBuilder,
        string? databaseName = null,
        bool enforceForeignKeys = true)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        RelationalInMemoryOptionsExtension extension;
        if (databaseName is null)
        {
            extension = new RelationalInMemoryOptionsExtension(new AnonymousDatabase(), enforceForeignKeys);
        }
        else
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
            RelationalInMemoryDatabase.EnsureAlive(databaseName);
            extension = new RelationalInMemoryOptionsExtension(databaseName, enforceForeignKeys);
        }

        optionsBuilder.UseSqlite(RelationalInMemoryDatabase.GetConnectionString(extension.DatabaseName));
        optionsBuilder.AddInterceptors(RelationalInMemoryConnectionInterceptor.Instance);

        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(extension);

        return optionsBuilder;
    }

    /// <summary>
    /// Generic overload of <see cref="UseRelationalInMemory(DbContextOptionsBuilder, string?, bool)"/>.
    /// </summary>
    public static DbContextOptionsBuilder<TContext> UseRelationalInMemory<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder,
        string? databaseName = null,
        bool enforceForeignKeys = true)
        where TContext : DbContext
        => (DbContextOptionsBuilder<TContext>)UseRelationalInMemory(
            (DbContextOptionsBuilder)optionsBuilder, databaseName, enforceForeignKeys);
}
