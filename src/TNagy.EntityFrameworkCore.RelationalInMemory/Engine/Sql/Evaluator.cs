using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>A column visible to an expression: the alias of its source and its name.</summary>
internal sealed record ScopeColumn(string Table, string Column);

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

            if (found >= 0)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotFound,
                    $"Column reference '{column}' is ambiguous.");
            }

            found = i;
        }

        return found;
    }
}

/// <summary>Runs a nested SELECT for an expression that needs its rows.</summary>
internal interface ISubqueryRunner
{
    QueryResult RunSubquery(SelectStmt select, EvalContext outer);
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
        IReadOnlyList<object?[]>? group = null)
    {
        Scope = scope;
        Row = row;
        Parameters = parameters;
        Runner = runner;
        Outer = outer;
        Group = group;
    }

    public Scope Scope { get; }

    public object?[] Row { get; }

    public IReadOnlyDictionary<string, object?> Parameters { get; }

    public ISubqueryRunner? Runner { get; }

    /// <summary>The enclosing query's row, for correlated subqueries.</summary>
    public EvalContext? Outer { get; }

    /// <summary>The rows of the current group when evaluating an aggregate query; null outside grouping.</summary>
    public IReadOnlyList<object?[]>? Group { get; }

    public EvalContext WithRow(object?[] row, IReadOnlyList<object?[]>? group = null) =>
        new(Scope, row, Parameters, Runner, Outer, group ?? Group);
}

/// <summary>Evaluates SQL expressions with three-valued logic.</summary>
/// <remarks>Booleans are returned as 1 or 0, and an unknown result as NULL, the same as in SQL.</remarks>
internal static class Evaluator
{
    private static readonly HashSet<string> AggregateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "TOTAL", "GROUP_CONCAT",
    };

    public static bool IsAggregate(Call call) =>
        AggregateNames.Contains(call.Name) && (call.Name is not ("MIN" or "MAX") || call.Args.Count <= 1);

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
        Like l => ContainsAggregate(l.Operand) || ContainsAggregate(l.Pattern),
        CaseExpr c => (c.Operand is not null && ContainsAggregate(c.Operand))
            || c.Whens.Any(w => ContainsAggregate(w.When) || ContainsAggregate(w.Then))
            || (c.Else is not null && ContainsAggregate(c.Else)),
        CastExpr c => ContainsAggregate(c.Operand),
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

            case CaseExpr caseExpr:
                return EvalCase(caseExpr, ctx);

            case Call call:
                return EvalCall(call, ctx);

            case CastExpr cast:
                return Cast(Eval(cast.Operand, ctx), cast.TypeName);

            case Exists exists:
                var rows = Run(exists.Select, ctx).Rows.Count > 0;
                return Bool(exists.Negated ? !rows : rows);

            case ScalarSubquery scalar:
                var scalarRows = Run(scalar.Select, ctx).Rows;
                return scalarRows.Count == 0 ? null : scalarRows[0][0];

            default:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unsupported expression {expr.GetType().Name}.");
        }
    }

    /// <summary>Evaluates an expression as a WHERE-style condition: true, false or unknown (null).</summary>
    public static bool? Predicate(Expr expr, EvalContext ctx) => SqlValue.Truth(Eval(expr, ctx));

    private static QueryResult Run(SelectStmt select, EvalContext ctx)
    {
        if (ctx.Runner is null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Subqueries are not allowed here.");
        }

        return ctx.Runner.RunSubquery(select, ctx);
    }

    private static object? ReadColumn(ColumnRef column, EvalContext ctx)
    {
        for (var current = ctx; current is not null; current = current.Outer)
        {
            var index = current.Scope.Resolve(column.Table, column.Column);
            if (index >= 0)
            {
                return current.Row[index];
            }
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
                    long l => -l,
                    double d => -d,
                    _ => Negate(ToNumber(operand)),
                };

            default:
                return operand;
        }
    }

    /// <summary>The result of dividing by zero: NULL in the MySQL family and the SQLite emulation, an error elsewhere.</summary>
    private static object? DivideByZero()
    {
        if (Dialect.DivideByZeroIsNull(DialectScope.Current))
        {
            return null;
        }

        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "Division by zero.");
    }

    private static object? EvalBinary(BinaryOp binary, EvalContext ctx)
    {
        if (binary.Op == "AND")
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

        if (binary.Op == "OR")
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

        var a = Eval(binary.Left, ctx);
        var b = Eval(binary.Right, ctx);

        switch (binary.Op)
        {
            case "=":
            case "<>":
            case "<":
            case "<=":
            case ">":
            case ">=":
                if (a is null || b is null)
                {
                    return null;
                }

                var order = SqlValue.Compare(a, b);
                return Bool(binary.Op switch
                {
                    "=" => order == 0,
                    "<>" => order != 0,
                    "<" => order < 0,
                    "<=" => order <= 0,
                    ">" => order > 0,
                    _ => order >= 0,
                });

            case "||":
                return a is null || b is null ? null : Text(a) + Text(b);

            default:
                return Arithmetic(binary.Op, a, b);
        }
    }

    private static object? Arithmetic(string op, object? a, object? b)
    {
        if (a is null || b is null)
        {
            return null;
        }

        var x = ToNumber(a);
        var y = ToNumber(b);
        if (x is long lx && y is long ly)
        {
            switch (op)
            {
                case "+": return lx + ly;
                case "-": return lx - ly;
                case "*": return lx * ly;
                case "/": return ly == 0 ? DivideByZero() : lx / ly;
                case "%": return ly == 0 ? DivideByZero() : lx % ly;
            }
        }

        var dx = SqlValue.ToDouble(x);
        var dy = SqlValue.ToDouble(y);
        return op switch
        {
            "+" => dx + dy,
            "-" => dx - dy,
            "*" => dx * dy,
            "/" => dy == 0 ? DivideByZero() : dx / dy,
            "%" => (object?)(dy == 0 ? DivideByZero() : (double)((long)dx % (long)dy)),
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown operator {op}."),
        };
    }

    private static object? EvalIn(InExpr inExpr, EvalContext ctx)
    {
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
        foreach (var candidate in candidates)
        {
            if (candidate is null)
            {
                sawNull = true;
            }
            else if (SqlValue.Compare(operand, candidate) == 0)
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

    private static object? EvalBetween(Between between, EvalContext ctx)
    {
        var value = Eval(between.Operand, ctx);
        var low = Eval(between.Low, ctx);
        var high = Eval(between.High, ctx);
        if (value is null || low is null || high is null)
        {
            return null;
        }

        var inside = SqlValue.Compare(value, low) >= 0 && SqlValue.Compare(value, high) <= 0;
        return Bool(between.Negated ? !inside : inside);
    }

    private static object? EvalLike(Like like, EvalContext ctx)
    {
        var value = Eval(like.Operand, ctx);
        var pattern = Eval(like.Pattern, ctx);
        var escape = like.Escape is null ? null : Eval(like.Escape, ctx) as string;
        if (value is null || pattern is null)
        {
            return null;
        }

        var matched = LikeRegex(Text(pattern), escape).IsMatch(Text(value));
        return Bool(like.Negated ? !matched : matched);
    }

    /// <summary>Translates a LIKE pattern. % matches any run, _ matches one character; matching is ASCII case-insensitive.</summary>
    private static Regex LikeRegex(string pattern, string? escape)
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
        return new Regex(sb.ToString(), RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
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

        var args = call.Args.Select(a => Eval(a, ctx)).ToArray();
        switch (call.Name.ToUpperInvariant())
        {
            case "COALESCE":
                return args.FirstOrDefault(a => a is not null);

            case "IFNULL":
                return args[0] ?? args[1];

            case "NULLIF":
                return args[0] is not null && args[1] is not null && SqlValue.Compare(args[0]!, args[1]!) == 0 ? null : args[0];

            case "LENGTH":
                return args[0] is null ? null : (object)(long)Text(args[0]!).Length;

            case "UPPER":
                return args[0] is null ? null : Text(args[0]!).ToUpperInvariant();

            case "LOWER":
                return args[0] is null ? null : Text(args[0]!).ToLowerInvariant();

            case "TRIM":
                return args[0] is null ? null : Text(args[0]!).Trim();

            case "LTRIM":
                return args[0] is null ? null : Text(args[0]!).TrimStart();

            case "RTRIM":
                return args[0] is null ? null : Text(args[0]!).TrimEnd();

            case "REPLACE":
                return args.Any(a => a is null) ? null : Text(args[0]!).Replace(Text(args[1]!), Text(args[2]!), StringComparison.Ordinal);

            case "SUBSTR":
            case "SUBSTRING":
                return Substring(args);

            case "ABS":
                return args[0] switch
                {
                    null => null,
                    long l => Math.Abs(l),
                    _ => Math.Abs(SqlValue.ToDouble(ToNumber(args[0]!))),
                };

            case "ROUND":
                return args[0] is null ? null : Math.Round(SqlValue.ToDouble(ToNumber(args[0]!)), args.Length > 1 && args[1] is not null ? (int)ToNumber(args[1]!) : 0, MidpointRounding.AwayFromZero);

            case "MIN" when args.Length > 1:
                return args.Any(a => a is null) ? null : args.OrderBy(a => a, Comparer<object?>.Create((x, y) => SqlValue.Compare(x!, y!))).First();

            case "MAX" when args.Length > 1:
                return args.Any(a => a is null) ? null : args.OrderByDescending(a => a, Comparer<object?>.Create((x, y) => SqlValue.Compare(x!, y!))).First();

            default:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown function {call.Name}.");
        }
    }

    private static object? Substring(object?[] args)
    {
        if (args[0] is null || args[1] is null)
        {
            return null;
        }

        var text = Text(args[0]!);
        var start = (int)ToNumber(args[1]!);
        // SQL positions are one-based; zero and negative starts count from the end.
        var index = start > 0 ? start - 1 : Math.Max(text.Length + start, 0);
        if (index >= text.Length)
        {
            return string.Empty;
        }

        var length = args.Length > 2 && args[2] is not null ? (int)ToNumber(args[2]!) : text.Length - index;
        return text.Substring(index, Math.Clamp(length, 0, text.Length - index));
    }

    private static object? Aggregate(Call call, EvalContext ctx)
    {
        var name = call.Name.ToUpperInvariant();
        if (name == "COUNT" && call.Star)
        {
            return (long)ctx.Group!.Count;
        }

        var values = new List<object>();
        foreach (var row in ctx.Group!)
        {
            var rowCtx = ctx.WithRow(row, group: null);
            var value = Eval(call.Args[0], rowCtx);
            if (value is not null)
            {
                values.Add(value);
            }
        }

        if (call.Distinct)
        {
            values = values.Distinct(KeyEqualityComparer.Instance).ToList();
        }

        switch (name)
        {
            case "COUNT":
                return (long)values.Count;

            case "SUM":
                return values.Count == 0 ? null : values.Aggregate((object?)0L, (acc, v) => Arithmetic("+", acc, v));

            case "TOTAL":
                return values.Sum(v => SqlValue.ToDouble(ToNumber(v)));

            case "AVG":
                return values.Count == 0 ? null : values.Sum(v => SqlValue.ToDouble(ToNumber(v))) / values.Count;

            case "MIN":
                return values.Count == 0 ? null : values.Aggregate((a, b) => SqlValue.Compare(b, a) < 0 ? b : a);

            case "MAX":
                return values.Count == 0 ? null : values.Aggregate((a, b) => SqlValue.Compare(b, a) > 0 ? b : a);

            case "GROUP_CONCAT":
                return values.Count == 0 ? null : string.Join(",", values.Select(Text));

            default:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown aggregate {call.Name}.");
        }
    }

    private static object? Cast(object? value, string typeName)
    {
        if (value is null)
        {
            return null;
        }

        var upper = typeName.ToUpperInvariant();
        if (upper.Contains("INT", StringComparison.Ordinal))
        {
            return (long)SqlValue.ToDouble(ToNumber(value));
        }

        if (upper is "REAL" or "DOUBLE" or "FLOAT" or "NUMERIC" or "DECIMAL")
        {
            return SqlValue.ToDouble(ToNumber(value));
        }

        return Text(value);
    }

    /// <summary>Numeric value of a stored value. Text that does not start with a number counts as zero.</summary>
    private static object Negate(object number) => number switch
    {
        long l => -l,
        double d => -d,
        _ => number,
    };

    public static object ToNumber(object value)
    {
        return value switch
        {
            long or double => value,
            bool b => b ? 1L : 0L,
            string s => ParseNumber(s),
            _ => 0L,
        };
    }

    private static object ParseNumber(string s)
    {
        var trimmed = s.Trim();
        if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0L;
    }

    private static string Text(object value) => value switch
    {
        string s => s,
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private static object Bool(bool value) => value ? 1L : 0L;
}

/// <summary>Equality used for DISTINCT over stored values.</summary>
internal sealed class KeyEqualityComparer : IEqualityComparer<object>
{
    public static readonly KeyEqualityComparer Instance = new();

    public new bool Equals(object? x, object? y) => SqlValue.KeyEquals(x, y);

    public int GetHashCode(object obj) => SqlValue.KeyHash(obj);
}
