using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Writes the SELECT statements of queries in the paging syntax of the emulated database: LIMIT ... OFFSET,
/// or OFFSET ... ROWS FETCH for SQL Server, Oracle and Db2.
/// </summary>
public sealed class RelationalInMemoryQuerySqlGenerator : QuerySqlGenerator
{
    private readonly RelationalInMemoryCompatibility _compatibility;

    /// <summary>Creates the generator.</summary>
    public RelationalInMemoryQuerySqlGenerator(QuerySqlGeneratorDependencies dependencies, RelationalInMemoryCompatibility compatibility)
        : base(dependencies)
    {
        _compatibility = compatibility;
    }

    /// <inheritdoc />
    protected override void GenerateLimitOffset(SelectExpression selectExpression)
    {
        if (!Dialect.UsesFetchPaging(_compatibility))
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

            return;
        }

        // OFFSET ... ROWS is written whenever paging is used; FETCH carries the row limit.
        if (selectExpression.Offset is not null || selectExpression.Limit is not null)
        {
            Sql.AppendLine().Append("OFFSET ");
            if (selectExpression.Offset is not null)
            {
                Visit(selectExpression.Offset);
            }
            else
            {
                Sql.Append("0");
            }

            Sql.Append(" ROWS");
        }

        if (selectExpression.Limit is not null)
        {
            Sql.AppendLine().Append(_compatibility is RelationalInMemoryCompatibility.Db2 or RelationalInMemoryCompatibility.Firebird or RelationalInMemoryCompatibility.Teradata ? "FETCH FIRST " : "FETCH NEXT ");
            Visit(selectExpression.Limit);
            Sql.Append(" ROWS ONLY");
        }
    }
}

/// <summary>Creates <see cref="RelationalInMemoryQuerySqlGenerator"/> instances.</summary>
public sealed class RelationalInMemoryQuerySqlGeneratorFactory : IQuerySqlGeneratorFactory
{
    private readonly QuerySqlGeneratorDependencies _dependencies;
    private readonly RelationalInMemoryCompatibility _compatibility;

    /// <summary>Creates the factory.</summary>
    public RelationalInMemoryQuerySqlGeneratorFactory(QuerySqlGeneratorDependencies dependencies, RelationalInMemoryCompatibility compatibility)
    {
        _dependencies = dependencies;
        _compatibility = compatibility;
    }

    /// <inheritdoc />
    public QuerySqlGenerator Create() => new RelationalInMemoryQuerySqlGenerator(_dependencies, _compatibility);
}
