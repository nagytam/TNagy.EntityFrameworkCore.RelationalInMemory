using Microsoft.EntityFrameworkCore.Query;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Query;

/// <summary>Creates the RelationalInMemory query translator, which adds the primitive collection translations.</summary>
internal sealed class RelationalInMemoryQueryableMethodTranslatingExpressionVisitorFactory(
    QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
    RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies)
    : IQueryableMethodTranslatingExpressionVisitorFactory
{
    /// <inheritdoc />
    public QueryableMethodTranslatingExpressionVisitorDependencies Dependencies { get; } = dependencies;

    /// <inheritdoc />
    public RelationalQueryableMethodTranslatingExpressionVisitorDependencies RelationalDependencies { get; } = relationalDependencies;

    /// <inheritdoc />
    public QueryableMethodTranslatingExpressionVisitor Create(QueryCompilationContext queryCompilationContext) =>
        new RelationalInMemoryQueryableMethodTranslatingExpressionVisitor(
            Dependencies,
            RelationalDependencies,
            (RelationalQueryCompilationContext)queryCompilationContext);
}
