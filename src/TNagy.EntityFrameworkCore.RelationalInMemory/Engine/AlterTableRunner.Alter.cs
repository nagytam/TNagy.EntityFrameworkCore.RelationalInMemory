using System.Text.RegularExpressions;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

internal sealed partial class AlterTableRunner
{
    /// <summary>SQLite and SQL Server refuse to drop a column that anything uses; the others drop what depends on it alone.</summary>
    private static bool DropsDependents =>
        DialectScope.Current != RelationalInMemoryCompatibility.Sqlite && !Dialect.IsSqlServerFamily(DialectScope.Current);

    private static bool MySqlDialect => DialectScope.Current is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb
        or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris;

    /// <summary>
    /// Drops the indexes and checks that use a column about to be dropped, and with CASCADE its foreign keys and those
    /// that refer to it. What is left in use is refused afterwards.
    /// </summary>
    private void DropDependents(string table, string column, bool cascade)
    {
        var def = _catalog.Get(table).Def;
        bool Uses(string sql) => Mentions(sql, column);
        bool UsesOthers(string sql) => def.Columns.Any(c => !Same(c.Name, column) && Mentions(sql, c.Name));

        var indexes = def.Indexes.ToList();
        for (var i = indexes.Count - 1; i >= 0; i--)
        {
            var index = indexes[i];
            var keyed = index.Columns.Any(c => Same(c, column));
            if (!keyed && !(index.ReferencedColumns.Any(c => Same(c, column)) || (index.FilterSql is not null && Uses(index.FilterSql))))
            {
                continue;
            }

            // MySQL takes the column out of the index, and drops an index left with none.
            var rest = index.Columns.Where(c => !Same(c, column)).ToArray();
            if (MySqlDialect && keyed && rest.Length > 0)
            {
                indexes[i] = index with { Columns = rest };
            }
            else
            {
                indexes.RemoveAt(i);
            }
        }

        var checks = def.Checks.Where(c => !Uses(c.Sql) || (!cascade && UsesOthers(c.Sql))).ToList();
        bool RefersBack(ForeignKeyDef fk) => Same(fk.PrincipalTable, table) && fk.PrincipalColumns.Any(c => Same(c, column));
        var foreignKeys = def.ForeignKeys.Where(fk => ((!cascade && MySqlDialect) || !fk.Columns.Any(c => Same(c, column))) && !(cascade && RefersBack(fk))).ToList();
        var primaryKey = def.PrimaryKey?.Any(c => Same(c, column)) == true && (cascade || DialectScope.Current == RelationalInMemoryCompatibility.PostgreSql);
        if (cascade)
        {
            foreach (var other in OtherTablesReferencing(table))
            {
                var kept = other.Def.ForeignKeys.Where(fk => !Same(fk.PrincipalTable, table) || !fk.PrincipalColumns.Any(c => Same(c, column))).ToList();
                Install(other.WithDefinition(Define(other.Def, foreignKeys: kept)));
            }
        }

        var updated = Define(def, indexes: indexes, checks: checks, foreignKeys: foreignKeys);
        if (primaryKey && !OtherTablesReferencing(table).Any(t => t.Def.ForeignKeys.Any(fk => Same(fk.PrincipalTable, table)))
            && !updated.ForeignKeys.Any(RefersBack))
        {
            updated = new TableDef(updated.Name, updated.Columns, null, updated.ForeignKeys, updated.Checks, updated.Indexes) { Versioning = updated.Versioning };
        }

        Install(_catalog.Get(table).WithDefinition(updated));
    }

    private static string RenameIn(string sql, string from, string to) => SqlText.RenameColumn(sql, from, to, DialectScope.Current);

    private static Expr Reparse(string sql) => Parser.ParseExpression(sql, DialectScope.Current);

    private static CheckDef RenameColumnIn(CheckDef check, string from, string to)
    {
        if (check.DomainColumn is { } column && Named(column, from))
        {
            check = check with { DomainColumn = to };
        }

        if (!Mentions(check.Sql, from))
        {
            return check;
        }

        var sql = RenameIn(check.Sql, from, to);
        return check with { Sql = sql, Expression = check.Expression is null ? null : Reparse(sql) };
    }

    private static IndexDef RenameColumnIn(IndexDef index, string from, string to)
    {
        if (index.FilterSql is null || !Mentions(index.FilterSql, from))
        {
            return index;
        }

        var sql = RenameIn(index.FilterSql, from, to);
        return index with { FilterSql = sql, Filter = Reparse(sql) };
    }

    private static ColumnDef RenameColumnIn(ColumnDef column, string from, string to)
    {
        if (column.GeneratedSql is null || !Mentions(column.GeneratedSql, from))
        {
            return column;
        }

        var sql = RenameIn(column.GeneratedSql, from, to);
        return column with { GeneratedSql = sql, Generated = Reparse(sql) };
    }

    /// <summary>Removes the checks a column took from its domain.</summary>
    public void RemoveDomainChecks(string table, string column)
    {
        var current = _catalog.Get(table);
        var kept = current.Def.Checks.Where(c => c.DomainColumn is null || !Named(c.DomainColumn, column)).ToList();
        if (kept.Count != current.Def.Checks.Count)
        {
            Install(current.WithDefinition(Define(current.Def, checks: kept)));
        }
    }

    private void DropUnique(string table, DropUniqueAction action)
    {
        var current = _catalog.Get(table);
        var index = current.Def.Indexes.FirstOrDefault(i => i.Unique && i.Columns.Length == action.Columns.Length
                && i.Columns.All(c => action.Columns.Any(a => Same(a, c))))
            ?? throw NotFound($"No unique constraint on ({string.Join(", ", action.Columns)}) of {table}.");
        Install(current.WithDefinition(Define(current.Def, indexes: current.Def.Indexes.Where(i => !ReferenceEquals(i, index)).ToList())));
    }

    private void UseIndex(string table, UsingIndexAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        var index = def.Indexes.FirstOrDefault(i => Named(i.Name, action.Index)) ?? throw NotFound($"No such index: {action.Index}.");
        if (!index.Unique || index.FilterSql is not null)
        {
            throw NotSupported($"Index {index.Name} is not a unique index over whole columns.");
        }

        if (action.Primary)
        {
            AddPrimaryKey(table, index.Columns, KeyTiming.Immediate);
            current = _catalog.Get(table);
            Install(current.WithDefinition(Define(current.Def, indexes: current.Def.Indexes.Where(i => !Named(i.Name, action.Index)).ToList())));
        }
        else if (action.Name is not null && !Named(index.Name, action.Name))
        {
            RenameIndex(table, new RenameIndexAction(action.Index, action.Name));
        }
    }

    private void SetExpression(string table, SetExpressionAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        var index = ColumnIndexOrThrow(def, action.Column);
        var column = def.Columns[index];
        if (column.Generated is null)
        {
            if (action.IfExists)
            {
                return;
            }

            throw NotSupported($"Column {column.Name} of {table} is not a generated column.");
        }

        var changed = column with { Generated = action.Expression, GeneratedSql = action.Sql };
        var updated = Define(def, columns: Replaced(def, index, _ => changed));
        if (action.Expression is not { } expression)
        {
            Install(current.WithDefinition(updated));
            return;
        }

        var scope = RowEvaluator.ScopeOf(updated);
        Install(Rebuild(current, updated, row =>
        {
            var copy = (object?[])row.Clone();
            var value = Evaluator.Eval(expression, new EvalContext(scope, row, NoParameters, runner: null));
            copy[index] = SqlValue.Coerce(value, column.Affinity, column.Name, column.MaxLength);
            return copy;
        }));
    }

    /// <summary>Exchanges the columns, constraints and rows of two tables, which keep their names.</summary>
    private void Swap(string table, SwapAction action)
    {
        var first = _catalog.Get(table);
        var second = _catalog.Get(action.Other);
        RefuseForeignKeys(first, "swapped");
        RefuseForeignKeys(second, "swapped");
        _catalog.Remove(first.Def.Name);
        _catalog.Remove(second.Def.Name);
        _catalog.Add(second.WithDefinition(Define(second.Def, name: first.Def.Name)));
        _catalog.Add(first.WithDefinition(Define(first.Def, name: second.Def.Name)));
    }

    private void Switch(string table, SwitchAction action)
    {
        var source = _catalog.Get(table);
        var target = _catalog.Get(action.Target);
        RefuseForeignKeys(source, "switched");
        RefuseForeignKeys(target, "switched");
        var same = source.Def.Columns.Count == target.Def.Columns.Count
            && source.Def.Columns.Zip(target.Def.Columns).All(p => Named(p.First.Name, p.Second.Name) && p.First.Affinity == p.Second.Affinity);
        if (!same || target.Rows.Count > 0)
        {
            throw NotSupported($"SWITCH needs an empty table with the columns of {table}: {action.Target}.");
        }

        var into = _catalog.GetForWrite(action.Target);
        foreach (var row in source.Rows.Values.ToList())
        {
            RefuseRowFor(into.Def, row);
            into.Insert((object?[])row.Clone());
        }

        _catalog.GetForWrite(table).Truncate(restartIdentity: false);
    }

    private static void RefuseRowFor(TableDef def, object?[] row)
    {
        for (var i = 0; i < def.Columns.Count; i++)
        {
            if (def.Columns[i].NotNull && row[i] is null)
            {
                throw NotNullViolation($"NOT NULL constraint failed: {def.Name}.{def.Columns[i].Name}.");
            }
        }

        var failed = def.Checks.FirstOrDefault(c => Dialect.EnforcesChecks(DialectScope.Current) && !c.Disabled
            && c.Expression is { } expression && RowEvaluator.Predicate(expression, def, row) == false);
        if (failed is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.CheckViolation, $"Check constraint {failed.Name} is violated by a row moved to {def.Name}.");
        }
    }

    private void RefuseForeignKeys(TableData table, string verb)
    {
        if (table.Def.ForeignKeys.Count > 0 || OtherTablesReferencing(table.Def.Name).Count > 0)
        {
            throw NotSupported($"Table {table.Def.Name} has foreign keys, so it cannot be {verb}.");
        }
    }

    public void RenameDomain(string table, string from, string to)
    {
        var current = _catalog.Get(table);
        if (current.Def.Columns.Any(c => from.Equals(c.Domain, StringComparison.OrdinalIgnoreCase)))
        {
            var columns = current.Def.Columns.Select(c => from.Equals(c.Domain, StringComparison.OrdinalIgnoreCase) ? c with { Domain = to } : c).ToList();
            Install(current.WithDefinition(Define(current.Def, columns: columns)));
        }
    }
}
