namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>SQL Server's FOR XML. Mode is RAW, AUTO or PATH; Element is the row element's name, null for the default.</summary>
internal sealed record ForXmlStmt(QueryStmt Query, string Mode, string? Element, string? Root, bool Elements, bool XsiNil, bool Type) : QueryStmt;

/// <summary>A query with SQL Server's OPTION (MAXRECURSION n). The other query hints change nothing.</summary>
internal sealed record OptionQueryStmt(QueryStmt Query, int MaxRecursion) : QueryStmt;

/// <summary>A write with SQL Server's OPTION (MAXRECURSION n).</summary>
internal sealed record OptionStmt(Statement Target, int MaxRecursion) : Statement;

/// <summary>MySQL's SET @a = expression, @b := expression.</summary>
internal sealed record SetUserVariablesStmt(IReadOnlyList<(string Name, Expr Value)> Assignments) : Statement;
