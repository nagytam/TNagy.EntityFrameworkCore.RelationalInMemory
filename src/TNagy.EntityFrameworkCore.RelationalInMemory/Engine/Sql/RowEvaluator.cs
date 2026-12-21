namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Evaluates a condition against one row of a table, such as a check constraint or an index filter.</summary>
internal static class RowEvaluator
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>();

    public static Scope ScopeOf(TableDef table, string? alias = null) =>
        new(table.Columns.Select(c => new ScopeColumn(alias ?? table.Name, c.Name, c.Collation)).ToList());

    /// <summary>The truth of the expression for the row: true, false, or null when unknown.</summary>
    public static bool? Predicate(Expr expr, TableDef table, object?[] row) =>
        Evaluator.Predicate(expr, new EvalContext(ScopeOf(table), row, NoParameters, runner: null));
}
