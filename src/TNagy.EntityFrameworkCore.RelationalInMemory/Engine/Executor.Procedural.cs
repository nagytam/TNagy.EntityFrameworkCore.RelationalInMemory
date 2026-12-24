using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Variables and control flow, and INSTEAD OF and statement-level triggers.</summary>
internal sealed partial class Executor
{
    private const int MaxIterations = 100_000;

    /// <summary>BREAK, CONTINUE or RETURN, until the loop or procedure it leaves has seen it.</summary>
    private string? _flow;

    /// <summary>True when the statement ran RETURN, which ends a batch.</summary>
    public bool RanReturn => _flow == "RETURN";

    /// <summary>The row a BEFORE trigger may change with SET NEW.column.</summary>
    private (TableDef Def, object?[] Row)? _triggerRow;

    /// <summary>The rows the current statement changes, kept for statement-level triggers.</summary>
    private ChangeCapture? _capture;

    private sealed class ChangeCapture(string table)
    {
        public List<(string Event, object?[]? Old, object?[]? New)> Changes { get; } = [];

        public void Add(string name, string @event, object?[]? old, object?[]? @new)
        {
            if (name.Equals(table, StringComparison.OrdinalIgnoreCase))
            {
                Changes.Add((@event, (object?[]?)old?.Clone(), (object?[]?)@new?.Clone()));
            }
        }
    }

    // ---- variables and control flow ----

    private object? Value(Expr expr) => Evaluator.Eval(expr, new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this));

    private bool Holds(Expr condition) => Evaluator.Predicate(condition, new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this)) == true;

    private void Assign(string name, object? value) => ((IDictionary<string, object?>)_parameters)[name] = value;

    private QueryResult Declare(DeclareStmt s)
    {
        foreach (var (name, _, value) in s.Variables)
        {
            Assign(name, value is null ? null : Value(value));
        }

        return QueryResult.Empty();
    }

    private QueryResult SetVariable(SetVariableStmt s)
    {
        Assign(s.Name, Value(s.Value));
        return QueryResult.Empty();
    }

    private QueryResult SetRow(SetRowStmt s)
    {
        if (_triggerRow is not var (def, row))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "SET NEW.column applies to a BEFORE INSERT or UPDATE trigger.");
        }

        var index = WritableColumnIndex(def, s.Column);
        var column = def.Columns[index];
        row[index] = SqlValue.Coerce(Value(s.Value), column.Affinity, column.Name, column.MaxLength);
        // A trigger function reads NEW.column as a variable, which follows the row.
        if (_parameters is IDictionary<string, object?> variables && variables.ContainsKey("new." + column.Name))
        {
            variables["new." + column.Name] = row[index];
        }
        return QueryResult.Empty();
    }

    private QueryResult AssignSelect(AssignSelectStmt s)
    {
        // As in SQL Server, a query with no row leaves the variables unchanged.
        var rows = RunQuery(s.Query, outer: null).Rows;
        if (rows.Count > 0)
        {
            for (var i = 0; i < s.Names.Count; i++)
            {
                Assign(s.Names[i], rows[^1][i]);
            }
        }

        return QueryResult.Empty();
    }

    private QueryResult If(IfStmt s) => Holds(s.Condition) ? Run(s.Then) : s.Else is { } other ? Run(other) : QueryResult.Empty();

    private QueryResult While(WhileStmt s) => Iterate(() => Holds(s.Condition), s.Body);

    /// <summary>Runs statements in order. The result is the last result set, with the total of the rows affected.</summary>
    private QueryResult RunBlock(IEnumerable<Statement> statements)
    {
        QueryResult? resultSet = null;
        long affected = 0;
        foreach (var statement in statements)
        {
            var result = Run(statement);
            affected += result.RowsAffected;
            resultSet = result.Columns.Length > 0 ? result : resultSet;
            if (_flow is not null)
            {
                break;
            }
        }

        return new QueryResult(resultSet?.Columns ?? QueryResult.NoColumns, resultSet?.Rows ?? [], affected) { Decimals = resultSet?.Decimals };
    }

    /// <summary>TRY/CATCH and EXCEPTION: a failure undoes what the block wrote, and the handler reads the message.</summary>
    private QueryResult Try(TryStmt s)
    {
        var before = _catalog.Snapshot();
        try
        {
            return RunBlock(s.Try);
        }
        catch (RelationalInMemoryException exception)
        {
            var handler = s.Handlers is null
                ? s.Catch
                : s.Handlers.FirstOrDefault(h => h.Conditions.Any(c => Matches(c, exception.Code))).Body;
            if (handler is null)
            {
                throw;
            }

            _catalog.Restore(before);
            Assign("error_message", exception.Message);
            Assign("sqlerrm", exception.Message);
            return RunBlock(handler);
        }
    }

    private static bool Matches(string condition, RelationalInMemoryErrorCode code) => condition.ToUpperInvariant() switch
    {
        "OTHERS" or "SQLEXCEPTION" => true,
        "UNIQUE_VIOLATION" or "DUP_VAL_ON_INDEX" => code is RelationalInMemoryErrorCode.UniqueViolation or RelationalInMemoryErrorCode.PrimaryKeyViolation,
        "FOREIGN_KEY_VIOLATION" => code == RelationalInMemoryErrorCode.ForeignKeyViolation,
        "CHECK_VIOLATION" => code == RelationalInMemoryErrorCode.CheckViolation,
        "NOT_NULL_VIOLATION" => code == RelationalInMemoryErrorCode.NotNullViolation,
        "NO_DATA_FOUND" => code == RelationalInMemoryErrorCode.NotFound,
        _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Exception condition {condition} is not supported."),
    };

    private List<long> Limited(TableData table, List<long> rowIds, RowLimit? limit, string? alias)
    {
        if (limit is null)
        {
            return rowIds;
        }

        var scope = RowEvaluator.RowIdScope(table.Def, alias);
        var keyed = rowIds.Select(id =>
        {
            var context = new EvalContext(scope, RowEvaluator.WithRowId(table.Def, table.Rows[id], id), _parameters, this);
            return (Id: id, Keys: limit.OrderBy.Select(o => Evaluator.Eval(o.Expr, context)).ToArray());
        }).ToList();
        keyed.Sort((a, b) =>
        {
            for (var i = 0; i < limit.OrderBy.Count; i++)
            {
                var (x, y) = (a.Keys[i], b.Keys[i]);
                var order = x is null ? (y is null ? 0 : -1) : y is null ? 1 : SqlValue.Compare(x, y);
                if (order != 0)
                {
                    return limit.OrderBy[i].Descending ? -order : order;
                }
            }

            return a.Id.CompareTo(b.Id);
        });
        var count = Convert.ToInt32(Value(limit.Count), System.Globalization.CultureInfo.InvariantCulture);
        return keyed.Take(count).Select(k => k.Id).ToList();
    }

    private List<object?[]> Ordered(List<object?[]> rows, IReadOnlyList<OrderItem> order, Scope scope)
    {
        if (order.Count == 0)
        {
            return rows;
        }

        var sorted = rows.ToList();
        sorted.Sort((a, b) => CompareKeys(Keys(a), Keys(b), order));
        return sorted;

        object?[] Keys(object?[] row) => order.Select(o => Evaluator.Eval(o.Expr, new EvalContext(scope, row, _parameters, this))).ToArray();
    }

    private static int CompareKeys(object?[] left, object?[] right, IReadOnlyList<OrderItem> order)
    {
        for (var i = 0; i < order.Count; i++)
        {
            var (x, y) = (left[i], right[i]);
            var result = x is null ? (y is null ? 0 : -1) : y is null ? 1 : SqlValue.Compare(x, y);
            if (result != 0)
            {
                return order[i].Descending ? -result : result;
            }
        }

        return 0;
    }

    /// <summary>CONNECT BY: the START WITH rows, each followed depth-first by its children, with LEVEL.</summary>
    private (Scope Scope, List<object?[]> Rows) Expand(Hierarchy hierarchy, Scope scope, List<object?[]> rows)
    {
        var withLevel = new Scope(scope.Columns.Append(new ScopeColumn("#level", "LEVEL")).ToList());
        var joined = new Scope(withLevel.Columns
            .Concat(scope.Columns.Select(c => new ScopeColumn("#prior", "#prior." + c.Column, c.Collation)))
            .ToList());
        var result = new List<object?[]>();
        var path = new HashSet<object?[]>(ReferenceEqualityComparer.Instance);

        void Visit(object?[] row, long level)
        {
            if (path.Contains(row) && hierarchy.NoCycle)
            {
                return;
            }

            if (!path.Add(row) || result.Count >= MaxIterations)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "CONNECT BY loop in the data.");
            }

            result.Add([.. row, level]);
            foreach (var child in Ordered(rows, hierarchy.Siblings, scope))
            {
                var context = new EvalContext(joined, [.. child, level + 1, .. row], _parameters, this);
                if (Evaluator.Predicate(hierarchy.ConnectBy, context) == true)
                {
                    Visit(child, level + 1);
                }
            }

            path.Remove(row);
        }

        foreach (var row in Ordered(rows, hierarchy.Siblings, scope))
        {
            if (hierarchy.StartWith is null || Evaluator.Predicate(hierarchy.StartWith, new EvalContext(scope, row, _parameters, this)) == true)
            {
                Visit(row, 1);
            }
        }

        return (withLevel, result);
    }

    private QueryResult Flow(FlowStmt s)
    {
        if (s.When is null || Holds(s.When))
        {
            _flow = s.Kind;
            _flowLabel = s.Label;
        }

        return QueryResult.Empty();
    }

    private QueryResult Raise(RaiseStmt s) => throw new RelationalInMemoryException(
        RelationalInMemoryErrorCode.InvalidValue,
        s.Message is null ? "The statement raised an error." : Convert.ToString(Value(s.Message), System.Globalization.CultureInfo.InvariantCulture)!);

    // ---- statement-level and INSTEAD OF triggers ----

    private IEnumerable<TriggerDef> TriggersOn(string table) =>
        _catalog.Objects.OfType<TriggerDef>().Where(t => t.Table.Equals(table, StringComparison.OrdinalIgnoreCase));

    private bool InsteadOf(string table, string @event) =>
        _catalog.FindObject("view:" + table) is ViewDef && TriggersOn(table).Any(t => t.Instead && t.Events.Contains(@event));

    private bool NeedsCapture(string table) => _capture is null && TriggersOn(table).Any(t => t.PerStatement && !t.Instead);

    private QueryResult WithStatementTriggers(string name, string[] events, Func<QueryResult> write)
    {
        var capture = _capture = new ChangeCapture(name);
        QueryResult result;
        try
        {
            result = write();
        }
        finally
        {
            _capture = null;
        }

        var def = _catalog.Get(name).Def;
        foreach (var trigger in TriggersOn(name).Where(t => t.PerStatement && !t.Instead).ToList())
        {
            var fired = trigger.Events.Where(e => events.Contains(e) || capture.Changes.Any(c => c.Event == e)).ToList();
            if (fired.Count == 0)
            {
                continue;
            }

            var changes = capture.Changes.Where(c => fired.Contains(c.Event)).ToList();
            RunStatementTrigger(trigger, def, changes.Where(c => c.New is not null).Select(c => c.New!), changes.Where(c => c.Old is not null).Select(c => c.Old!));
        }

        return result;
    }

    private void RunStatementTrigger(TriggerDef trigger, TableDef def, IEnumerable<object?[]> inserted, IEnumerable<object?[]> deleted)
    {
        if (NestingDepth >= MaxNestingDepth)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Procedures and triggers are nested too deeply.");
        }

        if (_catalog.Contains("inserted") || _catalog.Contains("deleted"))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Statement triggers cannot nest, and no table may be named inserted or deleted.");
        }

        // The pseudo-tables exist only while the trigger runs.
        try
        {
            Stage("inserted", def, inserted);
            Stage("deleted", def, deleted);
            var inner = new Executor(_catalog, new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase), _foreignKeys)
            {
                NestingDepth = NestingDepth + 1,
                ConnectionState = ConnectionState,
                _readsTransitionTables = true,
                _suppressedInstead = _suppressedInstead,
            };
            foreach (var body in trigger.Body)
            {
                inner.Run(Parser.ParseStatement(body, trigger.Compatibility));
                if (inner._flow is not null)
                {
                    break;
                }
            }
        }
        finally
        {
            foreach (var pseudo in new[] { "inserted", "deleted" })
            {
                DropTable(new DropTableStmt(pseudo, IfExists: true));
            }
        }
    }

    private void Stage(string name, TableDef like, IEnumerable<object?[]> rows)
    {
        var columns = like.Columns.Select(c => new ColumnDef(c.Name, c.Affinity, false, false, c.StoreType)).ToList();
        CreateTable(new CreateTableStmt(new TableDef(name, columns, null, [], [], []), IfNotExists: false));
        var table = _catalog.GetForWrite(name);
        foreach (var source in rows)
        {
            var row = (object?[])source.Clone();
            table.AssignSequence(row);
            table.Insert(row);
        }
    }

    /// <summary>A view described as a table, with its current rows.</summary>
    private (TableDef Def, List<object?[]> Rows) ViewRows(string name)
    {
        var view = (ViewDef)_catalog.FindObject("view:" + name)!;
        var result = RunQuery(view.Query, outer: null);
        var columns = (view.Columns ?? result.Columns).Select(c => new ColumnDef(c, StoreTypes.AffinityOf("text"), false, false, "text")).ToList();
        return (new TableDef(view.Name, columns, null, [], [], []), result.Rows);
    }

    private void FireInstead(TableDef view, string @event, List<(object?[]? Old, object?[]? New)> changes)
    {
        foreach (var trigger in TriggersOn(view.Name).Where(t => t.Instead && t.Events.Contains(@event)).ToList())
        {
            if (trigger.PerStatement)
            {
                RunStatementTrigger(trigger, view, changes.Where(c => c.New is not null).Select(c => c.New!), changes.Where(c => c.Old is not null).Select(c => c.Old!));
            }
            else
            {
                foreach (var (old, @new) in changes)
                {
                    RunRowTrigger(trigger, view, old, @new);
                }
            }
        }
    }

    private static int ViewColumn(TableDef view, string column)
    {
        var index = view.ColumnIndex(column);
        return index >= 0 ? index : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such column: {view.Name}.{column}.");
    }

    private QueryResult InsertInstead(InsertStmt s)
    {
        Demand(s.Table, "INSERT");
        var (view, _) = ViewRows(s.Table);
        var targets = s.Columns.Count == 0 ? Enumerable.Range(0, view.Columns.Count).ToList() : s.Columns.Select(c => ViewColumn(view, c)).ToList();
        var source = s.Query is null
            ? s.Rows.Select(row => row.Select(Value).ToArray()).ToList()
            : RunQuery(s.Query, outer: null).Rows;
        var changes = source.Select(values =>
        {
            if (values.Length != targets.Count)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{values.Length} values for {targets.Count} columns in view {view.Name}.");
            }

            var row = new object?[view.Columns.Count];
            for (var i = 0; i < targets.Count; i++)
            {
                row[targets[i]] = values[i];
            }

            return ((object?[]?)null, (object?[]?)row);
        }).ToList();
        FireInstead(view, "INSERT", changes);
        return QueryResult.Empty(changes.Count);
    }

    private QueryResult UpdateInstead(UpdateStmt s)
    {
        Demand(s.Table, "UPDATE");
        var (view, rows) = ViewRows(s.Table);
        var scope = RowEvaluator.ScopeOf(view, s.Alias);
        var changes = new List<(object?[]? Old, object?[]? New)>();
        foreach (var old in rows)
        {
            var context = new EvalContext(scope, old, _parameters, this);
            if (s.Where is not null && Evaluator.Predicate(s.Where, context) != true)
            {
                continue;
            }

            var row = (object?[])old.Clone();
            foreach (var (column, value) in s.Sets)
            {
                row[ViewColumn(view, column)] = Evaluator.Eval(value, context);
            }

            changes.Add((old, row));
        }

        FireInstead(view, "UPDATE", changes);
        return QueryResult.Empty(changes.Count);
    }

    private QueryResult DeleteInstead(DeleteStmt s)
    {
        Demand(s.Table, "DELETE");
        var (view, rows) = ViewRows(s.Table);
        var scope = RowEvaluator.ScopeOf(view, s.Alias);
        var changes = rows
            .Where(row => s.Where is null || Evaluator.Predicate(s.Where, new EvalContext(scope, row, _parameters, this)) == true)
            .Select(row => ((object?[]?)row, (object?[]?)null))
            .ToList();
        FireInstead(view, "DELETE", changes);
        return QueryResult.Empty(changes.Count);
    }
}
