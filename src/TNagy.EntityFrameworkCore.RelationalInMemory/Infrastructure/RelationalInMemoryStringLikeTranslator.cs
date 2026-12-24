using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Translates <c>string.Contains</c>, <c>string.StartsWith</c> and <c>string.EndsWith</c> to LIKE. EF Core's own string
/// translator does not produce a LIKE for these methods in this provider, so a query that uses them fails with
/// "Translation of method 'string.Contains' failed". <c>EF.Functions.Like</c> works, and this plugin builds the same
/// LIKE for the methods.
/// </summary>
/// <remarks>
/// The pattern escapes the wildcards <c>%</c> and <c>_</c> (and the escape character itself), so a search for
/// <c>"50%"</c> matches only the literal text. The escape character is <c>!</c>, which every dialect reads without
/// backslash processing. A constant argument is escaped while the query is translated. Any other argument is escaped in
/// SQL with <c>REPLACE</c>.
/// </remarks>
public sealed class RelationalInMemoryStringLikeTranslatorPlugin(ISqlExpressionFactory sqlExpressionFactory)
    : IMethodCallTranslatorPlugin
{
    /// <inheritdoc />
    public IEnumerable<IMethodCallTranslator> Translators { get; } =
        [new StringLikeMethodTranslator(sqlExpressionFactory)];
}

/// <summary>Translates the three string search methods to a LIKE expression.</summary>
internal sealed class StringLikeMethodTranslator(ISqlExpressionFactory sqlExpressionFactory) : IMethodCallTranslator
{
    /// <summary>The LIKE escape character. It is not a wildcard in any of the emulated dialects.</summary>
    internal const string EscapeCharacter = "!";

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        // Only the single-string overloads. The char, StringComparison and culture overloads are left alone.
        if (instance is null
            || method.DeclaringType != typeof(string)
            || arguments.Count != 1
            || method.GetParameters()[0].ParameterType != typeof(string))
        {
            return null;
        }

        var (prefix, suffix) = method.Name switch
        {
            nameof(string.Contains) => ("%", "%"),
            nameof(string.StartsWith) => ("", "%"),
            nameof(string.EndsWith) => ("%", ""),
            _ => (null, null),
        };

        if (prefix is null || suffix is null)
        {
            return null;
        }

        var argument = arguments[0];
        SqlExpression pattern = argument is SqlConstantExpression { Value: string text }
            ? sqlExpressionFactory.Constant(prefix + EscapeLike(text) + suffix)
            : sqlExpressionFactory.Function(
                "CONCAT",
                [sqlExpressionFactory.Constant(prefix), EscapeInSql(argument), sqlExpressionFactory.Constant(suffix)],
                nullable: true,
                argumentsPropagateNullability: [false, true, false],
                typeof(string));

        return sqlExpressionFactory.Like(instance, pattern, sqlExpressionFactory.Constant(EscapeCharacter));
    }

    /// <summary>Escapes the escape character, <c>%</c> and <c>_</c> of a literal search text.</summary>
    internal static string EscapeLike(string text) =>
        text.Replace(EscapeCharacter, EscapeCharacter + EscapeCharacter, StringComparison.Ordinal)
            .Replace("%", EscapeCharacter + "%", StringComparison.Ordinal)
            .Replace("_", EscapeCharacter + "_", StringComparison.Ordinal);

    /// <summary>The same escaping as <see cref="EscapeLike"/>, written as SQL over a value known only at run time.</summary>
    private SqlExpression EscapeInSql(SqlExpression value)
    {
        var escaped = value;
        foreach (var (from, to) in new[] { (EscapeCharacter, EscapeCharacter + EscapeCharacter), ("%", EscapeCharacter + "%"), ("_", EscapeCharacter + "_") })
        {
            escaped = sqlExpressionFactory.Function(
                "REPLACE",
                [escaped, sqlExpressionFactory.Constant(from), sqlExpressionFactory.Constant(to)],
                nullable: true,
                argumentsPropagateNullability: [true, false, false],
                typeof(string));
        }

        return escaped;
    }
}
