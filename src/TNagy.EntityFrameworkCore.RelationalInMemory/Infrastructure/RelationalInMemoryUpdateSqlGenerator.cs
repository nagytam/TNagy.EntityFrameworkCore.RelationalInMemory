using Microsoft.EntityFrameworkCore.Update;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>Generates the INSERT, UPDATE and DELETE statements for changes; the engine supports RETURNING.</summary>
public sealed class RelationalInMemoryUpdateSqlGenerator : UpdateSqlGenerator
{
    /// <summary>Creates the generator.</summary>
    public RelationalInMemoryUpdateSqlGenerator(UpdateSqlGeneratorDependencies dependencies)
        : base(dependencies)
    {
    }
}
