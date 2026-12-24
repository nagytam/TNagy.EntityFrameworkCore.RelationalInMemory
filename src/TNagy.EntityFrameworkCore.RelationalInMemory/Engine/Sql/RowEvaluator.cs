namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Evaluates a condition against one row of a table, such as a check constraint or an index filter.</summary>
internal static class RowEvaluator
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>();

    public static Scope ScopeOf(TableDef table, string? alias = null) =>
        new(table.Columns.Select(c => new ScopeColumn(alias ?? table.Name, c.Name, c.Collation, ExactDecimal: IsNumeric(c))).ToList());

    /// <summary>
    /// True when a column compares as a number: an exact decimal type in the other dialects, and a NUMERIC, INTEGER or REAL
    /// affinity in SQLite. SQLite converts a text operand compared with such a column, as it does here.
    /// </summary>
    private static bool IsNumeric(ColumnDef column) =>
        StoreTypes.IsExactDecimal(column.StoreType)
        || (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite
            && column.Affinity is ColumnAffinity.Numeric or ColumnAffinity.Integer or ColumnAffinity.Real);

    /// <summary>
    /// The scope of a table with SQLite's rowid: a last column named rowid, unless the table has a column of that name.
    /// Only the SQLite dialect has the rowid.
    /// </summary>
    public static Scope RowIdScope(TableDef table, string? alias = null)
    {
        var scope = ScopeOf(table, alias);
        if (!HasRowId(table))
        {
            return scope;
        }

        return new Scope([.. scope.Columns, new ScopeColumn(alias ?? table.Name, "rowid", RowId: true)]);
    }

    /// <summary>The row as <see cref="RowIdScope"/> lays it out: the stored values, then the rowid, which is the row's id or the integer primary key.</summary>
    public static object?[] WithRowId(TableDef table, object?[] row, long rowId)
    {
        if (!HasRowId(table))
        {
            return row;
        }

        var value = (object?)rowId;
        if (table.PrimaryKey is { Length: 1 } key && table.ColumnIndex(key[0]) is var index && index >= 0
            && table.Columns[index].Affinity == ColumnAffinity.Integer)
        {
            value = row[index];
        }

        var result = new object?[row.Length + 1];
        row.CopyTo(result, 0);
        result[^1] = value;
        return result;
    }

    private static bool HasRowId(TableDef table) =>
        DialectScope.Current == RelationalInMemoryCompatibility.Sqlite && table.ColumnIndex("rowid") < 0;

    /// <summary>The truth of the expression for the row: true, false, or null when unknown.</summary>
    public static bool? Predicate(Expr expr, TableDef table, object?[] row) =>
        Evaluator.Predicate(expr, new EvalContext(ScopeOf(table), row, NoParameters, runner: null));
}
