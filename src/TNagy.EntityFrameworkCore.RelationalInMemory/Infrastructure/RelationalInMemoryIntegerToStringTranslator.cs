using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Translates <c>ToString()</c> on an integer or <c>Nullable</c> integer column, such as <c>o.Score.ToString() == "5"</c>,
/// to a <c>CAST</c> to text. EF Core's relational translator has no <c>ToString</c> translation of its own, so without
/// this plugin the query fails with "Translation of method 'object.ToString' failed". A NULL value stays NULL.
/// </summary>
public sealed class RelationalInMemoryIntegerToStringPlugin(ISqlExpressionFactory sqlExpressionFactory)
    : IMethodCallTranslatorPlugin
{
    /// <inheritdoc />
    public IEnumerable<IMethodCallTranslator> Translators { get; } =
        [new IntegerToStringMethodTranslator(sqlExpressionFactory)];
}

/// <summary>Translates the parameterless <c>ToString</c> of an integer value to <c>CAST(value AS text)</c>.</summary>
internal sealed class IntegerToStringMethodTranslator(ISqlExpressionFactory sqlExpressionFactory) : IMethodCallTranslator
{
    private static readonly HashSet<Type> IntegerTypes = [typeof(byte), typeof(short), typeof(int), typeof(long)];

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (instance is null || arguments.Count != 0 || method.Name != nameof(ToString))
        {
            return null;
        }

        // A Nullable<int> receiver reaches the translator boxed to object, so look through the boxing Convert.
        var value = instance;
        if (value is SqlUnaryExpression { OperatorType: ExpressionType.Convert } boxed && boxed.Type == typeof(object))
        {
            value = boxed.Operand;
        }

        var type = Nullable.GetUnderlyingType(value.Type) ?? value.Type;
        return IntegerTypes.Contains(type)
            ? sqlExpressionFactory.Convert(value, typeof(string))
            : null;
    }
}
