using System.Text;
using Microsoft.EntityFrameworkCore.Storage;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>Writes identifiers and parameter markers the way the emulated database does.</summary>
public sealed class RelationalInMemorySqlGenerationHelper : RelationalSqlGenerationHelper
{
    private readonly RelationalInMemoryCompatibility _compatibility;

    /// <summary>Creates the helper for the configured compatibility.</summary>
    public RelationalInMemorySqlGenerationHelper(
        RelationalSqlGenerationHelperDependencies dependencies,
        RelationalInMemoryCompatibility compatibility)
        : base(dependencies)
    {
        _compatibility = compatibility;
    }

    /// <inheritdoc />
    public override string DelimitIdentifier(string identifier) => Dialect.Quote(_compatibility, identifier);

    /// <inheritdoc />
    public override void DelimitIdentifier(StringBuilder builder, string identifier) =>
        builder.Append(DelimitIdentifier(identifier));

    /// <inheritdoc />
    public override string EscapeIdentifier(string identifier) => DelimitIdentifier(identifier)[1..^1];

    /// <inheritdoc />
    public override void EscapeIdentifier(StringBuilder builder, string identifier) =>
        builder.Append(EscapeIdentifier(identifier));

    /// <inheritdoc />
    public override string GenerateParameterNamePlaceholder(string name) => Dialect.ParameterPrefix(_compatibility) + name;

    /// <inheritdoc />
    public override void GenerateParameterNamePlaceholder(StringBuilder builder, string name) =>
        builder.Append(GenerateParameterNamePlaceholder(name));
}
