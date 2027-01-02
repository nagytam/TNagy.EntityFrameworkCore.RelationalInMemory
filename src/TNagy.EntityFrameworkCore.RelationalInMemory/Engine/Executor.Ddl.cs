using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>CREATE TABLE ... LIKE, ALTER SCHEMA, ALTER POLICY and SQL Server's security policies.</summary>
internal sealed partial class Executor
{
    /// <summary>Above zero while a security predicate runs, so that its own reads are not filtered again.</summary>
    private int _inPredicate;

    private static RelationalInMemoryException Invalid(string message) => new(RelationalInMemoryErrorCode.InvalidValue, message);

    private static RelationalInMemoryException Missing(string message) => new(RelationalInMemoryErrorCode.NotFound, message);

    /// <summary>The table with the columns and, when asked for, the constraints of the tables named by LIKE.</summary>
    private TableDef ExpandLike(CreateTableStmt s)
    {
        var definition = s.Definition;
        var columns = definition.Columns.ToList();
        var checks = definition.Checks.ToList();
        var indexes = definition.Indexes.ToList();
        var primaryKey = definition.PrimaryKey;
        var added = 0;
        foreach (var like in s.Like)
        {
            var source = _catalog.Get(like.Source).Def;
            var copied = source.Columns.Select(c => c with
            {
                Autoincrement = like.Identity && c.Autoincrement,
                Default = like.Defaults ? c.Default : null,
                DefaultSql = like.Defaults ? c.DefaultSql : null,
                OnUpdate = like.Defaults ? c.OnUpdate : null,
                Generated = like.Generated ? c.Generated : null,
                GeneratedSql = like.Generated ? c.GeneratedSql : null,
            }).ToList();
            columns.InsertRange(like.Position + added, copied);
            added += copied.Count;
            if (like.Constraints)
            {
                checks.AddRange(source.Checks.Select(c => c with { Name = $"{definition.Name}_{c.Name}" }));
            }

            if (like.Indexes)
            {
                primaryKey ??= source.PrimaryKey;
                indexes.AddRange(source.Indexes.Select(i => i with { Name = $"{definition.Name}_{i.Name}" }));
            }
        }

        if (columns.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
        {
            throw Invalid($"Duplicate column name: {duplicate.Key}");
        }

        return new TableDef(definition.Name, columns, primaryKey, definition.ForeignKeys, checks, indexes) { Versioning = definition.Versioning, WithoutRowId = definition.WithoutRowId, PrimaryKeyTiming = definition.PrimaryKeyTiming };
    }

    private QueryResult AlterSchema(AlterSchemaStmt s)
    {
        if (s.Transfer is { } name)
        {
            var bare = name[(name.LastIndexOf('.') + 1)..];
            var target = s.Schema.ToUpperInvariant() is "DBO" or "PUBLIC" or "MAIN" ? bare : $"{s.Schema}.{bare}";
            return AlterTable(new AlterTableStmt(_catalog.Get(name).Def.Name, [new RenameTableAction(target)]));
        }

        if (s.RenameTo is not { } to)
        {
            return QueryResult.Empty();
        }

        var prefix = s.Schema + ".";
        bool Inside(string value) => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        var others = _catalog.Objects.Any(o => o switch
        {
            ViewDef view => Inside(view.Name),
            ProcedureDef procedure => Inside(procedure.Name),
            FunctionDef function => Inside(function.Name),
            _ => false,
        });
        if (others)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Schema {s.Schema} has views or routines, so it cannot be renamed.");
        }

        foreach (var table in _catalog.Tables.Select(t => t.Def.Name).Where(Inside).ToList())
        {
            AlterTable(new AlterTableStmt(table, [new RenameTableAction($"{to}.{table[prefix.Length..]}")]));
        }

        MoveGrants("schema::" + s.Schema, "schema::" + to);

        return QueryResult.Empty();
    }

    private QueryResult AlterPolicy(AlterPolicyStmt s)
    {
        var table = _catalog.Get(s.Table).Def.Name;
        var key = $"policy:{table}:{s.Name}";
        var policy = _catalog.FindObject(key) as PolicyDef ?? throw Missing($"No policy {s.Name} on {table}.");
        if (s.NewName is { } renamed)
        {
            if (_catalog.FindObject($"policy:{table}:{renamed}") is not null)
            {
                throw Invalid($"There is already a policy {renamed} on {table}.");
            }

            _catalog.SetObject(key, null);
            _catalog.SetObject($"policy:{table}:{renamed}", policy with { Name = renamed });
            return QueryResult.Empty();
        }

        if ((policy.Command == "INSERT" && s.Using is not null) || (policy.Command is "SELECT" or "DELETE" && s.Check is not null))
        {
            throw Invalid($"A {policy.Command} policy cannot have that expression.");
        }

        var roles = policy.Roles;
        if (s.Roles is { } named)
        {
            foreach (var role in named.Where(r => !r.Equals("public", StringComparison.OrdinalIgnoreCase)))
            {
                Existing(role);
            }

            roles = named.Contains("public", StringComparer.OrdinalIgnoreCase) ? [] : named;
        }

        _catalog.SetObject(key, policy with
        {
            Roles = roles,
            Using = s.Using ?? policy.Using,
            UsingSql = s.UsingSql ?? policy.UsingSql,
            Check = s.Check ?? policy.Check,
            CheckSql = s.CheckSql ?? policy.CheckSql,
        });
        return QueryResult.Empty();
    }

    // ---- security policies ----

    private QueryResult ChangeSecurityPolicy(SecurityPolicyStmt s)
    {
        var key = "secpolicy:" + s.Name;
        var existing = _catalog.FindObject(key) as SecurityPolicyDef;
        if (s.Create && existing is not null)
        {
            throw Invalid($"There is already a security policy named {s.Name}.");
        }

        if (!s.Create && existing is null)
        {
            throw Missing($"No security policy named {s.Name}.");
        }

        var predicates = existing?.Predicates.ToList() ?? [];
        foreach (var (verb, predicate) in s.Changes)
        {
            var table = _catalog.Get(predicate.Table).Def;
            bool Same(SecurityPredicate p) => p.Filter == predicate.Filter && p.Operation == predicate.Operation
                && p.Table.Equals(table.Name, StringComparison.OrdinalIgnoreCase);
            var found = predicates.FindIndex(Same);
            if (verb == "ADD" ? found >= 0 : found < 0)
            {
                throw Invalid(verb == "ADD" ? $"There is already such a predicate on {table.Name}." : $"No such predicate on {table.Name}.");
            }

            if (verb == "DROP")
            {
                predicates.RemoveAt(found);
                continue;
            }

            var function = _catalog.FindObject("function:" + predicate.Function) as FunctionDef;
            if (function?.Columns is null || function.Parameters.Count != predicate.Arguments.Count)
            {
                throw Invalid($"A predicate needs a table function with {predicate.Arguments.Count} parameter(s): {predicate.Function}.");
            }

            foreach (var column in predicate.Arguments.OfType<ColumnRef>())
            {
                ColumnIndex(table, column.Column);
            }

            var resolved = predicate with { Table = table.Name, Function = function.Name };
            if (found >= 0)
            {
                predicates[found] = resolved;
            }
            else
            {
                predicates.Add(resolved);
            }
        }

        _catalog.SetObject(key, new SecurityPolicyDef(s.Name, predicates, s.State ?? existing?.Enabled ?? true, existing?.Ordinal ?? _catalog.NextOrdinal()));
        return QueryResult.Empty();
    }

    private QueryResult DropSecurityPolicy(DropSecurityPolicyStmt s)
    {
        var key = "secpolicy:" + s.Name;
        if (_catalog.FindObject(key) is null && !s.IfExists)
        {
            throw Missing($"No security policy named {s.Name}.");
        }

        _catalog.SetObject(key, null);
        return QueryResult.Empty();
    }

    private IEnumerable<SecurityPredicate> Predicates(string table) =>
        _inPredicate > 0 || ConnectionState?.IgnoreSecurityPolicies == true
            ? []
            : _catalog.Objects.OfType<SecurityPolicyDef>().Where(p => p.Enabled).SelectMany(p => p.Predicates)
                .Where(p => p.Table.Equals(table, StringComparison.OrdinalIgnoreCase));

    private bool Holds(SecurityPredicate predicate, TableDef def, object?[] row)
    {
        var function = _catalog.FindObject("function:" + predicate.Function) as FunctionDef
            ?? throw Missing($"No function named {predicate.Function}.");
        var context = new EvalContext(RowEvaluator.ScopeOf(def), row.Length > def.Columns.Count ? row[..def.Columns.Count] : row, _parameters, this);
        var args = predicate.Arguments.Select(a => Evaluator.Eval(a, context)).ToArray();
        _inPredicate++;
        _elevated++;
        try
        {
            return RunTableFunction(function, args).Count > 0;
        }
        finally
        {
            _inPredicate--;
            _elevated--;
        }
    }

    /// <summary>The filter predicates of a table as one test, or null when there are none. They apply to every user.</summary>
    private Func<object?[], bool>? FilterPredicates(TableDef def)
    {
        var filters = Predicates(def.Name).Where(p => p.Filter).ToList();
        return filters.Count == 0 ? null : row => filters.All(p => Holds(p, def, row));
    }

    /// <summary>Refuses a write that a block predicate does not allow. A predicate without an operation covers all four.</summary>
    private void CheckBlockPredicates(TableDef def, object?[] row, string operation)
    {
        foreach (var predicate in Predicates(def.Name).Where(p => !p.Filter && (p.Operation is null || p.Operation == operation)).ToList())
        {
            if (!Holds(predicate, def, row))
            {
                throw Denied($"A block predicate of table {def.Name} does not allow this {operation[(operation.IndexOf(' ') + 1)..].ToLowerInvariant()}.");
            }
        }
    }

    private bool HasSecurityPredicate(string table) =>
        _catalog.Objects.OfType<SecurityPolicyDef>().Any(p => p.Predicates.Any(x => x.Table.Equals(table, StringComparison.OrdinalIgnoreCase)));

    private QueryResult SetSessionContext(SessionContextStmt s)
    {
        var key = Convert.ToString(Value(s.Key), System.Globalization.CultureInfo.InvariantCulture)
            ?? throw Invalid("A session context key cannot be NULL.");
        var readOnly = s.ReadOnly is { } flag && Value(flag) is { } set && Convert.ToInt64(set, System.Globalization.CultureInfo.InvariantCulture) != 0;
        if (Session.ReadOnlyContext.Contains(key))
        {
            throw Denied($"The session context key {key} is read-only.");
        }

        Session.Context[key] = Value(s.Value);
        if (readOnly)
        {
            Session.ReadOnlyContext.Add(key);
        }

        return QueryResult.Empty();
    }
}
