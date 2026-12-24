namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Row value comparisons, such as <c>(a, b) &lt; (1, 2)</c> and <c>(a, b) IN (SELECT ...)</c>.</summary>
internal static partial class Evaluator
{
    private static bool IsRowComparison(string op) =>
        op is "=" or "<>" or "<" or "<=" or ">" or ">=" or "IS DISTINCT FROM" or "IS NOT DISTINCT FROM";

    /// <summary>SQL Server has no row value comparisons, and Oracle compares rows for equality only.</summary>
    private static void RequireRowComparison(string op)
    {
        var dialect = DialectScope.Current;
        if (Dialect.IsSqlServerFamily(dialect) || (dialect == RelationalInMemoryCompatibility.Oracle && op is "<" or "<=" or ">" or ">="))
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                $"{dialect} does not compare row values with {op}.");
        }
    }

    private static bool HasRecords => DialectScope.Current is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb;

    // A composite column compared with ROW(..) compares the record text.
    private static bool ComparesRecord(BinaryOp binary) =>
        HasRecords && (binary.Left is not (RowExpr or ScalarSubquery) || binary.Right is not (RowExpr or ScalarSubquery));

    /// <summary>The text of a record: NULL is empty, and a field with a delimiter or a space is quoted.</summary>
    internal static string RecordText(IEnumerable<object?> values) => "(" + string.Join(",", values.Select(value =>
    {
        if (value is null)
        {
            return string.Empty;
        }

        var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
        return text.Length == 0 || text.Any(c => c is ',' or '(' or ')' or '"' or '\\' || char.IsWhiteSpace(c))
            ? "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : text;
    })) + ")";

    private static object? EvalRowComparison(BinaryOp binary, EvalContext ctx)
    {
        RequireRowComparison(binary.Op);
        var count = binary.Left is RowExpr l ? l.Items.Count : ((RowExpr)binary.Right).Items.Count;
        var left = RowValues(binary.Left, ctx, count);
        var right = RowValues(binary.Right, ctx, count);
        var result = CompareRows(binary.Op, left, right, binary.Left as RowExpr, binary.Right as RowExpr, ctx);
        return result is null ? null : Bool(result.Value);
    }

    /// <summary>The values of a row operand: a row of <paramref name="count"/> items, or a subquery of that many columns.</summary>
    private static object?[] RowValues(Expr expr, EvalContext ctx, int count)
    {
        if (expr is RowExpr row && row.Items.Count == count)
        {
            return row.Items.Select(item => Eval(item, ctx)).ToArray();
        }

        if (expr is ScalarSubquery subquery)
        {
            var result = Run(subquery.Select, ctx);
            RequireColumnCount(result.Columns.Length, count);
            if (result.Rows.Count > 1)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "A subquery used as a row returned more than one row.");
            }

            return result.Rows.Count == 0 ? new object?[count] : result.Rows[0];
        }

        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"A row of {count} values can only be compared with a row of {count} values.");
    }

    private static void RequireColumnCount(int actual, int expected)
    {
        if (actual != expected)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"A row of {expected} values cannot be compared with a row of {actual}.");
        }
    }

    /// <summary>
    /// Compares two rows with three-valued logic. Equality is FALSE when any pair differs, else unknown when any pair holds
    /// a NULL. An ordering compares the pairs from the left and is decided by the first pair that is unknown or differs.
    /// </summary>
    private static bool? CompareRows(string op, object?[] left, object?[] right, RowExpr? leftRow, RowExpr? rightRow, EvalContext ctx)
    {
        int? Order(int i)
        {
            if (left[i] is not { } a || right[i] is not { } b)
            {
                return null;
            }

            var x = leftRow?.Items[i];
            var y = rightRow?.Items[i];
            var collation = (x is null ? null : CollationOf(x, ctx)) ?? (y is null ? null : CollationOf(y, ctx));
            var exact = (x is not null && IsExactDecimal(x, ctx)) || (y is not null && IsExactDecimal(y, ctx));
            return OrderOf(a, b, collation, exact);
        }

        if (op is "IS DISTINCT FROM" or "IS NOT DISTINCT FROM")
        {
            var distinct = Enumerable.Range(0, left.Length)
                .Any(i => left[i] is null || right[i] is null ? left[i] is not null || right[i] is not null : Order(i) != 0);
            return op == "IS DISTINCT FROM" ? distinct : !distinct;
        }

        if (op is "=" or "<>")
        {
            var unknown = false;
            for (var i = 0; i < left.Length; i++)
            {
                var order = Order(i);
                if (order is null)
                {
                    unknown = true;
                }
                else if (order != 0)
                {
                    return op == "<>";
                }
            }

            return unknown ? null : op == "=";
        }

        for (var i = 0; i < left.Length; i++)
        {
            var order = Order(i);
            if (order is null)
            {
                return null;
            }

            if (order != 0)
            {
                return op[0] == '<' ? order < 0 : order > 0;
            }
        }

        return op.Length == 2;
    }

    private static object? EvalRowIn(RowExpr row, InExpr inExpr, EvalContext ctx)
    {
        RequireRowComparison("=");
        var count = row.Items.Count;
        var left = RowValues(row, ctx, count);
        IEnumerable<(object?[] Values, RowExpr? Row)> candidates;
        if (inExpr.Subquery is not null)
        {
            var result = Run(inExpr.Subquery, ctx);
            RequireColumnCount(result.Columns.Length, count);
            candidates = result.Rows.Select(r => (r, (RowExpr?)null));
        }
        else
        {
            candidates = inExpr.Items!.Select(item => (RowValues(item, ctx, count), item as RowExpr));
        }

        var unknown = false;
        foreach (var (values, other) in candidates)
        {
            var equal = CompareRows("=", left, values, row, other, ctx);
            if (equal == true)
            {
                return Bool(!inExpr.Negated);
            }

            unknown |= equal is null;
        }

        return unknown ? null : Bool(inExpr.Negated);
    }

    private static object? EvalRowQuantified(RowExpr row, Quantified quantified, EvalContext ctx)
    {
        RequireRowComparison(quantified.Op);
        if (quantified.Select is null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "A row value can be compared with ANY or ALL of a subquery only.");
        }

        var count = row.Items.Count;
        var left = RowValues(row, ctx, count);
        var result = Run(quantified.Select, ctx);
        RequireColumnCount(result.Columns.Length, count);
        var unknown = false;
        foreach (var candidate in result.Rows)
        {
            var compared = CompareRows(quantified.Op, left, candidate, row, null, ctx);
            if (compared is null)
            {
                unknown = true;
            }
            else if (compared != quantified.All)
            {
                return Bool(compared.Value);
            }
        }

        return unknown ? null : Bool(quantified.All);
    }
}
