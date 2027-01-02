using System.Text;
using System.Text.RegularExpressions;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Named schema objects, table variables, graph tables, ALTER TYPE, ALTER VIEW, ALTER INDEX and the catalog views of them.</summary>
internal sealed partial class Executor
{
    private readonly List<string> _tableVariableNames = [];
    private int _runDepth;

    /// <summary>The statements of this area, and existing statements on the objects it adds. Null for every other statement.</summary>
    private QueryResult? Intercept(Statement statement)
    {
        switch (statement)
        {
            case DefineStmt define: return DefineObject(define);
            case UndefineStmt undefine: return Undefine(undefine);
            case CreateHierarchyStmt create: return CreateHierarchy(create);
            case CreatePartitionStmt create: return CreatePartition(create);
            case AttachPartitionStmt attach: return AttachPartition(attach);
            case OnlyStmt only: return Only(only);
            case DeclareTableStmt declare: return DeclareTable(declare);
            case AlterViewStmt view: return AlterView(view);
            case AlterTypeStmt type: return AlterType(type);
            case AlterIndexStmt index: return AlterIndex(index);
            case SqlServerIndexStmt index: return SqlServerIndex(index);
            case DropObjectStmt { Kind: "TYPE" } drop when _catalog.FindObject("tabletype:" + drop.Name) is not null:
                _catalog.SetObject("tabletype:" + drop.Name, null);
                return QueryResult.Empty();
            case CreateTableStmt create:
                RefuseSynonymName(create.Definition.Name);
                RefusePartitionedReferences(create.Definition.ForeignKeys);
                RefuseSeveralIdentities(create.Definition);
                return null;
            case CreateViewStmt view:
                RefuseSynonymName(view.Name);
                return null;
            case AlterTableStmt alter when alter.Actions.Any(a => a is InheritAction):
                return Inherit(alter);
        }

        // Everything below concerns objects that only exist once a DefineStmt or its like has run.
        if (!_catalog.ObjectKeys.Any())
        {
            return null;
        }

        switch (statement)
        {
            case DropViewStmt view:
                RefuseSynonymName(view.Name);
                return null;
            case InsertStmt insert:
                return Ruled(insert.Table, "INSERT", insert.Returning) ?? InsertGraph(insert);
            case UpdateStmt update when Ruled(update.Table, "UPDATE", update.Returning) is { } ruled:
                return ruled;
            case UpdateStmt update when Parent(update.Table) is { } parent:
                return OverHierarchy(parent, "UPDATE", update.Returning, t => update with { Table = t, Alias = update.Alias ?? update.Table });
            case UpdateStmt update when update.Sets.Any(x => x.Column.StartsWith('$')):
                throw Unsupported("Graph id columns cannot be updated.");
            case DeleteStmt delete when Ruled(delete.Table, "DELETE", delete.Returning) is { } ruled:
                return ruled;
            case DeleteStmt delete when Parent(delete.Table) is { } parent:
                return OverHierarchy(parent, "DELETE", delete.Returning, t => delete with { Table = t, Alias = delete.Alias ?? delete.Table });
            case MergeStmt { Target.Table: { } target } when Parent(target) is not null:
                throw Unsupported("MERGE into a partitioned or parent table is not supported.");
            case TruncateStmt truncate:
                RefuseSynonym(truncate.Table);
                if (Parent(truncate.Table) is not { } truncated)
                {
                    return null;
                }

                foreach (var name in Descendants(truncated).Prepend(truncated))
                {
                    Truncate(truncate with { Table = name });
                }

                return QueryResult.Empty();
            case AlterTableStmt alter:
                RefuseSynonym(alter.Table);
                RefusePartitionedReferences(alter.Actions.OfType<AddForeignKeyAction>().Select(a => a.Key));
                if (alter.Actions.Any(a => a is RenameTableAction) && Defined<ScriptedDef>(string.Empty).Any(d => d is not IndexKindDef && d.Table?.Equals(alter.Table, StringComparison.OrdinalIgnoreCase) == true))
                {
                    throw Unsupported($"Table {alter.Table} has objects that are kept by its name, so it cannot be renamed.");
                }

                return AlterHierarchy(alter);
            case DropTableStmt drop:
                RefuseSynonym(drop.Table);
                return DropHierarchy(drop);
            case CreateIndexStmt create:
                if (_catalog.FindObject("disabled:" + create.Definition.Name) is not null)
                {
                    throw Unsupported($"Index {create.Definition.Name} already exists.");
                }

                return IndexPartitions(create);
            case DropIndexStmt drop when _catalog.FindObject("disabled:" + drop.Name) is not null || _catalog.FindObject("indexkind:" + drop.Name) is IndexKindDef { Kind: "CLUSTERED COLUMNSTORE" }:
                _catalog.SetObject("disabled:" + drop.Name, null);
                _catalog.SetObject("indexkind:" + drop.Name, null);
                return QueryResult.Empty();
            case DropIndexStmt drop:
                _catalog.SetObject("indexkind:" + drop.Name, null);
                DropPartitionIndexes(drop.Name);
                return null;
            case CreateTriggerStmt trigger when Partitioned(trigger.Definition.Table) is not null:
                throw Unsupported("Triggers on a partitioned table are not supported.");
            case RowSecurityStmt security when Parent(security.Table) is not null:
                throw Unsupported("Row level security on a partitioned or parent table is not supported.");
            case SecurityPolicyStmt policy when policy.Changes.Any(c => c.Verb != "DROP" && Parent(c.Predicate.Table) is not null):
                throw Unsupported("A security predicate on a partitioned or parent table is not supported.");
        }

        return null;
    }

    /// <summary>The name of a table that has tables below it, or is partitioned; null for any other.</summary>
    private string? Parent(string table) =>
        _catalog.Find(table)?.Def.Name is { } name && (Partitioned(name) is not null || ChildrenOf(name).Any()) ? name : null;

    private QueryResult Only(OnlyStmt s)
    {
        DemandFor(s.Inner);
        return Dispatch(s.Inner);
    }

    private void RefuseSynonym(string name)
    {
        if (_catalog.FindObject("synonym:" + name) is not null && !_catalog.Contains(name))
        {
            throw Unsupported($"{name} is a synonym: use the name of the object.");
        }
    }

    /// <summary>A drop removes the object stored under the name itself, so a synonym's name would remove nothing.</summary>
    private void RefuseSynonymDrop(string key, string name)
    {
        if (_catalog.FindObject("synonym:" + name) is not null && !_catalog.ObjectKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            throw Unsupported($"{name} is a synonym: use the name of the object.");
        }
    }

    private void RefuseSynonymName(string name)
    {
        if (_catalog.FindObject("synonym:" + name) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{name} is already the name of a synonym.");
        }
    }

    private void RefusePartitionedReferences(IEnumerable<ForeignKeyDef> keys)
    {
        foreach (var key in keys)
        {
            RefuseSynonym(key.PrincipalTable);
            if (Partitioned(key.PrincipalTable) is not null)
            {
                throw Unsupported($"Foreign keys that reference the partitioned table {key.PrincipalTable} are not supported.");
            }
        }
    }

    private static bool AllowsSeveralIdentities =>
        DialectScope.Current is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb;

    private static void RefuseSeveralIdentities(TableDef def)
    {
        if (!AllowsSeveralIdentities && def.Columns.Count(c => c.Autoincrement) > 1)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Table {def.Name} can have only one identity column.");
        }
    }

    // ---- named objects ----

    private QueryResult DefineObject(DefineStmt s)
    {
        var definition = s.Definition;
        foreach (var table in s.Requires)
        {
            _catalog.Get(table);
        }

        var existing = _catalog.FindObject(definition.Key) as ScriptedDef;
        if (existing is not null && !s.OrReplace)
        {
            return s.IfNotExists
                ? QueryResult.Empty()
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{definition.Key.Replace(':', ' ')} already exists.");
        }

        switch (definition)
        {
            case SynonymDef synonym when _catalog.Contains(synonym.Name) || _catalog.FindObject("view:" + synonym.Name) is not null:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{synonym.Name} is already the name of an object.");
            case SynonymDef synonym when _catalog.FindObject("synonym:" + synonym.Target) is not null:
                throw Unsupported("A synonym cannot stand for another synonym.");
            case AggregateDef aggregate:
                foreach (var function in new[] { aggregate.Transition, aggregate.Final }.OfType<string>())
                {
                    if (_catalog.FindObject("function:" + function) is null)
                    {
                        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No function named {function}.");
                    }
                }

                break;
        }

        Define(definition);
        return QueryResult.Empty();
    }

    private QueryResult Undefine(UndefineStmt s)
    {
        var keys = new List<string> { s.Key };
        if (s.Kind == "rule")
        {
            // A rule's key holds its event too: rule:table:event:name.
            var parts = s.Key.Split("::", 2);
            keys = _catalog.ObjectKeys.Where(k => k.StartsWith(parts[0] + ":", StringComparison.OrdinalIgnoreCase)
                && k.EndsWith(":" + parts[1], StringComparison.OrdinalIgnoreCase)).ToList();
        }
        else if (s.Kind == "statistics" && !keys.Any(k => _catalog.FindObject(k) is not null))
        {
            keys = _catalog.ObjectKeys.Where(k => k.Equals(s.Key, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!keys.Any(k => _catalog.FindObject(k) is not null))
        {
            return s.IfExists
                ? QueryResult.Empty()
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No {s.Kind} named {s.Key[(s.Key.IndexOf(':') + 1)..]}.");
        }

        foreach (var key in keys)
        {
            _catalog.SetObject(key, null);
        }

        return QueryResult.Empty();
    }

    /// <summary>A DO INSTEAD NOTHING rule replaces the write with nothing.</summary>
    private QueryResult? Ruled(string table, string action, IReadOnlyList<SelectItem>? returning)
    {
        var prefix = $"rule:{_catalog.Find(table)?.Def.Name ?? table}:{action}:";
        if (!_catalog.ObjectKeys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return returning is null ? QueryResult.Empty() : throw Unsupported("RETURNING is not supported on a table with a DO INSTEAD NOTHING rule.");
    }

    // ---- graph tables ----

    private QueryResult CreateGraphTable(CreateTableStmt s, bool edge)
    {
        var def = s.Definition;
        string[] ids = edge ? ["$edge_id", "$from_id", "$to_id"] : ["$node_id"];
        var columns = ids.Select(n => new ColumnDef(n, ColumnAffinity.Text, true, false, "nvarchar(1000)")).Concat(def.Columns).ToList();
        var indexes = def.Indexes.Prepend(new IndexDef($"GRAPH_UNIQUE_INDEX_{def.Name}", [ids[0]], true, null)).ToList();
        CreateTable(s with { Definition = new TableDef(def.Name, columns, def.PrimaryKey, def.ForeignKeys, def.Checks, indexes) });
        Define(new GraphTableDef(def.Name, edge) { Table = def.Name });
        return QueryResult.Empty();
    }

    /// <summary>An INSERT without a column list gives a graph table's columns other than its own id.</summary>
    private QueryResult? InsertGraph(InsertStmt s) =>
        s.Columns.Count == 0 && _catalog.FindObject("graphtable:" + s.Table) is GraphTableDef
            ? Dispatch(s with { Columns = _catalog.Get(s.Table).Def.Columns.Skip(1).Select(c => c.Name).ToList() })
            : null;

    /// <summary>What a table's kind does to a row before its constraints are checked.</summary>
    private void ApplyTableKind(TableDef def, object?[] row)
    {
        if (!_catalog.ObjectKeys.Any())
        {
            return;
        }

        if (Partitioned(def.Name) is not null)
        {
            throw Unsupported($"This statement cannot write the partitioned table {def.Name}.");
        }

        if (ChildOf(def.Name) is { Bound: not null } child && !Belongs(child, def, row))
        {
            throw PartitionViolation($"The row violates the partition constraint of {def.Name}.");
        }

        if (_catalog.FindObject("graphtable:" + def.Name) is GraphTableDef graph)
        {
            row[0] ??= $"{{\"type\":\"{(graph.Edge ? "edge" : "node")}\",\"schema\":\"dbo\",\"table\":\"{def.Name}\",\"id\":{_catalog.Get(def.Name).NextRowId - 1}}}";
            if (graph.Edge && new[] { row[1], row[2] }.Any(v => v is string text && !text.StartsWith("{\"type\":\"node\"", StringComparison.Ordinal)))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "An edge connects the $node_id values of node tables.");
            }
        }

        if (_catalog.FindObject("rtree:" + def.Name) is RtreeDef rtree)
        {
            for (var i = 1; i < row.Length; i++)
            {
                var value = row[i] is null ? 0d : Convert.ToDouble(row[i], System.Globalization.CultureInfo.InvariantCulture);
                row[i] = rtree.Integer ? (long)value : Outward(value, up: i % 2 == 0);
            }
        }
    }

    /// <summary>SQLite's rtree stores 32-bit floats, rounding a minimum down and a maximum up.</summary>
    private static double Outward(double value, bool up)
    {
        const double towards = 1.0 - (1.0 / 8388608.0);
        const double away = 1.0 + (1.0 / 8388608.0);
        var narrow = (float)value;
        if (up ? narrow < value : narrow > value)
        {
            narrow = (float)(value * (up == (value < 0) ? towards : away));
        }

        return narrow;
    }

    // ---- table variables and table types ----

    /// <summary>True in a command of several statements, where a table variable outlives the statement declaring it.</summary>
    public bool KeepTableVariables { get; init; }

    private QueryResult DeclareTable(DeclareTableStmt s)
    {
        var template = s.Create?.Definition
            ?? (_catalog.FindObject("tabletype:" + s.Type) as TableTypeDef)?.Create.Definition
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No table type named {s.Type}.");
        AddTableVariable(s.Name, template);
        _tableVariableNames.Add(s.Name);
        if (KeepTableVariables)
        {
            _catalog.SetObject("temporary:" + s.Name, new TempDef(s.Name, "PRESERVE", _catalog.NextOrdinal()));
        }
        return QueryResult.Empty();
    }

    private void AddTableVariable(string name, TableDef template)
    {
        if (_catalog.Contains(name))
        {
            throw Unsupported($"A table variable named {name} is already in use.");
        }

        var indexes = template.Indexes.Select(i => i with { Name = $"{name}_{i.Name}" }).ToList();
        _catalog.Add(new TableData(new TableDef(name, template.Columns, template.PrimaryKey, template.ForeignKeys, template.Checks, indexes)));
    }

    private TableTypeDef? TableType(string name) => _catalog.FindObject("tabletype:" + name) as TableTypeDef;

    /// <summary>A table-valued parameter is a copy of the table variable passed for it, or empty when none is.</summary>
    private string BindTableParameter(ProcedureParam parameter, TableTypeDef type, Expr? argument)
    {
        var name = "@" + parameter.Name;
        var source = argument switch
        {
            null => null,
            Parameter variable => _catalog.Get("@" + variable.Name),
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Parameter {parameter.Name} takes a table variable."),
        };
        var rows = source?.Rows.Values.Select(r => (object?[])r.Clone()).ToList() ?? [];
        if (source is not null && _catalog.Contains(name) && source.Def.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            throw Unsupported($"Pass {name} to a parameter of another name.");
        }

        AddTableVariable(name, type.Create.Definition);
        Fill(name, rows);
        return name;
    }

    private void DropTableVariables(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            _catalog.Remove(name);
        }
    }

    // ---- ALTER VIEW ----

    private QueryResult AlterView(AlterViewStmt s)
    {
        var view = _catalog.FindObject("view:" + s.Name) as ViewDef
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No view named {s.Name}.");
        if (s.Redefine is { } definition)
        {
            return CreateView(definition with { Name = view.Name });
        }

        var to = s.RenameTo!;
        if (_catalog.Contains(to) || _catalog.FindObject("view:" + to) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"'{to}' is already in use.");
        }

        // Other objects name the view in their text, which a rename would leave behind.
        var mention = new Regex($@"\b{Regex.Escape(view.Name)}\b", RegexOptions.IgnoreCase);
        if (_catalog.Objects.Any(o => o switch
        {
            ViewDef other => other != view && mention.IsMatch(other.Sql),
            ProcedureDef procedure => mention.IsMatch(procedure.Sql),
            FunctionDef function => mention.IsMatch(function.Sql),
            TriggerDef trigger => trigger.Table.Equals(view.Name, StringComparison.OrdinalIgnoreCase),
            _ => false,
        }))
        {
            throw Unsupported($"View {view.Name} is used by another object, so it cannot be renamed.");
        }

        var sql = new Regex($@"(\bVIEW\s+)[""\[`]?{Regex.Escape(view.Name)}[""\]`]?", RegexOptions.IgnoreCase).Replace(view.Sql, "${1}" + to, 1);
        _catalog.SetObject("view:" + view.Name, null);
        _catalog.SetObject("view:" + to, view with { Name = to, Sql = sql });
        MoveGrants(view.Name, to);
        return QueryResult.Empty();
    }

    // ---- ALTER TYPE ----

    private static string Quoted(string label) => "'" + label.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string ForColumn(string check, string column) =>
        Regex.Replace(check, @"\bVALUE\b(?=(?:[^']*'[^']*')*[^']*$)", column, RegexOptions.IgnoreCase);

    private QueryResult AlterType(AlterTypeStmt s)
    {
        var type = _catalog.FindObject("type:" + s.Name) as UserTypeDef
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No type named {s.Name}.");
        var isEnum = type.CheckSql?.StartsWith("VALUE IN (", StringComparison.Ordinal) == true && type.Sql.Contains("ENUM", StringComparison.OrdinalIgnoreCase);
        var labels = isEnum
            ? Regex.Matches(type.CheckSql!, "'((?:[^']|'')*)'").Select(m => m.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal)).ToList()
            : [];
        if (s.Action == "OWNER")
        {
            return QueryResult.Empty();
        }

        if (s.Action == "RENAME")
        {
            if (_catalog.FindObject("type:" + s.Value) is not null)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a type named {s.Value}.");
            }

            var renamed = isEnum ? EnumType(type, s.Value!, labels)
                : type.Attributes is { } kept ? Parser.CompositeType(s.Value!, kept, CompositeSql(s.Value!, kept)) with { Ordinal = type.Ordinal }
                : throw Unsupported("Only enum and composite types can be renamed.");
            _catalog.SetObject("type:" + s.Name, null);
            _catalog.SetObject("type:" + s.Value, renamed);
            return QueryResult.Empty();
        }

        if (s.Action.EndsWith("VALUE", StringComparison.Ordinal))
        {
            if (!isEnum)
            {
                throw Unsupported($"{s.Name} is not an enum type.");
            }

            if (_catalog.Objects.OfType<UserTypeDef>().Any(t => t.Name != type.Name && t.CheckSql == type.CheckSql))
            {
                throw Unsupported($"Another enum has the labels of {s.Name}, so its columns cannot be told apart.");
            }

            if (s.Action == "ADD VALUE")
            {
                if (labels.Contains(s.Value!))
                {
                    return s.IfNotExists
                        ? QueryResult.Empty()
                        : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Enum label {s.Value} already exists.");
                }

                var at = s.Other is null ? labels.Count : labels.IndexOf(s.Other) + (s.Before ? 0 : 1);
                if (s.Other is not null && !labels.Contains(s.Other))
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{s.Other} is not a label of {s.Name}.");
                }

                labels.Insert(at, s.Value!);
                ReplaceEnum(type, EnumType(type, type.Name, labels), null, null);
            }
            else
            {
                var at = labels.IndexOf(s.Value!);
                if (at < 0 || labels.Contains(s.Other!))
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{s.Value} cannot be renamed to {s.Other}.");
                }

                labels[at] = s.Other!;
                ReplaceEnum(type, EnumType(type, type.Name, labels), s.Value, s.Other);
            }

            return QueryResult.Empty();
        }

        var attributes = type.Attributes?.ToList() ?? throw Unsupported($"{s.Name} is not a composite type.");
        var index = attributes.FindIndex(a => a.Name.Equals(s.Value, StringComparison.OrdinalIgnoreCase));
        if (s.Action != "RENAME ATTRIBUTE" && _catalog.Tables.Any(t => t.Def.Columns.Any(c =>
            t.Def.Checks.Any(k => k.Sql == ForColumn(type.CheckSql!, c.Name)))))
        {
            throw Unsupported($"Type {s.Name} is used by a column, so its attributes cannot be added or dropped.");
        }

        if (s.Action == "ADD ATTRIBUTE")
        {
            if (index >= 0 || !StoreTypes.IsKnown(s.Other!))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Attribute {s.Value} cannot be added.");
            }

            attributes.Add((s.Value!, s.Other!));
        }
        else if (index < 0)
        {
            return s.IfNotExists
                ? QueryResult.Empty()
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No attribute named {s.Value}.");
        }
        else if (s.Action == "DROP ATTRIBUTE")
        {
            attributes.RemoveAt(index);
        }
        else
        {
            attributes[index] = (s.Other!, attributes[index].Type);
        }

        _catalog.SetObject("type:" + s.Name, Parser.CompositeType(type.Name, attributes, CompositeSql(type.Name, attributes)) with { Ordinal = type.Ordinal });
        return QueryResult.Empty();
    }

    private static string CompositeSql(string name, IReadOnlyList<(string Name, string Type)> attributes) =>
        $"CREATE TYPE {name} AS ({string.Join(", ", attributes.Select(a => a.Name + " " + a.Type))})";

    private static UserTypeDef EnumType(UserTypeDef old, string name, List<string> labels)
    {
        var list = string.Join(", ", labels.Select(Quoted));
        return old with { Name = name, CheckSql = $"VALUE IN ({list})", Sql = $"CREATE TYPE {name} AS ENUM ({list})" };
    }

    /// <summary>Columns of an enum hold its labels as a check constraint, which changes with the type, as do renamed values.</summary>
    private void ReplaceEnum(UserTypeDef old, UserTypeDef changed, string? from, string? to)
    {
        _catalog.SetObject("type:" + old.Name, changed);
        foreach (var name in _catalog.Tables.Select(t => t.Def.Name).ToList())
        {
            var table = _catalog.Get(name);
            var def = table.Def;
            var columns = def.Columns.Select((c, i) => (c.Name, Index: i, Old: ForColumn(old.CheckSql!, c.Name)))
                .Where(c => def.Checks.Any(k => k.Sql == c.Old))
                .ToList();
            if (columns.Count == 0)
            {
                continue;
            }

            var checks = def.Checks.Select(k =>
            {
                var column = columns.FirstOrDefault(c => c.Old == k.Sql);
                if (column.Name is null)
                {
                    return k;
                }

                var sql = ForColumn(changed.CheckSql!, column.Name);
                return new CheckDef(k.Name, sql) { Expression = Parser.ParseExpression(sql, DialectScope.Current) };
            }).ToList();
            var replaced = new TableData(new TableDef(name, def.Columns, def.PrimaryKey, def.ForeignKeys, checks, def.Indexes));
            var updated = table.WithDefinition(replaced.Def);
            if (from is not null)
            {
                foreach (var (rowId, row) in updated.Rows)
                {
                    if (columns.Any(c => from.Equals(row[c.Index])))
                    {
                        var copy = (object?[])row.Clone();
                        foreach (var column in columns.Where(c => from.Equals(copy[c.Index])))
                        {
                            copy[column.Index] = to;
                        }

                        updated.Update(rowId, copy);
                    }
                }
            }

            _catalog.Replace(updated);
        }
    }

    // ---- SQL Server indexes ----

    private QueryResult SqlServerIndex(SqlServerIndexStmt s)
    {
        var table = _catalog.Get(s.Table).Def;
        if (s.DropExisting)
        {
            DropIndex(new DropIndexStmt(s.Name, IfExists: false));
        }

        if (s.Create is { } create)
        {
            Run(create);
        }
        else if (IndexNameTaken(s.Name) || _catalog.FindObject("indexkind:" + s.Name) is not null)
        {
            throw Unsupported($"Index {s.Name} already exists.");
        }

        if (s.Kind != "NONCLUSTERED" && _catalog.FindObject("indexkind:" + s.Name) is null)
        {
            Define(new IndexKindDef(s.Name, table.Name, s.Kind) { Table = table.Name });
        }
        return QueryResult.Empty();
    }

    private QueryResult AlterIndex(AlterIndexStmt s)
    {
        var table = _catalog.Get(s.Table);
        var def = table.Def;
        var disabled = Defined<DisabledIndexDef>("disabled:").Where(d => d.Owner.Equals(def.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        bool Named(string name) => s.Name is null || name.Equals(s.Name, StringComparison.OrdinalIgnoreCase);
        var active = def.Indexes.Where(i => Named(i.Name)).ToList();
        var stopped = disabled.Where(d => Named(d.Index.Name)).ToList();
        var primary = s.Name is not null && def.PrimaryKey is not null && s.Name.Equals("PK_" + def.Name, StringComparison.OrdinalIgnoreCase);
        var columnStore = s.Name is not null && _catalog.FindObject("indexkind:" + s.Name) is IndexKindDef;
        if (s.Name is not null && active.Count == 0 && stopped.Count == 0 && !primary && !columnStore)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No index named {s.Name} on {def.Name}.");
        }

        List<IndexDef> indexes;
        switch (s.Action)
        {
            case "DISABLE":
                if (primary || (s.Name is null && def.PrimaryKey is not null) || (columnStore && active.Count == 0))
                {
                    throw Unsupported("A primary key or clustered index cannot be disabled.");
                }

                foreach (var index in active)
                {
                    Define(new DisabledIndexDef(index, def.Name) { Table = def.Name });
                }

                indexes = def.Indexes.Except(active).ToList();
                break;
            case "REBUILD":
                foreach (var index in stopped)
                {
                    _catalog.SetObject(index.Key, null);
                }

                indexes = def.Indexes.Concat(stopped.Select(d => d.Index)).ToList();
                break;
            default:
                return s.Action == "REORGANIZE" && stopped.Count > 0 && s.Name is not null
                    ? throw Unsupported($"Index {s.Name} is disabled.")
                    : QueryResult.Empty();
        }

        // Rebuilding checks the rows against a unique index again.
        _catalog.Replace(table.WithDefinition(new TableDef(def.Name, def.Columns, def.PrimaryKey, def.ForeignKeys, def.Checks, indexes) { Versioning = def.Versioning, WithoutRowId = def.WithoutRowId }));
        return QueryResult.Empty();
    }

    // ---- composite values and user aggregates ----

    private bool TrySchemaObjectFunction(string name, object?[] args, out object? result)
    {
        result = null;
        switch (name.ToUpperInvariant())
        {
            case "ROW" when DialectScope.Current == RelationalInMemoryCompatibility.PostgreSql:
                result = Record(args);
                return true;
            case "RECORD_VALID":
                if (args[0] is not null)
                {
                    var fields = Fields(Convert.ToString(args[0])!);
                    var types = Convert.ToString(args[1])!.Split(';');
                    if (fields.Count != types.Length)
                    {
                        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Malformed record literal: {args[0]}");
                    }

                    for (var i = 0; i < types.Length; i++)
                    {
                        SqlValue.Coerce(fields[i], StoreTypes.AffinityOf(types[i]), "attribute", StoreTypes.MaxLengthOf(types[i]));
                    }

                    result = 1L;
                }

                return true;
            case "#FIELD":
                result = Field(args[0], Convert.ToString(args[1])!);
                return true;
            case "#AGGREGATE":
                result = Aggregate((AggregateDef)_catalog.FindObject("aggregate:" + args[0])!, args[1] as object?[] ?? []);
                return true;
            default:
                return false;
        }
    }

    /// <summary>PostgreSQL's text form of a composite value: (1,"two words",).</summary>
    private static string Record(object?[] values) => "(" + string.Join(",", values.Select(v =>
    {
        if (v is null)
        {
            return string.Empty;
        }

        var text = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!;
        return text.Length == 0 || text.Any(c => c is ',' or '(' or ')' or '"' or '\\' || char.IsWhiteSpace(c))
            ? "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : text;
    })) + ")";

    private static List<string?> Fields(string record)
    {
        var text = record.Trim();
        if (text.Length < 2 || text[0] != '(' || text[^1] != ')')
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Malformed record literal: {record}");
        }

        var fields = new List<string?>();
        var field = new StringBuilder();
        var (quoted, wasQuoted) = (false, false);
        for (var i = 1; i < text.Length - 1; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length - 1)
            {
                field.Append(text[++i]);
            }
            else if (quoted && c == '"' && i + 1 < text.Length - 1 && text[i + 1] == '"')
            {
                field.Append(text[++i]);
            }
            else if (c == '"')
            {
                quoted = !quoted;
                wasQuoted = true;
            }
            else if (c == ',' && !quoted)
            {
                fields.Add(field.Length == 0 && !wasQuoted ? null : field.ToString());
                field.Clear();
                wasQuoted = false;
            }
            else
            {
                field.Append(c);
            }
        }

        fields.Add(field.Length == 0 && !wasQuoted ? null : field.ToString());
        return fields;
    }

    /// <summary>A value carries no type, so the field is found in the composite types that have it and fit the value.</summary>
    private object? Field(object? value, string field)
    {
        if (value is null)
        {
            return null;
        }

        var fields = Fields(Convert.ToString(value)!);
        var found = _catalog.Objects.OfType<UserTypeDef>()
            .Where(t => t.Attributes is { } a && a.Count == fields.Count)
            .SelectMany(t => t.Attributes!.Select((a, i) => (a.Name, a.Type, Index: i)).Where(a => a.Name.Equals(field, StringComparison.OrdinalIgnoreCase)))
            .Select(a => (a.Index, Affinity: StoreTypes.AffinityOf(a.Type)))
            .Distinct()
            .ToList();
        return found switch
        {
            [var only] => SqlValue.Coerce(fields[only.Index], only.Affinity, field, null),
            [] => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No composite type has a field {field} that fits the value."),
            _ => throw Unsupported($"Several composite types have a field {field} in different places."),
        };
    }

    private object? Aggregate(AggregateDef aggregate, object?[] values)
    {
        var transition = (FunctionDef)_catalog.FindObject("function:" + aggregate.Transition)!;
        var strict = Regex.IsMatch(transition.Sql, @"\bSTRICT\b|\bRETURNS\s+NULL\s+ON\s+NULL\s+INPUT\b", RegexOptions.IgnoreCase);
        object? Call(string function, params object?[] args) =>
            ((ISubqueryRunner)this).TryCallFunction(function, args, out var result) ? result : throw Unsupported($"No function named {function}.");

        var state = aggregate.Initial is null ? null : SqlValue.Coerce(aggregate.Initial, StoreTypes.AffinityOf(aggregate.StateType), aggregate.Name, null);
        foreach (var value in values)
        {
            if (strict && value is null)
            {
                continue;
            }

            // A strict transition function without an initial condition starts from the first value.
            state = strict && state is null && aggregate.Initial is null ? value : Call(aggregate.Transition, state, value);
        }

        return aggregate.Final is null ? state : Call(aggregate.Final, state);
    }
}
