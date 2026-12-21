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
    public RelationalInMemoryOptionsExtension(string? databaseName, bool enforceForeignKeys)
    {
        if (databaseName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        }

        DatabaseName = databaseName ?? $"relational-in-memory-{Guid.NewGuid():N}";
        EnforceForeignKeys = enforceForeignKeys;
        Anonymous = databaseName is null ? new InMemoryDatabase(DatabaseName) : null;
    }

    private RelationalInMemoryOptionsExtension(RelationalInMemoryOptionsExtension copy)
        : base(copy)
    {
        DatabaseName = copy.DatabaseName;
        EnforceForeignKeys = copy.EnforceForeignKeys;
        Anonymous = copy.Anonymous;
    }

    /// <summary>The name of the in-memory database.</summary>
    public string DatabaseName { get; }

    /// <summary>Whether foreign keys are enforced on every connection.</summary>
    public bool EnforceForeignKeys { get; }

    /// <summary>The database of an unnamed configuration, owned by these options. Null for named databases.</summary>
    internal InMemoryDatabase? Anonymous { get; }

    /// <summary>The database this configuration uses.</summary>
    internal InMemoryDatabase Database => Anonymous ?? RelationalInMemoryDatabase.Acquire(DatabaseName);

    /// <inheritdoc />
    public override DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public override void ApplyServices(IServiceCollection services) => services.AddEntityFrameworkRelationalInMemory();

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
            $"using RelationalInMemory database '{Extension.DatabaseName}' (foreign keys: {(Extension.EnforceForeignKeys ? "on" : "off")}) ";

        // The database is not part of the cache key. Connections and the database creator are scoped services that
        // read the database from each context's options, so no singleton holds database state, and contexts on
        // different databases can share one service provider.
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override int GetServiceProviderHashCode() => 0;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["RelationalInMemory:DatabaseName"] = Extension.DatabaseName;
            debugInfo["RelationalInMemory:EnforceForeignKeys"] = Extension.EnforceForeignKeys.ToString();
        }
    }
}
