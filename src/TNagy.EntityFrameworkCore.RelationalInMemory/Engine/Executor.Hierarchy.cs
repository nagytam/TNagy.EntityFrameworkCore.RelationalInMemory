using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// PostgreSQL's table hierarchies. A partitioned table holds no rows: they are routed to its partitions. An inheritance
/// parent holds its own rows, and reading it also reads its children.
/// </summary>
internal sealed partial class Executor
{
    internal static readonly object MinBound = new();
    internal static readonly object MaxBound = new();

    /// <summary>Rows that an UPDATE of a partitioned table moves; they are inserted when every partition has been updated.</summary>
    private List<object?[]>? _moves;

    private static RelationalInMemoryException PartitionViolation(string message) => new(RelationalInMemoryErrorCode.CheckViolation, message);

    private IEnumerable<T> Defined<T>(string prefix)
        where T : ScriptedDef =>
        _catalog.ObjectKeys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => _catalog.FindObject(k))
            .OfType<T>()
            .OrderBy(d => d.Ordinal)
            .ToList();

    private ChildDef? ChildOf(string table) => _catalog.FindObject("child:" + table) as ChildDef;

    private PartitionedDef? Partitioned(string table) => _catalog.FindObject("partitioned:" + table) as PartitionedDef;

    private IEnumerable<ChildDef> ChildrenOf(string table) =>
        Defined<ChildDef>("child:").Where(c => c.Parents.Contains(table, StringComparer.OrdinalIgnoreCase));

    /// <summary>Every table below this one, each after its parent.</summary>
    private List<string> Descendants(string table)
    {
        var found = new List<string>();
        foreach (var child in ChildrenOf(table))
        {
            foreach (var name in Descendants(child.Child).Prepend(child.Child))
            {
                if (!found.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    found.Add(name);
                }
            }
        }

        return found;
    }

    private void Define(ScriptedDef definition) => _catalog.SetObject(definition.Key, definition with { Ordinal = _catalog.NextOrdinal() });

    // ---- row level security ----

    /// <summary>
    /// A table's rows are read through its parent without the row level security of either, so a table that has row
    /// level security or a security predicate cannot become a parent.
    /// </summary>
    private void RefuseSecuredParent(string table)
    {
        if (_catalog.FindObject("rls:" + table) is RowSecurityDef { Enabled: true } || HasSecurityPredicate(table))
        {
            throw Unsupported($"A table cannot inherit from {table}, which has row level security.");
        }
    }

    // ---- creating ----

    private QueryResult CreateHierarchy(CreateHierarchyStmt s)
    {
        var def = s.Create.Definition;
        if (_catalog.Contains(def.Name) && s.Create.IfNotExists)
        {
            return QueryResult.Empty();
        }

        if (s.GraphEdge is { } edge)
        {
            return CreateGraphTable(s.Create, edge);
        }

        if (s.Inherits.Count > 0)
        {
            if (s.Strategy is not null)
            {
                throw Unsupported("A partitioned table cannot inherit.");
            }

            var columns = new List<ColumnDef>();
            var checks = new List<CheckDef>();
            foreach (var parent in s.Inherits)
            {
                if (Partitioned(parent) is not null || ChildOf(parent)?.Bound is not null)
                {
                    throw Unsupported($"A table cannot inherit from the partitioned table or partition {parent}.");
                }

                var inherited = _catalog.Get(parent).Def;
                RefuseSecuredParent(inherited.Name);
                MergeColumns(columns, inherited.Columns);
                checks.AddRange(inherited.Checks.Where(c => checks.All(x => x.Sql != c.Sql)));
            }

            MergeColumns(columns, def.Columns);
            checks.AddRange(def.Checks.Where(c => checks.All(x => x.Sql != c.Sql)));
            var merged = new TableDef(def.Name, columns, def.PrimaryKey, def.ForeignKeys, checks, def.Indexes);
            CreateTable(s.Create with { Definition = merged });
            Define(new ChildDef(def.Name, s.Inherits.Select(p => _catalog.Get(p).Def.Name).ToList(), null) { Table = def.Name });
            return QueryResult.Empty();
        }

        CheckPartitionKeys(def, s.Keys!);
        CreateTable(s.Create);
        Define(new PartitionedDef(def.Name, s.Strategy!, s.Keys!) { Table = def.Name });
        return QueryResult.Empty();
    }

    private static void MergeColumns(List<ColumnDef> columns, IReadOnlyList<ColumnDef> more)
    {
        foreach (var column in more)
        {
            var at = columns.FindIndex(c => c.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                columns.Add(column);
            }
            else if (!columns[at].StoreType.Equals(column.StoreType, StringComparison.OrdinalIgnoreCase))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Column {column.Name} has a type conflict.");
            }
            else
            {
                columns[at] = column with { NotNull = column.NotNull || columns[at].NotNull, Default = column.Default ?? columns[at].Default };
            }
        }
    }

    /// <summary>A unique index is enforced inside each partition, so it must hold every partition key column, as in PostgreSQL.</summary>
    private static void CheckPartitionKeys(TableDef def, IReadOnlyList<Expr> keys)
    {
        foreach (var key in keys.OfType<ColumnRef>())
        {
            RequireColumns(def, [key.Column]);
        }

        foreach (var unique in def.Indexes.Where(i => i.Unique).Select(i => i.Columns).Concat(def.PrimaryKey is { } primary ? [primary] : []))
        {
            RequireKeyColumns(unique, keys);
        }
    }

    private static void RequireKeyColumns(string[] unique, IReadOnlyList<Expr> keys)
    {
        if (!keys.All(k => k is ColumnRef column && unique.Contains(column.Column, StringComparer.OrdinalIgnoreCase)))
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                "A unique constraint on a partitioned table must include every partition key column.");
        }
    }

    private QueryResult CreatePartition(CreatePartitionStmt s)
    {
        if (_catalog.Contains(s.Name) && s.IfNotExists)
        {
            return QueryResult.Empty();
        }

        var parent = _catalog.Get(s.Parent).Def;
        var partitioned = Partitioned(parent.Name) ?? throw Unsupported($"{parent.Name} is not partitioned.");
        var bound = CheckBound(partitioned, parent, s.Bound, s.Name);
        if (s.Keys is not null)
        {
            CheckPartitionKeys(parent, s.Keys);
        }

        var indexes = parent.Indexes.Select(i => i with { Name = $"{s.Name}_{i.Name}" }).ToList();
        CreateTable(new CreateTableStmt(new TableDef(s.Name, parent.Columns, parent.PrimaryKey, parent.ForeignKeys, parent.Checks, indexes), false));
        Define(new ChildDef(s.Name, [parent.Name], bound) { Table = s.Name });
        if (s.Strategy is not null)
        {
            Define(new PartitionedDef(s.Name, s.Strategy, s.Keys!) { Table = s.Name });
        }

        return QueryResult.Empty();
    }

    /// <summary>The bound with its values converted to the key types, after checking that it overlaps no other partition.</summary>
    private PartitionBound CheckBound(PartitionedDef partitioned, TableDef parent, PartitionBound bound, string name)
    {
        var range = partitioned.Strategy == "RANGE";
        if (!bound.Default && (range ? bound.From is null : bound.In is null))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Invalid bound for a {partitioned.Strategy} partition.");
        }

        IReadOnlyList<Expr>? Convert(IReadOnlyList<Expr>? values) => values?.Select((e, i) =>
        {
            var value = Value(e);
            var key = partitioned.Keys[range ? i : 0];
            if (value != MinBound && value != MaxBound && key is ColumnRef column)
            {
                var definition = parent.Columns[ColumnIndex(parent, column.Column)];
                value = SqlValue.Coerce(value, definition.Affinity, definition.Name, definition.MaxLength);
            }

            return (Expr)new Literal(value);
        }).ToList();

        var converted = new PartitionBound(bound.Default, Convert(bound.From), Convert(bound.To), Convert(bound.In));
        if (range && !bound.Default
            && (converted.From!.Count != partitioned.Keys.Count || converted.To!.Count != partitioned.Keys.Count
                || CompareBounds(parent, partitioned, converted.From!, converted.To!) >= 0))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Empty or malformed range bound for partition {name}.");
        }

        foreach (var sibling in ChildrenOf(parent.Name))
        {
            var other = sibling.Bound!;
            var overlaps = bound.Default || other.Default
                ? bound.Default && other.Default
                : range
                    ? CompareBounds(parent, partitioned, converted.From!, other.To!) < 0 && CompareBounds(parent, partitioned, other.From!, converted.To!) < 0
                    : converted.In!.Any(a => other.In!.Any(b => SameKey(parent, partitioned.Keys[0], Value(a), Value(b))));
            if (overlaps)
            {
                throw PartitionViolation($"Partition {name} would overlap partition {sibling.Child}.");
            }
        }

        // Rows of the default partition must not belong to the new one.
        if (!bound.Default && ChildrenOf(parent.Name).FirstOrDefault(c => c.Bound!.Default) is { } fallback)
        {
            foreach (var table in Descendants(fallback.Child).Prepend(fallback.Child))
            {
                if (_catalog.Get(table).Rows.Values.Any(row => Matches(parent, partitioned, converted, row)))
                {
                    throw PartitionViolation($"The default partition holds rows that belong to {name}.");
                }
            }
        }

        return converted;
    }

    private int CompareKey(TableDef def, Expr key, object left, object right)
    {
        if (key is ColumnRef column && StoreTypes.IsExactDecimal(def.Columns[ColumnIndex(def, column.Column)].StoreType))
        {
            return decimal.Parse(System.Convert.ToString(left, System.Globalization.CultureInfo.InvariantCulture)!, System.Globalization.CultureInfo.InvariantCulture)
                .CompareTo(decimal.Parse(System.Convert.ToString(right, System.Globalization.CultureInfo.InvariantCulture)!, System.Globalization.CultureInfo.InvariantCulture));
        }

        return Value(new BinaryOp("<", new Literal(left), new Literal(right))) is { } less && SqlValue.Truth(less) == true ? -1
            : SqlValue.Truth(Value(new BinaryOp("=", new Literal(left), new Literal(right)))) == true ? 0 : 1;
    }

    private bool SameKey(TableDef def, Expr key, object? left, object? right) =>
        left is null || right is null ? left is null && right is null : CompareKey(def, key, left, right) == 0;

    /// <summary>Compares two range bounds column by column. MINVALUE and MAXVALUE end the comparison where they differ.</summary>
    private int CompareBounds(TableDef def, PartitionedDef partitioned, IReadOnlyList<Expr> left, IReadOnlyList<Expr> right)
    {
        for (var i = 0; i < left.Count; i++)
        {
            var (a, b) = (Value(left[i]), Value(right[i]));
            if (a == MinBound || a == MaxBound || b == MinBound || b == MaxBound)
            {
                if (a == b)
                {
                    return 0;
                }

                return a == MinBound || b == MaxBound ? -1 : 1;
            }

            if (CompareKey(def, partitioned.Keys[i], a!, b!) is var order and not 0)
            {
                return order;
            }
        }

        return 0;
    }

    private bool Matches(TableDef def, PartitionedDef partitioned, PartitionBound bound, object?[] row)
    {
        var context = new EvalContext(RowEvaluator.ScopeOf(def), row, _parameters, this);
        var values = partitioned.Keys.Select(k => Evaluator.Eval(k, context)).ToArray();
        if (bound.In is { } list)
        {
            return list.Any(x => SameKey(def, partitioned.Keys[0], values[0], Value(x)));
        }

        if (values.Any(v => v is null))
        {
            return false;
        }

        var key = values.Select(v => (Expr)new Literal(v)).ToList();
        return CompareBounds(def, partitioned, bound.From!, key) <= 0 && CompareBounds(def, partitioned, key, bound.To!) < 0;
    }

    /// <summary>Whether a row may be in the partition, by its bound and the bounds of the partitions above it.</summary>
    private bool Belongs(ChildDef child, TableDef def, object?[] row)
    {
        var partitioned = Partitioned(child.Parents[0])!;
        var fits = child.Bound!.Default
            ? !ChildrenOf(child.Parents[0]).Any(c => !c.Bound!.Default && Matches(def, partitioned, c.Bound, row))
            : Matches(def, partitioned, child.Bound, row);
        return fits && (ChildOf(child.Parents[0]) is not { Bound: not null } above || Belongs(above, def, row));
    }

    // ---- attaching and detaching ----

    private QueryResult AttachPartition(AttachPartitionStmt s)
    {
        var parent = _catalog.Get(s.Parent).Def;
        var partitioned = Partitioned(parent.Name) ?? throw Unsupported($"{parent.Name} is not partitioned.");
        var table = _catalog.Get(s.Child);
        var child = table.Def;
        if (s.Bound is null)
        {
            if (ChildOf(child.Name) is not { Bound: not null } attached || !attached.Parents[0].Equals(parent.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw Unsupported($"{child.Name} is not a partition of {parent.Name}.");
            }

            _catalog.SetObject("child:" + child.Name, null);
            return QueryResult.Empty();
        }

        if (ChildOf(child.Name) is not null)
        {
            throw Unsupported($"{child.Name} is already a partition or child table.");
        }

        if (!child.Columns.Select(c => (c.Name.ToUpperInvariant(), c.StoreType.ToUpperInvariant()))
                .SequenceEqual(parent.Columns.Select(c => (c.Name.ToUpperInvariant(), c.StoreType.ToUpperInvariant())))
            || parent.Columns.Where((c, i) => c.NotNull && !child.Columns[i].NotNull).Any())
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"{child.Name} must have the columns of {parent.Name}, in the same order, with the same types and NOT NULL.");
        }

        if (parent.PrimaryKey is not null && child.PrimaryKey is not null && !parent.PrimaryKey.SequenceEqual(child.PrimaryKey, StringComparer.OrdinalIgnoreCase))
        {
            throw Unsupported($"{child.Name} has a different primary key.");
        }

        var bound = CheckBound(partitioned, parent, s.Bound, child.Name);
        Define(new ChildDef(child.Name, [parent.Name], bound) { Table = child.Name });
        var indexes = child.Indexes.Concat(parent.Indexes
            .Where(i => !child.Indexes.Any(c => c.Unique == i.Unique && c.Columns.SequenceEqual(i.Columns, StringComparer.OrdinalIgnoreCase)))
            .Select(i => i with { Name = $"{child.Name}_{i.Name}" })).ToList();
        var checks = child.Checks.Concat(parent.Checks.Where(c => child.Checks.All(x => x.Sql != c.Sql))).ToList();
        var definition = new TableDef(child.Name, child.Columns, parent.PrimaryKey ?? child.PrimaryKey, child.ForeignKeys.Concat(parent.ForeignKeys).ToList(), checks, indexes);
        _catalog.Replace(table.WithDefinition(definition));
        foreach (var name in Descendants(child.Name).Prepend(child.Name))
        {
            var current = _catalog.Get(name);
            foreach (var row in current.Rows.Values)
            {
                CheckRow(current.Def, row);
                CheckForeignKeys(current.Def, row);
            }
        }

        return QueryResult.Empty();
    }

    // ---- writing ----

    /// <summary>The table a new row goes to: the table itself, or the partition that takes the row.</summary>
    private TableData Route(TableData table, object?[] row)
    {
        while (Partitioned(table.Def.Name) is { } partitioned)
        {
            var children = ChildrenOf(table.Def.Name).ToList();
            var target = children.FirstOrDefault(c => !c.Bound!.Default && Matches(table.Def, partitioned, c.Bound, row))
                ?? children.FirstOrDefault(c => c.Bound!.Default)
                ?? throw PartitionViolation($"No partition of {table.Def.Name} is found for the row.");
            table = _catalog.GetForWrite(target.Child);
        }

        return table;
    }

    /// <summary>A partition's generated values come from the sequence of the partitioned table above it.</summary>
    private void AssignRootSequence(TableDef def, object?[] row)
    {
        var name = def.Name;
        while (ChildOf(name) is { Bound: not null } child)
        {
            name = child.Parents[0];
        }

        if (name != def.Name)
        {
            _catalog.GetForWrite(name).AssignSequence(row);
        }
    }

    private bool MoveRow(TableData table, long rowId, object?[] row)
    {
        if (_moves is null || ChildOf(table.Def.Name) is not { Bound: not null } child || Belongs(child, table.Def, row))
        {
            return false;
        }

        if (WriteDelete(table, rowId))
        {
            _moves.Add(row);
        }

        return true;
    }

    /// <summary>Runs an UPDATE or DELETE of a parent table on it and on every table below it.</summary>
    private QueryResult OverHierarchy(string table, string privilege, IReadOnlyList<SelectItem>? returning, Func<string, Statement> on)
    {
        var parent = _catalog.Get(table).Def;
        Demand(parent.Name, privilege);
        var tables = Descendants(parent.Name).Prepend(parent.Name).ToList();
        if (returning is not null && returning.Any(i => i.Star) && tables.Any(t => _catalog.Get(t).Def.Columns.Count != parent.Columns.Count))
        {
            throw Unsupported("RETURNING * is not supported when child tables have more columns.");
        }

        var moves = _moves = privilege == "UPDATE" && Partitioned(parent.Name) is not null ? [] : null;
        _elevated++;
        try
        {
            QueryResult? result = null;
            var rows = new List<object?[]>();
            long affected = 0;
            foreach (var name in tables)
            {
                result = Dispatch(on(name));
                rows.AddRange(result.Rows);
                affected += result.RowsAffected;
            }

            _moves = null;
            if (moves is { Count: > 0 })
            {
                if (returning is not null)
                {
                    throw Unsupported("RETURNING is not supported when an UPDATE moves rows between partitions.");
                }

                foreach (var row in moves)
                {
                    var into = Route(_catalog.GetForWrite(parent.Name), row);
                    CheckRow(into.Def, row);
                    WriteInsert(into, row);
                    _writtenRows.Add((into.Def, row));
                    affected++;
                }

                Statement(() => QueryResult.Empty());
            }

            return new QueryResult(result!.Columns, rows, affected) { Decimals = result.Decimals };
        }
        finally
        {
            _moves = null;
            _elevated--;
        }
    }

    /// <summary>The rows of a parent table and of the tables below it, in the parent's columns; null for any other table.</summary>
    private (Scope Scope, List<object?[]> Rows)? HierarchyRows(FromSource source)
    {
        if (_catalog.Find(source.Table!) is not { } parent || !ChildrenOf(parent.Def.Name).Any())
        {
            return null;
        }

        Demand(parent.Def.Name, "SELECT");
        var rows = new List<object?[]>();
        foreach (var name in Descendants(parent.Def.Name).Prepend(parent.Def.Name))
        {
            var table = _catalog.Get(name);
            var positions = parent.Def.Columns.Select(c => table.Def.ColumnIndex(c.Name)).ToArray();
            foreach (var (rowId, row) in table.Rows)
            {
                rows.Add(RowEvaluator.WithRowId(parent.Def, positions.Select(p => row[p]).ToArray(), rowId));
            }
        }

        return (RowEvaluator.RowIdScope(parent.Def, source.Alias), rows);
    }

    // ---- changing and dropping ----

    private QueryResult? AlterHierarchy(AlterTableStmt s)
    {
        if (_catalog.Find(s.Table)?.Def is not { } def)
        {
            return null;
        }

        var below = Descendants(def.Name);
        var child = ChildOf(def.Name);
        if (child is null && below.Count == 0 && Partitioned(def.Name) is null)
        {
            return null;
        }

        var keys = Partitioned(def.Name)?.Keys ?? (child?.Bound is null ? [] : Partitioned(child.Parents[0])!.Keys);
        // These change the named table alone, or nothing.
        if (s.Actions.All(a => a is NoChangeAction or OwnerAction))
        {
            return null;
        }

        foreach (var action in s.Actions)
        {
            var column = action switch
            {
                DropColumnAction drop => drop.Column,
                RenameColumnAction rename => rename.From,
                SetTypeAction type => type.Column,
                _ => null,
            };
            var allowed = action is AddColumnAction or DropColumnAction or RenameColumnAction or SetNotNullAction or SetDefaultAction
                or SetTypeAction or AddCheckAction or DropConstraintAction;
            var ofChild = child is not null
                && (child.Bound is not null && action is AddColumnAction or DropColumnAction or RenameColumnAction or SetTypeAction
                    || column is not null && child.Parents.Any(p => _catalog.Get(p).Def.ColumnIndex(column) >= 0));
            if (!allowed || ofChild || column is not null && keys.OfType<ColumnRef>().Any(k => k.Column.Equals(column, StringComparison.OrdinalIgnoreCase)))
            {
                throw Unsupported($"This ALTER TABLE action is not supported on {def.Name}, which belongs to a partition or inheritance hierarchy.");
            }
        }

        foreach (var name in below.Prepend(def.Name))
        {
            AlterTable(s with { Table = name });
        }

        return QueryResult.Empty();
    }

    private QueryResult? DropHierarchy(DropTableStmt s)
    {
        if (_catalog.Find(s.Table)?.Def is not { } def || Descendants(def.Name) is not { Count: > 0 } below)
        {
            return null;
        }

        if (Partitioned(def.Name) is null)
        {
            throw Unsupported($"Table {def.Name} has child tables. Drop them first.");
        }

        foreach (var name in Enumerable.Reverse(below))
        {
            DropTable(new DropTableStmt(name, IfExists: false));
        }

        return DropTable(s);
    }

    private QueryResult? IndexPartitions(CreateIndexStmt s)
    {
        if (_catalog.Find(s.Table)?.Def is not { } def || Partitioned(def.Name) is not { } partitioned)
        {
            return null;
        }

        if (s.Definition.Unique)
        {
            RequireKeyColumns(s.Definition.Columns, partitioned.Keys);
        }

        var exists = IndexNameTaken(s.Definition.Name);
        CreateIndex(s);
        foreach (var name in exists ? [] : Descendants(def.Name))
        {
            CreateIndex(new CreateIndexStmt(s.Definition with { Name = $"{name}_{s.Definition.Name}" }, name, false));
        }

        return QueryResult.Empty();
    }

    private void DropPartitionIndexes(string index)
    {
        var owner = _catalog.Tables.FirstOrDefault(t => t.Def.Indexes.Any(i => i.Name.Equals(index, StringComparison.OrdinalIgnoreCase)));
        if (owner is null || Partitioned(owner.Def.Name) is null)
        {
            return;
        }

        foreach (var name in Descendants(owner.Def.Name))
        {
            DropIndex(new DropIndexStmt($"{name}_{index}", IfExists: true));
        }
    }
}
