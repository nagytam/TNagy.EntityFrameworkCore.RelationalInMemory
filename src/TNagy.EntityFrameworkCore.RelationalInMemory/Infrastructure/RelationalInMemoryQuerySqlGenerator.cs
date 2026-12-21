using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>Writes the SELECT statements of queries in the dialect the engine reads: LIMIT and OFFSET.</summary>
public sealed class RelationalInMemoryQuerySqlGenerator : QuerySqlGenerator
{
    /// <summary>Creates the generator.</summary>
    public RelationalInMemoryQuerySqlGenerator(QuerySqlGeneratorDependencies dependencies)
        : base(dependencies)
    {
    }

    /// <inheritdoc />
    protected override void GenerateLimitOffset(SelectExpression selectExpression)
    {
        if (selectExpression.Limit is not null)
        {
            Sql.AppendLine().Append("LIMIT ");
            Visit(selectExpression.Limit);
        }

        if (selectExpression.Offset is not null)
        {
            Sql.AppendLine().Append("OFFSET ");
            Visit(selectExpression.Offset);
        }
    }
}

/// <summary>Creates <see cref="RelationalInMemoryQuerySqlGenerator"/> instances.</summary>
public sealed class RelationalInMemoryQuerySqlGeneratorFactory : IQuerySqlGeneratorFactory
{
    private readonly QuerySqlGeneratorDependencies _dependencies;

    /// <summary>Creates the factory.</summary>
    public RelationalInMemoryQuerySqlGeneratorFactory(QuerySqlGeneratorDependencies dependencies)
    {
        _dependencies = dependencies;
    }

    /// <inheritdoc />
    public QuerySqlGenerator Create() => new RelationalInMemoryQuerySqlGenerator(_dependencies);
}
