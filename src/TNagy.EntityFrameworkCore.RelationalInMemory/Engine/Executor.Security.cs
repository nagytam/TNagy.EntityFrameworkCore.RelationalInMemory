using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// Privileges and row level security. A connection starts as the superuser, who may do everything; SET ROLE, SET SESSION
/// AUTHORIZATION and EXECUTE AS USER switch to a role, which then has only what was granted to it, to a role it belongs to,
/// or to PUBLIC.
/// </summary>
internal sealed partial class Executor
{
    /// <summary>Above zero while the engine reads or writes on its own behalf: a view, a policy, a referential action.</summary>
    private int _elevated;

    /// <summary>The inserted and deleted tables of a statement trigger, which any role may read.</summary>
    private bool _readsTransitionTables;

    private static RelationalInMemoryException Denied(string message) => new(RelationalInMemoryErrorCode.PermissionDenied, message);

    private RoleDef? Role(string name) => _catalog.FindObject("role:" + name) as RoleDef;

    /// <summary>The current role when its privileges must be checked; null for the superuser.</summary>
    private RoleDef? Restricted =>
        _elevated == 0 && ConnectionState?.Role is { } name
            // A role that was dropped keeps no rights at all.
            ? Role(name) is { } role ? role.Superuser ? null : role : new RoleDef(name, false, false, [])
            : null;

    /// <summary>The role, every role it is a member of, and PUBLIC.</summary>
    private HashSet<string> Memberships(RoleDef role)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "public" };
        var pending = new Stack<string>([role.Name]);
        while (pending.TryPop(out var name))
        {
            if (names.Add(name) && Role(name) is { } found)
            {
                foreach (var parent in found.MemberOf)
                {
                    pending.Push(parent);
                }
            }
        }

        return names;
    }

    private void Demand(string table, string privilege)
    {
        // A table variable belongs to the batch that declares it.
        if (table.StartsWith('@'))
        {
            return;
        }

        if (Restricted is not { } role || (_readsTransitionTables && table is "inserted" or "deleted"))
        {
            return;
        }

        var granted = Memberships(role).Any(grantee => new[] { table, PermissionDef.AllTables }.Any(name =>
            _catalog.FindObject($"grant:{name}:{grantee}") is PermissionDef grant && grant.Privileges.Contains(privilege)));
        if (!granted)
        {
            throw Denied($"Role {role.Name} has no {privilege} permission on {table}.");
        }
    }

    private void DemandSuperuser(string what)
    {
        if (Restricted is { } role)
        {
            throw Denied($"Role {role.Name} may not {what}. Only the superuser can.");
        }
    }

    /// <summary>A role may run queries, data changes and procedural code; everything that changes the schema or security is refused.</summary>
    private void DemandFor(Statement statement)
    {
        if (statement is not (DeclareTableStmt or OnlyStmt or QueryStmt or InsertStmt or UpdateStmt or DeleteStmt or MergeStmt or TruncateStmt or WithWriteStmt
            or ExecStmt or DynamicStmt or OutputIntoStmt or SessionContextStmt or SetRoleStmt or SetSettingStmt or NoOpStmt or BlockStmt or IfStmt or WhileStmt
            or TryStmt or ReturnStmt or ReturnRowsStmt or ForRangeStmt or ForQueryStmt or LoopStmt or LabelStmt or DeclareCursorStmt
            or CursorStmt or FetchStmt or HandlerStmt or SelectIntoStmt or DeclareStmt or SetVariableStmt or SetRowStmt or AssignSelectStmt or SetUserVariablesStmt or OptionStmt
            or FlowStmt or RaiseStmt or PackageSetStmt or ICommandStmt or ForCursorStmt))
        {
            DemandSuperuser("run this statement");
        }
    }

    // ---- row level security ----

    /// <summary>
    /// What a row must satisfy for the current role, or null when row level security does not apply. For a new row the WITH
    /// CHECK expression counts, and USING stands in when there is none.
    /// </summary>
    private Func<object?[], bool>? Policies(TableDef def, string command, bool newRow)
    {
        if (Restricted is not { BypassRls: false } role || _catalog.FindObject("rls:" + def.Name) is null)
        {
            return null;
        }

        var memberships = Memberships(role);
        var applying = _catalog.Objects.OfType<PolicyDef>()
            .Where(p => p.Table.Equals(def.Name, StringComparison.OrdinalIgnoreCase)
                && (p.Command == "ALL" || p.Command == command)
                && (p.Roles.Count == 0 || p.Roles.Any(memberships.Contains)))
            .ToList();
        var scope = RowEvaluator.ScopeOf(def);

        bool Passes(PolicyDef policy, EvalContext context)
        {
            var expression = newRow ? policy.Check ?? policy.Using : policy.Using;
            return expression is null || Evaluator.Predicate(expression, context) == true;
        }

        return row =>
        {
            // The policy's own subqueries read their tables without further checks.
            _elevated++;
            try
            {
                var context = new EvalContext(scope, row.Length > def.Columns.Count ? row[..def.Columns.Count] : row, _parameters, this);
                var permissive = applying.Where(p => p.Permissive).ToList();
                return permissive.Any(p => Passes(p, context)) && applying.Where(p => !p.Permissive).All(p => Passes(p, context));
            }
            finally
            {
                _elevated--;
            }
        };
    }

    /// <summary>The row ids of a table that the current role can see for SELECT, and for the command when one is given.</summary>
    private List<long> Visible(TableData table, IEnumerable<long> rowIds, string? command = null)
    {
        var select = Policies(table.Def, "SELECT", newRow: false);
        var own = command is null ? null : Policies(table.Def, command, newRow: false);
        var filter = FilterPredicates(table.Def);
        return rowIds.Where(id => (select is null || select(table.Rows[id])) && (own is null || own(table.Rows[id]))
            && (filter is null || filter(table.Rows[id]))).ToList();
    }

    private void CheckPolicies(TableDef def, object?[] row, string command)
    {
        if (Policies(def, command, newRow: true) is { } check && !check(row))
        {
            throw Denied($"The new row violates the row level security policy of table {def.Name}.");
        }

        // An updated row must stay visible to the role that wrote it.
        if (command == "UPDATE" && Policies(def, "SELECT", newRow: false) is { } visible && !visible(row))
        {
            throw Denied($"The updated row would be hidden by the row level security policy of table {def.Name}.");
        }
    }

    private void Elevated(Action action)
    {
        _elevated++;
        try
        {
            action();
        }
        finally
        {
            _elevated--;
        }
    }

    // ---- roles, grants and policies ----

    private QueryResult ChangeRole(RoleStmt s)
    {
        var existing = Role(s.Name);
        if (s.Create && existing is not null)
        {
            return s.IfNotExists ? QueryResult.Empty() : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a role named {s.Name}.");
        }

        if (!s.Create && existing is null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No role named {s.Name}.");
        }

        if (s.Name.Equals("public", StringComparison.OrdinalIgnoreCase))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "PUBLIC is reserved.");
        }

        var role = existing ?? new RoleDef(s.Name, false, false, [], _catalog.NextOrdinal());
        _catalog.SetObject("role:" + s.Name, role with { Superuser = s.Superuser ?? role.Superuser, BypassRls = s.BypassRls ?? role.BypassRls });
        return s.MemberOf is { } parents ? Membership(new MembershipStmt(parents, [s.Name], true)) : QueryResult.Empty();
    }

    private RoleDef Existing(string name) =>
        Role(name) ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No role named {name}.");

    private QueryResult Membership(MembershipStmt s)
    {
        foreach (var member in s.Members)
        {
            foreach (var parent in s.Roles)
            {
                var role = Existing(member);
                var granted = Existing(parent).Name;
                if (s.Grant && Memberships(Existing(parent)).Contains(role.Name))
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Role {role.Name} cannot be a member of itself.");
                }

                var others = role.MemberOf.Where(r => !r.Equals(granted, StringComparison.OrdinalIgnoreCase));
                _catalog.SetObject("role:" + role.Name, role with { MemberOf = (s.Grant ? others.Append(granted) : others).ToList() });
            }
        }

        return QueryResult.Empty();
    }

    private QueryResult DropRole(DropRoleStmt s)
    {
        foreach (var name in s.Names)
        {
            if (Role(name) is null)
            {
                if (s.IfExists)
                {
                    continue;
                }

                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No role named {name}.");
            }

            if (_catalog.Objects.OfType<PolicyDef>().FirstOrDefault(p => p.Roles.Contains(name, StringComparer.OrdinalIgnoreCase)) is { } policy)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Role {name} is named by the policy {policy.Name}.");
            }

            _catalog.SetObject("role:" + name, null);
            foreach (var grant in _catalog.Objects.OfType<PermissionDef>().Where(g => g.Grantee.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _catalog.SetObject($"grant:{grant.Object}:{grant.Grantee}", null);
            }

            foreach (var role in _catalog.Objects.OfType<RoleDef>().Where(r => r.MemberOf.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList())
            {
                _catalog.SetObject("role:" + role.Name, role with { MemberOf = role.MemberOf.Where(r => !r.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList() });
            }
        }

        return QueryResult.Empty();
    }

    private static readonly string[] TablePrivileges = ["SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER"];

    private QueryResult Permission(PermissionStmt s)
    {
        var privileges = new List<string>();
        foreach (var privilege in s.Privileges)
        {
            if (privilege == "ALL")
            {
                privileges.AddRange(TablePrivileges);
            }
            else if (privilege == "USAGE" && s.Objects.Contains(PermissionDef.AllTables))
            {
                // MySQL's "no privileges".
            }
            else if (TablePrivileges.Contains(privilege))
            {
                privileges.Add(privilege);
            }
            else if (privilege is not ("EXECUTE" or "USAGE" or "CONNECT" or "SHOW"))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"The privilege {privilege} is not supported.");
            }
        }

        foreach (var name in s.Objects)
        {
            var target = name == PermissionDef.AllTables ? name
                : _catalog.FindObject("view:" + name) is ViewDef view ? view.Name
                // EXECUTE on a routine is not checked.
                : _catalog.FindObject("procedure:" + name) is not null || _catalog.FindObject("function:" + name) is not null ? null
                : _catalog.Get(name).Def.Name;
            if (target is null)
            {
                continue;
            }

            foreach (var grantee in s.Grantees)
            {
                var to = grantee.Equals("public", StringComparison.OrdinalIgnoreCase) ? "public" : Existing(grantee).Name;
                var key = $"grant:{target}:{to}";
                var held = new HashSet<string>(((PermissionDef?)_catalog.FindObject(key))?.Privileges ?? [], StringComparer.Ordinal);
                if (s.Grant)
                {
                    held.UnionWith(privileges);
                }
                else
                {
                    held.ExceptWith(privileges);
                }

                _catalog.SetObject(key, held.Count == 0 ? null : new PermissionDef(target, to, held.Order(StringComparer.Ordinal).ToList(), _catalog.NextOrdinal()));

                // Revoking on every table also takes the privilege from the grants on single tables.
                if (!s.Grant && target == PermissionDef.AllTables)
                {
                    foreach (var single in _catalog.Objects.OfType<PermissionDef>().Where(g => g.Grantee.Equals(to, StringComparison.OrdinalIgnoreCase)).ToList())
                    {
                        var left = single.Privileges.Except(privileges).ToList();
                        _catalog.SetObject($"grant:{single.Object}:{single.Grantee}", left.Count == 0 ? null : single with { Privileges = left });
                    }
                }
            }
        }

        return QueryResult.Empty();
    }

    private QueryResult CreatePolicy(CreatePolicyStmt s)
    {
        var policy = s.Definition;
        var table = _catalog.Get(policy.Table).Def.Name;
        var key = $"policy:{table}:{policy.Name}";
        if (_catalog.FindObject(key) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a policy {policy.Name} on {table}.");
        }

        if ((policy.Command == "INSERT" && policy.Using is not null) || (policy.Command is "SELECT" or "DELETE" && policy.Check is not null))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"A {policy.Command} policy cannot have that expression.");
        }

        foreach (var role in policy.Roles.Where(r => !r.Equals("public", StringComparison.OrdinalIgnoreCase)))
        {
            Existing(role);
        }

        var roles = policy.Roles.Contains("public", StringComparer.OrdinalIgnoreCase) ? [] : policy.Roles;
        _catalog.SetObject(key, policy with { Table = table, Roles = roles, Ordinal = _catalog.NextOrdinal() });
        return QueryResult.Empty();
    }

    private QueryResult DropPolicy(DropPolicyStmt s)
    {
        var key = $"policy:{_catalog.Get(s.Table).Def.Name}:{s.Name}";
        if (_catalog.FindObject(key) is null && !s.IfExists)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No policy {s.Name} on {s.Table}.");
        }

        _catalog.SetObject(key, null);
        return QueryResult.Empty();
    }

    private QueryResult RowSecurity(RowSecurityStmt s)
    {
        var table = _catalog.Get(s.Table).Def.Name;
        _catalog.SetObject("rls:" + table, s.Enable ? new RowSecurityDef(table, _catalog.NextOrdinal()) : null);
        return QueryResult.Empty();
    }

    private bool HasRowSecurity(string table) =>
        _catalog.Objects.Any(o => o switch
        {
            PolicyDef policy => policy.Table.Equals(table, StringComparison.OrdinalIgnoreCase),
            RowSecurityDef security => security.Table.Equals(table, StringComparison.OrdinalIgnoreCase),
            SecurityPolicyDef policy => policy.Predicates.Any(p => p.Table.Equals(table, StringComparison.OrdinalIgnoreCase)),
            _ => false,
        });

    private void MoveGrants(string from, string to)
    {
        foreach (var grant in _catalog.Objects.OfType<PermissionDef>().Where(g => g.Object.Equals(from, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _catalog.SetObject($"grant:{grant.Object}:{grant.Grantee}", null);
            _catalog.SetObject($"grant:{to}:{grant.Grantee}", grant with { Object = to });
        }
    }

    private void ForgetSecurity(string table)
    {
        foreach (var grant in _catalog.Objects.OfType<PermissionDef>().Where(g => g.Object.Equals(table, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _catalog.SetObject($"grant:{grant.Object}:{grant.Grantee}", null);
        }

        foreach (var policy in _catalog.Objects.OfType<PolicyDef>().Where(p => p.Table.Equals(table, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _catalog.SetObject($"policy:{policy.Table}:{policy.Name}", null);
        }

        _catalog.SetObject("rls:" + table, null);
    }

    // ---- the session ----

    private SqliteConnectionState Session =>
        ConnectionState ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "This needs a connection.");

    private QueryResult SetRole(SetRoleStmt s)
    {
        var state = Session;
        var name = s.Role is null ? null : Existing(s.Role).Name;
        if (s.Authorization)
        {
            // The connection itself always authenticated as the superuser, so it may always change its session role.
            state.SessionRole = name;
            state.Role = name;
            return QueryResult.Empty();
        }

        if (name is not null && state.SessionRole is { } session && Role(session) is not { Superuser: true }
            && !Memberships(Existing(session)).Contains(name))
        {
            throw Denied($"Role {session} is not a member of {name}.");
        }

        state.Role = name ?? state.SessionRole;
        return QueryResult.Empty();
    }

    private QueryResult SetSetting(SetSettingStmt s)
    {
        var value = Value(s.Value);
        Session.Set(s.Name, value is null ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), s.Local);
        return QueryResult.Empty();
    }

    /// <summary>The functions that read or change the session.</summary>
    private bool TrySessionFunction(string name, object?[] args, out object? result)
    {
        static string Superuser() => DialectScope.Current switch
        {
            RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse => "dbo",
            RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb => "root",
            _ => "postgres",
        };

        string Text(int i) => Convert.ToString(args[i], System.Globalization.CultureInfo.InvariantCulture)!;
        switch (name.ToUpperInvariant())
        {
            case "CURRENT_USER" or "CURRENT_ROLE" or "USER_NAME" or "USER" when args.Length == 0:
                result = ConnectionState?.Role ?? Superuser();
                return true;
            case "SESSION_USER" when args.Length == 0:
                result = ConnectionState?.SessionRole ?? Superuser();
                return true;
            case "CURRENT_SETTING" when args.Length is 1 or 2 && args[0] is not null:
                result = Session.Get(Text(0), out var found);
                if (!found && DefaultSetting(Text(0)) is { } standard)
                {
                    (result, found) = (standard, true);
                }

                return found || (args.Length == 2 && args[1] is { } missing && Convert.ToInt64(missing) != 0)
                    ? true
                    : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No setting named {Text(0)}.");
            case "SESSION_CONTEXT" when args.Length == 1 && args[0] is not null:
                result = Session.Context.GetValueOrDefault(Text(0));
                return true;
            case "SET_CONFIG" when args.Length == 3 && args[0] is not null:
                result = args[1] is null ? null : Text(1);
                Session.Set(Text(0), (string?)result, args[2] is { } local && Convert.ToInt64(local) != 0);
                return true;
            default:
                result = null;
                return false;
        }
    }
}
