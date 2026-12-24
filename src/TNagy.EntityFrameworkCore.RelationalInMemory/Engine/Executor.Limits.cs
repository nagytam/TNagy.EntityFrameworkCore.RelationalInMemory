using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Column privileges, DENY, schema, routine and sequence privileges, ownership and deferrable keys.</summary>
internal sealed partial class Executor
{
    private const string DenyPrefix = "DENY ";

    /// <summary>Marks, on PUBLIC's grant, that a privilege PUBLIC holds by default was revoked.</summary>
    private const string NotPublicPrefix = "NOPUBLIC ";

    /// <summary>The dialects in which every role may execute a new function and use the default schema.</summary>
    private static bool PublicDefaults => DialectScope.Current is not (RelationalInMemoryCompatibility.SqlServer
        or RelationalInMemoryCompatibility.AzureSynapse or RelationalInMemoryCompatibility.Sybase or RelationalInMemoryCompatibility.MySql
        or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Oracle
        or RelationalInMemoryCompatibility.Db2 or RelationalInMemoryCompatibility.Snowflake);

    /// <summary>The dialects in which a schema's objects also need USAGE on the schema.</summary>
    private static bool SchemaUsageNeeded => DialectScope.Current is RelationalInMemoryCompatibility.PostgreSql
        or RelationalInMemoryCompatibility.CockroachDb or RelationalInMemoryCompatibility.Redshift;

    /// <summary>
    /// The dialects in which a privilege on a schema (or on everything) reaches the objects inside. Elsewhere a schema has
    /// only its own privileges, such as USAGE.
    /// </summary>
    private static bool SchemaCoversObjects => DialectScope.Current is RelationalInMemoryCompatibility.SqlServer
        or RelationalInMemoryCompatibility.AzureSynapse or RelationalInMemoryCompatibility.Sybase or RelationalInMemoryCompatibility.MySql
        or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb;

    private static string SchemaOf(string name) =>
        name.LastIndexOf('.') is var dot and > 0 ? name[..dot] : string.Empty;

    private string? OwnerOf(string target) => (_catalog.FindObject("owner:" + target) as OwnerDef)?.Owner;

    private bool Owns(HashSet<string> memberships, string target) => OwnerOf(target) is { } owner && memberships.Contains(owner);

    private bool Owns(string target) => Restricted is not { } role || Owns(Memberships(role), target);

    /// <summary>Every privilege the memberships hold on any of the targets.</summary>
    private HashSet<string> Held(HashSet<string> memberships, params string[] targets)
    {
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grantee in memberships)
        {
            foreach (var target in targets)
            {
                if (_catalog.FindObject($"grant:{target}:{grantee}") is PermissionDef grant)
                {
                    held.UnionWith(grant.Privileges);
                }
            }
        }

        return held;
    }

    private static string[] TableTargets(string table) =>
        SchemaCoversObjects ? [table, PermissionDef.AllTables, "schema::" + SchemaOf(table)] : [table, PermissionDef.AllTables];

    private void DemandUsage(RoleDef role, HashSet<string> memberships, string name)
    {
        if (!SchemaUsageNeeded)
        {
            return;
        }

        var schema = SchemaOf(name);
        var target = "schema::" + schema;
        if (Held(memberships, target).Contains("USAGE") || Owns(memberships, target)
            || (schema.Length == 0 && !Held(["public"], target).Contains(NotPublicPrefix + "USAGE")))
        {
            return;
        }

        throw Denied($"Role {role.Name} has no USAGE permission on schema {(schema.Length == 0 ? "public" : schema)}.");
    }

    /// <summary>Requires the privilege on the whole table: a grant on some of its columns does not do.</summary>
    private void Demand(string table, string privilege)
    {
        if (Restricted is not { } role || table.StartsWith('@') || (_readsTransitionTables && table is "inserted" or "deleted"))
        {
            return;
        }

        var memberships = Memberships(role);
        DemandUsage(role, memberships, table);
        if (Owns(memberships, table))
        {
            return;
        }

        var held = Held(memberships, TableTargets(table));
        if (!held.Contains(privilege) || held.Any(p => p.StartsWith(DenyPrefix + privilege, StringComparison.OrdinalIgnoreCase)))
        {
            throw Denied($"Role {role.Name} has no {privilege} permission on {table}.");
        }
    }

    /// <summary>
    /// The columns of a table the current role holds the privilege on: null for every column. Throws when it holds it on
    /// none.
    /// </summary>
    private HashSet<string>? Allowed(TableDef def, string privilege)
    {
        if (Restricted is not { } role || def.Name.StartsWith('@') || (_readsTransitionTables && def.Name is "inserted" or "deleted"))
        {
            return null;
        }

        var memberships = Memberships(role);
        DemandUsage(role, memberships, def.Name);
        if (Owns(memberships, def.Name))
        {
            return null;
        }

        var held = Held(memberships, TableTargets(def.Name));
        var columns = def.Columns.Select(c => c.Name).Where(c =>
            (held.Contains(privilege) || held.Contains($"{privilege}({c})"))
            && !held.Contains(DenyPrefix + privilege) && !held.Contains($"{DenyPrefix}{privilege}({c})"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (columns.Count == 0)
        {
            throw Denied($"Role {role.Name} has no {privilege} permission on {def.Name}.");
        }

        return columns.Count == def.Columns.Count ? null : columns;
    }

    private void DemandColumns(TableDef def, HashSet<string>? allowed, IEnumerable<int> columns, string privilege)
    {
        if (allowed is null)
        {
            return;
        }

        foreach (var column in columns)
        {
            if (!allowed.Contains(def.Columns[column].Name))
            {
                throw Denied($"The current role has no {privilege} permission on column {def.Columns[column].Name} of {def.Name}.");
            }
        }
    }

    private static void DemandColumn(ScopeColumn column)
    {
        if (column.Denied)
        {
            throw Denied($"The current role has no permission to read column {column.Column}.");
        }
    }

    /// <summary>The scope of a table's columns for reading: a column the role may not SELECT refuses when it is named.</summary>
    private Scope ReadScope(TableDef def, Scope scope)
    {
        if (Restricted is null)
        {
            return scope;
        }

        HashSet<string>? allowed;
        try
        {
            allowed = Allowed(def, "SELECT");
        }
        catch (RelationalInMemoryException exception) when (exception.Code == RelationalInMemoryErrorCode.PermissionDenied)
        {
            allowed = [];
        }

        return allowed is null ? scope : new Scope(scope.Columns.Select(c => c with { Denied = !allowed.Contains(c.Column) }).ToList());
    }

    /// <summary>Marks the columns the role may not read, and takes their values out of the rows as well.</summary>
    private static (Scope Scope, List<object?[]> Rows) Masked(Scope scope, List<object?[]> rows, HashSet<string> allowed)
    {
        var masked = scope.Columns.Select(c => c with { Denied = !allowed.Contains(c.Column) }).ToList();
        // A row may be the stored one, so the values are taken out of a copy.
        var copies = rows.Select(row => row.Select((value, i) => i < masked.Count && masked[i].Denied ? null : value).ToArray()).ToList();
        return (new Scope(masked), copies);
    }

    private void DemandExecute(string routine)
    {
        if (Restricted is not { } role)
        {
            return;
        }

        var memberships = Memberships(role);
        DemandUsage(role, memberships, routine);
        var target = "routine::" + routine;
        if (Owns(memberships, target))
        {
            return;
        }

        string[] targets = SchemaCoversObjects
            ? [target, "routine::*", PermissionDef.AllTables, "schema::" + SchemaOf(routine)]
            : [target, "routine::*", PermissionDef.AllTables];
        var held = Held(memberships, targets);
        if (!held.Contains(DenyPrefix + "EXECUTE")
            && (held.Contains("EXECUTE") || (PublicDefaults && !Held(["public"], targets).Contains(NotPublicPrefix + "EXECUTE"))))
        {
            return;
        }

        throw Denied($"Role {role.Name} has no EXECUTE permission on {routine}.");
    }

    /// <summary>
    /// NEXTVAL takes USAGE or UPDATE on the sequence and CURRVAL takes USAGE or SELECT, as in PostgreSQL. Oracle grants
    /// both with SELECT.
    /// </summary>
    private void DemandSequence(string name, string privilege)
    {
        if (Restricted is not { } role)
        {
            return;
        }

        var memberships = Memberships(role);
        DemandUsage(role, memberships, name);
        var target = "sequence::" + name;
        if (Owns(memberships, target))
        {
            return;
        }

        var held = Held(memberships, target, "sequence::*", SchemaCoversObjects ? "schema::" + SchemaOf(name) : target);
        var oracle = DialectScope.Current == RelationalInMemoryCompatibility.Oracle;
        if (!held.Contains(DenyPrefix + privilege) && !held.Contains(DenyPrefix + "USAGE")
            && (held.Contains("USAGE") || held.Contains(privilege) || (oracle && held.Contains("SELECT"))))
        {
            return;
        }

        throw Denied($"Role {role.Name} has no permission on sequence {name}.");
    }

    /// <summary>Whether a restricted role may run this statement because it owns what the statement changes.</summary>
    private bool OwnerMayRun(Statement statement)
    {
        if (Restricted is not { } role)
        {
            return false;
        }

        var memberships = Memberships(role);
        bool Table(string name) => _catalog.Find(name) is { } table && Owns(memberships, table.Def.Name);
        return statement switch
        {
            DropTableStmt drop => Table(drop.Table),
            RowSecurityStmt security => Table(security.Table),
            ForceRowSecurityStmt force => Table(force.Table),
            PermissionStmt permission => permission.Objects.All(name => Target(name, permission.Kind) is { } target && Owns(memberships, target)),
            _ => false,
        };
    }

    // ---- what a GRANT names ----

    /// <summary>The key under which the privileges on a named object are kept, or null when there is no such object.</summary>
    private string? Target(string name, PermissionKind kind)
    {
        if (name == PermissionDef.AllTables)
        {
            return name;
        }

        string? Routine() => (_catalog.FindObject("procedure:" + name) as ProcedureDef)?.Name ?? (_catalog.FindObject("function:" + name) as FunctionDef)?.Name;
        switch (kind)
        {
            case PermissionKind.Schema:
                return "schema::" + (name is "*" || !IsDefaultSchemaName(name) ? name : string.Empty);
            case PermissionKind.Sequence:
                return name == "*" || _catalog.Sequences.Contains(name) ? "sequence::" + name : null;
            case PermissionKind.Routine:
                return name == "*" ? "routine::*" : Routine() is { } named ? "routine::" + named : null;
            default:
                return _catalog.FindObject("view:" + name) is ViewDef view ? view.Name
                    : _catalog.Find(name) is { } table ? table.Def.Name
                    : Routine() is { } routine ? "routine::" + routine
                    : _catalog.Sequences.Contains(name) ? "sequence::" + name
                    : null;
        }
    }

    private static bool IsDefaultSchemaName(string schema) =>
        schema.Equals("dbo", StringComparison.OrdinalIgnoreCase) || schema.Equals("public", StringComparison.OrdinalIgnoreCase)
        || schema.Equals("main", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] ColumnPrivileges = ["SELECT", "INSERT", "UPDATE", "REFERENCES"];

    private QueryResult Permission(PermissionStmt s)
    {
        foreach (var name in s.Objects)
        {
            var target = Target(name, s.Kind)
                ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No object named {name}.");
            var privileges = PrivilegesFor(s, target);
            if (privileges.Count == 0)
            {
                continue;
            }

            foreach (var grantee in s.Grantees)
            {
                var toPublic = grantee.Equals("public", StringComparison.OrdinalIgnoreCase);
                var to = toPublic ? "public" : Existing(grantee).Name;
                Change(target, to, held =>
                {
                    foreach (var privilege in privileges)
                    {
                        Apply(held, privilege, s, toPublic, target);
                    }
                });

                // Revoking on every table also takes the privilege from the grants on single tables.
                if (!s.Grant && !s.Deny && target == PermissionDef.AllTables)
                {
                    foreach (var single in _catalog.Objects.OfType<PermissionDef>().Where(g => g.Grantee.Equals(to, StringComparison.OrdinalIgnoreCase)
                        && g.Object != PermissionDef.AllTables && (!g.Object.Contains("::", StringComparison.Ordinal) || privileges.Contains("EXECUTE"))).ToList())
                    {
                        Change(single.Object, to, held =>
                        {
                            foreach (var privilege in privileges)
                            {
                                Apply(held, privilege, s, toPublic: false, single.Object);
                            }
                        });
                    }
                }
            }
        }

        return QueryResult.Empty();
    }

    private void Change(string target, string grantee, Action<HashSet<string>> change)
    {
        var key = $"grant:{target}:{grantee}";
        var existing = (PermissionDef?)_catalog.FindObject(key);
        var held = new HashSet<string>(existing?.Privileges ?? [], StringComparer.OrdinalIgnoreCase);
        change(held);
        _catalog.SetObject(key, held.Count == 0
            ? null
            : new PermissionDef(target, grantee, held.Order(StringComparer.Ordinal).ToList(), existing?.Ordinal ?? _catalog.NextOrdinal()));
    }

    private static void Apply(HashSet<string> held, string privilege, PermissionStmt s, bool toPublic, string target)
    {
        // A privilege without a column list also covers the grants on single columns.
        void Remove(string entry)
        {
            held.Remove(entry);
            if (!entry.Contains('('))
            {
                held.RemoveWhere(p => p.StartsWith(entry + "(", StringComparison.OrdinalIgnoreCase));
            }
        }

        var byDefault = toPublic && PublicDefaults
            && (target.StartsWith("routine::", StringComparison.Ordinal) ? privilege == "EXECUTE" : target == "schema::" && privilege == "USAGE");
        if (s.Deny)
        {
            Remove(privilege);
            held.Add(DenyPrefix + privilege);
        }
        else if (s.Grant)
        {
            Remove(DenyPrefix + privilege);
            held.Remove(NotPublicPrefix + privilege);
            held.Add(privilege);
        }
        else
        {
            Remove(privilege);
            Remove(DenyPrefix + privilege);
            if (byDefault)
            {
                held.Add(NotPublicPrefix + privilege);
            }
        }
    }

    /// <summary>The entries a GRANT, REVOKE or DENY stands for on one object.</summary>
    private List<string> PrivilegesFor(PermissionStmt s, string target)
    {
        var routine = target.StartsWith("routine::", StringComparison.Ordinal);
        var sequence = target.StartsWith("sequence::", StringComparison.Ordinal);
        var schema = target.StartsWith("schema::", StringComparison.Ordinal);
        var table = _catalog.Find(target);
        var result = new List<string>();
        for (var i = 0; i < s.Privileges.Count; i++)
        {
            var privilege = s.Privileges[i];
            var columns = s.Columns?[i];
            var names = new List<string>();
            if (privilege == "ALL")
            {
                names.AddRange(routine ? ["EXECUTE"]
                    : sequence ? ["USAGE", "SELECT", "UPDATE"]
                    : schema && !SchemaCoversObjects ? ["USAGE"]
                    : columns is not null ? ColumnPrivileges
                    : TablePrivileges);
                // In SQL Server and MySQL, everything on a schema or on the whole database includes running its routines.
                if ((schema || target == PermissionDef.AllTables) && SchemaCoversObjects)
                {
                    names.Add("EXECUTE");
                }
            }
            else if (routine ? privilege == "EXECUTE"
                : sequence ? privilege is "USAGE" or "SELECT" or "UPDATE"
                : schema ? privilege == "USAGE" || (SchemaCoversObjects && (privilege == "EXECUTE" || TablePrivileges.Contains(privilege)))
                : TablePrivileges.Contains(privilege) || (privilege == "EXECUTE" && target == PermissionDef.AllTables))
            {
                names.Add(privilege);
            }
            else if (privilege == "USAGE" && target == PermissionDef.AllTables)
            {
                // MySQL's "no privileges".
            }
            else if (privilege is not ("CONNECT" or "SHOW" or "CREATE" or "EXECUTE" or "USAGE"))
            {
                // CREATE is left out: only the superuser and owners change the schema.
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"The privilege {privilege} is not supported on {target}.");
            }

            if (columns is null)
            {
                result.AddRange(names);
                continue;
            }

            if (table is null || names.Any(n => !ColumnPrivileges.Contains(n)))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported,
                    "Privileges on columns are SELECT, INSERT, UPDATE or REFERENCES on a table.");
            }

            foreach (var column in columns)
            {
                var found = table.Def.Columns[ColumnIndex(table.Def, column)].Name;
                result.AddRange(names.Select(n => $"{n}({found})"));
            }
        }

        return result;
    }

    /// <summary>A renamed column keeps its grants, and a dropped one loses them, so a later column of its name gets none.</summary>
    private void MoveColumnGrants(string table, string from, string? to)
    {
        var suffix = $"({from})";
        foreach (var grant in _catalog.Objects.OfType<PermissionDef>().Where(g => g.Object.Equals(table, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var privileges = grant.Privileges
                .Select(p => !p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? p : to is null ? null : p[..^suffix.Length] + $"({to})")
                .OfType<string>()
                .ToList();
            _catalog.SetObject($"grant:{grant.Object}:{grant.Grantee}", privileges.Count == 0 ? null : grant with { Privileges = privileges });
        }
    }

    // ---- ownership ----

    private QueryResult ChangeOwner(ChangeOwnerStmt s)
    {
        var target = Target(s.Object, s.Kind)
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No object named {s.Object}.");
        SetOwner(target, s.Owner);
        return QueryResult.Empty();
    }

    /// <summary>The superuser's names, and CURRENT_USER, hand the object back to the superuser.</summary>
    private void SetOwner(string target, string owner)
    {
        if (owner.ToUpperInvariant() is "CURRENT_USER" or "CURRENT_ROLE" or "SESSION_USER")
        {
            owner = ConnectionState?.Role ?? "postgres";
        }

        if (Role(owner) is null && owner.ToUpperInvariant() is "POSTGRES" or "DBO" or "ROOT" or "SA" or "SYS" or "SYSTEM")
        {
            _catalog.SetObject("owner:" + target, null);
            return;
        }

        _catalog.SetObject("owner:" + target, new OwnerDef(target, Existing(owner).Name, _catalog.NextOrdinal()));
    }

    private QueryResult ForceRowSecurity(ForceRowSecurityStmt s)
    {
        var table = _catalog.Get(s.Table).Def.Name;
        var existing = _catalog.FindObject("rls:" + table) as RowSecurityDef;
        var updated = (existing ?? new RowSecurityDef(table, _catalog.NextOrdinal()) { Enabled = false }) with { Force = s.Force };
        _catalog.SetObject("rls:" + table, updated.Enabled || updated.Force ? updated : null);
        return QueryResult.Empty();
    }

    // ---- renaming a table with row level security ----

    /// <summary>Moves the row level security of a renamed table. A policy that writes the old name in its condition stops the rename.</summary>
    private void MoveRowSecurity(string from, string to)
    {
        if (_catalog.FindObject("rls:" + from) is RowSecurityDef security)
        {
            _catalog.SetObject("rls:" + from, null);
            _catalog.SetObject("rls:" + to, security with { Table = to });
        }

        foreach (var policy in _catalog.Objects.OfType<PolicyDef>().Where(p => p.Table.Equals(from, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _catalog.SetObject($"policy:{policy.Table}:{policy.Name}", null);
            _catalog.SetObject($"policy:{to}:{policy.Name}", policy with { Table = to });
        }

        foreach (var policy in _catalog.Objects.OfType<SecurityPolicyDef>().ToList())
        {
            if (policy.Predicates.Any(p => p.Table.Equals(from, StringComparison.OrdinalIgnoreCase)))
            {
                var predicates = policy.Predicates.Select(p => p.Table.Equals(from, StringComparison.OrdinalIgnoreCase) ? p with { Table = to } : p).ToList();
                _catalog.SetObject("secpolicy:" + policy.Name, policy with { Predicates = predicates });
            }
        }
    }

    private bool NamedByAPolicy(string table)
    {
        var pattern = @"(?<![\w])" + System.Text.RegularExpressions.Regex.Escape(table) + @"(?![\w])";
        var conditions = _catalog.Objects.OfType<PolicyDef>().SelectMany(p => new[] { p.UsingSql, p.CheckSql })
            .Concat(_catalog.Objects.OfType<SecurityPolicyDef>().SelectMany(p => p.Predicates).SelectMany(p => p.ArgumentSql));
        return conditions.Any(sql => sql is not null && System.Text.RegularExpressions.Regex.IsMatch(sql, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    // ---- disabled constraints and deferrable keys ----

    /// <summary>Whether a write skips a constraint. A restore writes back rows that were never checked against a NOT VALID one.</summary>
    private bool Unenforced(bool disabled, bool notValidated) => disabled || (notValidated && ConnectionState?.IgnoreSecurityPolicies == true);

    /// <summary>The deferrable keys, immediate or deferred, of the rows this statement wrote.</summary>
    private void CheckDeferrableKeys()
    {
        foreach (var (def, row) in _writtenRows)
        {
            if (_catalog.Find(def.Name) is { } table)
            {
                CheckKeys(table, row, timing => timing == KeyTiming.DeferrableImmediate || (timing == KeyTiming.DeferrableDeferred && !DeferForeignKeys));
            }
        }
    }

    /// <summary>The checks a commit makes for the keys declared DEFERRABLE INITIALLY DEFERRED.</summary>
    internal void CheckDeferredKeys()
    {
        foreach (var table in _catalog.Tables)
        {
            if (table.Def.PrimaryKeyTiming == KeyTiming.DeferrableDeferred || table.Def.Indexes.Any(i => i.Timing == KeyTiming.DeferrableDeferred))
            {
                foreach (var row in table.Rows.Values)
                {
                    CheckKeys(table, row, timing => timing == KeyTiming.DeferrableDeferred);
                }
            }
        }
    }

    private static void CheckKeys(TableData table, object?[] row, Func<KeyTiming, bool> due)
    {
        var def = table.Def;
        if (def.PrimaryKey is not null && due(def.PrimaryKeyTiming))
        {
            table.CheckDuplicate(TableData.PrimaryKeyMap, def.PrimaryKey, row);
        }

        foreach (var index in def.Indexes)
        {
            if (index.Unique && due(index.Timing))
            {
                table.CheckDuplicate(index.Name, index.Columns, row);
            }
        }
    }
}
