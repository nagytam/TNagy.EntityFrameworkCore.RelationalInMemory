using System.Text.Json.Nodes;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// The functions that need more than their argument values: the expressions they were written as, or the rows of a group.
/// </summary>
internal static partial class BuiltinFunctions
{
    public static bool TryEvaluate(Call call, EvalContext ctx, out object? result)
    {
        result = null;
        var family = Family;
        switch (call.Name.ToUpperInvariant())
        {
            case "ROW" when family == In.Pg:
                result = "(" + string.Join(",", call.Args.Select(a => RecordField(Evaluator.Eval(a, ctx)))) + ")";
                return true;

            case "TO_JSON" or "TO_JSONB" when family == In.Pg:
                ScalarFunctions.Arity(call.Name, [.. call.Args], 1, 1);
                var value = Evaluator.Eval(call.Args[0], ctx);
                result = value is null ? null : JsonOf(call.Args[0], value)?.ToJsonString();
                return true;

            case "ROW_TO_JSON" when family == In.Pg:
                ScalarFunctions.Arity(call.Name, [.. call.Args], 1, 2);
                result = RowToJson(call.Args[0], ctx)?.ToJsonString();
                return true;

            case "PG_TYPEOF" when family == In.Pg:
                ScalarFunctions.Arity(call.Name, [.. call.Args], 1, 1);
                result = TypeOf(call.Args[0]);
                return true;

            default:
                return false;
        }
    }

    private static string RecordField(object? value)
    {
        var text = value is null ? string.Empty : S(value);
        return value is not null && (text.Length == 0 || text.IndexOfAny([',', '(', ')', '"', '\\', ' ']) >= 0)
            ? "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : text;
    }

    /// <summary>
    /// A value as JSON. The engine keeps arrays and JSON documents as text, so the expression tells whether the text is one:
    /// an array constructor or array function, a cast to json, or a JSON function.
    /// </summary>
    private static JsonNode? JsonOf(Expr expr, object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is string text)
        {
            var isArray = expr is ArrayExpr
                || expr is CastExpr { TypeName: var cast } && cast.EndsWith("[]", StringComparison.Ordinal)
                || expr is Call { Name: var array } && (array.StartsWith("ARRAY_", StringComparison.OrdinalIgnoreCase) || array.Equals("STRING_TO_ARRAY", StringComparison.OrdinalIgnoreCase));
            if (isArray)
            {
                return new JsonArray(ArrayValues.Parse(text).Select(ScalarFunctions.ToJsonNode).ToArray());
            }

            var isJson = expr is CastExpr { TypeName: var type } && type.StartsWith("JSON", StringComparison.OrdinalIgnoreCase)
                || expr is Call { Name: var json } && (json.StartsWith("JSON", StringComparison.OrdinalIgnoreCase)
                    || json.StartsWith("TO_JSON", StringComparison.OrdinalIgnoreCase) || json.Equals("ROW_TO_JSON", StringComparison.OrdinalIgnoreCase));
            if (isJson)
            {
                return ScalarFunctions.JsonRoot(text);
            }
        }

        return ScalarFunctions.ToJsonNode(value);
    }

    /// <summary>ROW_TO_JSON of a ROW(...) or of a table's whole row, named by its alias.</summary>
    private static JsonObject? RowToJson(Expr row, EvalContext ctx)
    {
        var result = new JsonObject();
        if (row is Call { Name: var name } constructor && name.Equals("ROW", StringComparison.OrdinalIgnoreCase) || row is RowExpr)
        {
            var items = row is RowExpr tuple ? tuple.Items : ((Call)row).Args;
            for (var i = 0; i < items.Count; i++)
            {
                result[$"f{i + 1}"] = JsonOf(items[i], Evaluator.Eval(items[i], ctx));
            }

            return result;
        }

        if (row is ColumnRef { Table: null } table)
        {
            var columns = ctx.Scope.Columns.Where(c => !c.RowId && string.Equals(c.Table, table.Column, StringComparison.OrdinalIgnoreCase)).ToList();
            if (columns.Count > 0)
            {
                foreach (var column in columns)
                {
                    result[column.Column] = ScalarFunctions.ToJsonNode(Evaluator.Eval(new ColumnRef(column.Table, column.Column), ctx));
                }

                return result;
            }
        }

        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "ROW_TO_JSON takes ROW(...) or a table alias.");
    }

    private static string TypeOf(Expr expr) => expr switch
    {
        CastExpr cast => cast.TypeName.ToUpperInvariant() switch
        {
            "INT" or "INTEGER" or "INT4" => "integer",
            "BIGINT" or "INT8" => "bigint",
            "SMALLINT" or "INT2" => "smallint",
            "FLOAT8" or "DOUBLE PRECISION" or "DOUBLE" or "FLOAT" => "double precision",
            "REAL" or "FLOAT4" => "real",
            "BOOL" or "BOOLEAN" => "boolean",
            "VARCHAR" or "CHARACTER VARYING" => "character varying",
            "TIMESTAMP" => "timestamp without time zone",
            "TIMESTAMPTZ" => "timestamp with time zone",
            "DECIMAL" => "numeric",
            var other => other.ToLowerInvariant(),
        },
        Literal { Value: null or string } => "unknown",
        Literal { Value: long n } => n is >= int.MinValue and <= int.MaxValue ? "integer" : "bigint",
        Literal { Value: double } => "numeric",
        _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "PG_TYPEOF is supported for constants and casts only: values do not carry their SQL type."),
    };

    // ---- aggregates ----

    /// <summary>The aggregates of one dialect family that do not fold a single list of values.</summary>
    public static bool TryAggregate(string name, Call call, IReadOnlyList<object?[]> rows, EvalContext ctx, out object? result)
    {
        result = null;
        var allowed = name switch
        {
            "STDEV" or "STDEVP" or "VAR" or "VARP" => In.Ms,
            "APPROX_COUNT_DISTINCT" => In.Ms | In.Ora,
            "WM_CONCAT" => In.Ora,
            "JSON_GROUP_ARRAY" or "JSON_GROUP_OBJECT" => In.Lite,
            _ when name.StartsWith("REGR_", StringComparison.Ordinal) => In.Pg | In.Ora,
            _ => In.All,
        };
        if (allowed == In.All)
        {
            return false;
        }

        if ((allowed & Family) == 0)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown function {name}.");
        }

        var contexts = rows.Select(row => ctx.WithRow(row, group: null));
        if (name == "JSON_GROUP_ARRAY")
        {
            ScalarFunctions.Arity(name, [.. call.Args], 1, 1);
            var values = contexts.Select(c => (Value: Evaluator.Eval(call.Args[0], c), Context: c)).ToList();
            if (call.Distinct)
            {
                values = values.DistinctBy(v => v.Value).ToList();
            }

            result = new JsonArray(values.Select(v => JsonOf(call.Args[0], v.Value)).ToArray()).ToJsonString();
            return true;
        }

        if (name == "JSON_GROUP_OBJECT")
        {
            ScalarFunctions.Arity(name, [.. call.Args], 2, 2);
            var obj = new JsonObject();
            foreach (var c in contexts)
            {
                if (Evaluator.Eval(call.Args[0], c) is { } key)
                {
                    obj[Evaluator.TextOf(key)] = JsonOf(call.Args[1], Evaluator.Eval(call.Args[1], c));
                }
            }

            result = obj.ToJsonString();
            return true;
        }

        if (!name.StartsWith("REGR_", StringComparison.Ordinal))
        {
            return false;
        }

        ScalarFunctions.Arity(name, [.. call.Args], 2, 2);
        var pairs = contexts
            .Select(c => (Y: Evaluator.Eval(call.Args[0], c), X: Evaluator.Eval(call.Args[1], c)))
            .Where(p => p.X is not null && p.Y is not null)
            .Select(p => (Y: D(p.Y), X: D(p.X)))
            .ToList();
        if (name == "REGR_COUNT")
        {
            result = (long)pairs.Count;
            return true;
        }

        if (pairs.Count == 0)
        {
            return true;
        }

        var (meanX, meanY) = (pairs.Average(p => p.X), pairs.Average(p => p.Y));
        var sxx = pairs.Sum(p => (p.X - meanX) * (p.X - meanX));
        var syy = pairs.Sum(p => (p.Y - meanY) * (p.Y - meanY));
        var sxy = pairs.Sum(p => (p.X - meanX) * (p.Y - meanY));
        result = name switch
        {
            "REGR_AVGX" => meanX,
            "REGR_AVGY" => meanY,
            "REGR_SXX" => sxx,
            "REGR_SYY" => syy,
            "REGR_SXY" => sxy,
            "REGR_SLOPE" => sxx == 0 ? null : sxy / sxx,
            "REGR_INTERCEPT" => sxx == 0 ? null : meanY - sxy / sxx * meanX,
            "REGR_R2" => sxx == 0 ? null : syy == 0 ? 1.0 : sxy * sxy / (sxx * syy),
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown function {name}."),
        };
        return true;
    }
}
