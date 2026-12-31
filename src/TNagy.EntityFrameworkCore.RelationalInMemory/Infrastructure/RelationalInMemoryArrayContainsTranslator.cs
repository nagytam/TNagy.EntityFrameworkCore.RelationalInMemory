using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Translates <c>Contains</c> over a <c>string[]</c> column, such as <c>p.Codes.Contains("x")</c>, to the PostgreSQL
/// form <c>"x" = ANY("Codes")</c>, which the engine evaluates. Queries that use the array as a parameter list are
/// translated by the query translator instead.
/// </summary>
public sealed class RelationalInMemoryArrayContainsPlugin(ISqlExpressionFactory sqlExpressionFactory)
    : IMethodCallTranslatorPlugin
{
    /// <inheritdoc />
    public IEnumerable<IMethodCallTranslator> Translators { get; } =
        [new ArrayContainsMethodTranslator(sqlExpressionFactory)];
}

/// <summary>Translates the two-argument <c>Contains</c> of <c>Enumerable</c> over a text array column.</summary>
internal sealed class ArrayContainsMethodTranslator(ISqlExpressionFactory sqlExpressionFactory) : IMethodCallTranslator
{
    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (instance is not null
            || method.DeclaringType != typeof(Enumerable)
            || method.Name != nameof(Enumerable.Contains)
            || arguments.Count != 2
            || !PrimitiveArrayConverter.IsStoredArray(arguments[0].Type)
            || (arguments[0].TypeMapping as RelationalInMemoryTypeMapping)?.Compatibility != RelationalInMemoryCompatibility.PostgreSql)
        {
            return null;
        }

        var anyArray = sqlExpressionFactory.Function(
            "ANY",
            [arguments[0]],
            nullable: true,
            argumentsPropagateNullability: [true],
            typeof(bool));

        return sqlExpressionFactory.Equal(arguments[1], anyArray);
    }
}
