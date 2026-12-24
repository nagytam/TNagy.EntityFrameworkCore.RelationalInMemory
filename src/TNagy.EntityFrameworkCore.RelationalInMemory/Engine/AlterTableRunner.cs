using System.Text.RegularExpressions;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// Runs ALTER TABLE on a working catalog. A table's rows are stored by column position, so a change of columns rebuilds the
/// table: its rows are mapped to the new layout and its unique maps are rebuilt, which also checks the rows against any new
/// constraint. Changes that only alter the definition keep the rows as they are.
/// </summary>
/// <remarks>
/// Not supported: dropping a column that something uses, where the dialect does not drop that with it; renaming a table that a
/// view mentions, and dropping a primary key that a foreign key refers to.
/// </remarks>
internal sealed partial class AlterTableRunner
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>();

    private readonly Catalog _catalog;
    private readonly bool _foreignKeys;

    private static bool SeveralIdentities =>
        DialectScope.Current is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb;

    public AlterTableRunner(Catalog catalog, bool foreignKeys)
    {
        _catalog = catalog;
        _foreignKeys = foreignKeys;
    }

    /// <summary>Applies the actions in order. The first failure stops the statement, and the caller discards the working catalog.</summary>
    public void Run(AlterTableStmt statement)
    {
        var table = statement.Table;
        _ = _catalog.Get(table);
        foreach (var action in statement.Actions)
        {
            switch (action)
            {
                case AddColumnAction add: AddColumn(table, add); break;
                case DropColumnAction drop: DropColumn(table, drop); break;
                case RenameColumnAction rename: RenameColumn(table, rename); break;
                case RenameTableAction rename: table = RenameTable(table, rename.To); break;
                case SetNotNullAction { KeepPrimaryKey: true, NotNull: false } notNull when InPrimaryKey(table, notNull.Column): break;
                case SetNotNullAction notNull: SetNotNull(table, notNull); break;
                case SetDefaultAction setDefault: SetDefault(table, setDefault); break;
                case SetTypeAction setType: SetType(table, setType); break;
                case AddForeignKeyAction foreignKey: AddForeignKey(table, foreignKey.Key); break;
                case AddUniqueAction unique: AddIndex(table, unique.Index); break;
                case AddIndexAction add: AddIndex(table, add.Index); break;
                case DropIndexAction drop: DropIndex(table, drop); break;
                case RenameIndexAction rename: RenameIndex(table, rename); break;
                case AddCheckAction check: AddCheck(table, check.Check); break;
                case AddPrimaryKeyAction primaryKey: AddPrimaryKey(table, primaryKey.Columns, primaryKey.Timing); break;
                case DropConstraintAction drop: DropConstraint(table, drop); break;
                case DropPrimaryKeyAction: DropPrimaryKey(table); break;
                case ColumnIdentityAction identity: SetColumnIdentity(table, identity); break;
                case RestartIdentityAction restart: _catalog.GetForWrite(table).ReplaceSequence(restart.Next - 1); break;
                case RenameConstraintAction rename: RenameConstraint(table, rename); break;
                case NoChangeAction: break;
                case ReadOnlyAction: break; // The executor records it.
                case DropUniqueAction drop: DropUnique(table, drop); break;
                case UsingIndexAction used: UseIndex(table, used); break;
                case SetExpressionAction expression: SetExpression(table, expression); break;
                case SwapAction swap: Swap(table, swap); break;
                case SwitchAction switched: Switch(table, switched); break;
                case OwnerAction: break; // The executor records the owner.
                case ConstraintStateAction state: SetConstraintState(table, state); break;
                case TriggerStateAction state: SetTriggerState(table, state); break;
                default:
                    throw NotSupported("This ALTER TABLE action is not supported.");
            }
        }
    }

    // ---- columns ----

    private void AddColumn(string table, AddColumnAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        var column = action.Column;
        if (def.ColumnIndex(column.Name) >= 0)
        {
            if (action.IfNotExists)
            {
                return;
            }

            throw NotSupported($"Column {column.Name} already exists in {table}.");
        }

        if (column.Autoincrement)
        {
            if (def.Columns.Any(c => c.Autoincrement) && !SeveralIdentities)
            {
                throw NotSupported($"Table {table} already has an identity column.");
            }

            // The existing rows are numbered in the order they were inserted.
            long next = 0;
            Install(Rebuild(current, Define(def, columns: def.Columns.Append(column with { NotNull = true }).ToList()), row => [.. row, ++next]));
            if (def.Columns.All(c => !c.Autoincrement))
            {
                _catalog.GetForWrite(table).SetSequence(next);
            }
            return;
        }

        if (column.Generated is { } generated)
        {
            var generatedDef = Define(def, columns: def.Columns.Append(column).ToList());
            var scope = RowEvaluator.ScopeOf(generatedDef);
            Install(Rebuild(current, generatedDef, row =>
            {
                object?[] extended = [.. row, null];
                var value = Evaluator.Eval(generated, new EvalContext(scope, extended, NoParameters, runner: null));
                extended[^1] = SqlValue.Coerce(value, column.Affinity, column.Name, column.MaxLength);
                if (column.NotNull && extended[^1] is null)
                {
                    throw NotNullViolation($"Column {column.Name} contains null values.");
                }

                return extended;
            }));
            return;
        }

        var fill = DefaultValue(column, def);
        if (column.NotNull && fill is null && current.Rows.Count > 0)
        {
            throw NotNullViolation($"Column {column.Name} contains null values: it is NOT NULL and has no default.");
        }

        var newDef = Define(def, columns: def.Columns.Append(column).ToList());
        Install(Rebuild(current, newDef, row => [.. row, fill]));
    }

    private void DropColumn(string table, DropColumnAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        var index = def.ColumnIndex(action.Column);
        if (index < 0)
        {
            if (action.IfExists)
            {
                return;
            }

            throw NotFound($"No such column: {table}.{action.Column}.");
        }

        var name = def.Columns[index].Name;
        if (action.Cascade || DropsDependents)
        {
            DropDependents(table, name, action.Cascade);
            current = _catalog.Get(table);
            def = current.Def;
        }

        EnsureUnused(table, name);
        var columns = def.Columns.Where((_, i) => i != index).ToList();
        Install(Rebuild(current, Define(def, columns: columns), row => row.Where((_, i) => i != index).ToArray()));
    }

    private void RenameColumn(string table, RenameColumnAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        var index = def.ColumnIndex(action.From);
        if (index < 0)
        {
            throw NotFound($"No such column: {table}.{action.From}.");
        }

        if (def.ColumnIndex(action.To) >= 0)
        {
            throw NotSupported($"Column {action.To} already exists in {table}.");
        }

        var from = def.Columns[index].Name;
        var columns = def.Columns.Select((c, i) => RenameColumnIn(i == index ? c with { Name = action.To } : c, from, action.To)).ToList();
        var checks = def.Checks.Select(c => RenameColumnIn(c, from, action.To)).ToList();
        var primaryKey = def.PrimaryKey is null ? null : Replace(def.PrimaryKey, from, action.To);
        var indexes = def.Indexes.Select(i => RenameColumnIn(i, from, action.To) with
        {
            Columns = Replace(i.Columns, from, action.To),
            IncludeColumns = i.IncludeColumns is null ? null : Replace(i.IncludeColumns, from, action.To),
        }).ToList();
        var foreignKeys = def.ForeignKeys.Select(fk => fk with
        {
            Columns = Replace(fk.Columns, from, action.To),
            PrincipalColumns = string.Equals(fk.PrincipalTable, table, StringComparison.OrdinalIgnoreCase)
                ? Replace(fk.PrincipalColumns, from, action.To)
                : fk.PrincipalColumns,
        }).ToList();
        Install(current.WithDefinition(Define(def, columns: columns, primaryKey: primaryKey, foreignKeys: foreignKeys, checks: checks, indexes: indexes)));

        // Foreign keys in other tables that refer to the renamed column.
        foreach (var other in OtherTablesReferencing(table))
        {
            var keys = other.Def.ForeignKeys.Select(fk => string.Equals(fk.PrincipalTable, table, StringComparison.OrdinalIgnoreCase)
                ? fk with { PrincipalColumns = Replace(fk.PrincipalColumns, from, action.To) }
                : fk).ToList();
            Install(other.WithDefinition(Define(other.Def, foreignKeys: keys)));
        }
    }

    private void SetNotNull(string table, SetNotNullAction action)
    {
        var current = _catalog.Get(table);
        var index = ColumnIndexOrThrow(current.Def, action.Column);
        if (action.NotNull && current.Rows.Values.Any(r => r[index] is null))
        {
            throw NotNullViolation($"Column {action.Column} contains null values.");
        }

        // A column that said NOT NULL itself keeps it when its domain stops requiring it.
        if (action.FromDomain && !action.NotNull && current.Def.Columns[index].DeclaredNotNull)
        {
            return;
        }

        var columns = Replaced(current.Def, index, c => c with { NotNull = action.NotNull, DeclaredNotNull = action.FromDomain ? c.DeclaredNotNull : action.NotNull });
        Install(current.WithDefinition(Define(current.Def, columns: columns)));
    }

    private void SetDefault(string table, SetDefaultAction action)
    {
        var current = _catalog.Get(table);
        var index = ColumnIndexOrThrow(current.Def, action.Column);
        var columns = Replaced(current.Def, index, c => c with { Default = action.Default, DefaultSql = action.DefaultSql, DefaultName = action.ConstraintName });
        Install(current.WithDefinition(Define(current.Def, columns: columns)));
    }

    private void SetType(string table, SetTypeAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        var index = ColumnIndexOrThrow(def, action.Column);
        if (def.Columns[index].Domain is not null)
        {
            // Another type leaves the domain, and its checks, behind.
            RemoveDomainChecks(table, action.Column);
            current = _catalog.Get(table);
            def = current.Def;
        }

        var affinity = StoreTypes.AffinityOf(action.TypeText);
        var maxLength = StoreTypes.MaxLengthOf(action.TypeText);
        var column = def.Columns[index] with
        {
            StoreType = action.TypeText,
            Domain = null,
            Affinity = affinity,
            MaxLength = maxLength,
            NotNull = action.NotNull ?? def.Columns[index].NotNull,
        };

        if (column.NotNull && action.Using is null && current.Rows.Values.Any(r => r[index] is null))
        {
            throw NotNullViolation($"Column {action.Column} contains null values.");
        }

        var columns = Replaced(def, index, _ => column);
        var scope = RowEvaluator.ScopeOf(def);
        Install(Rebuild(current, Define(def, columns: columns), row =>
        {
            var copy = (object?[])row.Clone();
            var value = action.Using is { } conversion ? Evaluator.Eval(conversion, new EvalContext(scope, row, NoParameters, runner: null)) : copy[index];
            copy[index] = SqlValue.Coerce(value, affinity, column.Name, maxLength);
            if (column.NotNull && copy[index] is null)
            {
                throw NotNullViolation($"Column {column.Name} contains null values.");
            }

            return copy;
        }));
    }

    private bool InPrimaryKey(string table, string column) =>
        _catalog.Get(table).Def.PrimaryKey?.Any(k => Named(k, column)) == true;

    private void SetColumnIdentity(string table, ColumnIdentityAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        var index = def.ColumnIndex(action.Column);
        if (index < 0)
        {
            throw NotFound($"No such column: {table}.{action.Column}.");
        }

        if (def.Columns[index].Autoincrement == action.Identity)
        {
            return;
        }

        if (action.Identity && def.Columns.Any(c => c.Autoincrement) && !SeveralIdentities)
        {
            throw NotSupported($"Table {table} already has an identity column.");
        }

        var columns = def.Columns.Select((c, i) => i == index ? c with { Autoincrement = action.Identity } : c).ToList();
        Install(current.WithDefinition(Define(def, columns: columns)));
        if (action.Identity)
        {
            var highest = _catalog.Get(table).Rows.Values.Select(r => r[index] as long? ?? 0).DefaultIfEmpty().Max();
            _catalog.GetForWrite(table).SetSequence(highest);
        }
    }

    private void RenameConstraint(string table, RenameConstraintAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        if (def.Checks.Any(c => Named(c.Name, action.From)))
        {
            var checks = def.Checks.Select(c => Named(c.Name, action.From) ? c with { Name = action.To } : c).ToList();
            Install(current.WithDefinition(Define(def, checks: checks)));
        }
        else if (def.ForeignKeys.Any(k => Named(k.Name, action.From)))
        {
            var keys = def.ForeignKeys.Select(k => Named(k.Name, action.From) ? k with { Name = action.To } : k).ToList();
            Install(current.WithDefinition(Define(def, foreignKeys: keys)));
        }
        else if (def.Indexes.Any(i => Named(i.Name, action.From)))
        {
            RenameIndex(table, new RenameIndexAction(action.From, action.To));
        }
        else
        {
            throw NotFound($"No constraint {action.From} on {table} can be renamed.");
        }
    }

    // ---- table ----

    private string RenameTable(string table, string to)
    {
        var current = _catalog.Get(table);
        if (current.Def.Versioning is not null)
        {
            throw NotSupported($"System-versioned table {table} cannot be renamed.");
        }

        if (_catalog.Contains(to))
        {
            throw NotSupported($"Table {to} already exists.");
        }

        if (_catalog.Objects.OfType<ViewDef>().Any(v => Mentions(v.Sql, table)))
        {
            throw NotSupported($"Table {table} cannot be renamed: a view refers to it.");
        }

        var others = OtherTablesReferencing(table);
        _catalog.Remove(table);
        _catalog.Add(current.WithDefinition(Define(current.Def, name: to)));

        foreach (var other in others)
        {
            var keys = other.Def.ForeignKeys.Select(fk => string.Equals(fk.PrincipalTable, table, StringComparison.OrdinalIgnoreCase)
                ? fk with { PrincipalTable = to }
                : fk).ToList();
            Install(other.WithDefinition(Define(other.Def, foreignKeys: keys)));
        }

        foreach (var trigger in _catalog.Objects.OfType<TriggerDef>().Where(t => string.Equals(t.Table, table, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _catalog.SetObject("trigger:" + trigger.Name, trigger with { Table = to });
        }

        return to;
    }

    // ---- constraints ----

    private void AddForeignKey(string table, ForeignKeyDef key)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        RequireColumns(def, key.Columns);

        var principal = string.Equals(key.PrincipalTable, table, StringComparison.OrdinalIgnoreCase)
            ? current
            : _catalog.Find(key.PrincipalTable) ?? throw NotFound($"No such table: {key.PrincipalTable}.");
        var principalColumns = key.PrincipalColumns.Length == 0
            ? principal.Def.PrimaryKey ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Table {key.PrincipalTable} has no primary key to reference.")
            : key.PrincipalColumns;
        if (principalColumns.Length != key.Columns.Length)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"Foreign key on {table} has {key.Columns.Length} column(s) but references {principalColumns.Length}.");
        }

        RequireColumns(principal.Def, principalColumns);
        var resolved = key with { PrincipalColumns = principalColumns };

        // The existing rows must already satisfy the new key.
        var childIndex = key.Columns.Select(def.ColumnIndex).ToArray();
        var parentIndex = principalColumns.Select(principal.Def.ColumnIndex).ToArray();
        var parentKeys = principal.Rows.Values.Select(r => parentIndex.Select(i => r[i]).ToArray()).ToList();
        foreach (var row in key.NotValidated || key.Disabled ? [] : current.Rows.Values)
        {
            var value = childIndex.Select(i => row[i]).ToArray();
            if (value.Any(v => v is null))
            {
                continue;
            }

            if (!parentKeys.Any(p => KeyComparer.Instance.Equals(p, value)))
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.ForeignKeyViolation,
                    $"Cannot add the foreign key: rows in {table} refer to a missing {key.PrincipalTable} row.");
            }
        }

        Install(current.WithDefinition(Define(def, foreignKeys: def.ForeignKeys.Append(resolved).ToList())));
    }

    /// <summary>Renames an index. Its table, columns, filter and uniqueness are kept; only the name changes.</summary>
    private void RenameIndex(string table, RenameIndexAction action)
    {
        var current = _catalog.Get(table);
        var index = current.Def.Indexes.FirstOrDefault(i => Named(i.Name, action.From));
        if (index is null && ExpressionIndexOf(table, action.From) is { } expression)
        {
            RenameExpressionIndex(expression, action.To);
            return;
        }

        if (index is null)
        {
            throw NotFound($"No such index: {action.From}.");
        }

        if (IndexNameTaken(action.To))
        {
            throw NotSupported($"Index {action.To} already exists.");
        }

        var indexes = current.Def.Indexes.Select(i => ReferenceEquals(i, index) ? i with { Name = action.To } : i).ToList();
        Install(current.WithDefinition(Define(current.Def, indexes: indexes)));
    }

    /// <summary>Adds an index, unique or not. A unique index is checked against the existing rows.</summary>
    private void AddIndex(string table, IndexDef index)
    {
        var current = _catalog.Get(table);
        RequireColumns(current.Def, index.ReferencedColumns);
        if (IndexNameTaken(index.Name))
        {
            throw NotSupported($"Index {index.Name} already exists.");
        }

        Install(current.WithDefinition(Define(current.Def, indexes: current.Def.Indexes.Append(index).ToList())));
        CheckUnique(_catalog.Get(table), index.Columns, index.Name, index.Timing);
    }

    /// <summary>Drops an index by name, unique or not. Unlike DROP CONSTRAINT, it does not need the index to be a constraint.</summary>
    private void DropIndex(string table, DropIndexAction action)
    {
        var current = _catalog.Get(table);
        var index = current.Def.Indexes.FirstOrDefault(i => Named(i.Name, action.Name));
        if (index is null && ExpressionIndexOf(table, action.Name) is { } expression)
        {
            _catalog.SetObject("exclusion:" + expression.Name, null);
            return;
        }

        if (index is null)
        {
            if (action.IfExists)
            {
                return;
            }

            throw NotFound($"No such index: {action.Name}.");
        }

        Install(current.WithDefinition(Define(current.Def, indexes: current.Def.Indexes.Where(i => !ReferenceEquals(i, index)).ToList())));
    }

    private void AddCheck(string table, CheckDef check)
    {
        var current = _catalog.Get(table);
        var expression = check.Expression ?? throw NotSupported("The check constraint has no expression.");
        // Redshift and Snowflake declare a check constraint without enforcing it, so the existing rows are not tested.
        IEnumerable<object?[]> rows = Dialect.EnforcesChecks(DialectScope.Current) && !check.NotValidated && !check.Disabled
            ? current.Rows.Values
            : Array.Empty<object?[]>();
        foreach (var row in rows)
        {
            if (RowEvaluator.Predicate(expression, current.Def, row) == false)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.CheckViolation,
                    $"Check constraint {check.Name} is violated by a row of {table}.");
            }
        }

        Install(current.WithDefinition(Define(current.Def, checks: current.Def.Checks.Append(check).ToList())));
    }

    private void AddPrimaryKey(string table, string[] columns, KeyTiming timing)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        if (def.PrimaryKey is not null)
        {
            throw NotSupported($"Table {table} already has a primary key.");
        }

        RequireColumns(def, columns);
        var positions = columns.Select(def.ColumnIndex).ToArray();
        if (current.Rows.Values.Any(r => positions.Any(i => r[i] is null)))
        {
            throw NotNullViolation($"A primary key column of {table} contains null values.");
        }

        var newColumns = def.Columns.Select((c, i) => positions.Contains(i) ? c with { NotNull = true } : c).ToList();
        var keyed = Define(def, columns: newColumns, primaryKey: columns, primaryKeyTiming: timing);
        Install(current.WithDefinition(keyed));
        CheckUnique(_catalog.Get(table), columns, TableData.PrimaryKeyMap, timing);
    }

    private void DropConstraint(string table, DropConstraintAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        TableDef? updated = null;
        if (def.Columns.Any(c => Named(c.DefaultName, action.Name)))
        {
            updated = Define(def, columns: def.Columns.Select(c => Named(c.DefaultName, action.Name)
                ? c with { Default = null, DefaultSql = null, DefaultName = null }
                : c).ToList());
        }
        else if (def.ForeignKeys.Any(fk => Named(fk.Name, action.Name)))
        {
            updated = Define(def, foreignKeys: def.ForeignKeys.Where(fk => !Named(fk.Name, action.Name)).ToList());
        }
        else if (def.Indexes.Any(i => i.Unique && Named(i.Name, action.Name)))
        {
            updated = Define(def, indexes: def.Indexes.Where(i => !Named(i.Name, action.Name)).ToList());
        }
        else if (def.Checks.Any(c => Named(c.Name, action.Name)))
        {
            updated = Define(def, checks: def.Checks.Where(c => !Named(c.Name, action.Name)).ToList());
        }

        // The primary key's name is not kept, so the dialects' default names stand for it.
        if (updated is null && def.PrimaryKey is not null
            && new[] { "PRIMARY", "PK_" + table, table + "_pkey", table + "_pk", "PK" }.Any(n => Same(n, action.Name)))
        {
            DropPrimaryKey(table);
            return;
        }

        if (updated is null)
        {
            if (action.IfExists)
            {
                return;
            }

            throw NotFound($"No such constraint: {action.Name}.");
        }

        Install(current.WithDefinition(updated));
    }

    private void DropPrimaryKey(string table)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        var key = def.PrimaryKey ?? throw NotFound($"Table {table} has no primary key.");
        if (OtherTablesReferencing(table).Append(current).Any(t => t.Def.ForeignKeys.Any(fk =>
            string.Equals(fk.PrincipalTable, table, StringComparison.OrdinalIgnoreCase)
            && fk.PrincipalColumns.Length == key.Length && fk.PrincipalColumns.All(c => key.Any(k => Same(k, c))))))
        {
            throw NotSupported($"The primary key of {table} cannot be dropped: a foreign key refers to it.");
        }

        var columns = def.Columns.Select(c => c with { Autoincrement = false }).ToList();
        var updated = new TableDef(def.Name, columns, null, def.ForeignKeys, def.Checks, def.Indexes) { Versioning = def.Versioning };
        Install(Rebuild(current, updated, row => row));
    }

    // ---- helpers ----

    /// <summary>Refuses a change to a column that a key, index, check or another table's key still uses.</summary>
    private void EnsureUnused(string table, string column)
    {
        var def = _catalog.Get(table).Def;
        var reason = (def.PrimaryKey?.Any(c => Same(c, column)) ?? false) ? "the primary key"
            : def.ForeignKeys.Any(fk => fk.Columns.Any(c => Same(c, column))
                || (string.Equals(fk.PrincipalTable, table, StringComparison.OrdinalIgnoreCase) && fk.PrincipalColumns.Any(c => Same(c, column)))) ? "a foreign key"
            : def.Indexes.Any(i => i.ReferencedColumns.Any(c => Same(c, column)) || (i.FilterSql is not null && Mentions(i.FilterSql, column))) ? "an index"
            : def.Checks.Any(c => Mentions(c.Sql, column)) ? "a check constraint"
            : def.Columns.Any(c => c.GeneratedSql is not null && Mentions(c.GeneratedSql, column)) ? "a generated column"
            : OtherTablesReferencing(table).Any(t => t.Def.ForeignKeys.Any(fk =>
                string.Equals(fk.PrincipalTable, table, StringComparison.OrdinalIgnoreCase) && fk.PrincipalColumns.Any(c => Same(c, column))))
                ? "a foreign key of another table"
            : null;
        if (reason is not null)
        {
            throw NotSupported($"Column {column} cannot be dropped: it is used by {reason}.");
        }
    }

    /// <summary>The fill value of a new column: its default, coerced to the column type, or NULL.</summary>
    private static object? DefaultValue(ColumnDef column, TableDef def)
    {
        if (column.Default is not { } expression)
        {
            return null;
        }

        var scope = RowEvaluator.ScopeOf(def);
        var value = Evaluator.Eval(expression, new EvalContext(scope, EvalContext.NoRow, NoParameters, runner: null));
        return SqlValue.Coerce(value, column.Affinity, column.Name, column.MaxLength);
    }

    /// <summary>Rebuilds a table with a new definition, mapping every row. The unique maps are rebuilt, so the new rows are checked.</summary>
    private static TableData Rebuild(TableData table, TableDef definition, Func<object?[], object?[]> map)
    {
        var rebuilt = new TableData(definition);
        rebuilt.ReplaceSequence(table.Sequence);
        foreach (var (_, row) in table.Rows)
        {
            rebuilt.Insert(map(row));
        }

        return rebuilt;
    }

    private void Install(TableData table) => _catalog.Replace(table);

    private List<TableData> OtherTablesReferencing(string table) =>
        _catalog.Tables
            .Where(t => !string.Equals(t.Def.Name, table, StringComparison.OrdinalIgnoreCase)
                && t.Def.ForeignKeys.Any(fk => string.Equals(fk.PrincipalTable, table, StringComparison.OrdinalIgnoreCase)))
            .ToList();

    private bool IndexNameTaken(string name) =>
        _catalog.Contains(name) || _catalog.FindObject("exclusion:" + name) is not null
        || _catalog.Tables.Any(t => t.Def.Indexes.Any(i => Named(i.Name, name)));

    /// <summary>A copy of the definition with the given parts replaced; the rest is kept.</summary>
    private static TableDef Define(
        TableDef def,
        string? name = null,
        IReadOnlyList<ColumnDef>? columns = null,
        string[]? primaryKey = null,
        IReadOnlyList<ForeignKeyDef>? foreignKeys = null,
        IReadOnlyList<CheckDef>? checks = null,
        IReadOnlyList<IndexDef>? indexes = null,
        KeyTiming? primaryKeyTiming = null) =>
        new TableDef(
            name ?? def.Name,
            columns ?? def.Columns,
            primaryKey ?? def.PrimaryKey,
            foreignKeys ?? def.ForeignKeys,
            checks ?? def.Checks,
            indexes ?? def.Indexes)
        {
            Versioning = def.Versioning,
            PrimaryKeyTiming = primaryKeyTiming ?? def.PrimaryKeyTiming,
        };

    private static List<ColumnDef> Replaced(TableDef def, int index, Func<ColumnDef, ColumnDef> change) =>
        def.Columns.Select((c, i) => i == index ? change(c) : c).ToList();

    private static int ColumnIndexOrThrow(TableDef def, string column)
    {
        var index = def.ColumnIndex(column);
        return index >= 0 ? index : throw NotFound($"No such column: {def.Name}.{column}.");
    }

    private static void RequireColumns(TableDef def, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (def.ColumnIndex(name) < 0)
            {
                throw NotFound($"No such column: {def.Name}.{name}.");
            }
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Named(string? name, string other) => name is not null && Same(name, other);

    private static string[] Replace(IEnumerable<string> names, string from, string to) =>
        names.Select(n => Same(n, from) ? to : n).ToArray();

    /// <summary>Whether SQL text uses the name as a whole word, quoted or bare.</summary>
    private static bool Mentions(string sql, string name) =>
        Regex.IsMatch(sql, @"(?<![\w])" + Regex.Escape(name) + @"(?![\w])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static RelationalInMemoryException NotFound(string message) =>
        new(RelationalInMemoryErrorCode.NotFound, message);

    private static RelationalInMemoryException NotSupported(string message) =>
        new(RelationalInMemoryErrorCode.NotSupported, message);

    private static RelationalInMemoryException NotNullViolation(string message) =>
        new(RelationalInMemoryErrorCode.NotNullViolation, message);
}
