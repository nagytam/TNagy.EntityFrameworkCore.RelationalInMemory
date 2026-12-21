using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>Identifies the RelationalInMemory provider to Entity Framework Core.</summary>
public sealed class RelationalInMemoryDatabaseProvider : IDatabaseProvider
{
    /// <inheritdoc />
    public string Name => "TNagy.EntityFrameworkCore.RelationalInMemory";

    /// <inheritdoc />
    public bool IsConfigured(IDbContextOptions options) =>
        options.FindExtension<RelationalInMemoryOptionsExtension>() is not null;
}
