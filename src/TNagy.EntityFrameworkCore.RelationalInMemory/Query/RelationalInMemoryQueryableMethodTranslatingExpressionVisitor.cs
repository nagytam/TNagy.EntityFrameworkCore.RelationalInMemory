using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Query;

/// <summary>
/// Translates LINQ over a stored array column (<c>string[]</c>, <c>int[]</c> and so on) for the RelationalInMemory provider. EF Core's relational translator
/// does not read a primitive collection column itself, so the provider supplies the table: the column is unnested with
/// <c>unnest(column) AS alias(value)</c>. EF Core then translates <c>Contains</c> over that table to an
/// <c>EXISTS</c> subquery, which the engine evaluates.
/// </summary>
internal sealed class RelationalInMemoryQueryableMethodTranslatingExpressionVisitor : RelationalQueryableMethodTranslatingExpressionVisitor
{
    private readonly RelationalQueryCompilationContext _queryCompilationContext;

    public RelationalInMemoryQueryableMethodTranslatingExpressionVisitor(
        QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
        RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies,
        RelationalQueryCompilationContext queryCompilationContext)
        : base(dependencies, relationalDependencies, queryCompilationContext)
    {
        _queryCompilationContext = queryCompilationContext;
    }

    private RelationalInMemoryQueryableMethodTranslatingExpressionVisitor(RelationalInMemoryQueryableMethodTranslatingExpressionVisitor parentVisitor)
        : base(parentVisitor)
    {
        _queryCompilationContext = parentVisitor._queryCompilationContext;
    }

    /// <inheritdoc />
    protected override QueryableMethodTranslatingExpressionVisitor CreateSubqueryVisitor() =>
        new RelationalInMemoryQueryableMethodTranslatingExpressionVisitor(this);

    /// <inheritdoc />
    protected override ShapedQueryExpression TranslatePrimitiveCollection(SqlExpression sqlExpression, IProperty? property, string tableAlias)
    {
        var elementMapping = (sqlExpression.TypeMapping as CoreTypeMapping)?.ElementTypeMapping as RelationalTypeMapping;
        var compatibility = (sqlExpression.TypeMapping as RelationalInMemoryTypeMapping)?.Compatibility;
        if (!PrimitiveArrayConverter.IsStoredArray(sqlExpression.Type)
            || elementMapping is null
            || compatibility != RelationalInMemoryCompatibility.PostgreSql)
        {
            return base.TranslatePrimitiveCollection(sqlExpression, property, tableAlias)!;
        }

        // SELECT alias."value" FROM unnest(column) AS alias("value")
        var table = new TableValuedFunctionExpression(tableAlias, RelationalInMemoryQuerySqlGenerator.UnnestFunctionName, [sqlExpression]);
        var value = new ColumnExpression(
            RelationalInMemoryQuerySqlGenerator.UnnestColumnName, tableAlias, sqlExpression.Type.GetElementType()!, elementMapping, nullable: true);
        var select = new SelectExpression(
            [table],
            value,
            new List<(ColumnExpression, ValueComparer)>(),
            _queryCompilationContext.SqlAliasManager);

        return new ShapedQueryExpression(
            select,
            new ProjectionBindingExpression(select, new ProjectionMember(), sqlExpression.Type.GetElementType()!));
    }
}
