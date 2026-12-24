namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Rewrites the column references of an expression. Subqueries are left as they are.</summary>
internal static class Expressions
{
    public static Expr Rewrite(Expr expr, Func<ColumnRef, Expr> column)
    {
        Expr Go(Expr e) => Rewrite(e, column);
        return expr switch
        {
            ColumnRef reference => column(reference),
            UnaryOp e => e with { Operand = Go(e.Operand) },
            BinaryOp e => e with { Left = Go(e.Left), Right = Go(e.Right) },
            IsNull e => e with { Operand = Go(e.Operand) },
            InExpr e => e with { Operand = Go(e.Operand), Items = e.Items?.Select(Go).ToList() },
            Between e => e with { Operand = Go(e.Operand), Low = Go(e.Low), High = Go(e.High) },
            Like e => e with { Operand = Go(e.Operand), Pattern = Go(e.Pattern), Escape = e.Escape is null ? null : Go(e.Escape) },
            TruthTest e => e with { Operand = Go(e.Operand) },
            CaseExpr e => e with
            {
                Operand = e.Operand is null ? null : Go(e.Operand),
                Whens = e.Whens.Select(w => (Go(w.When), Go(w.Then))).ToList(),
                Else = e.Else is null ? null : Go(e.Else),
            },
            Call e => e with { Args = e.Args.Select(Go).ToList(), Filter = e.Filter is null ? null : Go(e.Filter) },
            CastExpr e => e with { Operand = Go(e.Operand) },
            CollateExpr e => e with { Operand = Go(e.Operand) },
            SubscriptExpr e => e with { Operand = Go(e.Operand), Index = Go(e.Index) },
            ArrayExpr e => e with { Items = e.Items.Select(Go).ToList() },
            RowExpr e => e with { Items = e.Items.Select(Go).ToList() },
            _ => expr,
        };
    }
}
