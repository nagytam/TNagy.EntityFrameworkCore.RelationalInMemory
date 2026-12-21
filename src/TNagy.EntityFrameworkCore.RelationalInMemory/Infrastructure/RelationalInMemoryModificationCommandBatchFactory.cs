using Microsoft.EntityFrameworkCore.Update;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Creates one batch per statement. The engine parses one statement at a time, so statements are not combined.
/// </summary>
public sealed class RelationalInMemoryModificationCommandBatchFactory : IModificationCommandBatchFactory
{
    private readonly ModificationCommandBatchFactoryDependencies _dependencies;

    /// <summary>Creates the factory.</summary>
    public RelationalInMemoryModificationCommandBatchFactory(ModificationCommandBatchFactoryDependencies dependencies)
    {
        _dependencies = dependencies;
    }

    /// <inheritdoc />
    public ModificationCommandBatch Create() => new SingularModificationCommandBatch(_dependencies);
}
