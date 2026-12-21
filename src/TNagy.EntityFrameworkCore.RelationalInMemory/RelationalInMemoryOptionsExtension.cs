using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Carries the RelationalInMemory provider configuration inside <see cref="Microsoft.EntityFrameworkCore.DbContextOptions"/>.
/// </summary>
public sealed class RelationalInMemoryOptionsExtension : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    /// <summary>
    /// Creates the extension with the given configuration.
    /// </summary>
    public RelationalInMemoryOptionsExtension(string databaseName, bool enforceForeignKeys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        DatabaseName = databaseName;
        EnforceForeignKeys = enforceForeignKeys;
    }

    /// <summary>The name of the in-memory database.</summary>
    public string DatabaseName { get; }

    /// <summary>Whether SQLite foreign key enforcement (<c>PRAGMA foreign_keys</c>) is switched on for every connection.</summary>
    public bool EnforceForeignKeys { get; }

    /// <inheritdoc />
    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    /// <inheritdoc />
    public void ApplyServices(IServiceCollection services)
    {
        // The storage engine and the relational pipeline are registered by the SQLite provider
        // that UseRelationalInMemory adds alongside this extension.
    }

    /// <inheritdoc />
    public void Validate(IDbContextOptions options)
    {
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
