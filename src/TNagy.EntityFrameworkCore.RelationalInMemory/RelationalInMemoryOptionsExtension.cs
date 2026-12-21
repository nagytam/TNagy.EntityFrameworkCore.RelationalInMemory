using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Carries the RelationalInMemory provider configuration inside <see cref="Microsoft.EntityFrameworkCore.DbContextOptions"/>.
/// </summary>
public sealed class RelationalInMemoryOptionsExtension : IDbContextOptionsExtension
{
    private readonly AnonymousDatabase? _anonymous;
    private DbContextOptionsExtensionInfo? _info;

    /// <summary>
    /// Creates the extension for a named database.
    /// </summary>
    public RelationalInMemoryOptionsExtension(string databaseName, bool enforceForeignKeys)
        : this(databaseName, enforceForeignKeys, anonymous: null)
    {
    }

    internal RelationalInMemoryOptionsExtension(AnonymousDatabase anonymous, bool enforceForeignKeys)
        : this(anonymous.Name, enforceForeignKeys, anonymous)
    {
    }

    private RelationalInMemoryOptionsExtension(string databaseName, bool enforceForeignKeys, AnonymousDatabase? anonymous)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        DatabaseName = databaseName;
        EnforceForeignKeys = enforceForeignKeys;
        _anonymous = anonymous;
    }

    /// <summary>The name of the in-memory database.</summary>
    public string DatabaseName { get; }

    /// <summary>Whether SQLite foreign key enforcement (<c>PRAGMA foreign_keys</c>) is switched on for every connection.</summary>
    public bool EnforceForeignKeys { get; }

    /// <summary>
    /// Discards this extension's database: the named database for named configurations, or the unnamed
    /// database owned by these options. Returns <see langword="false"/> when a named database was not alive.
    /// </summary>
    internal bool Discard()
    {
        if (_anonymous is not null)
        {
            _anonymous.Dispose();
            return true;
        }

        return RelationalInMemoryDatabase.Drop(DatabaseName);
    }

    /// <summary>
    /// Makes sure the database behind this configuration is alive, so that it survives between connections.
    /// </summary>
    internal void EnsureStorage()
    {
        if (_anonymous is not null)
        {
            _anonymous.EnsureOpen();
        }
        else
        {
            RelationalInMemoryDatabase.EnsureAlive(DatabaseName);
        }
    }

    /// <inheritdoc />
    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public void ApplyServices(IServiceCollection services)
    {
        // The storage engine and the relational pipeline are registered by the SQLite provider
        // that UseRelationalInMemory adds alongside this extension. Only the database creator is
        // wrapped, so that EnsureDeleted discards the named in-memory database.
        WrapDatabaseCreator<IDatabaseCreator>(services);
        WrapDatabaseCreator<IRelationalDatabaseCreator>(services);
        Decorate<IDatabaseProvider>(services, DatabaseProviderProxy.Wrap);
    }

    /// <inheritdoc />
    public void Validate(IDbContextOptions options)
    {
    }

    private static void WrapDatabaseCreator<TService>(IServiceCollection services)
        where TService : class
        => Decorate<TService>(services, (inner, provider) => DatabaseCreatorProxy<TService>.Wrap(inner, provider));

    private static void Decorate<TService>(IServiceCollection services, Func<TService, IServiceProvider, TService> wrap)
        where TService : class
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(TService));
        if (descriptor is null)
        {
            return;
        }

        // Replace, rather than add beside, the original: EF rejects two registrations of a database provider.
        services.Remove(descriptor);
        services.Add(ServiceDescriptor.Describe(
            typeof(TService),
            provider => wrap(CreateInner<TService>(descriptor, provider), provider),
            descriptor.Lifetime));
    }

    private static void Decorate<TService>(IServiceCollection services, Func<TService, TService> wrap)
        where TService : class
        => Decorate<TService>(services, (inner, _) => wrap(inner));

    private static TService CreateInner<TService>(ServiceDescriptor descriptor, IServiceProvider provider)
        where TService : class
    {
        if (descriptor.ImplementationInstance is TService instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (TService)descriptor.ImplementationFactory(provider);
        }

        return (TService)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!);
    }

    private sealed class ExtensionInfo : DbContextOptionsExtensionInfo
    {
        public ExtensionInfo(IDbContextOptionsExtension extension) : base(extension)
        {
        }

        private new RelationalInMemoryOptionsExtension Extension
            => (RelationalInMemoryOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider => false;

        public override string LogFragment
            => $"using RelationalInMemory database '{Extension.DatabaseName}' (foreign keys: {(Extension.EnforceForeignKeys ? "on" : "off")}) ";

        // All RelationalInMemory contexts share one service provider. Per-database settings are read
        // from each context's options at the point of use, so the database name must not affect caching.
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
            => other is ExtensionInfo;

        public override int GetServiceProviderHashCode() => 0;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["RelationalInMemory:DatabaseName"] = Extension.DatabaseName;
            debugInfo["RelationalInMemory:EnforceForeignKeys"] = Extension.EnforceForeignKeys.ToString();
        }
    }
}
