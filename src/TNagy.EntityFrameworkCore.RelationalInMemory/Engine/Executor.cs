using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// Runs one statement against a catalog. Writes go to a catalog that the caller owns, so a failing statement
/// leaves the caller's catalog as it was.
/// </summary>
internal sealed class Executor : ISubqueryRunner
{
    private readonly Catalog _catalog;
    private readonly IReadOnlyDictionary<string, object?> _parameters;
    private readonly bool _foreignKeys;

    // Foreign keys are checked when the statement ends, as SQLite does for immediate constraints, so a row may
    // reference a row that the same statement writes, and a NO ACTION key may be deleted together with its dependents.
    private readonly List<(TableDef Def, object?[] Row)> _writtenRows = [];
    private readonly List<(string Child, ForeignKeyDef Fk, object?[] Key)> _pendingNoAction = [];

    public Executor(Catalog catalog, IReadOnlyDictionary<string, object?> parameters, bool foreignKeys)
    {
        _catalog = catalog;
        _parameters = parameters;
        _foreignKeys = foreignKeys;
    }

    private sealed record Projection(Expr Expr, string Name, string? Alias);

    public QueryResult Run(Statement statement) => statement switch
    {
        SelectStmt select => Select(select, outer: null),
        InsertStmt insert => Statement(() => Insert(insert)),
        UpdateStmt update => Statement(() => Update(update)),
        DeleteStmt delete => Statement(() => Delete(delete)),
        CreateTableStmt create => CreateTable(create),
        CreateIndexStmt index => CreateIndex(index),
        DropTableStmt drop => DropTable(drop),
        DropIndexStmt dropIndex => DropIndex(dropIndex),
        PragmaStmt pragma => Pragma(pragma),
        _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Statement not supported here."),
    };

    QueryResult ISubqueryRunner.RunSubquery(SelectStmt select, EvalContext outer) => Select(select, outer);

    /// <summary>Runs a write and then checks its foreign keys against the state the whole statement leaves.</summary>
    private QueryResult Statement(Func<QueryResult> write)
    {
        var result = write();
        if (_foreignKeys)
        {
            foreach (var (def, row) in _writtenRows)
            {
                CheckForeignKeys(def, row);
            }

            foreach (var (child, fk, key) in _pendingNoAction)
            {
                if (DependentRowIds(child, fk, key).Count > 0)
                {
                    throw ForeignKeyViolation(child, fk.Columns, "the row it references is still in use");
                }
            }
        }

        return result;
    }

    // ---- SELECT ----

    private QueryResult Select(SelectStmt s, EvalContext? outer)
    {
        var (scope, rows) = Source(s);
        var items = ExpandItems(s.Items, scope);
        var baseContext = new EvalContext(scope, EvalContext.NoRow, _parameters, this, outer);

        if (s.Where is not null)
        {
            rows = rows.Where(row => Evaluator.Predicate(s.Where, baseContext.WithRow(row)) == true).ToList();
        }

        var aggregate = s.GroupBy.Count > 0
            || s.Having is not null
            || items.Any(i => Evaluator.ContainsAggregate(i.Expr))
            || s.OrderBy.Any(o => Evaluator.ContainsAggregate(o.Expr));

        var outputs = new List<(object?[] Values, object?[] Keys)>();
        if (aggregate)
        {
            foreach (var group in Groups(s, rows, baseContext))
            {
                var representative = group.Count > 0 ? group[0] : new object?[scope.Columns.Count];
                var groupContext = new EvalContext(scope, representative, _parameters, this, outer, group);
                if (s.Having is not null && Evaluator.Predicate(s.Having, groupContext) != true)
                {
                    continue;
                }

                var values = Project(items, groupContext);
                outputs.Add((values, OrderKeys(s.OrderBy, items, values, groupContext)));
            }
        }
        else
        {
            foreach (var row in rows)
            {
                var context = baseContext.WithRow(row);
                var values = Project(items, context);
                outputs.Add((values, OrderKeys(s.OrderBy, items, values, context)));
            }
        }

        if (s.Distinct)
        {
            var seen = new HashSet<object?[]>(KeyComparer.Instance);
            outputs = outputs.Where(o => seen.Add(o.Values)).ToList();
        }

        if (s.OrderBy.Count > 0)
        {
            var descending = s.OrderBy.Select(o => o.Descending).ToArray();
            var ignoreCase = s.OrderBy.Select(o => Evaluator.CollationOf(o.Expr, baseContext)).ToArray();
            var indexed = outputs.Select((o, i) => (o, i)).ToList();
            indexed.Sort((x, y) =>
            {
                for (var k = 0; k < descending.Length; k++)
                {
                    var c = CompareNullsFirst(x.o.Keys[k], y.o.Keys[k], ignoreCase[k]);
                    if (c != 0)
                    {
                        return descending[k] ? -c : c;
                    }
                }

                return x.i.CompareTo(y.i);
            });
            outputs = indexed.Select(x => x.o).ToList();
        }

        var offset = s.Offset is null ? 0 : (int)ToLimit(s.Offset, outer);
        var limit = s.Limit is null ? long.MaxValue : ToLimit(s.Limit, outer);
        var result = outputs.Skip(offset).Take((int)Math.Min(limit, int.MaxValue)).Select(o => o.Values).ToList();

        return new QueryResult(items.Select(i => i.Name).ToArray(), result, 0);
    }

    private long ToLimit(Expr expr, EvalContext? outer)
    {
        var value = Evaluator.Eval(expr, new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this, outer));
        return value is null ? long.MaxValue : (long)SqlValue.ToDouble(Evaluator.ToNumber(value));
    }

    private static int CompareNullsFirst(object? a, object? b, bool? ignoreCase = null)
    {
        if (a is null || b is null)
        {
            if (a is null && b is null)
            {
                return 0;
            }

            // Where the dialect sorts NULL last, NULL is greater than every value.
            var nullIsLowest = Dialect.NullsSortFirst(DialectScope.Current);
            return (a is null) == nullIsLowest ? -1 : 1;
        }

        return SqlValue.Compare(a, b, ignoreCase);
    }

    private IEnumerable<List<object?[]>> Groups(SelectStmt s, List<object?[]> rows, EvalContext baseContext)
    {
        if (s.GroupBy.Count == 0)
        {
            // Without GROUP BY, an aggregate query yields one group, even when there are no rows.
            return [rows];
        }

        var groups = new Dictionary<object?[], List<object?[]>>(KeyComparer.Instance);
        var order = new List<List<object?[]>>();
        foreach (var row in rows)
        {
            var context = baseContext.WithRow(row);
            var key = s.GroupBy.Select(g => Evaluator.Eval(g, context)).ToArray();
            if (!groups.TryGetValue(key, out var group))
            {
                group = [];
                groups[key] = group;
                order.Add(group);
            }

            group.Add(row);
        }

        return order;
    }

    private List<Projection> ExpandItems(IReadOnlyList<SelectItem> items, Scope scope)
    {
        var result = new List<Projection>();
        foreach (var item in items)
        {
            if (item.Star)
            {
                foreach (var column in scope.Columns)
                {
                    if (item.StarTable is null || string.Equals(column.Table, item.StarTable, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(new Projection(new ColumnRef(column.Table, column.Column), column.Column, null));
                    }
                }

                continue;
            }

            var expr = item.Expr!;
            result.Add(new Projection(expr, item.Alias ?? NameOf(expr), item.Alias));
        }

        return result;
    }

    private static string NameOf(Expr expr) => expr switch
    {
        ColumnRef column => column.Column,
        Call call => call.Name,
        _ => "expr",
    };

    private static object?[] Project(List<Projection> items, EvalContext context)
    {
        var values = new object?[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            values[i] = Evaluator.Eval(items[i].Expr, context);
        }

        return values;
    }

    /// <summary>ORDER BY keys. A bare name that matches a select alias sorts by that output column.</summary>
    private object?[] OrderKeys(IReadOnlyList<OrderItem> order, List<Projection> items, object?[] values, EvalContext context)
    {
        var keys = new object?[order.Count];
        for (var k = 0; k < order.Count; k++)
        {
            var expr = order[k].Expr;
            var alias = expr is ColumnRef { Table: null } column
                ? items.FindIndex(i => string.Equals(i.Alias, column.Column, StringComparison.OrdinalIgnoreCase))
                : -1;
            keys[k] = alias >= 0 ? values[alias] : Evaluator.Eval(expr, context);
        }

        return keys;
    }

    private (Scope Scope, List<object?[]> Rows) Source(SelectStmt s)
    {
        if (s.From is null)
        {
            return (new Scope([]), [EvalContext.NoRow]);
        }

        var (scope, rows) = Load(s.From);
        foreach (var join in s.Joins)
        {
            var (rightScope, rightRows) = Load(join.Source);
            var combined = new Scope(scope.Columns.Concat(rightScope.Columns).ToList());
            var result = new List<object?[]>();
            foreach (var left in rows)
            {
                var matched = false;
                foreach (var right in rightRows)
                {
                    var row = Concat(left, right);
                    if (join.On is null || Evaluator.Predicate(join.On, new EvalContext(combined, row, _parameters, this)) == true)
                    {
                        result.Add(row);
                        matched = true;
                    }
                }

                if (!matched && join.Kind == "LEFT")
                {
                    result.Add(Concat(left, new object?[rightScope.Columns.Count]));
                }
            }

            scope = combined;
            rows = result;
        }

        return (scope, rows);
    }

    private (Scope Scope, List<object?[]> Rows) Load(FromSource source)
    {
        if (source.Subquery is not null)
        {
            var derived = Select(source.Subquery, outer: null);
            var columns = derived.Columns.Select(c => new ScopeColumn(source.Alias, c)).ToList();
            return (new Scope(columns), derived.Rows);
        }

        var table = _catalog.Get(source.Table!);
        var scope = new Scope(table.Def.Columns.Select(c => new ScopeColumn(source.Alias, c.Name, c.Collation)).ToList());
        var rows = table.Rows.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
        return (scope, rows);
    }

    private static object?[] Concat(object?[] left, object?[] right)
    {
        var row = new object?[left.Length + right.Length];
        left.CopyTo(row, 0);
        right.CopyTo(row, left.Length);
        return row;
    }

    // ---- INSERT / UPDATE / DELETE ----

    private QueryResult Insert(InsertStmt s)
    {
        var table = _catalog.GetForWrite(s.Table);
        var def = table.Def;
        // DEFAULT VALUES is an insert with no columns and one empty row: every column takes its default (NULL, or the next id).
        var defaultValues = s.Columns.Count == 0 && s.Rows.Count == 1 && s.Rows[0].Count == 0;
        var targets = defaultValues
            ? Array.Empty<int>()
            : s.Columns.Count == 0
            ? Enumerable.Range(0, def.Columns.Count).ToArray()
            : s.Columns.Select(c => ColumnIndex(def, c)).ToArray();
        var listedColumns = new HashSet<int>(targets);

        var constant = new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this);
        var inserted = new List<object?[]>();
        foreach (var values in s.Rows)
        {
            if (values.Count != targets.Length)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.InvalidValue,
                    $"{values.Count} values for {targets.Length} columns in table {def.Name}.");
            }

            var row = new object?[def.Columns.Count];
            // A column the statement does not list takes its database default, if it has one; otherwise it is NULL.
            for (var i = 0; i < def.Columns.Count; i++)
            {
                if (!listedColumns.Contains(i) && def.Columns[i].Default is { } defaultExpr)
                {
                    row[i] = SqlValue.Coerce(Evaluator.Eval(defaultExpr, constant), def.Columns[i].Affinity, def.Columns[i].Name, def.Columns[i].MaxLength);
                }
            }

            for (var i = 0; i < targets.Length; i++)
            {
                var column = def.Columns[targets[i]];
                row[targets[i]] = SqlValue.Coerce(Evaluator.Eval(values[i], constant), column.Affinity, column.Name, column.MaxLength);
            }

            table.AssignSequence(row);
            CheckRow(def, row);
            table.Insert(row);
            inserted.Add(row);
            _writtenRows.Add((def, row));
        }

        return Returning(s.Returning, def, inserted, inserted.Count);
    }

    private QueryResult Update(UpdateStmt s)
    {
        var table = _catalog.GetForWrite(s.Table);
        var def = table.Def;
        var scope = RowEvaluator.ScopeOf(def, s.Alias);
        var setColumns = s.Sets.Select(set => ColumnIndex(def, set.Column)).ToArray();

        var updated = new List<object?[]>();
        foreach (var rowId in MatchingRowIds(table, s.Where, s.Alias))
        {
            var old = table.Rows[rowId];
            var context = new EvalContext(scope, old, _parameters, this);
            var row = (object?[])old.Clone();
            for (var k = 0; k < s.Sets.Count; k++)
            {
                var column = def.Columns[setColumns[k]];
                var value = Evaluator.Eval(s.Sets[k].Value, context);
                row[setColumns[k]] = SqlValue.Coerce(value, column.Affinity, column.Name, column.MaxLength);
            }

            CheckRow(def, row);
            CheckReferencedKeyChange(def, old, row);
            table.AssignSequence(row);
            table.Update(rowId, row);
            updated.Add(row);
            _writtenRows.Add((def, row));
        }

        return Returning(s.Returning, def, updated, updated.Count);
    }

    private QueryResult Delete(DeleteStmt s)
    {
        var table = _catalog.GetForWrite(s.Table);
        var def = table.Def;
        var removed = new List<object?[]>();
        long affected = 0;
        foreach (var rowId in MatchingRowIds(table, s.Where, s.Alias))
        {
            if (!table.Rows.TryGetValue(rowId, out var old))
            {
                // An earlier cascade in this statement already removed the row.
                continue;
            }

            removed.Add(old);
            affected++;
            DeleteRow(def.Name, rowId);
        }

        return Returning(s.Returning, def, removed, affected);
    }

    private List<long> MatchingRowIds(TableData table, Expr? where, string? alias)
    {
        var scope = RowEvaluator.ScopeOf(table.Def, alias);
        return table.Rows
            .OrderBy(kv => kv.Key)
            .Where(kv => where is null || Evaluator.Predicate(where, new EvalContext(scope, kv.Value, _parameters, this)) == true)
            .Select(kv => kv.Key)
            .ToList();
    }

    /// <summary>Deletes a row, applying the delete action of every foreign key that refers to it.</summary>
    private void DeleteRow(string tableName, long rowId)
    {
        var table = _catalog.GetForWrite(tableName);
        var row = table.Rows[rowId];

        if (_foreignKeys)
        {
            foreach (var child in _catalog.Tables.Select(t => t.Def.Name).ToList())
            {
                foreach (var fk in _catalog.Get(child).Def.ForeignKeys)
                {
                    if (!string.Equals(fk.PrincipalTable, tableName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var key = fk.PrincipalColumns.Select(c => row[ColumnIndex(table.Def, c)]).ToArray();
                    if (key.Any(k => k is null))
                    {
                        continue;
                    }

                    var dependents = DependentRowIds(child, fk, key);
                    if (dependents.Count == 0)
                    {
                        continue;
                    }

                    switch (fk.OnDelete)
                    {
                        case ReferentialAction.Cascade:
                            foreach (var dependent in dependents)
                            {
                                if (_catalog.Get(child).Rows.ContainsKey(dependent))
                                {
                                    DeleteRow(child, dependent);
                                }
                            }

                            break;

                        case ReferentialAction.SetNull:
                            SetDependentsNull(child, fk, dependents);
                            break;

                        case ReferentialAction.NoAction:
                            // Checked at the end of the statement: a dependent the statement also deletes is no violation.
                            _pendingNoAction.Add((child, fk, key));
                            break;

                        default:
                            throw ForeignKeyViolation(child, fk.Columns, "the row it references is still in use");
                    }
                }
            }
        }

        // A cascade through a self-referencing key can remove this row too.
        if (table.Rows.ContainsKey(rowId))
        {
            table.Delete(rowId);
        }
    }

    private List<long> DependentRowIds(string child, ForeignKeyDef fk, object?[] key)
    {
        var childTable = _catalog.Get(child);
        var columns = fk.Columns.Select(c => ColumnIndex(childTable.Def, c)).ToArray();
        return childTable.Rows
            .OrderBy(kv => kv.Key)
            .Where(kv => columns.Select((c, i) => SqlValue.KeyEquals(kv.Value[c], key[i])).All(match => match))
            .Select(kv => kv.Key)
            .ToList();
    }

    private void SetDependentsNull(string child, ForeignKeyDef fk, List<long> dependents)
    {
        var childTable = _catalog.GetForWrite(child);
        var columns = fk.Columns.Select(c => ColumnIndex(childTable.Def, c)).ToArray();
        foreach (var dependent in dependents)
        {
            var row = (object?[])childTable.Rows[dependent].Clone();
            foreach (var column in columns)
            {
                row[column] = null;
            }

            CheckRow(childTable.Def, row);
            childTable.Update(dependent, row);
        }
    }

    /// <summary>Checks that the foreign keys of a written row have a principal row in the state the statement leaves.</summary>
    private void CheckForeignKeys(TableDef def, object?[] row)
    {
        foreach (var fk in def.ForeignKeys)
        {
            var key = fk.Columns.Select(c => row[ColumnIndex(def, c)]).ToArray();
            if (key.Any(k => k is null))
            {
                // A foreign key with a NULL part is not checked.
                continue;
            }

            if (!HasPrincipal(fk, key))
            {
                throw ForeignKeyViolation(def.Name, fk.Columns, $"no row in {fk.PrincipalTable} matches the key");
            }
        }
    }

    /// <summary>When a referenced key changes, rows that still refer to the old key block the change.</summary>
    private void CheckReferencedKeyChange(TableDef def, object?[] old, object?[] row)
    {
        if (!_foreignKeys)
        {
            return;
        }

        foreach (var child in _catalog.Tables.Select(t => t.Def.Name).ToList())
        {
            foreach (var fk in _catalog.Get(child).Def.ForeignKeys)
            {
                if (!string.Equals(fk.PrincipalTable, def.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var oldKey = fk.PrincipalColumns.Select(c => old[ColumnIndex(def, c)]).ToArray();
                var newKey = fk.PrincipalColumns.Select(c => row[ColumnIndex(def, c)]).ToArray();
                if (oldKey.Zip(newKey).All(pair => SqlValue.KeyEquals(pair.First, pair.Second)))
                {
                    continue;
                }

                if (oldKey.Any(k => k is null) || DependentRowIds(child, fk, oldKey).Count == 0)
                {
                    continue;
                }

                if (fk.OnDelete == ReferentialAction.NoAction)
                {
                    // The key may be restored by another row of this statement; checked at the end of the statement.
                    _pendingNoAction.Add((child, fk, oldKey));
                    continue;
                }

                throw ForeignKeyViolation(child, fk.Columns, "the referenced key is still in use");
            }
        }
    }

    /// <summary>Checks NOT NULL, CHECK and the foreign keys of one row before it is written.</summary>
    private void CheckRow(TableDef def, object?[] row)
    {
        for (var i = 0; i < def.Columns.Count; i++)
        {
            if (def.Columns[i].NotNull && row[i] is null)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotNullViolation,
                    $"NOT NULL constraint failed: {def.Name}.{def.Columns[i].Name}.");
            }
        }

        var context = new EvalContext(RowEvaluator.ScopeOf(def), row, _parameters, null);
        foreach (var check in def.Checks)
        {
            if (check.Expression is not null && Evaluator.Predicate(check.Expression, context) == false)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.CheckViolation,
                    $"CHECK constraint failed: {check.Name} ({check.Sql}) on table {def.Name}.");
            }
        }
    }

    private bool HasPrincipal(ForeignKeyDef fk, object?[] key)
    {
        var principal = _catalog.Get(fk.PrincipalTable);
        var columns = fk.PrincipalColumns.Select(c => ColumnIndex(principal.Def, c)).ToArray();
        return principal.Rows.Values.Any(row => columns.Select((c, i) => SqlValue.KeyEquals(row[c], key[i])).All(match => match));
    }

    private static RelationalInMemoryException ForeignKeyViolation(string table, string[] columns, string reason) =>
        new(
            RelationalInMemoryErrorCode.ForeignKeyViolation,
            $"FOREIGN KEY constraint failed on {table}({string.Join(", ", columns)}): {reason}.");

    private QueryResult Returning(IReadOnlyList<SelectItem>? items, TableDef def, List<object?[]> rows, long affected)
    {
        if (items is null)
        {
            return QueryResult.Empty(affected);
        }

        var scope = RowEvaluator.ScopeOf(def);
        var projections = ExpandItems(items, scope);
        var context = new EvalContext(scope, EvalContext.NoRow, _parameters, this);
        var projected = rows.Select(row => Project(projections, context.WithRow(row))).ToList();
        return new QueryResult(projections.Select(p => p.Name).ToArray(), projected, affected);
    }

    private static int ColumnIndex(TableDef def, string column)
    {
        var index = def.ColumnIndex(column);
        return index >= 0
            ? index
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such column: {def.Name}.{column}.");
    }

    // ---- DDL and PRAGMA ----

    private QueryResult CreateTable(CreateTableStmt s)
    {
        if (_catalog.Contains(s.Definition.Name))
        {
            if (s.IfNotExists)
            {
                return QueryResult.Empty();
            }

            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                $"Table {s.Definition.Name} already exists.");
        }

        var definition = Validate(s.Definition);
        _catalog.Add(new TableData(definition));
        return QueryResult.Empty();
    }

    private QueryResult CreateIndex(CreateIndexStmt s)
    {
        var current = _catalog.Get(s.Table);
        if (IndexNameTaken(s.Definition.Name))
        {
            if (s.IfNotExists)
            {
                return QueryResult.Empty();
            }

            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                $"Index {s.Definition.Name} already exists.");
        }

        foreach (var column in s.Definition.Columns)
        {
            ColumnIndex(current.Def, column);
        }

        var def = current.Def;
        var definition = new TableDef(
            def.Name,
            def.Columns,
            def.PrimaryKey,
            def.ForeignKeys,
            def.Checks,
            def.Indexes.Append(s.Definition).ToList());

        _catalog.Replace(current.WithDefinition(definition));
        return QueryResult.Empty();
    }

    private QueryResult DropTable(DropTableStmt s)
    {
        if (!_catalog.Contains(s.Table))
        {
            if (s.IfExists)
            {
                return QueryResult.Empty();
            }

            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such table: {s.Table}.");
        }

        // With enforcement on, a table whose rows are still referenced cannot go. Cascades are not run for a drop.
        if (_foreignKeys)
        {
            var referencing = _catalog.Tables.FirstOrDefault(t =>
                !string.Equals(t.Def.Name, s.Table, StringComparison.OrdinalIgnoreCase)
                && t.Rows.Count > 0
                && t.Def.ForeignKeys.Any(fk => string.Equals(fk.PrincipalTable, s.Table, StringComparison.OrdinalIgnoreCase)));
            if (referencing is not null)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.ForeignKeyViolation,
                    $"Cannot drop {s.Table}: rows in {referencing.Def.Name} still reference it.");
            }
        }

        _catalog.Remove(s.Table);
        return QueryResult.Empty();
    }

    private QueryResult DropIndex(DropIndexStmt s)
    {
        var owner = _catalog.Tables
            .Select(t => (Table: t, Index: t.Def.Indexes.FirstOrDefault(i => string.Equals(i.Name, s.Name, StringComparison.OrdinalIgnoreCase))))
            .FirstOrDefault(pair => pair.Index is not null);
        if (owner.Index is null)
        {
            if (s.IfExists)
            {
                return QueryResult.Empty();
            }

            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such index: {s.Name}.");
        }

        var def = owner.Table.Def;
        var definition = new TableDef(
            def.Name,
            def.Columns,
            def.PrimaryKey,
            def.ForeignKeys,
            def.Checks,
            def.Indexes.Where(i => !ReferenceEquals(i, owner.Index)).ToList());

        _catalog.Replace(owner.Table.WithDefinition(definition));
        return QueryResult.Empty();
    }

    /// <summary>True when the name is already used by an index, or by a table, in this catalog.</summary>
    private bool IndexNameTaken(string name) =>
        _catalog.Contains(name)
        || _catalog.Tables.Any(t => t.Def.Indexes.Any(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Checks a new table's keys and indexes against its own columns, and its foreign keys against the principal tables
    /// that exist. A foreign key without a column list takes its principal's primary key. Returns the definition to store.
    /// </summary>
    private TableDef Validate(TableDef def)
    {
        if (def.PrimaryKey is not null)
        {
            RequireColumns(def, def.PrimaryKey);
        }

        var seenIndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var index in def.Indexes)
        {
            RequireColumns(def, index.Columns);
            if (!seenIndexNames.Add(index.Name) || IndexNameTaken(index.Name))
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotSupported,
                    $"Index {index.Name} already exists.");
            }
        }

        var foreignKeys = new List<ForeignKeyDef>();
        foreach (var fk in def.ForeignKeys)
        {
            RequireColumns(def, fk.Columns);
            var principal = string.Equals(fk.PrincipalTable, def.Name, StringComparison.OrdinalIgnoreCase)
                ? def
                : _catalog.Find(fk.PrincipalTable)?.Def;

            var principalColumns = fk.PrincipalColumns;
            if (principalColumns.Length == 0)
            {
                if (principal is null)
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.NotFound,
                        $"No such table: {fk.PrincipalTable}.");
                }

                principalColumns = principal.PrimaryKey
                    ?? throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.InvalidValue,
                        $"Table {fk.PrincipalTable} has no primary key to reference.");
            }

            if (principalColumns.Length != fk.Columns.Length)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.InvalidValue,
                    $"Foreign key on {def.Name} has {fk.Columns.Length} column(s) but references {principalColumns.Length}.");
            }

            if (principal is not null)
            {
                RequireColumns(principal, principalColumns);
            }

            foreignKeys.Add(fk with { PrincipalColumns = principalColumns });
        }

        return new TableDef(def.Name, def.Columns, def.PrimaryKey, foreignKeys, def.Checks, def.Indexes);
    }

    private static void RequireColumns(TableDef table, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (table.ColumnIndex(name) < 0)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotFound,
                    $"No such column: {table.Name}.{name}.");
            }
        }
    }

    /// <summary>The schema pragmas: table_info, index_list and foreign_key_list, with the column names those statements return.</summary>
    private QueryResult Introspect(string pragma, string tableName)
    {
        var table = _catalog.Get(tableName).Def;
        switch (pragma)
        {
            case "table_info":
            {
                var columns = new[] { "cid", "name", "type", "notnull", "dflt_value", "pk" };
                var primaryKey = table.PrimaryKey ?? [];
                var rows = table.Columns.Select((c, i) => new object?[]
                {
                    (long)i,
                    c.Name,
                    c.Affinity.ToString().ToUpperInvariant(),
                    c.NotNull ? 1L : 0L,
                    null,
                    Array.IndexOf(primaryKey, c.Name) is var position and >= 0 ? (long)position + 1 : 0L,
                }).ToList();
                return new QueryResult(columns, rows, 0);
            }

            case "index_list":
            {
                var columns = new[] { "seq", "name", "unique", "origin", "partial" };
                var rows = table.Indexes.Select((index, i) => new object?[]
                {
                    (long)i,
                    index.Name,
                    index.Unique ? 1L : 0L,
                    "c",
                    index.FilterSql is null ? 0L : 1L,
                }).ToList();
                return new QueryResult(columns, rows, 0);
            }

            default:
            {
                var columns = new[] { "id", "seq", "table", "from", "to", "on_update", "on_delete", "match" };
                var rows = new List<object?[]>();
                for (var id = 0; id < table.ForeignKeys.Count; id++)
                {
                    var fk = table.ForeignKeys[id];
                    for (var seq = 0; seq < fk.Columns.Length; seq++)
                    {
                        rows.Add(new object?[]
                        {
                            (long)id,
                            (long)seq,
                            fk.PrincipalTable,
                            fk.Columns[seq],
                            fk.PrincipalColumns[seq],
                            "NO ACTION",
                            ActionText(fk.OnDelete),
                            "NONE",
                        });
                    }
                }

                return new QueryResult(columns, rows, 0);
            }
        }
    }

    private static string ActionText(ReferentialAction action) => action switch
    {
        ReferentialAction.Cascade => "CASCADE",
        ReferentialAction.SetNull => "SET NULL",
        ReferentialAction.Restrict => "RESTRICT",
        _ => "NO ACTION",
    };

    private QueryResult Pragma(PragmaStmt pragma)
    {
        var name = pragma.Name.ToLowerInvariant();
        if (name is "table_info" or "index_list" or "foreign_key_list")
        {
            return Introspect(name, Convert.ToString(pragma.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
        }

        if (!string.Equals(pragma.Name, "foreign_key_check", StringComparison.OrdinalIgnoreCase))
        {
            return QueryResult.Empty();
        }

        var rows = new List<object?[]>();
        foreach (var table in _catalog.Tables.ToList())
        {
            var fkIndex = 0;
            foreach (var fk in table.Def.ForeignKeys)
            {
                var columns = fk.Columns.Select(c => ColumnIndex(table.Def, c)).ToArray();
                foreach (var (rowId, row) in table.Rows.OrderBy(kv => kv.Key))
                {
                    var key = columns.Select(c => row[c]).ToArray();
                    if (key.Any(k => k is null) || HasPrincipal(fk, key))
                    {
                        continue;
                    }

                    rows.Add([table.Def.Name, rowId, fk.PrincipalTable, (long)fkIndex]);
                }

                fkIndex++;
            }
        }

        return new QueryResult(["table", "rowid", "parent", "fkid"], rows, 0);
    }
}
