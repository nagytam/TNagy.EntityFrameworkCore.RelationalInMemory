namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Evaluates a condition against one row of a table, such as a check constraint or an index filter.</summary>
internal static class RowEvaluator
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>();

    public static Scope ScopeOf(TableDef table, string? alias = null) =>
        new(table.Columns.Select(c => new ScopeColumn(alias ?? table.Name, c.Name, c.Collation, ExactDecimal: IsNumeric(c), IntegerBits: StoreTypes.IntegerBitsOf(c.StoreType))).ToList());

    /// <summary>
    /// True when a column compares as a number: an exact decimal type in the other dialects, and a NUMERIC, INTEGER or REAL
    /// affinity in SQLite. SQLite converts a text operand compared with such a column, as it does here.
    /// </summary>
    private static bool IsNumeric(ColumnDef column) =>
        StoreTypes.IsExactDecimal(column.StoreType)
        || (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite
            && column.Affinity is ColumnAffinity.Numeric or ColumnAffinity.Integer or ColumnAffinity.Real);

    /// <summary>
    /// The names of SQLite's rowid: rowid, _rowid_ and oid, which are the same column. A name the table declares itself is
    /// not one of them. Only the SQLite dialect has the rowid.
    /// </summary>
    private static readonly string[] RowIdColumnNames = ["rowid", "_rowid_", "oid"];

    /// <summary>
    /// The scope of a table with SQLite's rowid: the last columns are rowid, _rowid_ and oid, unless the table has a column of
    /// that name.
    /// </summary>
    public static Scope RowIdScope(TableDef table, string? alias = null)
    {
        var scope = ScopeOf(table, alias);
        var names = RowIdNames(table);
        if (names.Count == 0)
        {
            return scope;
        }

        return new Scope([.. scope.Columns, .. names.Select(name => new ScopeColumn(alias ?? table.Name, name, RowId: true))]);
    }

    /// <summary>The row as <see cref="RowIdScope"/> lays it out: the stored values, then each rowid name's value, which is the row's id or the integer primary key.</summary>
    public static object?[] WithRowId(TableDef table, object?[] row, long rowId)
    {
        var names = RowIdNames(table);
        if (names.Count == 0)
        {
            return row;
        }

        var value = (object?)rowId;
        if (table.PrimaryKey is { Length: 1 } key && table.ColumnIndex(key[0]) is var index && index >= 0
            && table.Columns[index].Affinity == ColumnAffinity.Integer)
        {
            value = row[index];
        }

        var result = new object?[row.Length + names.Count];
        row.CopyTo(result, 0);
        for (var i = row.Length; i < result.Length; i++)
        {
            result[i] = value;
        }

        return result;
    }

    private static IReadOnlyList<string> RowIdNames(TableDef table) =>
        DialectScope.Current == RelationalInMemoryCompatibility.Sqlite && !table.WithoutRowId
            ? RowIdColumnNames.Where(name => table.ColumnIndex(name) < 0).ToList()
            : [];

    /// <summary>The truth of the expression for the row: true, false, or null when unknown.</summary>
    public static bool? Predicate(Expr expr, TableDef table, object?[] row) =>
        Evaluator.Predicate(expr, new EvalContext(ScopeOf(table), row, NoParameters, runner: null));
}
