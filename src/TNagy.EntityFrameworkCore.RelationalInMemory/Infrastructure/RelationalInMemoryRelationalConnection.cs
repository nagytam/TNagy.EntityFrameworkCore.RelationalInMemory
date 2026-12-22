using System.Data.Common;
using Microsoft.EntityFrameworkCore.Storage;
using TNagy.EntityFrameworkCore.RelationalInMemory.Data;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>The relational connection Entity Framework Core uses; it opens <see cref="RelationalInMemoryConnection"/>.</summary>
public sealed class RelationalInMemoryRelationalConnection : RelationalConnection
{
    private readonly RelationalInMemoryOptionsExtension _options;

    /// <summary>Creates the connection for the options of a context.</summary>
    public RelationalInMemoryRelationalConnection(RelationalConnectionDependencies dependencies)
        : base(dependencies)
    {
        _options = dependencies.ContextOptions.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("UseRelationalInMemory() must be called to configure the context.");
    }

    /// <summary>The options of the context this connection serves.</summary>
    internal RelationalInMemoryOptionsExtension Options => _options;

    /// <inheritdoc />
    protected override DbConnection CreateDbConnection() =>
        new RelationalInMemoryConnection(
            _options.Database,
            _options.EnforceForeignKeys,
            _options.Compatibility,
            new ConnectionSettings(
                _options.BusyDatabase,
                _options.DiskFull,
                _options.StatementCheck,
                _options.Clock,
                _options.Faults,
                _options.Recorder,
                _options.ReadOnly,
                _options.ConnectionLimit,
                _options.Meter));
}
