using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Disabling, enabling and validating constraints and triggers.</summary>
internal sealed partial class AlterTableRunner
{
    /// <summary>A deferrable key has no map that refuses duplicates, so adding one checks the rows here.</summary>
    private static void CheckUnique(TableData table, string[] columns, string name, KeyTiming timing)
    {
        if (timing != KeyTiming.Immediate && Dialect.EnforcesKeys(DialectScope.Current))
        {
            foreach (var row in table.Rows.Values)
            {
                table.CheckDuplicate(name, columns, row);
            }
        }
    }

    private void SetConstraintState(string table, ConstraintStateAction action)
    {
        var current = _catalog.Get(table);
        var def = current.Def;
        bool Matches(string? name) => action.Name is null || Named(name, action.Name);
        if (action.Name is not null && !def.Checks.Any(c => Named(c.Name, action.Name)) && !def.ForeignKeys.Any(k => Named(k.Name, action.Name)))
        {
            if (def.Indexes.Any(i => i.Unique && Named(i.Name, action.Name)))
            {
                throw NotSupported($"Only foreign keys and check constraints can be disabled, not {action.Name}.");
            }

            throw NotFound($"No foreign key or check constraint {action.Name} on {table}.");
        }

        var validate = action.Enabled && action.Validate;
        var checks = def.Checks.Select(c => !Matches(c.Name)
            ? c
            : c with { Disabled = !action.Enabled, NotValidated = !validate && (c.NotValidated || !action.Enabled) }).ToList();
        var keys = def.ForeignKeys.Select(k => !Matches(k.Name)
            ? k
            : k with { Disabled = !action.Enabled, NotValidated = !validate && (k.NotValidated || !action.Enabled) }).ToList();

        if (validate && Dialect.EnforcesChecks(DialectScope.Current))
        {
            foreach (var check in def.Checks.Where(c => Matches(c.Name) && c.Expression is not null))
            {
                if (current.Rows.Values.Any(row => RowEvaluator.Predicate(check.Expression!, def, row) == false))
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.CheckViolation,
                        $"Check constraint {check.Name} is violated by a row of {table}.");
                }
            }
        }

        if (validate && Dialect.EnforcesForeignKeys(DialectScope.Current))
        {
            foreach (var key in def.ForeignKeys.Where(k => Matches(k.Name)))
            {
                var principal = _catalog.Get(key.PrincipalTable);
                var child = key.Columns.Select(def.ColumnIndex).ToArray();
                var parent = key.PrincipalColumns.Select(principal.Def.ColumnIndex).ToArray();
                var parents = principal.Rows.Values.Select(r => parent.Select(i => r[i]).ToArray()).ToHashSet(KeyComparer.Instance);
                if (current.Rows.Values.Select(r => child.Select(i => r[i]).ToArray()).Any(v => v.All(x => x is not null) && !parents.Contains(v)))
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.ForeignKeyViolation,
                        $"Rows in {table} refer to a missing {key.PrincipalTable} row.");
                }
            }
        }

        Install(current.WithDefinition(Define(def, foreignKeys: keys, checks: checks)));
    }

    private void SetTriggerState(string table, TriggerStateAction action)
    {
        var name = _catalog.Get(table).Def.Name;
        var triggers = _catalog.Objects.OfType<TriggerDef>()
            .Where(t => Same(t.Table, name) && (action.Name is null || Same(t.Name, action.Name)))
            .ToList();
        if (action.Name is not null && triggers.Count == 0)
        {
            throw NotFound($"No trigger {action.Name} on {table}.");
        }

        foreach (var trigger in triggers)
        {
            _catalog.SetObject("trigger:" + trigger.Name, trigger with { Disabled = !action.Enabled });
        }

        if (!action.Internal)
        {
            return;
        }

        // PostgreSQL's ALL also covers the triggers that enforce foreign keys, on both sides of each key.
        var off = !action.Enabled;
        foreach (var other in _catalog.Tables.ToList())
        {
            var keys = other.Def.ForeignKeys.Select(k =>
            {
                var changed = k;
                if (Same(other.Def.Name, name))
                {
                    changed = changed with { ChildUnchecked = off };
                }

                if (Same(k.PrincipalTable, name))
                {
                    changed = changed with { ParentUnchecked = off };
                }

                // Rows written while a side was off were never checked.
                return changed == k || !off ? changed : changed with { NotValidated = true };
            }).ToList();
            if (!keys.SequenceEqual(other.Def.ForeignKeys))
            {
                Install(other.WithDefinition(Define(other.Def, foreignKeys: keys)));
            }
        }
    }
}
