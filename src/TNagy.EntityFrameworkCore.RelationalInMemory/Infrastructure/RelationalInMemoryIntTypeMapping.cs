using Microsoft.EntityFrameworkCore.Storage;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// The mapping of <c>int</c>. It derives from EF Core's <see cref="IntTypeMapping"/>, which EF Core casts to when it
/// expands a collection parameter into a VALUES table, so an <c>int</c> mapping of any other type fails there.
/// </summary>
public sealed class RelationalInMemoryIntTypeMapping : IntTypeMapping
{
    private readonly RelationalInMemoryCompatibility _compatibility;

    /// <summary>Creates the mapping for an integer column with the dialect's type name.</summary>
    public RelationalInMemoryIntTypeMapping(string storeType, RelationalInMemoryCompatibility compatibility)
        : base(storeType)
    {
        _compatibility = compatibility;
    }

    private RelationalInMemoryIntTypeMapping(RelationalTypeMappingParameters parameters, RelationalInMemoryCompatibility compatibility)
        : base(parameters)
    {
        _compatibility = compatibility;
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new RelationalInMemoryIntTypeMapping(parameters, _compatibility);
}
