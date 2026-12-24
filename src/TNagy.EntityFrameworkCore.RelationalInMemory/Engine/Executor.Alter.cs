using System.Text.RegularExpressions;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>ALTER of domains, routines, triggers, views, indexes and roles, and INHERIT.</summary>
internal sealed partial class Executor
{
    private static RelationalInMemoryException Invalid(string kind, string name) =>
        new(RelationalInMemoryErrorCode.InvalidValue, $"There is already a {kind.ToLowerInvariant()} named {name}.");

    private QueryResult AlterObject(AlterObjectStmt s)
    {
        if (!ObjectExists(s.Kind, s.Name))
        {
            return s.IfExists
                ? QueryResult.Empty()
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No {s.Kind.ToLowerInvariant()} named {s.Name}.");
        }

        if (s.Action != "NOTHING")
        {
            switch (s.Kind)
            {
                case "SEQUENCE":
                    RenameSequence(s.Name, s.Value!);
                    break;
                case "INDEX":
                    return RenameIndex(new RenameIndexStmt(s.Name, s.Value!));
                case "VIEW" or "MATERIALIZED VIEW":
                    AlterViewObject(s);
                    break;
                case "DOMAIN":
                    AlterDomain(s);
                    break;
                case "TYPE":
                    AlterTypeObject(s);
                    break;
                case "ROLE":
                    AlterRoleObject(s);
                    break;
                default:
                    RenameModule(s);
                    break;
            }
        }

        return QueryResult.Empty();
    }

    private bool ObjectExists(string kind, string name) => kind switch
    {
        "SEQUENCE" => _catalog.Sequences.Contains(name),
        "INDEX" => _catalog.Tables.Any(t => t.Def.Indexes.Any(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                || (t.Def.PrimaryKey is not null && ("PK_" + t.Def.Name).Equals(name, StringComparison.OrdinalIgnoreCase)))
            || _catalog.FindObject("exclusion:" + name) is not null || _catalog.FindObject("disabled:" + name) is not null,
        "VIEW" => _catalog.FindObject("view:" + name) is ViewDef,
        "MATERIALIZED VIEW" => _catalog.FindObject("materialized:" + name) is MaterializedViewDef,
        "DOMAIN" => _catalog.FindObject("type:" + name) is UserTypeDef { IsDomain: true },
        "TYPE" => _catalog.FindObject("type:" + name) is not null || _catalog.FindObject("objecttype:" + name) is not null
            || _catalog.FindObject("tabletype:" + name) is not null,
        "ROLE" => Role(name) is not null,
        "FUNCTION" => _catalog.FindObject("function:" + name) is not null,
        "PROCEDURE" => _catalog.FindObject("procedure:" + name) is not null,
        "ROUTINE" => _catalog.FindObject("function:" + name) is not null || _catalog.FindObject("procedure:" + name) is not null,
        "TRIGGER" => _catalog.FindObject("trigger:" + name) is not null,
        "AGGREGATE" => _catalog.FindObject("aggregate:" + name) is not null,
        "SYNONYM" => _catalog.FindObject("synonym:" + name) is not null,
        "PACKAGE" => _catalog.ObjectKeys.Any(k => k.Equals("package:" + name, StringComparison.OrdinalIgnoreCase))
            || _catalog.Objects.Any(o => o is FunctionDef f && f.Name.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase)
                || o is ProcedureDef p && p.Name.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    private QueryResult Redefine(RedefineStmt s) =>
        ObjectExists(s.Kind, s.Name)
            ? Run(s.Create)
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No {s.Kind.ToLowerInvariant()} named {s.Name}.");

    private void RenameSequence(string name, string to)
    {
        RefuseIfMentioned(name, except: null);
        var sequences = _catalog.Sequences;
        sequences.Rename(name, to);
        _catalog.OnRollback(() => sequences.Rename(to, name));
        MoveGrants("sequence::" + name, "sequence::" + to);
    }

    /// <summary>Views, routines, policies and defaults name other objects in their text, which a rename would leave behind.</summary>
    private void RefuseIfMentioned(string name, object? except)
    {
        var mention = new Regex($@"(?<![\w]){Regex.Escape(name)}(?![\w])", RegexOptions.IgnoreCase);
        bool Has(string? sql) => sql is not null && mention.IsMatch(sql);
        var used = _catalog.Objects.Any(o => !ReferenceEquals(o, except) && o switch
        {
            ViewDef view => Has(view.Sql),
            MaterializedViewDef materialized => Has(materialized.Sql),
            ProcedureDef procedure => Has(procedure.Sql),
            FunctionDef function => Has(function.Sql),
            TriggerDef trigger => Has(trigger.Sql),
            PolicyDef policy => Has(policy.UsingSql) || Has(policy.CheckSql),
            SecurityPolicyDef security => Has(security.Sql),
            AggregateDef aggregate => Has(aggregate.Transition) || Has(aggregate.Final),
            SynonymDef synonym => Has(synonym.Target),
            ExclusionDef exclusion => Has(exclusion.Sql),
            UserTypeDef type => Has(type.CheckSql) || Has(type.DefaultSql),
            _ => false,
        }) || _catalog.Tables.Any(t => t.Def.Columns.Any(c => Has(c.DefaultSql) || Has(c.GeneratedSql))
            || t.Def.Checks.Any(k => Has(k.Sql)) || t.Def.Indexes.Any(i => Has(i.FilterSql)));
        if (used)
        {
            throw Unsupported($"{name} is used by another object, so it cannot be renamed.");
        }
    }

    private static string Renamed(string sql, string to) => SqlText.RenameObject(sql, to, DialectScope.Current);

    private void RenameModule(AlterObjectStmt s)
    {
        var to = s.Value!;
        var kind = s.Kind == "ROUTINE" ? _catalog.FindObject("function:" + s.Name) is not null ? "FUNCTION" : "PROCEDURE" : s.Kind;
        var key = kind.ToLowerInvariant() + ":";
        if (_catalog.FindObject(key + to) is not null)
        {
            throw Invalid(kind, to);
        }

        var existing = _catalog.FindObject(key + s.Name)!;
        if (kind != "TRIGGER")
        {
            RefuseIfMentioned(s.Name, existing);
        }

        object renamed = existing switch
        {
            FunctionDef function => function with { Name = to, Sql = Renamed(function.Sql, to) },
            ProcedureDef procedure => procedure with { Name = to, Sql = Renamed(procedure.Sql, to) },
            AggregateDef aggregate => aggregate with { Name = to, Sql = Renamed(aggregate.Sql, to) },
            TriggerDef trigger => trigger with { Name = to, Sql = Renamed(trigger.Sql, to) },
            _ => throw Unsupported($"A {kind.ToLowerInvariant()} cannot be renamed."),
        };
        _catalog.SetObject(key + s.Name, null);
        // A scripted definition keeps its key, which holds the name.
        _catalog.SetObject(key + to, renamed);
        if (kind != "TRIGGER")
        {
            MoveGrants("routine::" + s.Name, "routine::" + to);
        }
    }

    private void AlterViewObject(AlterObjectStmt s)
    {
        if (s.Kind == "MATERIALIZED VIEW")
        {
            if (s.Action != "RENAME")
            {
                throw Unsupported("The columns of a materialized view cannot be renamed.");
            }

            var materialized = (MaterializedViewDef)_catalog.FindObject("materialized:" + s.Name)!;
            RefuseIfMentioned(s.Name, materialized);
            AlterTable(new AlterTableStmt(materialized.Name, [new RenameTableAction(s.Value!)]));
            _catalog.SetObject("materialized:" + s.Name, null);
            _catalog.SetObject("materialized:" + s.Value, materialized with { Name = s.Value!, Sql = Renamed(materialized.Sql, s.Value!) });
            return;
        }

        var view = (ViewDef)_catalog.FindObject("view:" + s.Name)!;
        if (s.Action == "RENAME")
        {
            AlterView(new AlterViewStmt(view.Name, s.Value, null));
            return;
        }

        var columns = view.Columns?.ToArray() ?? RunQuery(view.Query, outer: null).Columns.ToArray();
        var index = Array.FindIndex(columns, c => c.Equals(s.Value, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || columns.Contains(s.Other!, StringComparer.OrdinalIgnoreCase))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Column {s.Value} of {view.Name} cannot be renamed to {s.Other}.");
        }

        RefuseIfMentioned(view.Name, view);
        columns[index] = s.Other!;
        var sql = SqlText.WithViewColumns(view.Sql, columns, DialectScope.Current);
        _catalog.SetObject("view:" + view.Name, view with { Columns = columns, Sql = sql });
        MoveColumnGrants(view.Name, s.Value!, s.Other);
    }

    private void AlterTypeObject(AlterObjectStmt s)
    {
        if (s.Action == "RENAME")
        {
            AlterType(new AlterTypeStmt(s.Name, "RENAME", s.Value));
            return;
        }

        var type = _catalog.FindObject("type:" + s.Name) as UserTypeDef;
        var attributes = type?.Attributes?.ToList() ?? throw Unsupported($"{s.Name} is not a composite type.");
        var index = attributes.FindIndex(a => a.Name.Equals(s.Value, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || !StoreTypes.IsKnown(s.Other!))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Attribute {s.Value} cannot be changed to {s.Other}.");
        }

        if (_catalog.Tables.Any(t => t.Def.Columns.Any(c => type.Name.Equals(c.Domain, StringComparison.OrdinalIgnoreCase))))
        {
            throw Unsupported($"Type {s.Name} is used by a column, so its attributes cannot be changed.");
        }

        attributes[index] = (attributes[index].Name, s.Other!);
        _catalog.SetObject("type:" + s.Name, Parser.CompositeType(type.Name, attributes, CompositeSql(type.Name, attributes)) with { Ordinal = type.Ordinal });
    }

    // ---- domains ----

    private void AlterDomain(AlterObjectStmt s)
    {
        var old = (UserTypeDef)_catalog.FindObject("type:" + s.Name)!;
        var constraints = old.Constraints?.ToList() ?? (old.CheckSql is null ? [] : [($"{old.Name}_check", old.CheckSql)]);
        var domain = old;
        var notValid = s.Action.EndsWith("NOT VALID", StringComparison.Ordinal);
        int Find(string name) => constraints.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        switch (s.Action)
        {
            case "RENAME":
                if (_catalog.FindObject("type:" + s.Value) is not null)
                {
                    throw Invalid("type", s.Value!);
                }

                domain = old with { Name = s.Value! };
                break;
            case "SET DEFAULT":
                domain = old with { DefaultSql = s.Value };
                break;
            case "DROP DEFAULT":
                domain = old with { DefaultSql = null };
                break;
            case "SET NOT NULL":
                domain = old with { NotNull = true };
                break;
            case "DROP NOT NULL":
                domain = old with { NotNull = false };
                break;
            case "ADD CHECK" or "ADD CHECK NOT VALID":
                var added = s.Value ?? $"{old.Name}_check{(constraints.Count == 0 ? string.Empty : constraints.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))}";
                if (Find(added) >= 0)
                {
                    throw Invalid("constraint", added);
                }

                constraints.Add((added, s.Other!));
                break;
            default:
                var at = Find(s.Value!);
                if (at < 0)
                {
                    if (s.IfExists)
                    {
                        return;
                    }

                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"Domain {old.Name} has no constraint {s.Value}.");
                }

                if (s.Action == "DROP CONSTRAINT")
                {
                    constraints.RemoveAt(at);
                }
                else if (s.Action == "RENAME CONSTRAINT")
                {
                    constraints[at] = (s.Other!, constraints[at].Sql);
                }

                break;
        }

        var check = constraints.Count == 0 ? null
            : constraints.Count == 1 ? constraints[0].Sql
            : string.Join(" AND ", constraints.Select(c => $"({c.Sql})"));
        var checks = string.Concat(constraints.Select(c => $" CONSTRAINT {Dialect.Quote(DialectScope.Current, c.Name)} CHECK ({c.Sql})"));
        var sql = $"CREATE DOMAIN {Dialect.Quote(DialectScope.Current, domain.Name)} AS {domain.BaseType}{(domain.DefaultSql is null ? "" : " DEFAULT " + domain.DefaultSql)}"
            + $"{(domain.NotNull ? " NOT NULL" : "")}{checks}";
        domain = domain with { CheckSql = check, Constraints = constraints, Sql = sql };
        ApplyDomain(old, domain, notValid);
        _catalog.SetObject("type:" + old.Name, null);
        _catalog.SetObject("type:" + domain.Name, domain);
    }

    /// <summary>Changes the columns declared with a domain as the domain changed.</summary>
    private void ApplyDomain(UserTypeDef old, UserTypeDef domain, bool notValid)
    {
        foreach (var table in _catalog.Tables.Select(t => t.Def.Name).ToList())
        {
            foreach (var column in _catalog.Get(table).Def.Columns.Where(c => c.Domain?.Equals(old.Name, StringComparison.OrdinalIgnoreCase) == true).ToList())
            {
                var actions = new List<AlterAction>();
                if (old.NotNull != domain.NotNull)
                {
                    actions.Add(new SetNotNullAction(column.Name, domain.NotNull) { KeepPrimaryKey = true, FromDomain = true });
                }

                // A default the column set itself wins over the domain's.
                if (old.DefaultSql != domain.DefaultSql && column.DefaultSql == old.DefaultSql)
                {
                    var value = domain.DefaultSql is null ? null : Parser.ParseExpression(domain.DefaultSql, DialectScope.Current);
                    actions.Add(new SetDefaultAction(column.Name, value, domain.DefaultSql));
                }

                if (old.CheckSql != domain.CheckSql)
                {
                    new AlterTableRunner(_catalog, _foreignKeys).RemoveDomainChecks(table, column.Name);
                    if (domain.CheckSql is { } check)
                    {
                        // The column may have been renamed since the table was created, so the plain name can be taken.
                        var name = $"{table}_{column.Name}_check";
                        for (var n = 1; _catalog.Get(table).Def.Checks.Any(c => name.Equals(c.Name, StringComparison.OrdinalIgnoreCase)); n++)
                        {
                            name = $"{table}_{column.Name}_check{n}";
                        }

                        var text = SqlText.RenameColumn(check, "VALUE", column.Name, DialectScope.Current);
                        var definition = new CheckDef(name, text)
                        {
                            Expression = Parser.ParseExpression(text, DialectScope.Current), NotValidated = notValid, DomainColumn = column.Name,
                        };
                        actions.Add(new AddCheckAction(definition));
                    }
                }

                if (actions.Count > 0)
                {
                    new AlterTableRunner(_catalog, _foreignKeys).Run(new AlterTableStmt(table, actions));
                }
            }

            if (old.Name != domain.Name)
            {
                new AlterTableRunner(_catalog, _foreignKeys).RenameDomain(table, old.Name, domain.Name);
            }
        }
    }

    // ---- roles ----

    private void AlterRoleObject(AlterObjectStmt s)
    {
        var role = Role(s.Name)!;
        if (s.Action is "ADD MEMBER" or "DROP MEMBER")
        {
            Dispatch(new MembershipStmt([role.Name], [s.Value!], s.Action == "ADD MEMBER"));
            return;
        }

        var to = s.Value!;
        if (Role(to) is not null)
        {
            throw Invalid("role", to);
        }

        if (ConnectionState?.Role?.Equals(role.Name, StringComparison.OrdinalIgnoreCase) == true)
        {
            throw Unsupported($"Role {role.Name} is the current role, so it cannot be renamed.");
        }

        bool Is(string name) => name.Equals(role.Name, StringComparison.OrdinalIgnoreCase);
        List<string> Moved(IEnumerable<string> names) => names.Select(n => Is(n) ? to : n).ToList();
        foreach (var other in _catalog.Objects.ToList())
        {
            switch (other)
            {
                case RoleDef member when member.MemberOf.Any(Is):
                    _catalog.SetObject("role:" + member.Name, member with { MemberOf = Moved(member.MemberOf) });
                    break;
                case PermissionDef grant when Is(grant.Grantee):
                    _catalog.SetObject($"grant:{grant.Object}:{grant.Grantee}", null);
                    _catalog.SetObject($"grant:{grant.Object}:{to}", grant with { Grantee = to });
                    break;
                case OwnerDef owner when Is(owner.Owner):
                    _catalog.SetObject("owner:" + owner.Object, owner with { Owner = to });
                    break;
                case PolicyDef policy when policy.Roles.Any(Is):
                    _catalog.SetObject($"policy:{policy.Table}:{policy.Name}", policy with { Roles = Moved(policy.Roles) });
                    break;
            }
        }

        var current = Role(role.Name)!;
        _catalog.SetObject("role:" + role.Name, null);
        _catalog.SetObject("role:" + to, current with { Name = to });
    }

    // ---- INHERIT ----

    private QueryResult Inherit(AlterTableStmt s)
    {
        if (s.IfExists && !_catalog.Contains(s.Table))
        {
            return QueryResult.Empty();
        }

        var others = s.Actions.Where(a => a is not InheritAction).ToList();
        if (others.Count > 0)
        {
            Run(s with { Actions = others });
        }

        var def = _catalog.Get(s.Table).Def;
        foreach (var action in s.Actions.OfType<InheritAction>())
        {
            var parent = _catalog.Get(action.Parent).Def;
            var existing = ChildOf(def.Name);
            if (existing?.Bound is not null || Partitioned(def.Name) is not null || Partitioned(parent.Name) is not null || ChildOf(parent.Name)?.Bound is not null)
            {
                throw Unsupported("Partitioned tables and partitions cannot inherit.");
            }

            var parents = existing?.Parents.ToList() ?? [];
            var at = parents.FindIndex(p => p.Equals(parent.Name, StringComparison.OrdinalIgnoreCase));
            if (action.Inherit)
            {
                RefuseSecuredParent(parent.Name);
                if (at >= 0 || parent.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase)
                    || Descendants(def.Name).Contains(parent.Name, StringComparer.OrdinalIgnoreCase))
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Table {def.Name} cannot inherit from {parent.Name}.");
                }

                if (parent.Columns.FirstOrDefault(c => def.ColumnIndex(c.Name) is var i && (i < 0 || def.Columns[i].Affinity != c.Affinity)) is { } missing)
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Table {def.Name} lacks the column {missing.Name} of {parent.Name}.");
                }

                parents.Add(parent.Name);
            }
            else
            {
                if (at < 0)
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"Table {def.Name} does not inherit from {parent.Name}.");
                }

                parents.RemoveAt(at);
            }

            if (parents.Count == 0)
            {
                _catalog.SetObject("child:" + def.Name, null);
            }
            else
            {
                Define(new ChildDef(def.Name, parents, null) { Table = def.Name });
            }
        }

        return QueryResult.Empty();
    }

    // ---- SWAP and SWITCH ----

    /// <summary>
    /// Rows that move to another name would leave behind what protects or describes them by name: row level security, a
    /// read-only or append-only mark, partitions and the like. Such tables are refused.
    /// </summary>
    private void RefuseUnsafeMove(AlterTableStmt s)
    {
        foreach (var action in s.Actions)
        {
            var other = action switch { SwapAction swap => swap.Other, SwitchAction moved => moved.Target, _ => null };
            if (other is null)
            {
                continue;
            }

            foreach (var table in new[] { _catalog.Get(s.Table).Def.Name, _catalog.Get(other).Def.Name })
            {
                RefuseIfReadOnly(table);
                RefuseIfAppendOnly(table);
                if (HasRowSecurity(table) || _catalog.Get(table).Def.Versioning is not null
                    || _catalog.FindObject("fts:" + table) is not null || _catalog.FindObject("temporary:" + table) is not null
                    || _catalog.Objects.OfType<ExclusionDef>().Any(x => x.Table.Equals(table, StringComparison.OrdinalIgnoreCase))
                    || Defined<ScriptedDef>(string.Empty).Any(d => d is not IndexKindDef && d.Table?.Equals(table, StringComparison.OrdinalIgnoreCase) == true))
                {
                    throw Unsupported($"Table {table} has row level security or other objects kept by its name, so its rows cannot move.");
                }
            }
        }
    }

    /// <summary>SWAP WITH takes the privileges and the owner along with the tables.</summary>
    private void SwapPrivileges(string first, string second)
    {
        const string Aside = "#swapped";
        MoveGrants(first, Aside);
        MoveGrants(second, first);
        MoveGrants(Aside, second);
        var one = _catalog.FindObject("owner:" + first) as OwnerDef;
        var two = _catalog.FindObject("owner:" + second) as OwnerDef;
        _catalog.SetObject("owner:" + first, two is null ? null : two with { Object = one?.Object ?? first });
        _catalog.SetObject("owner:" + second, one is null ? null : one with { Object = two?.Object ?? second });
    }

    // ---- read-only tables ----

    private void SetReadOnly(string table, bool readOnly)
    {
        if (readOnly)
        {
            Define(new ReadOnlyTableDef(table, $"ALTER TABLE {Dialect.Quote(DialectScope.Current, table)} READ ONLY") { Table = table });
        }
        else
        {
            _catalog.SetObject("readonly:" + table, null);
        }
    }

    private void RefuseIfReadOnly(string table)
    {
        if (_catalog.FindObject("readonly:" + table) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Table {table} is read only.");
        }
    }
}
