using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>A column visible to an expression: the alias of its source and its name.</summary>
/// <summary>
/// A column a row exposes. A hidden column is reachable only by its qualified name: it is left out of * and of
/// unqualified references, as the right side of a USING join and the excluded row of an upsert are.
/// </summary>
/// <summary>
/// A column of a scope. <see cref="RowId"/> marks SQLite's rowid, which is found by name but is not part of *.
/// <see cref="IntegerBits"/> is 32 for an int-width column, and null when the width is not known.
/// </summary>
internal sealed record ScopeColumn(string Table, string Column, string? Collation = null, bool Hidden = false, bool RowId = false, bool ExactDecimal = false, bool Denied = false, int? IntegerBits = null);

/// <summary>The columns a row exposes, in row order.</summary>
internal sealed class Scope
{
    public Scope(IReadOnlyList<ScopeColumn> columns)
    {
        Columns = columns;
    }

    public IReadOnlyList<ScopeColumn> Columns { get; }

    /// <summary>The position of a column, or -1 when no column in this scope has the name.</summary>
    public int Resolve(string? table, string column)
    {
        var found = -1;
        for (var i = 0; i < Columns.Count; i++)
        {
            var candidate = Columns[i];
            if (!string.Equals(candidate.Column, column, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (table is not null && !string.Equals(candidate.Table, table, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (table is null && candidate.Hidden)
            {
                continue;
            }

            if (found >= 0)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotFound,
                    $"Column reference '{column}' is ambiguous.");
            }

            found = i;
        }

        if (found >= 0 && Columns[found].Denied)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.PermissionDenied,
                $"The current role has no permission to read column {Columns[found].Column}.");
        }

        return found;
    }
}

/// <summary>Runs a nested SELECT for an expression that needs its rows.</summary>
internal interface ISubqueryRunner
{
    QueryResult RunSubquery(QueryStmt query, EvalContext outer);

    /// <summary>Calls a function made by CREATE FUNCTION. False when the database has none of that name.</summary>
    bool TryCallFunction(string name, object?[] args, out object? result)
    {
        result = null;
        return false;
    }
}

/// <summary>The sequence functions of the statement's database: NEXTVAL and CURRVAL.</summary>
internal interface ISequenceHost
{
    long NextValue(string name);

    long CurrentValue(string name);
}

/// <summary>Everything an expression needs while it is evaluated.</summary>
internal sealed class EvalContext
{
    public static readonly object?[] NoRow = [];

    public EvalContext(
        Scope scope,
        object?[] row,
        IReadOnlyDictionary<string, object?> parameters,
        ISubqueryRunner? runner,
        EvalContext? outer = null,
        IReadOnlyList<object?[]>? group = null,
        WindowSet? windows = null,
        int unit = -1,
        IReadOnlySet<Expr>? ungrouped = null)
    {
        Scope = scope;
        Row = row;
        Parameters = parameters;
        Runner = runner;
        Outer = outer;
        Group = group;
        Windows = windows;
        Unit = unit;
        Ungrouped = ungrouped;
    }

    /// <summary>
    /// The grouped columns that a grouping set leaves out (GROUP BY ROLLUP, CUBE or GROUPING SETS). They read as NULL in
    /// that group, and GROUPING() reports them. Null when the query has no grouping sets.
    /// </summary>
    public IReadOnlySet<Expr>? Ungrouped { get; }

    public Scope Scope { get; }

    public object?[] Row { get; }

    public IReadOnlyDictionary<string, object?> Parameters { get; }

    public ISubqueryRunner? Runner { get; }

    /// <summary>The enclosing query's row, for correlated subqueries.</summary>
    public EvalContext? Outer { get; }

    /// <summary>The rows of the current group when evaluating an aggregate query; null outside grouping.</summary>
    public IReadOnlyList<object?[]>? Group { get; }

    /// <summary>The window values of the query this row belongs to; null outside a SELECT that has window functions.</summary>
    public WindowSet? Windows { get; }

    /// <summary>The position of this row (or group) among the query's units, for window values.</summary>
    public int Unit { get; }

    /// <summary>Oracle's ROWNUM of this row: its position among the rows that pass the WHERE clause.</summary>
    public long RowNumber { get; init; }

    public EvalContext WithRow(object?[] row, IReadOnlyList<object?[]>? group = null) =>
        new(Scope, row, Parameters, Runner, Outer, group ?? Group) { RowNumber = RowNumber };
}

/// <summary>Evaluates SQL expressions with three-valued logic.</summary>
/// <remarks>Booleans are returned as 1 or 0, and an unknown result as NULL, the same as in SQL.</remarks>
internal static partial class Evaluator
{
    private static readonly HashSet<string> AggregateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "TOTAL", "GROUP_CONCAT", "STRING_AGG", "LISTAGG",
        "STDDEV", "STDDEV_POP", "STDDEV_SAMP", "VARIANCE", "VAR_POP", "VAR_SAMP",
        "BOOL_AND", "BOOL_OR", "EVERY", "ARRAY_AGG", "#COLLECT", "JSON_ARRAYAGG",
        "PERCENTILE_CONT", "PERCENTILE_DISC", "MODE",
        "JSON_AGG", "JSONB_AGG", "JSON_OBJECT_AGG", "JSONB_OBJECT_AGG", "JSON_OBJECTAGG", "ANY_VALUE", "MEDIAN",
        "BIT_AND", "BIT_OR", "BIT_XOR", "CORR", "COVAR_POP", "COVAR_SAMP",
        "STDEV", "STDEVP", "VAR", "VARP", "APPROX_COUNT_DISTINCT", "WM_CONCAT", "JSON_GROUP_ARRAY", "JSON_GROUP_OBJECT",
        "REGR_SLOPE", "REGR_INTERCEPT", "REGR_R2", "REGR_COUNT", "REGR_AVGX", "REGR_AVGY", "REGR_SXX", "REGR_SYY", "REGR_SXY",
    };

    /// <summary>True for the names of the aggregate functions that the engine folds.</summary>
    public static bool IsAggregateName(string name) => AggregateNames.Contains(name);

    public static bool IsAggregate(Call call) =>
        AggregateNames.Contains(call.Name) && (!(string.Equals(call.Name, "MIN", StringComparison.OrdinalIgnoreCase) || string.Equals(call.Name, "MAX", StringComparison.OrdinalIgnoreCase)) || call.Args.Count <= 1);

    /// <summary>True when the expression contains an aggregate call that is not inside a subquery.</summary>
    public static bool ContainsAggregate(Expr expr) => expr switch
    {
        Call call when IsAggregate(call) => true,
        Call call => call.Args.Any(ContainsAggregate),
        BinaryOp op => ContainsAggregate(op.Left) || ContainsAggregate(op.Right),
        UnaryOp op => ContainsAggregate(op.Operand),
        IsNull n => ContainsAggregate(n.Operand),
        InExpr i => ContainsAggregate(i.Operand) || (i.Items?.Any(ContainsAggregate) ?? false),
        Between b => ContainsAggregate(b.Operand) || ContainsAggregate(b.Low) || ContainsAggregate(b.High),
        Like l => ContainsAggregate(l.Operand) || ContainsAggregate(l.Pattern) || (l.Escape is not null && ContainsAggregate(l.Escape)),
        TruthTest t => ContainsAggregate(t.Operand),
        Quantified q => ContainsAggregate(q.Left) || (q.Array is not null && ContainsAggregate(q.Array)),
        CollateExpr c => ContainsAggregate(c.Operand),
        SubscriptExpr s => ContainsAggregate(s.Operand) || ContainsAggregate(s.Index),
        ArrayExpr arrayExpr => arrayExpr.Items.Any(ContainsAggregate),
        RowExpr row => row.Items.Any(ContainsAggregate),
        CaseExpr c => (c.Operand is not null && ContainsAggregate(c.Operand))
            || c.Whens.Any(w => ContainsAggregate(w.When) || ContainsAggregate(w.Then))
            || (c.Else is not null && ContainsAggregate(c.Else)),
        CastExpr c => ContainsAggregate(c.Operand),
        // A window call is not a GROUP BY aggregate, even when its function is one.
        WindowCall => false,
        _ => false,
    };

    public static object? Eval(Expr expr, EvalContext ctx)
    {
        switch (expr)
        {
            case Literal literal:
                return literal.Value;

            case Parameter parameter:
                if (!ctx.Parameters.TryGetValue(parameter.Name, out var value))
                {
                    // A MySQL user variable set earlier on the connection reads like a parameter.
                    if (ctx.Runner?.TryCallFunction("#USERVARIABLE", [parameter.Name], out var variable) == true)
                    {
                        return variable;
                    }

                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.NotFound,
                        $"No value was supplied for parameter '{parameter.Name}'.");
                }

                return value;

            case ColumnRef column:
                return ReadColumn(column, ctx);

            case UnaryOp unary:
                return EvalUnary(unary, ctx);

            case BinaryOp binary:
                return EvalBinary(binary, ctx);

            case IsNull isNull:
                var isNullValue = Eval(isNull.Operand, ctx) is null;
                return Bool(isNull.Negated ? !isNullValue : isNullValue);

            case InExpr inExpr:
                return EvalIn(inExpr, ctx);

            case Between between:
                return EvalBetween(between, ctx);

            case Like like:
                return EvalLike(like, ctx);

            case TruthTest truth:
                return EvalTruth(truth, ctx);

            case Quantified quantified:
                return EvalQuantified(quantified, ctx);

            case CollateExpr collate:
                return Eval(collate.Operand, ctx);

            case SubscriptExpr subscript:
                return EvalSubscript(subscript, ctx);

            case ArrayExpr arrayExpr:
                return ArrayValues.Format(arrayExpr.Items.Select(item => Eval(item, ctx)).ToList());

            // PostgreSQL holds a composite value as its record text.
            case RowExpr { Explicit: true } record when HasRecords:
                return RecordText(record.Items.Select(item => Eval(item, ctx)));

            case RowExpr:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "A row value is only supported in a comparison, IN or OVERLAPS.");

            case RowFieldExpr field:
                return RowValues(field.Row, ctx, field.Count)[field.Index];

            case CaseExpr caseExpr:
                return EvalCase(caseExpr, ctx);

            case Call call:
                return EvalCall(call, ctx);

            case CastExpr cast:
                if (!cast.Try)
                {
                    var operand = Eval(cast.Operand, ctx);
                    RejectFractionalTextLiteral(cast);
                    try
                    {
                        return InRange(Cast(operand, cast.TypeName), cast.TypeName);
                    }
                    catch (RelationalInMemoryException exception) when (exception.Code == RelationalInMemoryErrorCode.InvalidValue)
                    {
                        exception.Condition ??= "conversion";
                        throw;
                    }
                }

                var source = Eval(cast.Operand, ctx);
                try
                {
                    return InRange(Cast(source, cast.TypeName), cast.TypeName);
                }
                catch (Exception exception) when (exception is RelationalInMemoryException or FormatException or OverflowException)
                {
                    return null;
                }

            case Exists exists:
                var rows = Run(exists.Select, ctx).Rows.Count > 0;
                return Bool(exists.Negated ? !rows : rows);

            case ScalarSubquery scalar:
                var scalarRows = Run(scalar.Select, ctx).Rows;
                return scalarRows.Count == 0 ? null : scalarRows[0][0];

            case WindowCall window:
                if (ctx.Windows is null)
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.NotSupported,
                        "Window functions are only allowed in the select list and ORDER BY of a SELECT.");
                }

                return ctx.Windows.ValueOf(window, ctx.Unit);

            default:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unsupported expression {expr.GetType().Name}.");
        }
    }

    /// <summary>Evaluates an expression as a WHERE-style condition: true, false or unknown (null).</summary>
    public static bool? Predicate(Expr expr, EvalContext ctx) => SqlValue.Truth(Eval(expr, ctx));

    private static QueryResult Run(QueryStmt query, EvalContext ctx)
    {
        if (ctx.Runner is null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Subqueries are not allowed here.");
        }

        return ctx.Runner.RunSubquery(query, ctx);
    }

    private static object? ReadColumn(ColumnRef column, EvalContext ctx)
    {
        for (var current = ctx; current is not null; current = current.Outer)
        {
            var index = current.Scope.Resolve(column.Table, column.Column);
            if (index >= 0)
            {
                // A column left out of the grouping set is NULL in this group.
                return current.Ungrouped?.Contains(column) == true ? null : current.Row[index];
            }
        }

        if (column.Table is null && ctx.RowNumber > 0 && column.Column.Equals("ROWNUM", StringComparison.OrdinalIgnoreCase)
            && DialectScope.Current == RelationalInMemoryCompatibility.Oracle)
        {
            return ctx.RowNumber;
        }

        var name = column.Table is null ? column.Column : column.Table + "." + column.Column;
        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such column: {name}.");
    }

    private static object? EvalUnary(UnaryOp unary, EvalContext ctx)
    {
        var operand = Eval(unary.Operand, ctx);
        switch (unary.Op)
        {
            case "NOT":
                var truth = SqlValue.Truth(operand);
                return truth is null ? null : Bool(!truth.Value);

            case "-":
                return operand switch
                {
                    null => null,
                    long l when DialectScope.Current == RelationalInMemoryCompatibility.Sqlite && l == long.MinValue =>
                        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "integer overflow"),
                    long l => -l,
                    double d => -d,
                    _ => Negate(ToNumber(operand)),
                };

            case "~":
                return operand is null ? null : ~ToInteger(operand);

            default:
                return operand;
        }
    }

    /// <summary>The result of dividing by zero: NULL in the MySQL family and the SQLite emulation, an error elsewhere.</summary>
    /// <summary>The result of <c>/</c> by zero: infinity in DuckDB, signed by the numerator; otherwise <see cref="DivideByZero"/>.</summary>
    private static object? QuotientByZero(double numerator)
    {
        if (Dialect.DivideByZeroIsInfinity(DialectScope.Current))
        {
            return numerator > 0 ? double.PositiveInfinity : numerator < 0 ? double.NegativeInfinity : double.NaN;
        }

        return DivideByZero();
    }

    private static object? DivideByZero()
    {
        if (Dialect.DivideByZeroIsNull(DialectScope.Current))
        {
            return null;
        }

        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "Division by zero.") { Condition = "division_by_zero" };
    }

    /// <summary>
    /// The exact value of an arithmetic tree over integer and decimal literals, such as <c>0.1 + 0.2</c>. Its
    /// <paramref name="hasDecimal"/> is true when a decimal literal takes part. Integer division keeps its own rules, so a
    /// division of integers alone is not exact here. Returns false for a tree that contains anything else, divides by zero or overflows.
    /// </summary>
    private static bool TryExactDecimal(Expr expr, out decimal value, out bool hasDecimal)
    {
        value = 0m;
        hasDecimal = false;
        switch (expr)
        {
            case Literal { Exact: decimal exact }:
                value = exact;
                hasDecimal = true;
                return true;

            case Literal { Value: long whole }:
                value = whole;
                return true;

            case UnaryOp { Op: "-" or "+" } unary:
                if (!TryExactDecimal(unary.Operand, out var operand, out hasDecimal))
                {
                    return false;
                }

                value = unary.Op == "-" ? -operand : operand;
                return true;

            case BinaryOp { Op: "+" or "-" or "*" or "/" } binary:
                if (!TryExactDecimal(binary.Left, out var x, out var leftDecimal) || !TryExactDecimal(binary.Right, out var y, out var rightDecimal))
                {
                    return false;
                }

                hasDecimal = leftDecimal || rightDecimal;
                if (binary.Op == "/" && (!hasDecimal || y == 0m))
                {
                    return false;
                }

                try
                {
                    value = binary.Op switch
                    {
                        "+" => x + y,
                        "-" => x - y,
                        "*" => x * y,
                        _ => x / y,
                    };
                }
                catch (OverflowException)
                {
                    return false;
                }

                return true;

            default:
                return false;
        }
    }

    private static object? EvalBinary(BinaryOp binary, EvalContext ctx)
    {
        // Outside SQLite a decimal literal is exact, so 0.1 + 0.2 is 0.3. The result is still carried as a double.
        if (binary.Op is "+" or "-" or "*" or "/" && DialectScope.Current != RelationalInMemoryCompatibility.Sqlite
            && TryExactDecimal(binary, out var exact, out var hasDecimal) && hasDecimal)
        {
            return (double)exact;
        }

        if (binary.Op == "AND" || (binary.Op == "&&" && Dialect.DoubleAmpersandIsAnd(DialectScope.Current)))
        {
            var left = SqlValue.Truth(Eval(binary.Left, ctx));
            if (left == false)
            {
                return Bool(false);
            }

            var right = SqlValue.Truth(Eval(binary.Right, ctx));
            if (right == false)
            {
                return Bool(false);
            }

            return left is null || right is null ? null : Bool(true);
        }

        if (binary.Op == "OVERLAPS")
        {
            return EvalOverlaps(binary, ctx);
        }

        if (binary.Op == "XOR")
        {
            var x = SqlValue.Truth(Eval(binary.Left, ctx));
            var y = SqlValue.Truth(Eval(binary.Right, ctx));
            return x is null || y is null ? null : Bool(x != y);
        }

        // In the MySQL family, || is logical OR unless PIPES_AS_CONCAT is set; this emulation uses the default.
        if (binary.Op == "OR" || (binary.Op == "||" && Dialect.PipesAreOr(DialectScope.Current)))
        {
            var left = SqlValue.Truth(Eval(binary.Left, ctx));
            if (left == true)
            {
                return Bool(true);
            }

            var right = SqlValue.Truth(Eval(binary.Right, ctx));
            if (right == true)
            {
                return Bool(true);
            }

            return left is null || right is null ? null : Bool(false);
        }

        if ((binary.Left is RowExpr || binary.Right is RowExpr) && IsRowComparison(binary.Op) && !ComparesRecord(binary))
        {
            return EvalRowComparison(binary, ctx);
        }

        var a = Eval(binary.Left, ctx);
        var b = Eval(binary.Right, ctx);

        if (binary.Op is "IS DISTINCT FROM" or "IS NOT DISTINCT FROM")
        {
            // Null-safe: two NULLs are not distinct, and NULL is distinct from every value.
            var distinct = a is null || b is null ? a is not null || b is not null : SqlValue.Compare(a, b) != 0;
            return Bool(binary.Op == "IS DISTINCT FROM" ? distinct : !distinct);
        }

        switch (binary.Op)
        {
            case "=":
            case "<>":
            case "<":
            case "<=":
            case ">":
            case ">=":
                var result = Compare3(
                    binary.Op,
                    a,
                    b,
                    CollationOf(binary.Left, ctx) ?? CollationOf(binary.Right, ctx),
                    IsExactDecimal(binary.Left, ctx) || IsExactDecimal(binary.Right, ctx));
                return result is null ? null : Bool(result.Value);

            case "||":
                if (IsArrayExpression(binary.Left) || IsArrayExpression(binary.Right))
                {
                    return ConcatArrays(binary.Left, a, binary.Right, b);
                }

                if (Dialect.ConcatenationTreatsNullAsEmpty(DialectScope.Current))
                {
                    // Oracle has no empty string (it is NULL), and || skips a NULL operand. Two NULLs still give NULL.
                    return a is null && b is null ? null : (a is null ? string.Empty : Text(a)) + (b is null ? string.Empty : Text(b));
                }

                return a is null || b is null ? null : Text(a) + Text(b);

            case "+" when Dialect.IsSqlServerFamily(DialectScope.Current) && a is string && b is string:
                // SQL Server concatenates two strings with +; the other dialects add them as numbers.
                return Text(a) + Text(b);

            case "^" when DialectScope.Current is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb
                or RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.DuckDb:
                return a is null || b is null ? null : Math.Pow(SqlValue.ToDouble(ToNumber(a)), SqlValue.ToDouble(ToNumber(b)));

            case "&":
            case "|":
            case "^":
            case "#":
            case "<<":
            case ">>":
                return a is null || b is null ? null : Bitwise(binary.Op == "#" ? "^" : binary.Op, ToInteger(a), ToInteger(b));

            case "&&":
            case "@>":
            case "<@":
            case "?":
            case "?|":
            case "?&":
            case "->":
            case "->>":
            case "#>":
            case "#>>":
                return a is null || b is null ? null : ExtendedOperators.Apply(binary.Op, a, b, DialectScope.Current);

            default:
                if (a is long x && b is long y && binary.Op is "+" or "-" or "*" && DialectScope.Current != RelationalInMemoryCompatibility.Sqlite)
                {
                    return CheckedIntegerArithmetic(binary, x, y, ctx);
                }

                return Arithmetic(binary.Op, a, b);
        }
    }

    /// <summary>
    /// Integer <c>+</c>, <c>-</c> and <c>*</c> with the overflow rules of the dialect. Two operands that are both 32-bit give
    /// a 32-bit result, which overflows at 32 bits in the dialects that error there. A 64-bit overflow is an error, except in
    /// the dialects that compute with arbitrary precision, where the result becomes a fraction.
    /// </summary>
    private static object CheckedIntegerArithmetic(BinaryOp binary, long x, long y, EvalContext? ctx)
    {
        var dialect = DialectScope.Current;
        long result;
        try
        {
            result = binary.Op switch
            {
                "+" => checked(x + y),
                "-" => checked(x - y),
                _ => checked(x * y),
            };
        }
        catch (OverflowException)
        {
            if (Dialect.IntegerOverflowIsNumeric(dialect))
            {
                return binary.Op switch
                {
                    "+" => (double)x + y,
                    "-" => (double)x - y,
                    _ => (double)x * y,
                };
            }

            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "bigint out of range.") { Condition = "conversion" };
        }

        if (result is < int.MinValue or > int.MaxValue
            && IntegerWidth(binary.Left, ctx) == 32 && IntegerWidth(binary.Right, ctx) == 32
            && Dialect.IntegerOverflowIsError32(dialect))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "integer out of range.") { Condition = "conversion" };
        }

        return result;
    }

    /// <summary>
    /// The bit width of an integer expression: 32 when it is certainly a 32-bit integer (an int column or cast, a literal that
    /// fits, or arithmetic on those), and 64 otherwise. Unknown widths count as 64, so an overflow is never reported by mistake.
    /// </summary>
    private static int IntegerWidth(Expr expr, EvalContext? ctx)
    {
        switch (expr)
        {
            case Literal { Value: long value }:
                return value is >= int.MinValue and <= int.MaxValue ? 32 : 64;

            case UnaryOp { Op: "-" or "+" } unary:
                return IntegerWidth(unary.Operand, ctx);

            case BinaryOp { Op: "+" or "-" or "*" } binary:
                return IntegerWidth(binary.Left, ctx) == 32 && IntegerWidth(binary.Right, ctx) == 32 ? 32 : 64;

            case CastExpr cast:
                return StoreTypes.IntegerBitsOf(cast.TypeName) ?? 64;

            case ColumnRef column when ctx is not null:
                for (var current = ctx; current is not null; current = current.Outer)
                {
                    var index = current.Scope.Resolve(column.Table, column.Column);
                    if (index >= 0)
                    {
                        return current.Scope.Columns[index].IntegerBits ?? 64;
                    }
                }

                return 64;

            default:
                return 64;
        }
    }

    /// <summary>
    /// True when the expression is a column of an exact decimal type. Its values are stored as text, so the comparison
    /// must read them as numbers (see <see cref="StoreTypes.IsExactDecimal"/>).
    /// </summary>
    internal static bool IsExactDecimal(Expr expr, EvalContext? ctx)
    {
        // MIN and MAX of a decimal column are decimals too.
        if (expr is Call { Args.Count: 1 } extreme && (extreme.Name.Equals("MIN", StringComparison.OrdinalIgnoreCase) || extreme.Name.Equals("MAX", StringComparison.OrdinalIgnoreCase)))
        {
            return IsExactDecimal(extreme.Args[0], ctx);
        }

        if (ctx is null || expr is not ColumnRef column)
        {
            return false;
        }

        for (var current = ctx; current is not null; current = current.Outer)
        {
            var index = current.Scope.Resolve(column.Table, column.Column);
            if (index >= 0)
            {
                return current.Scope.Columns[index].ExactDecimal;
            }
        }

        return false;
    }

    /// <summary>
    /// Orders two values. When <paramref name="exactDecimal"/> is set and both read as decimal numbers, they are compared as
    /// numbers, so '10.50' is greater than '5'. Otherwise the ordinary rules apply.
    /// </summary>
    internal static int OrderOf(object a, object b, bool? ignoreCase, bool exactDecimal)
    {
        if (exactDecimal && TryAsDecimal(a, out var x) && TryAsDecimal(b, out var y))
        {
            return x.CompareTo(y);
        }

        // A number compared with text: the strict dialects convert the text to a number (and reject text that is not one),
        // the MySQL family reads its leading number. SQLite keeps the rule that a number sorts before any text.
        if (DialectScope.Current != RelationalInMemoryCompatibility.Sqlite
            && (a is string && b is long or double || b is string && a is long or double))
        {
            return SqlValue.Compare(a is string ta ? OperandNumber(ta) : a, b is string tb ? OperandNumber(tb) : b, ignoreCase);
        }

        return SqlValue.Compare(a, b, ignoreCase);
    }

    private static bool TryAsDecimal(object value, out decimal number)
    {
        switch (value)
        {
            case long integer:
                number = integer;
                return true;
            case double real when double.IsFinite(real):
                number = (decimal)real;
                return true;
            case string text:
                return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
            default:
                number = 0;
                return false;
        }
    }

    /// <summary>Applies a comparison operator with SQL NULL semantics: null when either side is NULL.</summary>
    private static bool? Compare3(string op, object? a, object? b, bool? ignoreCase = null, bool exactDecimal = false)
    {
        if (a is null || b is null)
        {
            return null;
        }

        var order = OrderOf(a, b, ignoreCase, exactDecimal);
        return op switch
        {
            "=" => order == 0,
            "<>" => order != 0,
            "<" => order < 0,
            "<=" => order <= 0,
            ">" => order > 0,
            _ => order >= 0,
        };
    }

    private static long ToInteger(object value)
    {
        var number = ToNumber(value);
        return number is long l ? l : (long)SqlValue.ToDouble(number);
    }

    /// <summary>Bitwise operators on 64-bit integers. A shift by 64 or more (or a negative shift) clears the value, or keeps its sign for &gt;&gt;.</summary>
    private static object Bitwise(string op, long x, long y)
    {
        if (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite && op is "<<" or ">>")
        {
            // SQLite shifts the other way for a negative count, and a count of 64 or more gives 0, or -1 for a negative value shifted right.
            var left = (op == "<<") == (y >= 0);
            var count = y == long.MinValue ? 64 : Math.Abs(y);
            if (count >= 64)
            {
                return left || x >= 0 ? 0L : -1L;
            }

            return left ? x << (int)count : x >> (int)count;
        }

        return op switch
        {
            "&" => x & y,
            "|" => x | y,
            "^" => x ^ y,
            "<<" => y < 0 || y >= 64 ? 0L : x << (int)y,
            _ => y < 0 || y >= 64 ? (x < 0 ? -1L : 0L) : x >> (int)y,
        };
    }

    private static object IntegerOrReal(string op, long x, long y)
    {
        try
        {
            return op switch
            {
                "+" => checked(x + y),
                "-" => checked(x - y),
                _ => checked(x * y),
            };
        }
        catch (OverflowException)
        {
            return op switch
            {
                "+" => (double)x + y,
                "-" => (double)x - y,
                _ => (double)x * y,
            };
        }
    }

    private static object? Arithmetic(string op, object? a, object? b)
    {
        if (a is null || b is null)
        {
            return null;
        }

        var x = OperandNumber(a);
        var y = OperandNumber(b);
        if (op == "%" && DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
        {
            // SQLite's remainder works on integers: both operands are truncated first. A REAL operand makes the result a REAL.
            var ix = ToInteger(x);
            var iy = ToInteger(y);
            object? remainder = iy == 0 ? null : iy == -1 ? 0L : ix % iy;
            return remainder is long r && (x is double || y is double) ? (double)r : remainder;
        }

        if (x is long lx && y is long ly)
        {
            switch (op)
            {
                case "+" or "-" or "*" when DialectScope.Current == RelationalInMemoryCompatibility.Sqlite:
                    // SQLite turns an integer result that does not fit into a REAL instead of wrapping around.
                    return IntegerOrReal(op, lx, ly);
                case "+": return lx + ly;
                case "-": return lx - ly;
                case "*": return lx * ly;
                case "/":
                    if (ly == 0)
                    {
                        return QuotientByZero(lx);
                    }

                    // MySQL and Oracle divide to a fraction; the other dialects truncate an integer quotient.
                    if (Dialect.DivideReturnsFraction(DialectScope.Current))
                    {
                        return (double)lx / ly;
                    }

                    return lx / ly;
                case "%": return ly == 0 ? DivideByZero() : lx % ly;
                case "DIV": return ly == 0 ? DivideByZero() : lx / ly;
            }
        }

        var dx = SqlValue.ToDouble(x);
        var dy = SqlValue.ToDouble(y);
        return op switch
        {
            "+" => dx + dy,
            "-" => dx - dy,
            "*" => dx * dy,
            "/" => dy == 0 ? QuotientByZero(dx) : dx / dy,
            "%" => dy == 0 ? DivideByZero() : dx % dy,
            "DIV" => dy == 0 ? DivideByZero() : (long)Math.Truncate(dx / dy),
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown operator {op}."),
        };
    }

    private static object? EvalIn(InExpr inExpr, EvalContext ctx)
    {
        // SQLite: an empty list holds no value, so the test is false even for a NULL operand.
        if (inExpr.Subquery is null && inExpr.Items is { Count: 0 } && DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
        {
            return Bool(inExpr.Negated);
        }

        if (inExpr.Operand is RowExpr row)
        {
            return EvalRowIn(row, inExpr, ctx);
        }

        var operand = Eval(inExpr.Operand, ctx);
        if (operand is null)
        {
            return null;
        }

        IEnumerable<object?> candidates = inExpr.Subquery is not null
            ? Run(inExpr.Subquery, ctx).Rows.Select(r => r[0])
            : inExpr.Items!.Select(item => Eval(item, ctx));

        var sawNull = false;
        var found = false;
        var collation = CollationOf(inExpr.Operand, ctx);
        var exactDecimal = IsExactDecimal(inExpr.Operand, ctx);
        foreach (var candidate in candidates)
        {
            if (candidate is null)
            {
                sawNull = true;
            }
            else if (OrderOf(operand, candidate, collation, exactDecimal) == 0)
            {
                found = true;
                break;
            }
        }

        if (found)
        {
            return Bool(!inExpr.Negated);
        }

        if (sawNull)
        {
            return null;
        }

        return Bool(inExpr.Negated);
    }

    /// <summary>BETWEEN is low &lt;= value AND value &lt;= high, with three-valued logic: FALSE if either bound is definitely violated.</summary>
    private static object? EvalBetween(Between between, EvalContext ctx)
    {
        var value = Eval(between.Operand, ctx);
        var low = Eval(between.Low, ctx);
        var high = Eval(between.High, ctx);
        var collation = CollationOf(between.Operand, ctx);
        var exactDecimal = IsExactDecimal(between.Operand, ctx);
        var aboveLow = Compare3(">=", value, low, collation, exactDecimal);
        var belowHigh = Compare3("<=", value, high, collation, exactDecimal);
        bool? inside = aboveLow == false || belowHigh == false ? false
            : aboveLow is null || belowHigh is null ? (bool?)null
            : true;
        if (inside is null)
        {
            return null;
        }

        return Bool(between.Negated ? !inside.Value : inside.Value);
    }

    /// <summary>IS [NOT] TRUE, FALSE or UNKNOWN: these tests never return NULL.</summary>
    private static object? EvalTruth(TruthTest test, EvalContext ctx)
    {
        var truth = SqlValue.Truth(Eval(test.Operand, ctx));
        var matches = truth == test.Value;
        return Bool(test.Negated ? !matches : matches);
    }

    /// <summary>
    /// <c>left op ANY (subquery)</c> is TRUE if any comparison is TRUE, FALSE if none is and none is NULL, otherwise NULL.
    /// <c>left op ALL (subquery)</c> is the reverse: FALSE if any comparison is FALSE. An empty subquery gives FALSE for ANY and TRUE for ALL.
    /// </summary>
    private static object? EvalQuantified(Quantified quantified, EvalContext ctx)
    {
        if (quantified.Left is RowExpr rowLeft)
        {
            return EvalRowQuantified(rowLeft, quantified, ctx);
        }

        var left = Eval(quantified.Left, ctx);
        IEnumerable<object?> candidates;
        if (quantified.Select is not null)
        {
            candidates = Run(quantified.Select, ctx).Rows.Select(row => row[0]);
        }
        else
        {
            var items = ArrayValues.ItemsOf(Eval(quantified.Array!, ctx));
            if (items is null)
            {
                return null;
            }

            candidates = items;
        }

        var collation = CollationOf(quantified.Left, ctx);
        var sawNull = false;
        foreach (var candidate in candidates)
        {
            var result = Compare3(quantified.Op, left, candidate, collation);
            if (result is null)
            {
                sawNull = true;
            }
            else if (quantified.All && result == false)
            {
                return Bool(false);
            }
            else if (!quantified.All && result == true)
            {
                return Bool(true);
            }
        }

        if (sawNull)
        {
            return null;
        }

        return Bool(quantified.All);
    }

    /// <summary>Evaluates a pattern operator. Matching is anchored to the whole value except for REGEXP, which searches.</summary>
    private static object? EvalLike(Like like, EvalContext ctx)
    {
        var value = Eval(like.Operand, ctx);
        var pattern = Eval(like.Pattern, ctx);
        // PostgreSQL's LIKE, ILIKE and SIMILAR TO escape with a backslash unless an ESCAPE clause says otherwise.
        var escape = like.Escape is null
            ? DialectScope.Current == RelationalInMemoryCompatibility.PostgreSql ? "\\" : null
            : Eval(like.Escape, ctx) as string;
        if (value is null || pattern is null)
        {
            return null;
        }

        var text = Text(pattern);
        var regex = like.Kind switch
        {
            "LIKE" => LikeRegex(text, escape, CollationOf(like.Operand, ctx) ?? Dialect.LikeIgnoresCase(DialectScope.Current)),
            "ILIKE" => LikeRegex(text, escape, ignoreCase: true),
            "SIMILAR" => SimilarRegex(text, escape),
            "GLOB" => GlobRegex(text),
            "REGEXP" => RegexFrom(text, RegexOptions.CultureInvariant),
            _ => RegexFrom(text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        };

        var matched = regex.IsMatch(Text(value));
        return Bool(like.Negated ? !matched : matched);
    }

    /// <summary>Translates a LIKE or ILIKE pattern. % matches any run, _ matches one character; the escape character makes the next character literal.</summary>
    internal static Regex LikeRegex(string pattern, string? escape, bool ignoreCase)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (escape is not null && escape.Length > 0 && c == escape[0] && i + 1 < pattern.Length)
            {
                sb.Append(Regex.Escape(pattern[++i].ToString()));
            }
            else if (c == '%')
            {
                sb.Append(".*");
            }
            else if (c == '_')
            {
                sb.Append('.');
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        var options = RegexOptions.Singleline | RegexOptions.CultureInvariant;
        return RegexFrom(sb.ToString(), ignoreCase ? options | RegexOptions.IgnoreCase : options);
    }

    /// <summary>Translates a SQL:1999 SIMILAR TO pattern: LIKE wildcards plus the regular-expression operators | * + ? ( ) [ ] { }.</summary>
    private static Regex SimilarRegex(string pattern, string? escape)
    {
        var sb = new StringBuilder("^(?:");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (escape is not null && escape.Length > 0 && c == escape[0] && i + 1 < pattern.Length)
            {
                sb.Append(Regex.Escape(pattern[++i].ToString()));
            }
            else if (c == '%')
            {
                sb.Append(".*");
            }
            else if (c == '_')
            {
                sb.Append('.');
            }
            else if ("|*+?(){}[]".Contains(c))
            {
                sb.Append(c);
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append(")$");
        return RegexFrom(sb.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
    }

    /// <summary>Translates a SQLite GLOB pattern: * any run, ? one character, [...] a character class (case-sensitive).</summary>
    internal static Regex GlobRegex(string pattern)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                sb.Append(".*");
            }
            else if (c == '?')
            {
                sb.Append('.');
            }
            else if (c == '[' && pattern.IndexOf(']', i + 1) is var close and > 0)
            {
                var body = pattern[(i + 1)..close].Replace(@"\", @"\\", StringComparison.Ordinal);
                sb.Append('[').Append(body).Append(']');
                i = close;
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return RegexFrom(sb.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
    }

    private static Regex RegexFrom(string pattern, RegexOptions options)
    {
        try
        {
            return new Regex(pattern, options);
        }
        catch (ArgumentException e)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "Invalid pattern: " + e.Message);
        }
    }

    /// <summary>
    /// OVERLAPS as PostgreSQL defines it. A period is half-open, [start, end), and a period whose start equals its end
    /// is the single instant start. Periods given with the end before the start are swapped first.
    /// </summary>
    private static object? EvalOverlaps(BinaryOp binary, EvalContext ctx)
    {
        if (binary.Left is not RowExpr left || binary.Right is not RowExpr right || left.Items.Count != 2 || right.Items.Count != 2)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "OVERLAPS compares two rows of two values each.");
        }

        var s1 = Eval(left.Items[0], ctx);
        var e1 = Eval(left.Items[1], ctx);
        var s2 = Eval(right.Items[0], ctx);
        var e2 = Eval(right.Items[1], ctx);
        if (s1 is null || e1 is null || s2 is null || e2 is null)
        {
            return null;
        }

        if (SqlValue.Compare(s1, e1) > 0) (s1, e1) = (e1, s1);
        if (SqlValue.Compare(s2, e2) > 0) (s2, e2) = (e2, s2);

        var instant1 = SqlValue.Compare(s1, e1) == 0;
        var instant2 = SqlValue.Compare(s2, e2) == 0;
        bool overlap;
        if (instant1 && instant2)
        {
            overlap = SqlValue.Compare(s1, s2) == 0;
        }
        else if (instant1)
        {
            overlap = SqlValue.Compare(s2, s1) <= 0 && SqlValue.Compare(s1, e2) < 0;
        }
        else if (instant2)
        {
            overlap = SqlValue.Compare(s1, s2) <= 0 && SqlValue.Compare(s2, e1) < 0;
        }
        else
        {
            overlap = SqlValue.Compare(s1, e2) < 0 && SqlValue.Compare(s2, e1) < 0;
        }

        return Bool(overlap);
    }

    private static object? EvalSubscript(SubscriptExpr subscript, EvalContext ctx)
    {
        var items = ArrayValues.ItemsOf(Eval(subscript.Operand, ctx));
        var index = Eval(subscript.Index, ctx);
        if (items is null || index is null)
        {
            return null;
        }

        var position = ToInteger(index);
        return position >= 1 && position <= items.Count ? items[(int)position - 1] : null;
    }

    /// <summary>The case rule an explicit COLLATE clause gives an operand, or null when there is none.</summary>
    /// <summary>
    /// The case rule that applies to an operand: an explicit COLLATE clause, or the collation the column was declared with.
    /// Null when neither applies, so the dialect's default is used.
    /// </summary>
    internal static bool? CollationOf(Expr expr, EvalContext? ctx = null)
    {
        switch (expr)
        {
            case CollateExpr collate:
                return Collations.IgnoresCase(collate.Collation);

            case ColumnRef column when ctx is not null:
                for (var current = ctx; current is not null; current = current.Outer)
                {
                    var index = current.Scope.Resolve(column.Table, column.Column);
                    if (index >= 0)
                    {
                        var collation = current.Scope.Columns[index].Collation;
                        return collation is null ? null : Collations.IgnoresCase(collation);
                    }
                }

                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// Arrays have no static type here, so || joins arrays only when an operand is written as an array (ARRAY[...] or
    /// a cast to an array type). Otherwise || is text concatenation.
    /// </summary>
    private static bool IsArrayExpression(Expr expr) =>
        expr is ArrayExpr || (expr is CastExpr cast && cast.TypeName.EndsWith("[]", StringComparison.Ordinal));

    private static object? ConcatArrays(Expr leftExpr, object? a, Expr rightExpr, object? b)
    {
        var items = new List<object?>();
        AppendArrayOperand(items, leftExpr, a);
        AppendArrayOperand(items, rightExpr, b);
        return ArrayValues.Format(items);
    }

    private static void AppendArrayOperand(List<object?> items, Expr expr, object? value)
    {
        if (value is null)
        {
            return;
        }

        if (IsArrayExpression(expr))
        {
            items.AddRange(ArrayValues.ItemsOf(value)!);
        }
        else
        {
            items.Add(value);
        }
    }

    private static object? EvalCase(CaseExpr caseExpr, EvalContext ctx)
    {
        var operand = caseExpr.Operand is null ? null : Eval(caseExpr.Operand, ctx);
        foreach (var (when, then) in caseExpr.Whens)
        {
            var whenValue = Eval(when, ctx);
            var matches = caseExpr.Operand is null
                ? SqlValue.Truth(whenValue) == true
                : operand is not null && whenValue is not null && SqlValue.Compare(operand, whenValue) == 0;
            if (matches)
            {
                return Eval(then, ctx);
            }
        }

        return caseExpr.Else is null ? null : Eval(caseExpr.Else, ctx);
    }

    private static object? EvalCall(Call call, EvalContext ctx)
    {
        // GROUPING(a, b) is a bit mask: bit n is 1 when the n-th argument is left out of the current grouping set.
        if (string.Equals(call.Name, "GROUPING", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Group is null)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "GROUPING is allowed only in an aggregate query.");
            }

            long mask = 0;
            foreach (var argument in call.Args)
            {
                mask = mask * 2 + (ctx.Ungrouped?.Contains(argument) == true ? 1 : 0);
            }

            return mask;
        }

        if (IsAggregate(call))
        {
            if (ctx.Group is null)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotSupported,
                    $"Aggregate {call.Name} is not allowed here.");
            }

            return Aggregate(call, ctx);
        }

        // A name that this dialect does not have is unknown here, so a user-defined function of that name is the only match.
        if (!ScalarFunctions.IsAvailable(call.Name, DialectScope.Current))
        {
            var userArgs = call.Args.Select(a => Eval(a, ctx)).ToArray();
            if (ctx.Runner?.TryCallFunction(call.Name, userArgs, out var userResult) == true)
            {
                return userResult;
            }

            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown function {call.Name}.");
        }

        if (BuiltinFunctions.TryEvaluate(call, ctx, out var evaluated))
        {
            return evaluated;
        }

        var args = call.Args.Select(a => Eval(a, ctx)).ToArray();
        switch (call.Name.ToUpperInvariant())
        {
            case "COALESCE":
                if (args.Length < 2 && DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.SyntaxError, "wrong number of arguments to function coalesce()");
                }

                return args.FirstOrDefault(a => a is not null);

            case "IFNULL":
                return args[0] ?? args[1];

            case "NULLIF":
                return args[0] is not null && args[1] is not null && SqlValue.Compare(args[0]!, args[1]!) == 0 ? null : args[0];

            case "LENGTH":
                return args[0] switch
                {
                    null => null,
                    // The length of a blob is its byte count. MySQL and MariaDB count the bytes of a text too (UTF-8); the
                    // other dialects count its characters.
                    byte[] bytes => (object)(long)bytes.Length,
                    _ when Dialect.IsMySqlFamily(DialectScope.Current) => (long)Encoding.UTF8.GetByteCount(Text(args[0]!)),
                    _ => ScalarFunctions.CharacterCount(Text(args[0]!)),
                };

            case "UPPER":
                return args[0] is null ? null : CaseMapped(Text(args[0]!), upper: true);

            case "LOWER":
                return args[0] is null ? null : CaseMapped(Text(args[0]!), upper: false);

            case "TRIM":
                return Trim(args, (text, chars) => text.Trim(chars));

            case "LTRIM":
                return Trim(args, (text, chars) => text.TrimStart(chars));

            case "RTRIM":
                return Trim(args, (text, chars) => text.TrimEnd(chars));

            case "IIF":
                return SqlValue.Truth(args[0]) == true ? args[1] : args.Length > 2 ? args[2] : null;

            // POSITION(needle IN haystack) is the standard form of INSTR(haystack, needle).
            case "INSTR":
            case "POSITION":
                if (args[0] is null || args[1] is null)
                {
                    return null;
                }

                // Oracle's INSTR(string, substring, [position], [occurrence]); the other dialects take no position here.
                if (DialectScope.Current == RelationalInMemoryCompatibility.Oracle && args.Length > 2)
                {
                    return args.Take(4).Any(a => a is null) ? null : OracleInstr(Text(args[0]!), Text(args[1]!), (long)ToNumber(args[2]!), args.Length > 3 ? (long)ToNumber(args[3]!) : 1);
                }

                return (object)(long)(Text(args[0]!).IndexOf(Text(args[1]!), StringComparison.Ordinal) + 1);

            case "REPLACE":
                return ReplaceCall(args);

            case "SUBSTR":
            case "SUBSTRING":
                return Substring(args);

            case "ABS":
                return args[0] switch
                {
                    null => null,
                    long l when DialectScope.Current == RelationalInMemoryCompatibility.Sqlite && l == long.MinValue =>
                        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "integer overflow"),
                    long l => Math.Abs(l),
                    double d when DialectScope.Current == RelationalInMemoryCompatibility.Sqlite => d < 0 ? -d : d,
                    _ => Math.Abs(SqlValue.ToDouble(ToNumber(args[0]!))),
                };

            case "ROUND":
                return args[0] is null ? null : RoundTo(ToNumber(args[0]!), args.Length > 1 && args[1] is not null ? Math.Clamp(Convert.ToInt32(ToNumber(args[1]!), CultureInfo.InvariantCulture), -28, 15) : 0);

            case "MIN" when args.Length > 1:
                return args.Any(a => a is null) ? null : args.OrderBy(a => a, Comparer<object?>.Create((x, y) => SqlValue.Compare(x!, y!))).First();

            case "MAX" when args.Length > 1:
                return args.Any(a => a is null) ? null : args.OrderByDescending(a => a, Comparer<object?>.Create((x, y) => SqlValue.Compare(x!, y!))).First();

            case "NEXTVAL" or "CURRVAL" when ctx.Runner is ISequenceHost sequences:
            {
                var name = args.Length == 1 && args[0] is string text
                    ? text
                    : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{call.Name} takes one sequence name.");
                return call.Name.ToUpperInvariant() == "NEXTVAL" ? sequences.NextValue(name) : sequences.CurrentValue(name);
            }

            default:
                if (BuiltinFunctions.TryInvoke(call.Name, args, out var builtin))
                {
                    return builtin;
                }

                if (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite && SqliteFunctions.TryInvoke(call.Name, args, (ctx.Runner as Executor)?.ConnectionState, call.Args, out var sqliteValue))
                {
                    return sqliteValue;
                }

                if (ScalarFunctions.TryInvoke(call.Name, args, DialectScope.Current, out var scalar))
                {
                    return scalar;
                }

                if (ctx.Runner?.TryCallFunction(call.Name, args, out var called) == true)
                {
                    return called;
                }

                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown function {call.Name}.");
        }
    }

    private static object? Trim(object?[] args, Func<string, char[], string> trim)
    {
        if (args[0] is null || args.Length > 1 && args[1] is null)
        {
            return null;
        }

        // A second argument gives the characters to remove; without it, spaces are removed.
        var chars = args.Length > 1 ? Text(args[1]!).ToCharArray() : [' '];
        return trim(Text(args[0]!), chars);
    }

    /// <summary>
    /// ROUND to a number of decimal places, half away from zero. A negative count rounds to tens, hundreds and so on, so
    /// ROUND(123.456, -1) is 120. An integer stays an integer when it is rounded to a whole unit.
    /// </summary>
    private static object RoundTo(object number, int digits)
    {
        if (digits >= 0)
        {
            return Math.Round(SqlValue.ToDouble(number), Math.Min(digits, 15), MidpointRounding.AwayFromZero);
        }

        var unit = 1m;
        for (var i = 0; i < -digits; i++)
        {
            unit *= 10m;
        }

        if (number is long whole)
        {
            var rounded = Math.Round((decimal)whole / unit, MidpointRounding.AwayFromZero) * unit;
            return rounded is >= long.MinValue and <= long.MaxValue ? (long)rounded : (double)rounded;
        }

        return Math.Round(SqlValue.ToDouble(number) / (double)unit, MidpointRounding.AwayFromZero) * (double)unit;
    }

    private static object? Substring(object?[] args)
    {
        if (args[0] is null || args[1] is null || args.Length > 2 && args[2] is null)
        {
            return null;
        }

        var text = Text(args[0]!);
        var length = text.Length;
        var start = (long)ToNumber(args[1]!);
        if (start == 0)
        {
            if (Dialect.SubstringFromZeroIsEmpty(DialectScope.Current))
            {
                return string.Empty;
            }

            if (Dialect.SubstringFromZeroIsFirst(DialectScope.Current))
            {
                start = 1;
            }
        }

        // Positions are one-based. Zero is the position before the first character, so it shortens a length
        // argument by one. A negative start counts from the end, except in PostgreSQL, where it is also a position before
        // the text. The window is then clipped to the text.
        var index = start > 0 ? start - 1
            : DialectScope.Current == RelationalInMemoryCompatibility.PostgreSql ? start - 1
            : start == 0 ? -1
            : length + start;
        long begin;
        long end;
        if (args.Length < 3)
        {
            begin = index;
            end = length;
        }
        else
        {
            var count = (long)ToNumber(args[2]!);
            begin = count >= 0 ? index : index + count;
            end = count >= 0 ? index + count : index;
        }

        begin = Math.Max(begin, 0);
        end = Math.Min(end, length);
        return end <= begin ? string.Empty : text.Substring((int)begin, (int)(end - begin));
    }

    private static object? Aggregate(Call call, EvalContext ctx)
    {
        var name = call.Name.ToUpperInvariant();

        // FILTER (WHERE ...) keeps only the rows of the group that satisfy the condition.
        var rows = ctx.Group!;
        if (call.Filter is not null)
        {
            rows = rows.Where(row => Predicate(call.Filter, ctx.WithRow(row, group: null)) == true).ToList();
        }

        if (name == "COUNT" && call.Star)
        {
            return (long)rows.Count;
        }

        if (call.WithinGroup is not null)
        {
            if (name is "PERCENTILE_CONT" or "PERCENTILE_DISC" or "MODE")
            {
                return OrderedSetAggregate(name, call, rows, ctx);
            }

            // STRING_AGG, LISTAGG, ARRAY_AGG and JSON_AGG collect the values in the given order.
            var order = call.WithinGroup;
            var keyed = rows.Select(row => (Row: row, Keys: order.Select(o => Eval(o.Expr, ctx.WithRow(row, group: null))).ToArray())).ToList();
            var decimals = order.Select(o => IsExactDecimal(o.Expr, ctx)).ToArray();
            rows = SqlOrdering.SortRows(keyed, k => k.Keys, order, new bool?[order.Count], decimals).Select(k => k.Row).ToList();
        }

        // ARRAY_AGG and JSON_ARRAYAGG keep NULL values, as PostgreSQL does; the other aggregates skip them.
        if (name is "JSON_OBJECT_AGG" or "JSONB_OBJECT_AGG" or "JSON_OBJECTAGG")
        {
            return ObjectAggregate(name, call, rows, ctx);
        }

        if (name is "CORR" or "COVAR_POP" or "COVAR_SAMP")
        {
            return Covariance(name, call, rows, ctx);
        }

        if (BuiltinFunctions.TryAggregate(name, call, rows, ctx, out var builtin))
        {
            return builtin;
        }

        var keepNulls = name is "#COLLECT" or "ARRAY_AGG" or "JSON_ARRAYAGG" or "JSON_AGG" or "JSONB_AGG";
        var values = new List<object>();
        var nullable = new List<object?>();
        foreach (var row in rows)
        {
            var value = Eval(call.Args[0], ctx.WithRow(row, group: null));
            if (keepNulls)
            {
                nullable.Add(value);
            }
            else if (value is not null)
            {
                values.Add(value);
            }
        }

        if (keepNulls)
        {
            return CollectAggregate(name, nullable, call.Distinct);
        }

        // The separator is an argument of GROUP_CONCAT, STRING_AGG and LISTAGG; it is the same for every row, so the first row's value is used.
        var separator = ",";
        if (call.Args.Count > 1 && rows.Count > 0)
        {
            var separatorValue = Eval(call.Args[1], ctx.WithRow(rows[0], group: null));
            separator = separatorValue is null ? null! : Text(separatorValue);
        }

        return Fold(name, values, call.Distinct, separator, call.Args.Count > 0 && IsExactDecimal(call.Args[0], ctx.WithRow(ctx.Row, group: null)));
    }

    /// <summary>ARRAY_AGG (a PostgreSQL array) and JSON_ARRAYAGG (a JSON array) of the group's values, including NULLs; NULL for an empty group.</summary>
    private static object? CollectAggregate(string name, List<object?> values, bool distinct)
    {
        if (distinct)
        {
            values = values.Distinct(new NullableKeyComparer()).ToList();
        }

        if (values.Count == 0)
        {
            return null;
        }

        if (name == "#COLLECT")
        {
            return values.ToArray();
        }

        if (name is "JSON_AGG" or "JSONB_AGG")
        {
            name = "JSON_ARRAYAGG";
        }

        return name == "ARRAY_AGG"
            ? ArrayValues.Format(values)
            : ScalarFunctions.TryInvoke("JSON_ARRAY", values.ToArray(), DialectScope.Current, out var json) ? json : null;
    }

    /// <summary>
    /// An ordered-set aggregate: PERCENTILE_CONT, PERCENTILE_DISC and MODE, written with WITHIN GROUP (ORDER BY expr). The
    /// values are sorted by the ORDER BY expression; NULLs are skipped.
    /// </summary>
    internal static object? OrderedSetAggregate(string name, Call call, IReadOnlyList<object?[]> rows, EvalContext ctx)
    {
        if (call.WithinGroup!.Count != 1)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"{name} takes one ORDER BY expression.");
        }

        var order = call.WithinGroup[0];
        var sorted = rows
            .Select(row => Eval(order.Expr, ctx.WithRow(row, group: null)))
            .Where(value => value is not null)
            .Select(value => value!)
            .ToList();
        sorted.Sort((a, b) => SqlValue.Compare(a, b));
        if (order.Descending)
        {
            sorted.Reverse();
        }

        if (name == "MODE")
        {
            if (sorted.Count == 0)
            {
                return null;
            }

            // The most frequent value; on a tie, the one that sorts first.
            return sorted
                .GroupBy(value => value, KeyEqualityComparer.Instance)
                .OrderByDescending(group => group.Count())
                .First().Key;
        }

        if (call.Args.Count != 1)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"{name} takes one fraction argument.");
        }

        var fractionValue = rows.Count > 0 ? Eval(call.Args[0], ctx.WithRow(rows[0], group: null)) : null;
        if (fractionValue is null || sorted.Count == 0)
        {
            return null;
        }

        var fraction = SqlValue.ToDouble(ToNumber(fractionValue));
        if (fraction < 0 || fraction > 1)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "percentile value must be between 0 and 1.");
        }

        if (name == "PERCENTILE_DISC")
        {
            var index = (int)Math.Max(0, Math.Ceiling(fraction * sorted.Count) - 1);
            return sorted[index];
        }

        // PERCENTILE_CONT interpolates linearly between the two values around the position.
        var position = fraction * (sorted.Count - 1);
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        var low = SqlValue.ToDouble(ToNumber(sorted[lower]));
        var high = SqlValue.ToDouble(ToNumber(sorted[upper]));
        return low + (position - lower) * (high - low);
    }

    /// <summary>JSON_OBJECT_AGG(key, value): a JSON object of the pairs of the group. A later key replaces an earlier one.</summary>
    private static object? ObjectAggregate(string name, Call call, IReadOnlyList<object?[]> rows, EvalContext ctx)
    {
        if (call.Args.Count != 2)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{name} takes a key and a value.");
        }

        if (rows.Count == 0)
        {
            return null;
        }

        var pairs = new List<object?>();
        foreach (var row in rows)
        {
            var context = ctx.WithRow(row, group: null);
            var key = Eval(call.Args[0], context)
                ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "A JSON object key cannot be NULL.");
            pairs.Add(Text(key));
            pairs.Add(Eval(call.Args[1], context));
        }

        return ScalarFunctions.TryInvoke("JSON_OBJECT", pairs.ToArray(), DialectScope.Current, out var json) ? json : null;
    }

    private static object? Covariance(string name, Call call, IReadOnlyList<object?[]> rows, EvalContext ctx)
    {
        var pairs = rows.Select(row => ctx.WithRow(row, group: null))
            .Select(c => (Y: Eval(call.Args[0], c), X: Eval(call.Args[1], c)))
            .Where(p => p.X is not null && p.Y is not null)
            .Select(p => (Y: SqlValue.ToDouble(ToNumber(p.Y!)), X: SqlValue.ToDouble(ToNumber(p.X!))))
            .ToList();
        var minimum = name == "COVAR_POP" ? 1 : 2;
        if (pairs.Count < minimum)
        {
            return null;
        }

        var meanX = pairs.Average(p => p.X);
        var meanY = pairs.Average(p => p.Y);
        var sum = pairs.Sum(p => (p.X - meanX) * (p.Y - meanY));
        if (name != "CORR")
        {
            return sum / (name == "COVAR_POP" ? pairs.Count : pairs.Count - 1);
        }

        var spread = Math.Sqrt(pairs.Sum(p => (p.X - meanX) * (p.X - meanX)) * pairs.Sum(p => (p.Y - meanY) * (p.Y - meanY)));
        return spread == 0 ? null : sum / spread;
    }

    /// <summary>Folds the non-NULL values of an aggregate. GROUP BY aggregates and window aggregates both use it.</summary>
    public static object? Fold(string name, List<object> values, bool distinct, string? separator, bool exactDecimal = false)
    {
        name = name.ToUpperInvariant();
        if (distinct)
        {
            values = values.Distinct(KeyEqualityComparer.Instance).ToList();
        }

        switch (name)
        {
            case "COUNT":
            case "APPROX_COUNT_DISTINCT":
                return name == "COUNT" ? (long)values.Count : (long)values.Distinct(KeyEqualityComparer.Instance).Count();

            case "SUM":
                return values.Count == 0 ? null : values.Aggregate((object?)0L, (acc, v) => Arithmetic("+", acc, v));

            case "TOTAL":
                return values.Sum(v => SqlValue.ToDouble(ToNumber(v)));

            case "AVG":
                if (values.Count == 0)
                {
                    return null;
                }

                // SQL Server averages integers as an integer, truncated toward zero. The other dialects return the exact average.
                if (Dialect.AverageOfIntegersIsInteger(DialectScope.Current) && values.All(v => ToNumber(v) is long))
                {
                    return values.Sum(v => (long)ToNumber(v)) / values.Count;
                }

                return values.Sum(v => SqlValue.ToDouble(ToNumber(v))) / values.Count;

            case "MIN":
                return values.Count == 0 ? null : values.Aggregate((a, b) => OrderOf(b, a, null, exactDecimal) < 0 ? b : a);

            case "MAX":
                return values.Count == 0 ? null : values.Aggregate((a, b) => OrderOf(b, a, null, exactDecimal) > 0 ? b : a);

            case "GROUP_CONCAT":
            case "STRING_AGG":
            case "LISTAGG":
            case "WM_CONCAT":
                return values.Count == 0 || separator is null ? null : string.Join(separator, values.Select(Text));

            case "STDDEV":
            case "STDDEV_SAMP":
            case "VARIANCE":
            case "VAR_SAMP":
            case "STDDEV_POP":
            case "VAR_POP":
            case "STDEV":
            case "STDEVP":
            case "VAR":
            case "VARP":
            {
                // The sample forms need two values; the population forms need one.
                var population = name.EndsWith("_POP", StringComparison.Ordinal) || name is "STDEVP" or "VARP";
                var count = values.Count;
                if (count == 0 || (!population && count < 2))
                {
                    return null;
                }

                var numbers = values.Select(v => SqlValue.ToDouble(ToNumber(v))).ToList();
                var mean = numbers.Average();
                var squares = numbers.Sum(x => (x - mean) * (x - mean));
                var variance = squares / (population ? count : count - 1);
                return name.StartsWith("STDDEV", StringComparison.Ordinal) || name.StartsWith("STDEV", StringComparison.Ordinal) ? Math.Sqrt(variance) : variance;
            }

            case "ANY_VALUE":
                return values.Count == 0 ? null : values[0];

            case "MEDIAN":
            {
                if (values.Count == 0)
                {
                    return null;
                }

                var sorted = values.Select(v => SqlValue.ToDouble(ToNumber(v))).OrderBy(x => x).ToList();
                return (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
            }

            case "BIT_AND":
                return values.Count == 0 ? null : values.Select(v => (long)SqlValue.ToDouble(ToNumber(v))).Aggregate((a, b) => a & b);

            case "BIT_OR":
                return values.Count == 0 ? null : values.Select(v => (long)SqlValue.ToDouble(ToNumber(v))).Aggregate((a, b) => a | b);

            case "BIT_XOR":
                return values.Count == 0 ? null : values.Select(v => (long)SqlValue.ToDouble(ToNumber(v))).Aggregate((a, b) => a ^ b);

            case "BOOL_AND":
            case "EVERY":
                return values.Count == 0 ? null : Bool(values.All(v => SqlValue.Truth(v) == true));

            case "BOOL_OR":
                return values.Count == 0 ? null : Bool(values.Any(v => SqlValue.Truth(v) == true));

            default:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown aggregate {name}.");
        }
    }

    private static object? InRange(object? value, string typeName)
    {
        if (value is long number && StoreTypes.IntegerRange(typeName) is var (low, high) && (number < low || number > high))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"The value {number} is out of range for type {typeName}.");
        }

        return value;
    }

    /// <summary>
    /// PostgreSQL and SQL Server do not convert a text literal such as '1.5' or '1e3' to an integer: it is an error there. The
    /// other dialects round or read the number. Only literals are checked; a decimal column is stored as text and is cast as a number.
    /// </summary>
    private static void RejectFractionalTextLiteral(CastExpr cast)
    {
        if (cast.Operand is not Literal { Value: string text } || cast.TypeName.EndsWith("[]", StringComparison.Ordinal)
            || !cast.TypeName.Contains("INT", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var strict = DialectScope.Current == RelationalInMemoryCompatibility.PostgreSql || Dialect.IsSqlServerFamily(DialectScope.Current);
        if (strict && !Regex.IsMatch(text, @"^\s*[+-]?\d+\s*$"))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Cannot cast '{text}' to an integer.") { Condition = "conversion" };
        }
    }

    private static object? Cast(object? value, string typeName)
    {
        if (value is null)
        {
            return null;
        }

        if (typeName.EndsWith("[]", StringComparison.Ordinal))
        {
            var element = typeName[..^2];
            return ArrayValues.Format(ArrayValues.ItemsOf(value)!.Select(item => Cast(item, element)).ToList());
        }

        var upper = typeName.ToUpperInvariant();
        if (upper is "JSON" or "JSONB")
        {
            return JsonValues.Normalize(value);
        }
        // Size arguments and qualifiers do not change the type: DECIMAL(5, 2) is DECIMAL for the cast.
        var baseName = StoreTypes.BaseName(upper);
        if (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
        {
            if (upper == "BLOB")
            {
                return value as byte[] ?? Encoding.UTF8.GetBytes(Text(value));
            }

            // NUMERIC keeps a value that is a whole number as an INTEGER, and any other number as a REAL.
            if (baseName is "NUMERIC" or "DECIMAL" or "DEC" && ToNumber(value) is var number)
            {
                return number is double d && d == Math.Floor(d) && Math.Abs(d) < 9.2e18 ? (object)(long)d : number;
            }
        }

        if (upper.Contains("INT", StringComparison.Ordinal))
        {
            if (value is string text && DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
            {
                return SqliteIntegerPrefix(text);
            }

            var number = CastOperand(value);
            if (number is long whole)
            {
                return whole;
            }

            // PostgreSQL, Oracle and the MySQL family round a fraction to the nearest integer; the others truncate it.
            var fraction = SqlValue.ToDouble(number);
            return Dialect.CastRoundsToInteger(DialectScope.Current)
                ? (long)Math.Round(fraction, MidpointRounding.AwayFromZero)
                : (long)fraction;
        }

        // A DECIMAL(p, s) cast rounds to the scale, half away from zero, and rejects a value too large for the precision, as a
        // decimal column does. The result is still carried as a double.
        if (baseName is "DECIMAL" or "NUMERIC" or "DEC" && StoreTypes.DecimalOf(typeName) is var (precision, scale))
        {
            var number = CastOperand(value);
            var text = number is long whole ? whole.ToString(CultureInfo.InvariantCulture) : SqlValue.ToDouble(number).ToString("R", CultureInfo.InvariantCulture);
            return double.Parse(SqlValue.FitDecimal(text, precision, scale, "the cast", typeName), CultureInfo.InvariantCulture);
        }

        if (baseName is "REAL" or "DOUBLE" or "FLOAT" or "NUMERIC" or "DECIMAL" or "DEC")
        {
            return SqlValue.ToDouble(CastOperand(value));
        }

        // SQL Server and MySQL read the bytes of a binary value as characters; here the text is UTF-8.
        if (value is byte[] binary && upper.Contains("CHAR", StringComparison.Ordinal)
            && (Dialect.IsSqlServerFamily(DialectScope.Current) || DialectScope.Current is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb))
        {
            return Encoding.UTF8.GetString(binary);
        }

        // PostgreSQL, Oracle and SQL Server reject text that is not a date when it is cast to DATE. The check reads ISO-style
        // dates and date-times, which is what the engine stores; MySQL gives NULL instead and is left as it is.
        var dialect = DialectScope.Current;
        var strictDates = dialect is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.Oracle || Dialect.IsSqlServerFamily(dialect);
        if (baseName == "DATE" && strictDates && value is string dateText
            && !DateTime.TryParse(dateText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out _))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Cannot cast '{dateText}' to a date.") { Condition = "conversion" };
        }

        return Text(value);
    }

    /// <summary>The number a value is cast to. A text that is not a number is an error, except in SQLite and the MySQL family.</summary>
    private static object CastOperand(object value)
    {
        if (value is string text && !Dialect.ReadsNumericPrefix(DialectScope.Current) && !IsNumericText(text))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Cannot cast '{text}' to a number.");
        }

        return ToNumber(value);
    }

    /// <summary>Numeric value of a stored value. Text that does not start with a number counts as zero.</summary>
    private static object Negate(object number) => number switch
    {
        long l => -l,
        double d => -d,
        _ => number,
    };

    /// <summary>True when the whole text is a number, ignoring surrounding spaces.</summary>
    internal static bool IsNumericText(string text) =>
        Regex.IsMatch(text.Trim(' ', '\t', '\n', '\r'), @"^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$");

    public static object ToNumber(object value)
    {
        return value switch
        {
            long or double => value,
            bool b => b ? 1L : 0L,
            string s => ParseNumber(s),
            // SQLite reads a blob's bytes as text when it converts it to a number.
            byte[] bytes when DialectScope.Current == RelationalInMemoryCompatibility.Sqlite => ParseNumber(Encoding.UTF8.GetString(bytes)),
            _ => 0L,
        };
    }

    /// <summary>
    /// An operand of an arithmetic operator. The strict dialects accept only text that is a whole number, and raise an error for
    /// any other text; SQLite and the MySQL family read the number at the start of the text.
    /// </summary>
    private static object OperandNumber(object value)
    {
        if (value is string text && !Dialect.ReadsNumericPrefix(DialectScope.Current) && !IsNumericText(text))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Invalid number '{text}'.");
        }

        return ToNumber(value);
    }

    private static object ParseNumber(string s)
    {
        if (Dialect.ReadsNumericPrefix(DialectScope.Current))
        {
            return SqlitePrefixNumber(s);
        }

        var trimmed = s.Trim();
        if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0L;
    }

    /// <summary>
    /// CAST of SQLite text to an integer keeps only the whole digits at the start: '1e3z' is 1 and '3.9kg' is 3. A value
    /// beyond the 64-bit range is clamped to it.
    /// </summary>
    private static long SqliteIntegerPrefix(string s)
    {
        var match = Regex.Match(s, @"^\s*[+-]?\d+");
        if (!match.Success)
        {
            return 0L;
        }

        var text = match.Value.TrimStart();
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        return text.StartsWith('-') ? long.MinValue : long.MaxValue;
    }

    /// <summary>
    /// SQLite reads the longest number at the start of a text, after leading spaces, and ignores the rest: '12abc' is 12
    /// and 'x12' is 0. A number with a point or an exponent is a REAL, and anything else an INTEGER.
    /// </summary>
    private static object SqlitePrefixNumber(string s)
    {
        var match = Regex.Match(s, @"^\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?");
        if (!match.Success)
        {
            return 0L;
        }

        var text = match.Value.TrimStart();
        if (text.IndexOfAny(['.', 'e', 'E']) < 0 && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0L;
    }

    /// <summary>The text of a value, as a conversion or a string function reads it.</summary>
    internal static string TextOf(object value) => Text(value);

    private static string Text(object value) => value switch
    {
        string s => s,
        // SQLite converts a REAL to text with 15 significant digits, and reads a BLOB's bytes as text.
        double d when DialectScope.Current == RelationalInMemoryCompatibility.Sqlite => SqliteRealText(d),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        byte[] bytes when DialectScope.Current == RelationalInMemoryCompatibility.Sqlite => Encoding.UTF8.GetString(bytes),
        byte[] bytes => Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    /// <summary>
    /// The text of a REAL as SQLite prints it. The digits are the 15 significant ones when they read back as the same
    /// REAL, and otherwise 17. The notation is fixed for exponents from -4 up to 16, and an exponent form (1.0e+17) beyond
    /// that. A whole number keeps a digit after the point (1000000000000000.0). Infinities are Inf and -Inf.
    /// </summary>
    internal static string SqliteRealText(double d)
    {
        if (double.IsPositiveInfinity(d)) return "Inf";
        if (double.IsNegativeInfinity(d)) return "-Inf";
        if (d == 0) return "0.0";

        // 17 significant digits, rounding the exact binary value half away from zero (SQLite rounds a tie upward).
        string RoundedDigits17()
        {
            const int digits = 17;
            var exact = Math.Abs(d).ToString("E40", CultureInfo.InvariantCulture);
            var at = exact.IndexOf('E');
            var mantissa = exact[..at].Replace(".", string.Empty, StringComparison.Ordinal).ToCharArray();
            var exponent = int.Parse(exact[(at + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            var kept = mantissa[..digits];
            if (mantissa[digits] >= '5')
            {
                var i = digits - 1;
                while (i >= 0 && kept[i] == '9')
                {
                    kept[i--] = '0';
                }

                if (i >= 0)
                {
                    kept[i]++;
                }
                else
                {
                    kept = ("1" + new string(kept))[..digits].ToCharArray();
                    exponent++;
                }
            }

            return (d < 0 ? "-" : string.Empty) + kept[0] + "." + new string(kept[1..]) + "E" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString("000", CultureInfo.InvariantCulture);
        }

        var scientific = d.ToString("E14", CultureInfo.InvariantCulture);
        if (double.Parse(scientific, CultureInfo.InvariantCulture) != d)
        {
            scientific = RoundedDigits17();
        }

        var e = scientific.IndexOf('E');
        var exponent = int.Parse(scientific[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var digits = scientific[..e].Replace(".", string.Empty, StringComparison.Ordinal).TrimStart('-').TrimEnd('0');
        var sign = d < 0 ? "-" : string.Empty;
        if (digits.Length == 0)
        {
            digits = "0";
        }

        if (exponent < -4 || exponent >= 17)
        {
            var mantissa = digits.Length > 1 ? digits[..1] + "." + digits[1..] : digits + ".0";
            return sign + mantissa + "e" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture);
        }

        string fixedText;
        if (exponent >= 0)
        {
            var integerDigits = digits.PadRight(exponent + 1, '0');
            var integerPart = integerDigits[..(exponent + 1)];
            var fraction = integerDigits[(exponent + 1)..];
            fixedText = integerPart + "." + (fraction.Length == 0 ? "0" : fraction);
        }
        else
        {
            fixedText = "0." + new string('0', -exponent - 1) + digits;
        }

        return sign + fixedText;
    }

    /// <summary>REPLACE: an empty search text leaves the string unchanged, as in SQLite, PostgreSQL and MySQL.</summary>
    private static string ReplaceText(string text, string search, string replacement) =>
        search.Length == 0 ? text : text.Replace(search, replacement, StringComparison.Ordinal);

    /// <summary>
    /// REPLACE(text, search [, replacement]). In Oracle an empty string is NULL, so a NULL search returns the text unchanged,
    /// and an omitted or NULL replacement removes the matches. Elsewhere a NULL argument gives NULL.
    /// </summary>
    private static object? ReplaceCall(object?[] args)
    {
        var oracle = DialectScope.Current == RelationalInMemoryCompatibility.Oracle;
        if (args[0] is null)
        {
            return null;
        }

        if (args[1] is null)
        {
            return oracle ? args[0] : null;
        }

        var replacement = args.Length > 2 ? args[2] : null;
        if (replacement is null)
        {
            return oracle ? ReplaceText(Text(args[0]!), Text(args[1]!), string.Empty) : null;
        }

        return ReplaceText(Text(args[0]!), Text(args[1]!), Text(replacement));
    }

    /// <summary>
    /// Oracle's INSTR: the one-based position of the <paramref name="occurrence"/>-th match that starts at or after
    /// <paramref name="position"/>. A negative position counts back from the end and searches backwards. 0 when there is no match.
    /// </summary>
    private static long OracleInstr(string text, string search, long position, long occurrence)
    {
        if (position == 0 || occurrence < 1)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "argument is out of range");
        }

        long found = 0;
        if (position > 0)
        {
            if (position - 1 > text.Length)
            {
                return 0;
            }

            var from = (int)(position - 1);
            for (var n = 0; n < occurrence; n++)
            {
                var index = text.IndexOf(search, from, StringComparison.Ordinal);
                if (index < 0)
                {
                    return 0;
                }

                found = index + 1;
                from = index + 1;
            }

            return found;
        }

        // The last allowed start of a match, as a zero-based index, counted back from the end.
        var limit = text.Length + position;
        for (var n = 0; n < occurrence; n++)
        {
            if (limit < 0 || text.Length == 0)
            {
                return 0;
            }

            var last = (int)Math.Min(limit + search.Length - 1, text.Length - 1);
            var index = text.LastIndexOf(search, last, StringComparison.Ordinal);
            if (index < 0)
            {
                return 0;
            }

            found = index + 1;
            limit = index - 1;
        }

        return found;
    }

    /// <summary>UPPER and LOWER. SQLite maps only ASCII letters; the other dialects map every letter.</summary>
    private static string CaseMapped(string text, bool upper)
    {
        if (DialectScope.Current != RelationalInMemoryCompatibility.Sqlite)
        {
            return upper ? text.ToUpperInvariant() : text.ToLowerInvariant();
        }

        return string.Create(text.Length, text, (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = upper ? (c is >= 'a' and <= 'z' ? (char)(c - 32) : c) : (c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);
            }
        });
    }

    private static object Bool(bool value) => value ? 1L : 0L;
}

/// <summary>Equality of stored values that treats two NULLs as equal, for DISTINCT in aggregates that keep NULLs.</summary>
internal sealed class NullableKeyComparer : IEqualityComparer<object?>
{
    public new bool Equals(object? x, object? y) => SqlValue.KeyEquals(x, y);

    public int GetHashCode(object? obj) => obj is null ? 0 : SqlValue.KeyHash(obj);
}

/// <summary>Equality used for DISTINCT over stored values.</summary>
internal sealed class KeyEqualityComparer : IEqualityComparer<object>
{
    public static readonly KeyEqualityComparer Instance = new();

    public new bool Equals(object? x, object? y) => SqlValue.KeyEquals(x, y);

    public int GetHashCode(object obj) => SqlValue.KeyHash(obj);
}
