using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>Builds the conventions of the RelationalInMemory provider: the relational conventions, unchanged.</summary>
public sealed class RelationalInMemoryConventionSetBuilder : RelationalConventionSetBuilder
{
    /// <summary>Creates the builder.</summary>
    public RelationalInMemoryConventionSetBuilder(
        ProviderConventionSetBuilderDependencies dependencies,
        RelationalConventionSetBuilderDependencies relationalDependencies)
        : base(dependencies, relationalDependencies)
    {
    }
}
