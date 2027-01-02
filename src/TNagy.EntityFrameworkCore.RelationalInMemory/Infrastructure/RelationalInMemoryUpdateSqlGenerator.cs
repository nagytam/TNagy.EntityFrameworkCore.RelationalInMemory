using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Update;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>Generates the INSERT, UPDATE and DELETE statements for changes; the engine supports RETURNING.</summary>
public sealed class RelationalInMemoryUpdateSqlGenerator : UpdateSqlGenerator
{
    private static readonly Regex ParameterPlaceholder = new(@"@p(\d+)", RegexOptions.CultureInvariant);

    private readonly RelationalInMemoryCompatibility _compatibility;

    /// <summary>Creates the generator.</summary>
    public RelationalInMemoryUpdateSqlGenerator(UpdateSqlGeneratorDependencies dependencies, RelationalInMemoryCompatibility compatibility)
        : base(dependencies)
    {
        _compatibility = compatibility;
    }

    /// <summary>
    /// A mapped stored procedure that reports its rows affected is called as EXEC @n = procedure args in SQL Server, so the
    /// count comes back in the variable. EF does not name that variable in the base call, so it takes the next placeholder
    /// after the parameters of the call.
    /// </summary>
    public override ResultSetMapping AppendStoredProcedureCall(
        StringBuilder commandStringBuilder,
        IReadOnlyModificationCommand command,
        int commandPosition,
        out bool requiresTransaction)
    {
        var start = commandStringBuilder.Length;
        var mapping = base.AppendStoredProcedureCall(commandStringBuilder, command, commandPosition, out requiresTransaction);
        if (_compatibility is not (RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse)
            || command.StoreStoredProcedure.ReturnValue is null)
        {
            return mapping;
        }

        var call = commandStringBuilder.ToString(start, commandStringBuilder.Length - start);
        if (!call.StartsWith("CALL ", StringComparison.Ordinal))
        {
            return mapping;
        }

        var highest = ParameterPlaceholder.Matches(call)
            .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .DefaultIfEmpty(-1)
            .Max();
        commandStringBuilder.Length = start;
        commandStringBuilder.Append("EXEC @p").Append(highest + 1).Append(" = ").Append(call, "CALL ".Length, call.Length - "CALL ".Length);

        // EF reads the rows affected from the first output parameter only when the mapping says the call has output parameters.
        return mapping | ResultSetMapping.HasOutputParameters;
    }
}
