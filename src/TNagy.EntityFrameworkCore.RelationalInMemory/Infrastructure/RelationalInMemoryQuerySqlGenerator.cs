using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Writes the SELECT statements of queries in the paging syntax of the emulated database: LIMIT ... OFFSET,
/// or OFFSET ... ROWS FETCH for SQL Server, Oracle and Db2.
/// </summary>
public sealed class RelationalInMemoryQuerySqlGenerator : QuerySqlGenerator
{
    private readonly RelationalInMemoryCompatibility _compatibility;
    private readonly ISqlGenerationHelper _sqlGenerationHelper;

    /// <summary>Creates the generator.</summary>
    public RelationalInMemoryQuerySqlGenerator(QuerySqlGeneratorDependencies dependencies, RelationalInMemoryCompatibility compatibility)
        : base(dependencies)
    {
        _compatibility = compatibility;
        _sqlGenerationHelper = dependencies.SqlGenerationHelper;
    }

    /// <summary>The name of the table function that unnests a primitive collection column.</summary>
    internal const string UnnestFunctionName = "unnest";

    /// <summary>The column that an unnested primitive collection produces.</summary>
    internal const string UnnestColumnName = "value";

    /// <inheritdoc />
    /// <remarks>
    /// An <c>unnest</c> of one array is written with its column named, as <c>unnest(array) AS alias("value")</c>.
    /// The column list is needed because a function table is otherwise named only by its alias.
    /// </remarks>
    protected override Expression VisitTableValuedFunction(TableValuedFunctionExpression tableValuedFunctionExpression)
    {
        if (tableValuedFunctionExpression.Name != UnnestFunctionName
            || tableValuedFunctionExpression.Arguments.Count != 1
            || !string.IsNullOrEmpty(tableValuedFunctionExpression.Schema))
        {
            return base.VisitTableValuedFunction(tableValuedFunctionExpression);
        }

        Sql.Append(UnnestFunctionName).Append("(");
        Visit(tableValuedFunctionExpression.Arguments[0]);
        Sql.Append(")")
            .Append(" AS ")
            .Append(_sqlGenerationHelper.DelimitIdentifier(tableValuedFunctionExpression.Alias))
            .Append("(")
            .Append(_sqlGenerationHelper.DelimitIdentifier(UnnestColumnName))
            .Append(")");
        return tableValuedFunctionExpression;
    }

    /// <inheritdoc />
    /// <remarks>
    /// EF Core writes string concatenation as <c>+</c>, which is the SQL Server form. Elsewhere <c>+</c> adds numbers, so
    /// the string form is written in the dialect's own syntax: <c>||</c>, or <c>CONCAT</c> for the MySQL family, where
    /// <c>||</c> is OR. SQL Server and Sybase keep <c>+</c>.
    /// </remarks>
    protected override Expression VisitSqlBinary(SqlBinaryExpression sqlBinaryExpression)
    {
        if (sqlBinaryExpression.OperatorType != ExpressionType.Add
            || sqlBinaryExpression.Type != typeof(string)
            || Dialect.IsSqlServerFamily(_compatibility)
            || _compatibility is RelationalInMemoryCompatibility.Sybase)
        {
            return base.VisitSqlBinary(sqlBinaryExpression);
        }

        if (Dialect.IsMySqlFamily(_compatibility))
        {
            Sql.Append("CONCAT(");
            Visit(sqlBinaryExpression.Left);
            Sql.Append(", ");
            Visit(sqlBinaryExpression.Right);
            Sql.Append(")");
            return sqlBinaryExpression;
        }

        Sql.Append("(");
        Visit(sqlBinaryExpression.Left);
        Sql.Append(" || ");
        Visit(sqlBinaryExpression.Right);
        Sql.Append(")");
        return sqlBinaryExpression;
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
