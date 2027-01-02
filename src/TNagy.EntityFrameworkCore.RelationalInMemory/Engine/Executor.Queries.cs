using System.Globalization;
using System.Text.Json.Nodes;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Table functions, sampling, pivots, FOR JSON, EXPLAIN and the system views.</summary>
internal sealed partial class Executor
{
    /// <summary>The most rows generate_series may produce, so a mistyped bound fails instead of filling memory.</summary>
    private const int MaxSeriesRows = 5_000_000;

    private EvalContext ConstantContext(EvalContext? outer) => new(new Scope([]), EvalContext.NoRow, _parameters, this, outer);

    private List<object?[]> Filtered(Expr where, List<object?[]> rows, EvalContext baseContext)
    {
        if (DialectScope.Current != RelationalInMemoryCompatibility.Oracle)
        {
            return rows.Where(row => Evaluator.Predicate(where, baseContext.WithRow(row)) == true).ToList();
        }

        // ROWNUM counts the rows that pass, so it is the next number while a row is being tested.
        var passed = new List<object?[]>();
        foreach (var row in rows)
        {
            var context = new EvalContext(baseContext.Scope, row, _parameters, this, baseContext.Outer) { RowNumber = passed.Count + 1 };
            if (Evaluator.Predicate(where, context) == true)
            {
                passed.Add(row);
            }
        }

        return passed;
    }

    /// <summary>The columns of a SQLite table-valued pragma, as the PRAGMA statement returns them (see Introspect); null for other functions.</summary>
    private static string[]? PragmaTableFunctionColumns(string name) => name switch
    {
        "PRAGMA_TABLE_INFO" => ["cid", "name", "type", "notnull", "dflt_value", "pk"],
        "PRAGMA_INDEX_LIST" => ["seq", "name", "unique", "origin", "partial"],
        "PRAGMA_FOREIGN_KEY_LIST" => ["id", "seq", "table", "from", "to", "on_update", "on_delete", "match"],
        _ => null,
    };

    private List<ScopeColumn> TableFunctionColumns(FromSource source)
    {
        if (PragmaTableFunctionColumns(source.Function!.Name) is { } pragmaColumns)
        {
            return pragmaColumns.Select(c => new ScopeColumn(source.Alias, c)).ToList();
        }

        if (JsonFunctionColumns(source) is { } jsonColumns)
        {
            return jsonColumns;
        }

        if (_catalog.FindObject("function:" + source.Function!.Name) is FunctionDef { Columns: { } declared })
        {
            return declared.Select((c, i) => new ScopeColumn(source.Alias, source.ColumnAliases is { } renamed && i < renamed.Count ? renamed[i] : c)).ToList();
        }

        var name = source.Function!.Name switch
        {
            "STRING_SPLIT" => "value",
            "GENERATE_SERIES" => source.Alias.Equals("generate_series", StringComparison.OrdinalIgnoreCase) ? "generate_series" : source.Alias,
            "REGEXP_MATCHES" => source.Alias.Equals("regexp_matches", StringComparison.OrdinalIgnoreCase) ? "regexp_matches" : source.Alias,
            "JSONB_PATH_QUERY" => source.Alias.Equals("jsonb_path_query", StringComparison.OrdinalIgnoreCase) ? "jsonb_path_query" : source.Alias,
            "UNNEST" => source.Alias.Equals("unnest", StringComparison.OrdinalIgnoreCase) ? "unnest" : source.Alias,
            var other when other.StartsWith("JSON", StringComparison.Ordinal) => "value",
            _ => source.Alias,
        };

        // SQL Server names the column of its GENERATE_SERIES "value".
        if (source.Function.Name == "GENERATE_SERIES" && DialectScope.Current is RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse)
        {
            name = "value";
        }

        var columns = new List<ScopeColumn> { new(source.Alias, name) };
        if (source.ColumnAliases is { Count: 1 } aliases)
        {
            columns[0] = columns[0] with { Column = aliases[0] };
        }

        return columns;
    }

    private (Scope Scope, List<object?[]> Rows) TableFunctionRows(FromSource source, EvalContext? outer)
    {
        var call = source.Function!;
        var context = ConstantContext(outer);
        var args = call.Args.Select(a => Evaluator.Eval(a, context)).ToArray();
        var scope = new Scope(TableFunctionColumns(source));
        var rows = new List<object?[]>();
        if (_catalog.FindObject("function:" + call.Name) is FunctionDef { Columns: not null } function)
        {
            DemandExecute(function.Name);
            return (scope, RunTableFunction(function, args));
        }

        if (JsonFunctionRows(source, args) is { } jsonRows)
        {
            return (scope, jsonRows);
        }

        if (args.Length == 0 || args.Any(a => a is null))
        {
            return (scope, rows);
        }

        if (PragmaTableFunctionColumns(call.Name) is not null)
        {
            // pragma_table_info('t') and its relatives return the rows of the matching PRAGMA statement.
            var pragma = call.Name["PRAGMA_".Length..].ToLowerInvariant();
            return (scope, Introspect(pragma, Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty).Rows);
        }

        switch (call.Name)
        {
            case "GENERATE_SERIES":
            {
                if (args.Length < 2)
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "generate_series needs a start and a stop.");
                }

                var values = args.Select(a => Evaluator.ToNumber(a!)).ToArray();
                if (values.All(v => v is long))
                {
                    var (from, to) = ((long)values[0], (long)values[1]);
                    var step = values.Length > 2 ? (long)values[2] : from <= to || DialectScope.Current != RelationalInMemoryCompatibility.SqlServer ? 1L : -1L;
                    if (step == 0)
                    {
                        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "generate_series step cannot be zero.");
                    }

                    for (var i = from; step > 0 ? i <= to : i >= to; i += step)
                    {
                        AddBounded(rows, i);
                        if (step > 0 ? i > long.MaxValue - step : i < long.MinValue - step)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    var (from, to) = (SqlValue.ToDouble(values[0]), SqlValue.ToDouble(values[1]));
                    var step = values.Length > 2 ? SqlValue.ToDouble(values[2]) : 1;
                    if (step == 0)
                    {
                        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "generate_series step cannot be zero.");
                    }

                    for (var i = 0; step > 0 ? from + i * step <= to : from + i * step >= to; i++)
                    {
                        AddBounded(rows, from + i * step);
                    }
                }

                break;
            }

            case "STRING_SPLIT":
                rows.AddRange(Convert.ToString(args[0], CultureInfo.InvariantCulture)!
                    .Split(Convert.ToString(args.ElementAtOrDefault(1), CultureInfo.InvariantCulture) ?? ",")
                    .Select(part => new object?[] { part }));
                break;

            case "REGEXP_SPLIT_TO_TABLE":
                rows.AddRange(System.Text.RegularExpressions.Regex
                    .Split(Convert.ToString(args[0], CultureInfo.InvariantCulture)!, Convert.ToString(args.ElementAtOrDefault(1), CultureInfo.InvariantCulture) ?? @"\s+", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(2))
                    .Select(part => new object?[] { part }));
                break;

            case "REGEXP_MATCHES":
                rows.AddRange(BuiltinFunctions.RegexpMatches(args).Select(v => new object?[] { v }));
                break;

            case "JSONB_PATH_QUERY":
                rows.AddRange(BuiltinFunctions.JsonPathAll(args[0], Convert.ToString(args[1], CultureInfo.InvariantCulture)!)
                    .Select(n => new object?[] { n?.ToJsonString() ?? "null" }));
                break;

            case "UNNEST":
                rows.AddRange((ArrayValues.Parse(Convert.ToString(args[0], CultureInfo.InvariantCulture)!) ?? []).Select(v => new object?[] { v }));
                break;

            default:
            {
                var asText = call.Name.EndsWith("_TEXT", StringComparison.Ordinal);
                if (ParseJson(args[0]!) is not JsonArray array)
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{call.Name} needs a JSON array.");
                }

                rows.AddRange(array.Select(node => new object?[]
                {
                    node is null ? null : asText && node is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : node.ToJsonString(),
                }));
                break;
            }
        }

        return (scope, rows);
    }

    private static void AddBounded(List<object?[]> rows, object value)
    {
        if (rows.Count >= MaxSeriesRows)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "generate_series produces too many rows.");
        }

        rows.Add([value]);
    }

    private static JsonNode? ParseJson(object value)
    {
        try
        {
            return JsonNode.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "Malformed JSON.");
        }
    }

    private List<object?[]> Sampled(List<object?[]> rows, SampleSpec sample)
    {
        var context = ConstantContext(null);
        var amount = SqlValue.ToDouble(Evaluator.ToNumber(Evaluator.Eval(sample.Amount, context) ?? 0L));
        var seed = sample.Seed is null ? (int?)null : (int)SqlValue.ToDouble(Evaluator.ToNumber(Evaluator.Eval(sample.Seed, context) ?? 0L));
        var random = seed is { } s ? new Random(s) : Random.Shared;
        if (sample.Rows)
        {
            return rows.OrderBy(_ => random.Next()).Take((int)Math.Clamp(amount, 0, rows.Count)).ToList();
        }

        if (amount is < 0 or > 100)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "The sample percentage must be between 0 and 100.");
        }

        return rows.Where(_ => random.NextDouble() * 100 < amount).ToList();
    }

    private (Scope Scope, List<object?[]> Rows) Pivoted(string alias, PivotSpec pivot)
    {
        var (input, rows) = Load(pivot.Input);
        var pivotColumn = input.Resolve(null, pivot.ForColumn);
        var argument = pivot.Aggregate.Args.Count > 0 && pivot.Aggregate.Args[0] is ColumnRef reference ? input.Resolve(reference.Table, reference.Column) : -1;
        if (pivotColumn < 0 || (!pivot.Aggregate.Star && argument < 0))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, "PIVOT names a column the source does not have.");
        }

        // The other columns of the source group the rows.
        var keys = Enumerable.Range(0, input.Columns.Count)
            .Where(i => i != pivotColumn && i != argument && !input.Columns[i].Hidden && !input.Columns[i].RowId)
            .ToArray();
        var context = ConstantContext(null);
        var values = pivot.Values.Select(v => Evaluator.Eval(v.Value, context)).ToArray();
        var result = new List<object?[]>();
        foreach (var group in rows.GroupBy(row => keys.Select(k => row[k]).ToArray(), KeyComparer.Instance))
        {
            var output = new object?[keys.Length + values.Length];
            group.Key.CopyTo(output, 0);
            for (var v = 0; v < values.Length; v++)
            {
                var members = group.Where(row => row[pivotColumn] is { } held && values[v] is { } wanted && SqlValue.Compare(held, wanted) == 0).ToList();
                if (pivot.Aggregate.Star)
                {
                    output[keys.Length + v] = (long)members.Count;
                }
                else
                {
                    var present = members.Select(row => row[argument]).Where(x => x is not null).Select(x => x!).ToList();
                    output[keys.Length + v] = Evaluator.Fold(pivot.Aggregate.Name, present, pivot.Aggregate.Distinct, ",", input.Columns[argument].ExactDecimal);
                }
            }

            result.Add(output);
        }

        var columns = keys.Select(k => input.Columns[k] with { Table = alias })
            .Concat(pivot.Values.Select(v => new ScopeColumn(alias, v.Name)))
            .ToList();
        return (new Scope(columns), result);
    }

    private (Scope Scope, List<object?[]> Rows) Unpivoted(string alias, UnpivotSpec spec)
    {
        var (input, rows) = Load(spec.Input);
        var unpivoted = spec.Columns.Select(c => input.Resolve(null, c)).ToArray();
        if (unpivoted.Any(i => i < 0))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, "UNPIVOT names a column the source does not have.");
        }

        var kept = Enumerable.Range(0, input.Columns.Count)
            .Where(i => !unpivoted.Contains(i) && !input.Columns[i].Hidden && !input.Columns[i].RowId)
            .ToArray();
        var result = new List<object?[]>();
        foreach (var row in rows)
        {
            for (var c = 0; c < unpivoted.Length; c++)
            {
                var value = row[unpivoted[c]];
                if (value is not null || spec.IncludeNulls)
                {
                    result.Add([.. kept.Select(k => row[k]), spec.Columns[c], value]);
                }
            }
        }

        var columns = kept.Select(k => input.Columns[k] with { Table = alias })
            .Append(new ScopeColumn(alias, spec.NameColumn))
            .Append(new ScopeColumn(alias, spec.ValueColumn))
            .ToList();
        return (new Scope(columns), result);
    }

    private QueryResult ForJson(ForJsonStmt statement, EvalContext? outer)
    {
        var result = RunQuery(statement.Query, outer);
        var array = new JsonArray();
        foreach (var row in result.Rows)
        {
            var item = new JsonObject();
            for (var i = 0; i < row.Length; i++)
            {
                if (row[i] is null && !statement.IncludeNulls)
                {
                    continue;
                }

                // A dotted name, such as 'owner.name', nests the value under 'owner'.
                var parts = result.Columns[i].Split('.');
                var target = item;
                for (var p = 0; p < parts.Length - 1; p++)
                {
                    if (target[parts[p]] is not JsonObject child)
                    {
                        child = new JsonObject();
                        target[parts[p]] = child;
                    }

                    target = child;
                }

                target[parts[^1]] = row[i] switch
                {
                    long l => JsonValue.Create(l),
                    double d => JsonValue.Create(d),
                    byte[] b => JsonValue.Create(Convert.ToBase64String(b)),
                    string s when result.Decimals?[i] == true && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var m) => JsonValue.Create(m),
                    var other => JsonValue.Create(Convert.ToString(other, CultureInfo.InvariantCulture)),
                };
            }

            array.Add((JsonNode)item);
        }

        var json = statement.WithoutArrayWrapper ? string.Join(",", array.Select(n => n!.ToJsonString())) : array.ToJsonString();
        if (statement.Root is { } root)
        {
            json = new JsonObject { [root] = array }.ToJsonString();
        }

        return new QueryResult(["JSON_F52E2B61-18A1-11d1-B105-00805F49916B"], result.Rows.Count == 0 ? [] : [[json]], 0);
    }

    /// <summary>
    /// How the engine reads each table of the statement: SEARCH through the index or primary key when an equality lookup
    /// applies, else SCAN. Joins are nested loops. There are no costs or row estimates, because the engine has none.
    /// </summary>
    private QueryResult Explain(ExplainStmt statement)
    {
        var steps = new List<object?[]>();
        var depth = 0;
        void Add(string detail) => steps.Add([(long)(steps.Count + 2), 0L, 0L, detail]);
        void Read(FromSource source, Expr? where)
        {
            if (source.Subquery is not null)
            {
                Walk(source.Subquery);
            }
            else if (source.Table is { } name && _catalog.Find(name) is { } table)
            {
                // A role that may not read every column is never given an index lookup.
                var masked = ReadScope(table.Def, RowEvaluator.ScopeOf(table.Def, source.Alias)).Columns.Any(c => c.Denied);
                Add(!masked && IndexLookup(table, where, source.Alias) is { } lookup
                    ? $"SEARCH {name} USING {(lookup.Name == TableData.PrimaryKeyMap ? "PRIMARY KEY" : "INDEX " + lookup.Name)}"
                        + $" ({string.Join(" AND ", lookup.Columns.Select(c => c + "=?"))})"
                    : $"SCAN {name}");
            }
            else if (source.Table is { } view && _catalog.FindObject("view:" + view) is ViewDef definition && depth < MaxViewDepth)
            {
                depth++;
                Walk(definition.Query);
                depth--;
            }
            else
            {
                Add($"SCAN {source.Alias}");
            }
        }

        void Joins(IReadOnlyList<JoinClause> joins)
        {
            foreach (var join in joins)
            {
                Add($"NESTED LOOP {join.Kind} JOIN");
                Read(join.Source, null);
            }
        }

        // The target of an UPDATE or DELETE: an index narrows it only without FROM or USING.
        void Change(string name, string? alias, Expr? where, FromItems? others)
        {
            Read(new FromSource(name, null, alias ?? name), others is null ? where : null);
            if (others is not null)
            {
                Read(others.First, null);
                Joins(others.Joins);
            }
        }

        void Walk(Statement target)
        {
            switch (target)
            {
                case SelectStmt select:
                    if (select.From is not null)
                    {
                        Read(select.From, select.Joins.Count == 0 ? select.Where : null);
                    }

                    Joins(select.Joins);
                    if (select.GroupBy.Count > 0)
                    {
                        Add("USE TEMP B-TREE FOR GROUP BY");
                    }

                    if (select.OrderBy.Count > 0)
                    {
                        Add("USE TEMP B-TREE FOR ORDER BY");
                    }

                    break;
                case SetOpStmt set:
                    Walk(set.Left);
                    Add($"COMPOUND {set.Kind}");
                    Walk(set.Right);
                    break;
                case WithStmt with:
                    foreach (var cte in with.Ctes)
                    {
                        Walk(cte.Query);
                    }

                    Walk(with.Body);
                    break;
                case InsertStmt insert:
                    Add($"INSERT {insert.Table}");
                    if (insert.Query is not null)
                    {
                        Walk(insert.Query);
                    }

                    break;
                case UpdateStmt update:
                    Change(update.Table, update.Alias, update.Where, update.From);
                    break;
                case DeleteStmt delete:
                    Change(delete.Table, delete.Alias, delete.Where, delete.Using);
                    break;
            }
        }

        Walk(statement.Target);
        return new QueryResult(["id", "parent", "notused", "detail"], steps, 0);
    }

    /// <summary>information_schema, pg_catalog and sys views over the tables, columns and views of the catalog.</summary>
    private (Scope Scope, List<object?[]> Rows)? SystemView(string alias, string name)
    {
        if (_catalog.Find(name) is not null || _ctes.ContainsKey(name))
        {
            return null;
        }

        var tables = _catalog.Tables.OrderBy(t => t.Def.Name, StringComparer.OrdinalIgnoreCase).Select(t => t.Def).ToList();
        var views = _catalog.Objects.OfType<ViewDef>().ToList();
        (string[] Columns, IEnumerable<object?[]> Rows)? view = name.ToLowerInvariant() switch
        {
            "information_schema.tables" => (["table_catalog", "table_schema", "table_name", "table_type"],
                tables.Select(t => new object?[] { "main", "public", t.Name, "BASE TABLE" })
                    .Concat(views.Select(v => new object?[] { "main", "public", v.Name, "VIEW" }))),
            "information_schema.columns" => (["table_catalog", "table_schema", "table_name", "column_name", "ordinal_position", "is_nullable", "data_type"],
                tables.SelectMany(t => t.Columns.Select((c, i) => new object?[] { "main", "public", t.Name, c.Name, (long)(i + 1), c.NotNull ? "NO" : "YES", c.StoreType }))),
            "information_schema.views" => (["table_catalog", "table_schema", "table_name", "view_definition"],
                views.Select(v => new object?[] { "main", "public", v.Name, v.Sql })),
            "pg_catalog.pg_tables" or "pg_tables" => (["schemaname", "tablename"], tables.Select(t => new object?[] { "public", t.Name })),
            "sys.tables" => (["name", "object_id", "type", "is_node", "is_edge"], tables.Select((t, i) => new object?[]
            {
                t.Name, (long)(i + 1), "U",
                _catalog.FindObject("graphtable:" + t.Name) is GraphTableDef { Edge: false } ? 1L : 0L,
                _catalog.FindObject("graphtable:" + t.Name) is GraphTableDef { Edge: true } ? 1L : 0L,
            })),
            "sys.columns" => (["name", "object_id", "column_id", "is_nullable", "is_identity"],
                tables.SelectMany((t, i) => t.Columns.Select((c, j) => new object?[] { c.Name, (long)(i + 1), (long)(j + 1), c.NotNull ? 0L : 1L, c.Autoincrement ? 1L : 0L }))),
            "user_tables" => (["table_name"], tables.Select(t => new object?[] { t.Name })),
            var other => ObjectView(other, tables, views),
        };
        if (view is not { } found)
        {
            return null;
        }

        return (new Scope(found.Columns.Select(c => new ScopeColumn(alias, c)).ToList()), found.Rows.ToList());
    }
}
