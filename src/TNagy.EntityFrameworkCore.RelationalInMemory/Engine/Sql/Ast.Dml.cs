namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>One column of the row a subquery returns, for SET (a, b) = (SELECT ...). <see cref="Row"/> is that subquery.</summary>
internal sealed record RowFieldExpr(Expr Row, int Index, int Count) : Expr;
