using System.Text.RegularExpressions;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Updatable views, materialized views, CREATE TABLE AS, user types and SQL functions.</summary>
internal sealed partial class Executor
{
    // ---- functions ----

    private int _functionDepth;

    bool ISubqueryRunner.TryCallFunction(string name, object?[] args, out object? result)
    {
        if (TrySessionFunction(name, args, out result) || TrySchemaObjectFunction(name, args, out result)
            || TryQuerySyntaxFunction(name, args, out result) || TryServerFunction(name, args, out result))
        {
            return true;
        }

        result = null;
        switch (name.ToUpperInvariant())
        {
            case "XML_VALID":
                result = args[0] is null ? null : ValidXml(Convert.ToString(args[0])!, Convert.ToString(args[1])!);
                return true;
            case "PACKAGE_VAR":
                result = PackageValue(Convert.ToString(args[0])!);
                return true;
            case "COLLECTION_NEW":
                result = args;
                return true;
            case "COLLECTION_MAP":
                result = System.Collections.Immutable.ImmutableSortedDictionary.Create<string, object?>(StringComparer.Ordinal);
                return true;
            case "COLLECTION_NEXT" or "COLLECTION_PRIOR" or "COLLECTION_DELETE":
                result = Collection(name.ToUpperInvariant(), args);
                return true;
            case "CURSOR_ATTR":
                result = CursorAttribute((string)args[0]!, (string)args[1]!);
                return true;
            case "PG_NOTIFY" when args.Length == 2 && DialectScope.Current == RelationalInMemoryCompatibility.PostgreSql:
                Signalled(new Signal("NOTIFY", Convert.ToString(args[0])!, Convert.ToString(args[1]) ?? ""));
                result = null;
                return true;
            case "COLLECTION_AT" or "COLLECTION_COUNT" or "COLLECTION_FIRST" or "COLLECTION_LAST" or "COLLECTION_SET" or "COLLECTION_EXTEND"
                or "COLLECTION_TRIM" or "COLLECTION_EXISTS":
                result = Collection(name.ToUpperInvariant(), args);
                return true;
            case "@@FETCH_STATUS":
                result = ConnectionState?.FetchStatus ?? -1L;
                return true;
            case "@@ROWCOUNT":
                result = ConnectionState?.Changes ?? 0L;
                return true;
            case "@@IDENTITY" or "SCOPE_IDENTITY" or "LAST_INSERT_ID":
                result = ConnectionState?.LastInsertRowId;
                return true;
            case "OBJECT_ID" when args.Length > 0 && args[0] is string target:
                var plain = target.Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);
                plain = plain.StartsWith("dbo.", StringComparison.OrdinalIgnoreCase) ? plain[4..] : plain;
                result = ObjectId(plain);
                return true;
        }

        if (_catalog.FindObject("function:" + name) is not FunctionDef function)
        {
            return false;
        }

        EnsurePackageOf(function.Name);
        DemandExecute(function.Name);

        if (function.Defaults is { } defaults && args.Length < function.Parameters.Count && defaults.Skip(args.Length).All(d => d is not null))
        {
            var constant = new EvalContext(new Scope([]), [], _parameters, this);
            args = [.. args, .. defaults.Skip(args.Length).Select(d => Evaluator.Eval(d!, constant))];
        }

        if (args.Length != function.Parameters.Count)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Function {name} takes {function.Parameters.Count} argument(s).");
        }

        if (_functionDepth + NestingDepth >= MaxNestingDepth)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Functions are nested too deeply.");
        }

        // A parameter is read by name, as @name, or by position as $1.
        if (function.Columns is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Function {name} returns rows, so it is read with FROM.");
        }

        var names = function.Parameters.Select(p => p.TrimStart('@')).ToList();
        var bound = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            bound[names[i]] = args[i];
            bound[(i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = args[i];
        }

        var inner = new Executor(_catalog, bound, _foreignKeys) { NestingDepth = NestingDepth, ConnectionState = ConnectionState, _functionDepth = _functionDepth + 1 };
        var context = new EvalContext(new Scope(names.Select(n => new ScopeColumn(function.Name, n)).ToList()), args, bound, inner);
        var body = function.Body.Trim().TrimEnd(';').Trim();
        if (body.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) || body.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase))
        {
            var package = function.Name.Contains('.') ? function.Name[..function.Name.LastIndexOf('.')] : null;
            inner.Run(Parser.ParseStatement(body, function.Compatibility, variables: names, find: _catalog.FindObject, package: package));
            result = inner._returnValue;
            return true;
        }

        if (body.StartsWith("RETURN", StringComparison.OrdinalIgnoreCase))
        {
            result = Evaluator.Eval(Parser.ParseExpression(body[6..].Trim().TrimEnd(';'), function.Compatibility), context);
            return true;
        }

        if (Parser.ParseStatement(body, function.Compatibility) is not QueryStmt query)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Function {name} must be one query, RETURN or a block.");
        }

        var rows = inner.RunQuery(query, context);
        result = rows.Rows.Count > 0 ? rows.Rows[0][0] : null;
        return true;
    }

    /// <summary>A PL/SQL collection is an array of values, numbered from 1.</summary>
    private static object? Collection(string name, object?[] args)
    {
        if (args[0] is System.Collections.Immutable.ImmutableSortedDictionary<string, object?> map)
        {
            return Map(name, map, args);
        }

        var items = args[0] as object?[] ?? [];
        if (name is "COLLECTION_NEXT" or "COLLECTION_PRIOR")
        {
            var next = Convert.ToInt64(args[1], System.Globalization.CultureInfo.InvariantCulture) + (name == "COLLECTION_NEXT" ? 1 : -1);
            next = name == "COLLECTION_NEXT" ? Math.Max(next, 1) : Math.Min(next, items.Length);
            return next >= 1 && next <= items.Length ? next : null;
        }

        if (name == "COLLECTION_DELETE")
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Deleting single collection elements is not supported.");
        }

        if (name == "COLLECTION_COUNT")
        {
            return (long)items.Length;
        }

        if (name is "COLLECTION_EXTEND" or "COLLECTION_TRIM")
        {
            var by = Convert.ToInt32(args[1], System.Globalization.CultureInfo.InvariantCulture);
            var length = name == "COLLECTION_EXTEND" ? items.Length + by : items.Length - by;
            if (by < 0 || length < 0 || length > MaxIterations)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"A collection cannot hold {length} elements.");
            }

            var resized = items;
            Array.Resize(ref resized, length);
            return ReferenceEquals(resized, items) ? items.ToArray() : resized;
        }

        if (name == "COLLECTION_EXISTS")
        {
            var at = Convert.ToInt64(args[1], System.Globalization.CultureInfo.InvariantCulture);
            return at >= 1 && at <= items.Length ? 1L : 0L;
        }

        if (name == "COLLECTION_SET")
        {
            var at = Convert.ToInt64(args[1], System.Globalization.CultureInfo.InvariantCulture);
            if (at < 1 || at > items.Length)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"Collection has no element {at}.") { Condition = "subscript_beyond_count" };
            }

            var copy = items.ToArray();
            copy[at - 1] = args[2];
            return copy;
        }

        if (name != "COLLECTION_AT")
        {
            return items.Length == 0 ? null : name == "COLLECTION_FIRST" ? 1L : (long)items.Length;
        }

        var index = Convert.ToInt64(args[1], System.Globalization.CultureInfo.InvariantCulture);
        return index >= 1 && index <= items.Length
            ? items[index - 1]
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"Collection has no element {index}.") { Condition = "subscript_beyond_count" };
    }

    /// <summary>The rows of a set-returning function.</summary>
    private List<object?[]> RunTableFunction(FunctionDef function, object?[] args)
    {
        if (args.Length != function.Parameters.Count)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Function {function.Name} takes {function.Parameters.Count} argument(s).");
        }

        var names = function.Parameters.Select(p => p.TrimStart('@')).ToList();
        var bound = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            bound[names[i]] = args[i];
            bound[(i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = args[i];
        }

        var inner = Nested(bound);
        var body = function.Body.Trim().TrimEnd(';').Trim();
        var block = body.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) || body.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase);
        List<object?[]> rows;
        if (block)
        {
            // Without RETURN QUERY the body fills the output columns as variables and returns them with RETURN NEXT.
            var variables = body.Contains("RETURN QUERY", StringComparison.OrdinalIgnoreCase) ? names : [.. names, .. function.Columns!];
            inner._resultColumns = function.Columns;
            inner.Run(Parser.ParseStatement(body, function.Compatibility, variables: variables));
            rows = inner._resultRows;
        }
        else
        {
            rows = inner.Run(Parser.ParseStatement(body, function.Compatibility, variables: names)).Rows.ToList();
        }

        return rows.All(r => r.Length == function.Columns!.Count)
            ? rows
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Function {function.Name} returned a row of the wrong width.");
    }

    private QueryResult CreateFunction(CreateFunctionStmt s)
    {
        var key = "function:" + s.Name;
        var existing = _catalog.FindObject(key) as FunctionDef;
        if (existing is not null && !s.OrReplace)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a function named {s.Name}.");
        }

        _catalog.SetObject(key, new FunctionDef(s.Name, s.Parameters, s.Body, DialectScope.Current, s.Sql, existing?.Ordinal ?? _catalog.NextOrdinal()) { Defaults = s.Defaults, Columns = s.Columns });
        return QueryResult.Empty();
    }

    private QueryResult CreateType(CreateTypeStmt s)
    {
        var key = "type:" + s.Definition.Name;
        if (_catalog.FindObject(key) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a type named {s.Definition.Name}.");
        }

        if (!StoreTypes.IsKnown(s.Definition.BaseType))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Column type '{s.Definition.BaseType}' is not supported.");
        }

        _catalog.SetObject(key, s.Definition with { Ordinal = _catalog.NextOrdinal() });
        return QueryResult.Empty();
    }

    private QueryResult DropObject(DropObjectStmt s)
    {
        if (s.Kind == "FUNCTION" && _catalog.Objects.OfType<SecurityPolicyDef>().Any(p => p.Predicates.Any(x => x.Function.Equals(s.Name, StringComparison.OrdinalIgnoreCase))))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Function {s.Name} is used by a security policy.");
        }

        var key = s.Kind switch
        {
            "FUNCTION" => "function:",
            "TYPE" or "DOMAIN" => "type:",
            _ => "materialized:",
        } + s.Name;
        RefuseSynonymDrop(key, s.Name);
        if (_catalog.FindObject(key) is null)
        {
            return s.IfExists
                ? QueryResult.Empty()
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No {s.Kind.ToLowerInvariant()} named {s.Name}.");
        }

        _catalog.SetObject(key, null);
        if (s.Kind == "FUNCTION")
        {
            ForgetSecurity("routine::" + s.Name);
        }

        if (s.Kind == "MATERIALIZED")
        {
            DropTable(new DropTableStmt(s.Name, IfExists: true));
        }

        return QueryResult.Empty();
    }

    // ---- tables from queries ----

    private QueryResult CreateTableAs(CreateTableAsStmt s)
    {
        if (_catalog.Contains(s.Name))
        {
            return s.IfNotExists
                ? QueryResult.Empty()
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Table {s.Name} already exists.");
        }

        var result = RunQuery(s.Query, outer: null);
        var columns = result.Columns.Select((name, i) =>
        {
            var sample = result.Rows.Select(r => r[i]).FirstOrDefault(v => v is not null);
            var type = result.Decimals?[i] == true ? "decimal(38,10)"
                : sample switch
                {
                    long => "bigint",
                    double => "float",
                    byte[] => "varbinary",
                    _ => "text",
                };
            return new ColumnDef(name, StoreTypes.AffinityOf(type), false, false, type);
        }).ToList();
        var definition = new TableDef(s.Name, columns, null, [], [], []);
        CreateTable(new CreateTableStmt(definition, IfNotExists: false));
        Fill(s.Name, result.Rows);
        return QueryResult.Empty(result.Rows.Count);
    }

    private void Fill(string name, List<object?[]> rows)
    {
        var table = _catalog.GetForWrite(name);
        foreach (var source in rows)
        {
            var row = source.Select((v, i) => SqlValue.Coerce(v, table.Def.Columns[i].Affinity, table.Def.Columns[i].Name, table.Def.Columns[i].MaxLength)).ToArray();
            table.AssignSequence(row);
            WriteInsert(table, row);
        }
    }

    private QueryResult CreateMaterializedView(CreateMaterializedViewStmt s)
    {
        var key = "materialized:" + s.Name;
        if (!(_catalog.Contains(s.Name) && s.IfNotExists))
        {
            CreateTableAs(new CreateTableAsStmt(s.Name, s.Query, IfNotExists: false));
        }
        else if (_catalog.FindObject(key) is not null)
        {
            return QueryResult.Empty();
        }

        _catalog.SetObject(key, new MaterializedViewDef(s.Name, s.Query, s.Sql, _catalog.NextOrdinal()));
        return QueryResult.Empty();
    }

    private QueryResult RefreshMaterializedView(RefreshMaterializedViewStmt s)
    {
        if (_catalog.FindObject("materialized:" + s.Name) is not MaterializedViewDef view)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No materialized view named {s.Name}.");
        }

        var result = RunQuery(view.Query, outer: null);
        _catalog.GetForWrite(s.Name).Truncate(restartIdentity: true);
        Fill(s.Name, result.Rows);
        return QueryResult.Empty();
    }

    // ---- updatable views ----

    /// <summary>A view over one table that lists columns: the table, the view-to-table column names and its WHERE.</summary>
    private (SelectStmt Query, string Table, List<(string View, string Base)> Columns) UpdatableView(ViewDef view)
    {
        var refused = new RelationalInMemoryException(
            RelationalInMemoryErrorCode.NotSupported,
            $"View {view.Name} is not updatable: it must select columns of one table without DISTINCT, GROUP BY, aggregates or LIMIT.");
        if (view.Query is not SelectStmt { From: { Table: { } table } from, Distinct: false, DistinctOn: null, Limit: null, Offset: null } query
            || query.Joins.Count > 0 || query.GroupBy.Count > 0 || query.Having is not null || from.Function is not null)
        {
            throw refused;
        }

        var columns = new List<(string View, string Base)>();
        foreach (var item in query.Items)
        {
            if (item.Star)
            {
                var source = _catalog.FindObject("view:" + table) is ViewDef nested
                    ? UpdatableView(nested).Columns.Select(c => c.View)
                    : _catalog.Get(table).Def.Columns.Select(c => c.Name);
                columns.AddRange(source.Select(c => (c, c)));
            }
            else if (item.Expr is ColumnRef column)
            {
                columns.Add((item.Alias ?? column.Column, column.Column));
            }
            else
            {
                throw refused;
            }
        }

        if (view.Columns is { } names)
        {
            columns = columns.Select((c, i) => (names[i], c.Base)).ToList();
        }

        return (query, table, columns);
    }

    private static string BaseColumn(List<(string View, string Base)> columns, ViewDef view, string name)
    {
        var index = columns.FindIndex(c => c.View.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0
            ? columns[index].Base
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such column: {view.Name}.{name}.");
    }

    private static IReadOnlyList<SelectItem>? Returned(IReadOnlyList<SelectItem>? items, ViewDef view, List<(string View, string Base)> columns) =>
        items?.SelectMany(item => item.Star
            ? columns.Select(c => new SelectItem(new ColumnRef(null, c.Base), c.View, false, null))
            : [item with { Expr = Expressions.Rewrite(item.Expr!, c => new ColumnRef(null, BaseColumn(columns, view, c.Column))), Alias = item.Alias ?? (item.Expr as ColumnRef)?.Column }])
            .ToList();

    private QueryResult Writable(Func<Statement> rewrite)
    {
        DemandSuperuser("write through a view");
        return Run(rewrite());
    }

    private Statement ThroughView(InsertStmt s, ViewDef view)
    {
        var (query, table, columns) = UpdatableView(view);
        var targets = s.Columns.Count == 0 ? columns.Select(c => c.Base).ToList() : s.Columns.Select(c => BaseColumn(columns, view, c)).ToList();
        var (checks, cascade) = ViewChecksThrough(s.ViewChecks, s.CascadeChecks, view, query, columns);
        return s with { Table = table, Columns = targets, Returning = Returned(s.Returning, view, columns), ViewChecks = checks, CascadeChecks = cascade };
    }

    private static Expr? Restrict(Expr? own, Expr? condition, ViewDef view, List<(string View, string Base)> columns)
    {
        var rewritten = own is null ? null : Expressions.Rewrite(own, c => c.Table is null || c.Table.Equals(view.Name, StringComparison.OrdinalIgnoreCase)
            ? new ColumnRef(null, BaseColumn(columns, view, c.Column))
            : c);
        var viewCondition = condition is null ? null : Expressions.Rewrite(condition, c => new ColumnRef(null, c.Column));
        return rewritten is null ? viewCondition : viewCondition is null ? rewritten : new BinaryOp("AND", viewCondition, rewritten);
    }

    private Statement ThroughView(UpdateStmt s, ViewDef view)
    {
        var (query, table, columns) = UpdatableView(view);
        var sets = s.Sets.Select(set => (BaseColumn(columns, view, set.Column), Expressions.Rewrite(set.Value, c =>
            c.Table is null || c.Table.Equals(view.Name, StringComparison.OrdinalIgnoreCase) ? new ColumnRef(null, BaseColumn(columns, view, c.Column)) : c))).ToList();
        var (checks, cascade) = ViewChecksThrough(s.ViewChecks, s.CascadeChecks, view, query, columns);
        return s with
        {
            Table = table,
            Alias = null,
            Sets = sets,
            Where = Restrict(s.Where, query.Where, view, columns),
            Returning = Returned(s.Returning, view, columns),
            ViewChecks = checks,
            CascadeChecks = cascade,
        };
    }

    private Statement ThroughView(DeleteStmt s, ViewDef view)
    {
        var (query, table, columns) = UpdatableView(view);
        return s with { Table = table, Alias = null, Where = Restrict(s.Where, query.Where, view, columns), Returning = Returned(s.Returning, view, columns) };
    }

    /// <summary>DuckDB's SUMMARIZE table: the count, distinct count, NULLs, minimum and maximum of each column.</summary>
    private QueryResult Summarize(SummarizeStmt s)
    {
        var table = _catalog.Get(s.Table);
        Demand(table.Def.Name, "SELECT");
        var readable = Visible(table, table.Rows.Keys).Select(id => table.Rows[id]).ToList();
        var rows = table.Def.Columns.Select((column, i) =>
        {
            var values = readable.Select(r => r[i]).Where(v => v is not null).Select(v => v!).ToList();
            var exact = column.StoreType.StartsWith("decimal", StringComparison.OrdinalIgnoreCase) || column.StoreType.StartsWith("numeric", StringComparison.OrdinalIgnoreCase);
            return new object?[]
            {
                column.Name,
                column.StoreType,
                Evaluator.Fold("MIN", values, false, null, exact),
                Evaluator.Fold("MAX", values, false, null, exact),
                (long)values.Distinct(KeyEqualityComparer.Instance).Count(),
                (long)readable.Count,
                (long)(readable.Count - values.Count),
            };
        }).ToList();
        return new QueryResult(["column_name", "column_type", "min", "max", "approx_unique", "count", "null_count"], rows, 0);
    }

    // ---- temporary tables ----

    private QueryResult CreateTemp(CreateTempStmt s)
    {
        if (_catalog.Contains(s.Name) && s.IfNotExists)
        {
            return QueryResult.Empty();
        }

        var result = Run(s.Create);
        _catalog.SetObject("temporary:" + s.Name, new TempDef(s.Name, s.OnCommit, _catalog.NextOrdinal()));
        return result;
    }

    /// <summary>Drops what belongs to a table that is dropped: its expression indexes and temporary marker.</summary>
    private void ForgetTableObjects(string table)
    {
        foreach (var exclusion in _catalog.Objects.OfType<ExclusionDef>().Where(x => x.Table.Equals(table, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _catalog.SetObject("exclusion:" + exclusion.Name, null);
        }

        _catalog.SetObject("temporary:" + table, null);
        ForgetSecurity(table);
        _catalog.SetObject("appendonly:" + table, null);
        _catalog.SetObject("fts:" + table, null);
        foreach (var owned in Defined<ScriptedDef>(string.Empty).Where(d => d.Table?.Equals(table, StringComparison.OrdinalIgnoreCase) == true))
        {
            _catalog.SetObject(owned.Key, null);
        }
    }

    // Expression indexes and temporary markers are kept by name, which these changes would leave behind.
    private void RefuseUnsafeAlter(AlterTableStmt s)
    {
        var renames = s.Actions.Any(a => a is RenameTableAction or RenameColumnAction);
        var indexed = _catalog.Objects.OfType<ExclusionDef>().Any(x => x.Table.Equals(s.Table, StringComparison.OrdinalIgnoreCase));
        if (s.Actions.Any(a => a is RenameTableAction) && HasRowSecurity(s.Table) && NamedByAPolicy(s.Table))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Table {s.Table} cannot be renamed: a policy names it.");
        }

        if ((renames && (indexed || _catalog.FindObject("fts:" + s.Table) is not null || _catalog.FindObject("appendonly:" + s.Table) is not null || (s.Actions.Any(a => a is RenameColumnAction) && HasRowSecurity(s.Table)))) || (s.Actions.Any(a => a is RenameTableAction) && _catalog.FindObject("temporary:" + s.Table) is not null))
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                $"A temporary table, or a table with an expression index, exclusion constraint or row level security, cannot be renamed: {s.Table}.");
        }
    }

    // ---- package variables ----

    private QueryResult DefinePackage(PackageVariablesStmt s)
    {
        _catalog.SetObject("package:" + s.Package, new PackageDef(s.Package, s.Variables, _catalog.NextOrdinal())
        {
            Symbols = s.Symbols,
            Members = s.Members,
            Init = s.Init,
            NeedsContext = s.NeedsContext,
        });
        return QueryResult.Empty();
    }

    /// <summary>Where the connection keeps a package variable, and its declaration.</summary>
    private (Dictionary<string, object?> Values, string Key, Expr? Default) PackageSlot(string name)
    {
        var dot = name.LastIndexOf('.');
        EnsureInitialised(name[..dot]);
        var package = _catalog.FindObject("package:" + name[..dot]) as PackageDef
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No package variable {name}.");
        var variable = package.Variables.First(v => v.Name.Equals(name[(dot + 1)..], StringComparison.OrdinalIgnoreCase));
        var state = ConnectionState
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Package variables need a connection.");
        return (state.PackageValues, name + "#" + package.Ordinal, variable.Default);
    }

    private object? PackageValue(string name)
    {
        var (values, key, initial) = PackageSlot(name);
        if (!values.TryGetValue(key, out var value))
        {
            values[key] = value = initial is null ? null : Value(initial);
        }

        return value;
    }

    private QueryResult SetPackageVariable(PackageSetStmt s)
    {
        var (values, key, _) = PackageSlot(s.Name);
        values[key] = Value(s.Value);
        return QueryResult.Empty();
    }

    // ---- append-only and full-text tables ----

    private QueryResult MakeAppendOnly(AppendOnlyStmt s)
    {
        var table = _catalog.Get(s.Table).Def.Name;
        _catalog.SetObject("appendonly:" + table, new AppendOnlyDef(table, s.Sql, _catalog.NextOrdinal()));
        return QueryResult.Empty();
    }

    private void RefuseIfAppendOnly(string table)
    {
        if (_catalog.FindObject("appendonly:" + table) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Table {table} is append-only: its rows cannot be changed or removed.");
        }
    }

    private QueryResult CreateFts(CreateFtsStmt s)
    {
        var name = s.Definition.Table;
        if (_catalog.FindObject("fts:" + name) is not null && s.Table.IfNotExists)
        {
            return QueryResult.Empty();
        }

        CreateTable(s.Table);
        _catalog.SetObject("fts:" + name, s.Definition with { Ordinal = _catalog.NextOrdinal() });
        return QueryResult.Empty();
    }

    // ---- expression indexes and exclusion constraints ----

    private QueryResult CreateExclusion(CreateExclusionStmt s)
    {
        var definition = s.Definition;
        var table = _catalog.Get(definition.Table);
        var key = "exclusion:" + definition.Name;
        if (_catalog.FindObject(key) is not null || IndexNameTaken(definition.Name))
        {
            return s.IfNotExists
                ? QueryResult.Empty()
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Index {definition.Name} already exists.");
        }

        // Every expression is evaluated now, so a wrong column name fails at CREATE, and the existing rows are checked.
        var scope = RowEvaluator.ScopeOf(table.Def);
        var seen = new List<object?[]>();
        foreach (var row in table.Rows.Values)
        {
            var values = ElementValues(definition, scope, row);
            if (values is not null)
            {
                if (seen.Any(other => Conflicts(definition, values, other)))
                {
                    throw Excluded(definition);
                }

                seen.Add(values);
            }
        }

        ElementValues(definition, scope, new object?[table.Def.Columns.Count]);
        _catalog.SetObject(key, definition with { Ordinal = _catalog.NextOrdinal() });
        return QueryResult.Empty();
    }

    private void CheckExclusions(TableData table, object?[] row, long? self)
    {
        foreach (var exclusion in _catalog.Objects.OfType<ExclusionDef>().Where(x => x.Table.Equals(table.Def.Name, StringComparison.OrdinalIgnoreCase)))
        {
            var scope = RowEvaluator.ScopeOf(table.Def);
            if (ElementValues(exclusion, scope, row) is not { } values)
            {
                continue;
            }

            foreach (var (id, other) in table.Rows)
            {
                if (id != self && ElementValues(exclusion, scope, other) is { } existing && Conflicts(exclusion, values, existing))
                {
                    throw Excluded(exclusion);
                }
            }
        }
    }

    /// <summary>The element values of a row, or null when the constraint's WHERE leaves the row out.</summary>
    private object?[]? ElementValues(ExclusionDef exclusion, Scope scope, object?[] row)
    {
        var context = new EvalContext(scope, row, _parameters, this);
        return exclusion.Filter is not null && Evaluator.Predicate(exclusion.Filter, context) != true
            ? null
            : exclusion.Elements.Select(e => Evaluator.Eval(e.Expression, context)).ToArray();
    }

    private bool Conflicts(ExclusionDef exclusion, object?[] left, object?[] right) =>
        exclusion.Elements.All(e => e.Operator is not null)
        && exclusion.Elements.Select((e, i) => e.Operator switch
        {
            // [from, to) overlaps another period when each one starts before the other ends.
            "period from" => Holds(new BinaryOp("<", new Literal(left[i]), new Literal(right[i + 1]))),
            "period to" => Holds(new BinaryOp(">", new Literal(left[i]), new Literal(right[i - 1]))),
            var op => Holds(new BinaryOp(op!, new Literal(left[i]), new Literal(right[i]))),
        }).All(x => x);

    private static RelationalInMemoryException Excluded(ExclusionDef exclusion) => new(
        RelationalInMemoryErrorCode.UniqueViolation,
        $"Constraint {exclusion.Name} on table {exclusion.Table} is violated by another row.");
}
