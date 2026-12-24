using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Writes over joined tables, INSTEAD OF triggers on tables, view check options and named conflict targets.</summary>
internal sealed partial class Executor
{
    // ---- UPDATE and DELETE over joined tables ----

    /// <summary>The FROM sources whose rows carry their row id, while a joined write reads its tables.</summary>
    private HashSet<FromSource>? _tracked;

    private const string TrackedColumn = "#rowid";

    private sealed record WrittenSource(FromSource Source, TableData Table);

    private static (Scope Scope, List<object?[]> Rows) Tracked(FromSource source, Scope scope, List<object?[]> rows, List<long> rowIds) =>
        (new Scope([.. scope.Columns, new ScopeColumn(source.Alias, TrackedColumn, Hidden: true)]),
         rows.Select((row, i) => (object?[])[.. row, rowIds[i]]).ToList());

    private static IEnumerable<FromSource> SourcesOf(FromItems items) => items.Joins.Select(j => j.Source).Prepend(items.First);

    /// <summary>
    /// MySQL's multi-table UPDATE, and SQL Server's UPDATE ... FROM whose FROM clause names the updated table, which is
    /// then that same table and not a second copy of it.
    /// </summary>
    private bool IsJoined(UpdateStmt s) =>
        s.Joined || (Dialect.IsSqlServerFamily(DialectScope.Current) && s.From is not null
            && SourceNamed(s.From, s.Alias ?? s.Table) is not null);

    private bool IsJoined(DeleteStmt s) =>
        s.Targets is not null || (Dialect.IsSqlServerFamily(DialectScope.Current) && s.Using is not null
            && SourceNamed(s.Using, s.Alias ?? s.Table) is not null);

    /// <summary>The source a write names: the one with that alias, else the only one that reads the table of that name.</summary>
    private static FromSource? SourceNamed(FromItems items, string name)
    {
        var byAlias = SourcesOf(items).FirstOrDefault(s => s.Alias.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (byAlias is not null)
        {
            return byAlias;
        }

        var byTable = SourcesOf(items).Where(s => name.Equals(s.Table, StringComparison.OrdinalIgnoreCase)).ToList();
        return byTable.Count <= 1
            ? byTable.FirstOrDefault()
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"The table {name} is ambiguous; name it by its alias.");
    }

    private bool IsBaseTable(FromSource source) =>
        source is { Table: { } name, Subquery: null, Function: null, Pivot: null, Unpivot: null, SystemTime: null }
        && !_ctes.ContainsKey(name) && _catalog.Find(name) is not null;

    private WrittenSource Written(FromSource source, string @event)
    {
        if (!IsBaseTable(source))
        {
            throw Unsupported($"{source.Alias} is not a table. An UPDATE or DELETE over joined tables writes tables only.");
        }

        if (InsteadOfTable(source.Table!, @event))
        {
            throw Unsupported($"An UPDATE or DELETE over joined tables cannot write {source.Table}, which has an INSTEAD OF trigger.");
        }

        var table = _catalog.GetForWrite(source.Table!);
        Demand(table.Def.Name, @event);
        return new WrittenSource(source, table);
    }

    /// <summary>The joined rows that pass the WHERE clause, with the row id of each base table's row.</summary>
    private (Scope Scope, List<object?[]> Rows) JoinedRows(FromItems items, Expr? where)
    {
        _tracked = new HashSet<FromSource>(SourcesOf(items).Where(IsBaseTable), ReferenceEqualityComparer.Instance);
        try
        {
            var (scope, rows) = Source(items.First, items.Joins);
            if (where is not null)
            {
                rows = rows.Where(row => Evaluator.Predicate(where, new EvalContext(scope, row, _parameters, this)) == true).ToList();
            }

            return (scope, rows);
        }
        finally
        {
            _tracked = null;
        }
    }

    /// <summary>Runs a joined write, with the statement triggers of its table around it.</summary>
    private QueryResult Triggered(IReadOnlyList<WrittenSource> targets, string @event, Func<QueryResult> write)
    {
        var captured = targets.Select(t => t.Table.Def.Name).Distinct(StringComparer.OrdinalIgnoreCase).Where(NeedsCapture).ToList();
        return captured.Count == 0 ? write()
            : targets.Count == 1 ? WithStatementTriggers(captured[0], [@event], write)
            : throw Unsupported($"A write of several tables cannot run the statement triggers of {captured[0]}.");
    }

    private QueryResult UpdateJoined(UpdateStmt s)
    {
        var items = s.From!;
        var mysql = s.Joined;
        if (s.RowLimit is not null || (mysql && s.Returning is not null))
        {
            throw Unsupported("An UPDATE over joined tables takes no ORDER BY, LIMIT or RETURNING.");
        }

        // Each assignment belongs to one table: the named one, or the only one that has the column.
        var sources = SourcesOf(items).ToList();
        var single = mysql ? null : SourceNamed(items, s.Alias ?? s.Table);
        var assignments = new Dictionary<FromSource, List<(int Column, Expr Value)>>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < s.Sets.Count; i++)
        {
            var (column, value) = s.Sets[i];
            var qualifier = s.SetQualifiers?[i];
            var source = single;
            if (qualifier is not null)
            {
                var named = SourceNamed(items, qualifier)
                    ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No table {qualifier} in this UPDATE.");
                if (single is not null && !ReferenceEquals(single, named))
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"A SET column must belong to the updated table {s.Table}.");
                }

                source = named;
            }

            if (source is null)
            {
                var owners = sources.Where(x => IsBaseTable(x) && _catalog.Get(x.Table!).Def.ColumnIndex(column) >= 0).ToList();
                source = owners.Count == 1
                    ? owners[0]
                    : throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.NotFound,
                        owners.Count == 0 ? $"No such column: {column}." : $"Column reference '{column}' is ambiguous.");
            }

            if (!assignments.TryGetValue(source, out var list))
            {
                assignments[source] = list = [];
            }

            list.Add((IsBaseTable(source) ? WritableColumnIndex(_catalog.Get(source.Table!).Def, column) : 0, value));
        }

        var targets = sources.Where(assignments.ContainsKey).Select(x => Written(x, "UPDATE")).ToList();
        return Triggered(targets, "UPDATE", () =>
        {
            var (scope, rows) = JoinedRows(items, s.Where);

            // The new values of every row, all computed before any row is written. A target row is updated once.
            var pending = new Dictionary<(TableData Table, long RowId), Dictionary<int, object?>>();
            var order = new List<(TableData Table, long RowId)>();
            foreach (var target in targets)
            {
                var id = scope.Resolve(target.Source.Alias, TrackedColumn);
                var visible = Visible(target.Table, target.Table.Rows.Keys, "UPDATE").ToHashSet();
                var done = new HashSet<long>();
                foreach (var row in rows)
                {
                    if (row[id] is not long rowId || !visible.Contains(rowId) || !done.Add(rowId))
                    {
                        continue;
                    }

                    var context = new EvalContext(scope, row, _parameters, this);
                    var key = (target.Table, rowId);
                    if (!pending.TryGetValue(key, out var values))
                    {
                        pending[key] = values = [];
                        order.Add(key);
                    }

                    foreach (var (column, value) in assignments[target.Source])
                    {
                        var definition = target.Table.Def.Columns[column];
                        values[column] = SqlValue.Coerce(Evaluator.Eval(value, context), definition.Affinity, definition.Name, definition.MaxLength);
                    }
                }
            }

            var changes = new List<(object?[]? Old, object?[]? New, string Action)>();
            foreach (var key in order)
            {
                var (table, rowId) = key;
                if (!table.Rows.TryGetValue(rowId, out var old))
                {
                    continue;
                }

                var updated = (object?[])old.Clone();
                foreach (var (column, value) in pending[key])
                {
                    updated[column] = value;
                }

                CheckRow(table.Def, updated);
                CheckReferencedKeyChange(table.Def, old, updated);
                table.AssignSequence(updated);
                if (WriteUpdate(table, rowId, updated))
                {
                    changes.Add((old, updated, "UPDATE"));
                    _writtenRows.Add((table.Def, updated));
                }
            }

            return Returning(s.Returning, targets[0].Table.Def, changes, changes.Count);
        });
    }

    private QueryResult DeleteJoined(DeleteStmt s)
    {
        var items = s.Using!;
        var names = s.Targets ?? [s.Alias ?? s.Table];
        var sources = names.Select(name => SourceNamed(items, name)).ToList();
        if (sources.Count == 1 && sources[0] is null)
        {
            // MySQL's DELETE FROM t USING u, where t is not among the joined tables.
            return Run(s with { Targets = null });
        }

        if (s.RowLimit is not null || (s.Targets is not null && s.Returning is not null))
        {
            throw Unsupported("A DELETE over joined tables takes no ORDER BY, LIMIT or RETURNING.");
        }

        var targets = sources.Select((source, i) => Written(
            source ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No table {names[i]} in this DELETE."),
            "DELETE")).ToList();
        return Triggered(targets, "DELETE", () =>
        {
            var (scope, rows) = JoinedRows(items, s.Where);
            var doomed = targets.SelectMany(target =>
            {
                var id = scope.Resolve(target.Source.Alias, TrackedColumn);
                var visible = Visible(target.Table, target.Table.Rows.Keys, "DELETE").ToHashSet();
                return rows.Select(row => row[id]).OfType<long>().Where(visible.Contains).Distinct().Select(rowId => (target.Table, RowId: rowId)).ToList();
            }).Distinct().ToList();

            var changes = new List<(object?[]? Old, object?[]? New, string Action)>();
            foreach (var (table, rowId) in doomed)
            {
                if (table.Rows.TryGetValue(rowId, out var old) && DeleteRow(table.Def.Name, rowId))
                {
                    changes.Add((old, null, "DELETE"));
                }
            }

            return Returning(s.Returning, targets[0].Table.Def, changes, changes.Count);
        });
    }

    // ---- INSTEAD OF triggers on tables ----

    /// <summary>The tables whose INSTEAD OF trigger is running: its own writes to them are ordinary writes.</summary>
    private IReadOnlySet<string>? _suppressedInstead;

    /// <summary>True when an INSTEAD OF trigger of a table replaces this write. A null event asks about any event.</summary>
    private bool InsteadOfTable(string table, string? @event) =>
        _catalog.FindObject("view:" + table) is null
        && _suppressedInstead?.Contains(table) != true
        && TriggersOn(table).Any(t => t.Instead && (@event is null || t.Events.Contains(@event)));

    private void RequireInsteadOfTable(TriggerDef trigger)
    {
        if (!Dialect.IsSqlServerFamily(trigger.Compatibility))
        {
            throw Unsupported("INSTEAD OF triggers are supported on views only.");
        }

        var def = _catalog.Get(trigger.Table).Def;
        var cascades = def.ForeignKeys.Any(fk =>
            (trigger.Events.Contains("DELETE") && fk.OnDelete is not (ReferentialAction.NoAction or ReferentialAction.Restrict))
            || (trigger.Events.Contains("UPDATE") && fk.OnUpdate is not (ReferentialAction.NoAction or ReferentialAction.Restrict)));
        if (cascades)
        {
            throw Unsupported($"{def.Name} has a cascading foreign key, so it cannot have an INSTEAD OF DELETE or UPDATE trigger.");
        }
    }

    private QueryResult FireInsteadOfTable(TableDef def, string @event, List<(object?[]? Old, object?[]? New)> changes)
    {
        var suppressed = _suppressedInstead;
        _suppressedInstead = new HashSet<string>(suppressed ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase) { def.Name };
        try
        {
            FireInstead(def, @event, changes);
        }
        finally
        {
            _suppressedInstead = suppressed;
        }

        return QueryResult.Empty(changes.Count);
    }

    private TableData InsteadTarget(string name, string privilege, bool plain)
    {
        if (!plain)
        {
            throw Unsupported($"{name} has an INSTEAD OF trigger, which does not support this form of {privilege}.");
        }

        var table = _catalog.Get(name);
        Demand(table.Def.Name, privilege);
        return table;
    }

    /// <summary>The inserted rows as SQL Server shows them to the trigger: defaults applied, and 0 for an identity value.</summary>
    private QueryResult InsertInsteadOfTable(InsertStmt s)
    {
        var table = InsteadTarget(s.Table, "INSERT", s is { Returning: null, Upsert: null, ViewChecks: null });
        var def = table.Def;
        var defaultValues = s.Columns.Count == 0 && s.Rows.Count == 1 && s.Rows[0].Count == 0;
        var targets = defaultValues ? []
            : s.Columns.Count == 0 ? Enumerable.Range(0, def.Columns.Count).ToArray()
            : s.Columns.Select(c => WritableColumnIndex(def, c)).ToArray();
        IEnumerable<IReadOnlyList<Expr>> source = s.Query is null
            ? s.Rows
            : RunQuery(s.Query, outer: null).Rows.Select(row => (IReadOnlyList<Expr>)row.Select(v => (Expr)new Literal(v)).ToList()).ToList();
        var constant = new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this);
        var changes = new List<(object?[]? Old, object?[]? New)>();
        foreach (var values in source)
        {
            if (values.Count != targets.Length)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{values.Count} values for {targets.Length} columns in table {def.Name}.");
            }

            var row = NewRow(def, targets, values, constant);
            for (var i = 0; i < def.Columns.Count; i++)
            {
                if (def.Columns[i].Autoincrement && row[i] is null)
                {
                    row[i] = 0L;
                }
            }

            changes.Add((null, row));
        }

        return FireInsteadOfTable(def, "INSERT", changes);
    }

    private QueryResult UpdateInsteadOfTable(UpdateStmt s)
    {
        var table = InsteadTarget(s.Table, "UPDATE", s is { Returning: null, From: null, RowLimit: null, ViewChecks: null });
        var def = table.Def;
        var scope = RowEvaluator.RowIdScope(def, s.Alias);
        var columns = s.Sets.Select(set => WritableColumnIndex(def, set.Column)).ToArray();
        var changes = new List<(object?[]? Old, object?[]? New)>();
        foreach (var rowId in MatchingRowIds(table, s.Where, s.Alias, "UPDATE"))
        {
            var old = table.Rows[rowId];
            var context = new EvalContext(scope, RowEvaluator.WithRowId(def, old, rowId), _parameters, this);
            var row = (object?[])old.Clone();
            for (var i = 0; i < columns.Length; i++)
            {
                var column = def.Columns[columns[i]];
                row[columns[i]] = SqlValue.Coerce(Evaluator.Eval(s.Sets[i].Value, context), column.Affinity, column.Name, column.MaxLength);
            }

            changes.Add((old, row));
        }

        return FireInsteadOfTable(def, "UPDATE", changes);
    }

    private QueryResult DeleteInsteadOfTable(DeleteStmt s)
    {
        var table = InsteadTarget(s.Table, "DELETE", s is { Returning: null, Using: null, RowLimit: null });
        var changes = MatchingRowIds(table, s.Where, s.Alias, "DELETE")
            .Select(id => ((object?[]?)table.Rows[id], (object?[]?)null))
            .ToList();
        return FireInsteadOfTable(table.Def, "DELETE", changes);
    }

    // ---- WITH CHECK OPTION ----

    /// <summary>The conditions the rows written by the current statement must meet, and the table they are written to.</summary>
    private (string Table, IReadOnlyList<Expr> Conditions)? _viewChecks;

    private readonly struct CheckScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private CheckScope Checking(TableDef def, IReadOnlyList<Expr>? conditions)
    {
        var previous = _viewChecks;
        _viewChecks = conditions is null ? previous : (def.Name, conditions);
        return new CheckScope(() => _viewChecks = previous);
    }

    private void CheckViewOption(TableDef def, object?[] row)
    {
        if (_viewChecks is not { } checks || !checks.Table.Equals(def.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var context = new EvalContext(RowEvaluator.ScopeOf(def), row, _parameters, this);
        if (checks.Conditions.Any(condition => Evaluator.Predicate(condition, context) != true))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.CheckViolation, $"The new row of {def.Name} violates the check option of a view.");
        }
    }

    /// <summary>
    /// Moves the check conditions one view down: the columns of those gathered above are renamed to the view's table, and
    /// this view's WHERE joins them when it, or a view above with CASCADED, asks for the check.
    /// </summary>
    private static (IReadOnlyList<Expr>? Checks, bool Cascade) ViewChecksThrough(
        IReadOnlyList<Expr>? above, bool cascade, ViewDef view, SelectStmt query, List<(string View, string Base)> columns)
    {
        var checks = above?.Select(e => Expressions.Rewrite(e, c => new ColumnRef(null, BaseColumn(columns, view, c.Column)))).ToList() ?? [];
        if ((cascade || view.CheckOption is not null) && query.Where is not null)
        {
            checks.Add(Expressions.Rewrite(query.Where, c => new ColumnRef(null, c.Column)));
        }

        return (checks.Count == 0 ? null : checks, cascade || view.CheckOption == "CASCADED");
    }

    // ---- ON CONFLICT ON CONSTRAINT ----

    /// <summary>
    /// The columns of a primary key or unique constraint by name. A primary key keeps no name, so it answers to the names
    /// PostgreSQL and EF Core give it: table_pkey and PK_table.
    /// </summary>
    private static IReadOnlyList<string> ConstraintColumns(TableData table, string name)
    {
        bool Named(string other) => other.Equals(name, StringComparison.OrdinalIgnoreCase);
        var def = table.Def;
        var bare = def.Name[(def.Name.LastIndexOf('.') + 1)..];
        var index = def.Indexes.FirstOrDefault(i => i.Unique && i.FilterSql is null && Named(i.Name))
            ?? def.Indexes.FirstOrDefault(i => i.Unique && i.FilterSql is null && Named($"{bare}_{string.Join("_", i.Columns)}_key"));
        return index?.Columns
            ?? (def.PrimaryKey is { } key && (Named(bare + "_pkey") || Named("PK_" + bare)) ? key : null)
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No unique or primary key constraint named {name} on table {def.Name}.");
    }
}
