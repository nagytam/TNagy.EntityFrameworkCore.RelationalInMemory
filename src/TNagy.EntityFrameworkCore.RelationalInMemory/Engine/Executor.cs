using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// Runs one statement against a catalog. Writes go to a catalog that the caller owns, so a failing statement
/// leaves the caller's catalog as it was.
/// </summary>
internal sealed partial class Executor : ISubqueryRunner, ISequenceHost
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

    /// <summary>Common table expressions visible to the statement being run, by name.</summary>
    private Dictionary<string, QueryResult> _ctes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True inside a transaction, where DEFERRABLE INITIALLY DEFERRED keys wait for the commit.</summary>
    internal bool DeferForeignKeys { get; init; }

    /// <summary>The rows the last write of this executor changed, which @@ROWCOUNT reads; null before any write.</summary>
    private long? _statementRowCount;

    public QueryResult Run(Statement statement)
    {
        DemandFor(statement);
        RequireNamedIndex(statement);
        _runDepth++;
        try
        {
            var result = Intercept(statement) ?? Dispatch(statement);
            if (statement is InsertStmt or UpdateStmt or DeleteStmt or MergeStmt)
            {
                // @@ROWCOUNT inside procedural code reads the last write of that code, not the connection's last write.
                _statementRowCount = result.RowsAffected;
            }

            CheckDeferrableKeys();
            return result;
        }
        finally
        {
            // Table variables last for the batch that declares them.
            if (--_runDepth == 0 && !KeepTableVariables)
            {
                DropTableVariables(_tableVariableNames);
                _tableVariableNames.Clear();
            }
        }
    }

    private QueryResult Dispatch(Statement statement) => statement switch
    {
        DatabaseFileStmt file => throw Unsupported($"{file.Action} runs only as a statement of a command, not inside procedural code."),
        ForceRowSecurityStmt force => ForceRowSecurity(force),
        AlterObjectStmt alter => AlterObject(alter),
        RedefineStmt redefine => Redefine(redefine),
        ChangeOwnerStmt owner => ChangeOwner(owner),
        AlterSchemaStmt schema => AlterSchema(schema),
        AlterPolicyStmt policy => AlterPolicy(policy),
        SecurityPolicyStmt policy => ChangeSecurityPolicy(policy),
        DropSecurityPolicyStmt policy => DropSecurityPolicy(policy),
        SessionContextStmt context => SetSessionContext(context),
        RoleStmt role => ChangeRole(role),
        DropRoleStmt role => DropRole(role),
        MembershipStmt membership => Membership(membership),
        PermissionStmt permission => Permission(permission),
        CreatePolicyStmt policy => CreatePolicy(policy),
        DropPolicyStmt policy => DropPolicy(policy),
        RowSecurityStmt security => RowSecurity(security),
        SetRoleStmt role => SetRole(role),
        SetSettingStmt setting => SetSetting(setting),
        TryStmt attempt => Try(attempt),
        ReturnStmt value => Return(value),
        NoOpStmt => QueryResult.Empty(),
        PackageVariablesStmt package => DefinePackage(package),
        PackageSetStmt set => SetPackageVariable(set),
        CreateFtsStmt fts => CreateFts(fts),
        ReturnRowsStmt rows => ReturnRows(rows),
        AppendOnlyStmt appendOnly => MakeAppendOnly(appendOnly),
        CreateXmlSchemaStmt schema => CreateXmlSchema(schema),
        CopyStmt copy => Copy(copy),
        CreatePropertyGraphStmt graph => CreatePropertyGraph(graph),
        DynamicStmt dynamic => Dynamic(dynamic),
        OutputIntoStmt output => OutputInto(output),
        ForRangeStmt loop => ForRange(loop),
        ForQueryStmt loop => ForQuery(loop),
        LoopStmt loop => Loop(loop),
        LabelStmt label => Labelled(label),
        DeclareCursorStmt cursor => DeclareCursor(cursor),
        CursorStmt cursor => CursorStatement(cursor),
        FetchStmt fetch => Fetch(fetch),
        HandlerStmt handler => Handle(handler),
        SelectIntoStmt into => SelectInto(into),
        UpdateStmt update when IsJoined(update) => Statement(() => UpdateJoined(update)),
        DeleteStmt delete when IsJoined(delete) => Statement(() => DeleteJoined(delete)),
        InsertStmt write when InsteadOfTable(write.Table, "INSERT") => InsertInsteadOfTable(write),
        UpdateStmt write when InsteadOfTable(write.Table, "UPDATE") => UpdateInsteadOfTable(write),
        DeleteStmt write when InsteadOfTable(write.Table, "DELETE") => DeleteInsteadOfTable(write),
        MergeStmt { Target.Table: { } target } when InsteadOfTable(target, null) =>
            throw Unsupported($"MERGE into {target}, which has an INSTEAD OF trigger, is not supported."),
        InsertStmt { ViewChecks: not null } view when InsteadOf(view.Table, "INSERT") => throw Unsupported($"A check option cannot reach the INSTEAD OF trigger of {view.Table}."),
        UpdateStmt { ViewChecks: not null } view when InsteadOf(view.Table, "UPDATE") => throw Unsupported($"A check option cannot reach the INSTEAD OF trigger of {view.Table}."),
        InsertStmt view when InsteadOf(view.Table, "INSERT") => InsertInstead(view),
        UpdateStmt view when InsteadOf(view.Table, "UPDATE") => UpdateInstead(view),
        DeleteStmt view when InsteadOf(view.Table, "DELETE") => DeleteInstead(view),
        InsertStmt write when NeedsCapture(write.Table) => WithStatementTriggers(write.Table, ["INSERT"], () => Statement(() => Insert(write))),
        UpdateStmt write when NeedsCapture(write.Table) => WithStatementTriggers(write.Table, ["UPDATE"], () => Statement(() => Update(write))),
        DeleteStmt write when NeedsCapture(write.Table) => WithStatementTriggers(write.Table, ["DELETE"], () => Statement(() => Delete(write))),
        MergeStmt { Target.Table: { } target } write when NeedsCapture(target) => WithStatementTriggers(target, [], () => Merge(write)),
        DeclareStmt declare => Declare(declare),
        SetVariableStmt set => SetVariable(set),
        SetRowStmt set => SetRow(set),
        AssignSelectStmt assign => AssignSelect(assign),
        IfStmt branch => If(branch),
        WhileStmt loop => While(loop),
        BlockStmt block => RunBlock(block.Statements),
        FlowStmt flow => Flow(flow),
        RaiseStmt raise => Raise(raise),
        InsertStmt view when _catalog.FindObject("view:" + view.Table) is ViewDef target => Writable(() => ThroughView(view, target)),
        UpdateStmt view when _catalog.FindObject("view:" + view.Table) is ViewDef target => Writable(() => ThroughView(view, target)),
        DeleteStmt view when _catalog.FindObject("view:" + view.Table) is ViewDef target => Writable(() => ThroughView(view, target)),
        CreateMaterializedViewStmt view => CreateMaterializedView(view),
        RefreshMaterializedViewStmt view => RefreshMaterializedView(view),
        CreateTableAsStmt create => CreateTableAs(create),
        CreateTypeStmt type => CreateType(type),
        CreateFunctionStmt function => CreateFunction(function),
        DropObjectStmt drop => DropObject(drop),
        QueryStmt query => TopQuery(query),
        OptionStmt option => WithRecursionLimit(option.MaxRecursion, () => Run(option.Target)),
        SetUserVariablesStmt set => SetUserVariables(set),
        CreateSequenceStmt sequence => CreateSequence(sequence),
        DropSequenceStmt sequence => DropSequence(sequence),
        AlterSequenceStmt sequence => AlterSequence(sequence),
        TruncateStmt truncate => Truncate(truncate),
        CreateViewStmt view => CreateView(view),
        DropViewStmt view => DropView(view),
        CreateProcedureStmt procedure => CreateProcedure(procedure),
        DropProcedureStmt procedure => DropProcedure(procedure),
        ExecStmt exec => Exec(exec),
        CreateTriggerStmt trigger => CreateTrigger(trigger),
        DropTriggerStmt trigger => DropTrigger(trigger),
        WithWriteStmt write => BindCtes(write.Ctes, write.Recursive, outer: null, () => Run(write.Body)),
        MergeStmt merge => Statement(() => Merge(merge)),
        InsertStmt insert => Statement(() => Insert(insert)),
        UpdateStmt update => Statement(() => Update(update)),
        DeleteStmt delete => Statement(() => Delete(delete)),
        CreateTableStmt create => CreateTable(WithoutObjectColumns(create)),
        CreateIndexStmt index => CreateIndex(index),
        CreateTempStmt temporary => CreateTemp(temporary),
        CreateExclusionStmt exclusion => CreateExclusion(exclusion),
        DropTableStmt drop => DropTable(drop),
        DropIndexStmt dropIndex => DropIndex(dropIndex),
        RenameIndexStmt renameIndex => RenameIndex(renameIndex),
        AlterTableStmt alter => AlterTable(alter),
        PragmaStmt pragma => Pragma(pragma),
        _ => Command(statement),
    };

    QueryResult ISubqueryRunner.RunSubquery(QueryStmt query, EvalContext outer) => RunQuery(query, outer);

    /// <summary>Procedures and triggers may call each other. Nesting past this depth is refused.</summary>
    private const int MaxNestingDepth = 16;

    /// <summary>How deep this executor sits inside procedure and trigger bodies. Zero for a statement from the client.</summary>
    internal int NestingDepth { get; init; }

    /// <summary>The connection state of the SQLite change functions. Null outside a session.</summary>
    internal SqliteConnectionState? ConnectionState { get; init; }

    /// <summary>Views may use views. A cycle (a view that ends up using itself) is refused.</summary>
    private const int MaxViewDepth = 32;

    private int _viewDepth;

    private QueryResult CreateView(CreateViewStmt s)
    {
        if (_catalog.Contains(s.Name))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"'{s.Name}' is already the name of a table.");
        }

        var key = "view:" + s.Name;
        var existing = _catalog.FindObject(key);
        if (existing is not null && !s.OrReplace)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a view named {s.Name}.");
        }

        // The definition must run now, so that an error surfaces at CREATE rather than at the first use.
        var probe = RunQuery(s.Query, outer: null);
        if (s.Columns is { } names && names.Length != probe.Columns.Length)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"View {s.Name} names {names.Length} columns but its query returns {probe.Columns.Length}.");
        }

        var ordinal = existing is ViewDef prior ? prior.Ordinal : _catalog.NextOrdinal();
        var view = new ViewDef(s.Name, s.Columns, s.Query, s.Sql, ordinal) { CheckOption = s.CheckOption };
        if (s.CheckOption is not null)
        {
            // The check needs a view that rows can be written through.
            UpdatableView(view);
        }

        _catalog.SetObject(key, view);
        return QueryResult.Empty();
    }

    private QueryResult DropView(DropViewStmt s)
    {
        var key = "view:" + s.Name;
        if (_catalog.FindObject(key) is not ViewDef)
        {
            if (s.IfExists)
            {
                return QueryResult.Empty();
            }

            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No view named {s.Name}.");
        }

        _catalog.SetObject(key, null);
        foreach (var trigger in TriggersOn(s.Name).ToList())
        {
            _catalog.SetObject("trigger:" + trigger.Name, null);
        }
        ForgetSecurity(s.Name);
        return QueryResult.Empty();
    }

    private QueryResult CreateProcedure(CreateProcedureStmt s)
    {
        var key = "procedure:" + s.Name;
        var existing = _catalog.FindObject(key);
        if (existing is not null && !s.OrReplace)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a procedure named {s.Name}.");
        }

        var ordinal = existing is ProcedureDef prior ? prior.Ordinal : _catalog.NextOrdinal();
        _catalog.SetObject(key, new ProcedureDef(s.Name, s.Params, s.Body, s.Sql, ordinal));
        return QueryResult.Empty();
    }

    private QueryResult DropProcedure(DropProcedureStmt s)
    {
        var key = "procedure:" + s.Name;
        RefuseSynonymDrop(key, s.Name);
        if (_catalog.FindObject(key) is not ProcedureDef)
        {
            if (s.IfExists)
            {
                return QueryResult.Empty();
            }

            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No procedure named {s.Name}.");
        }

        _catalog.SetObject(key, null);
        ForgetSecurity("routine::" + s.Name);
        return QueryResult.Empty();
    }

    /// <summary>
    /// EXEC: binds the arguments to the parameters by position or by name, fills defaults, and runs the body statements.
    /// The result is the last statement that returned a result set. A procedure sees only its own parameters.
    /// </summary>
    private QueryResult Exec(ExecStmt s)
    {
        if (_catalog.FindObject("procedure:" + s.Name) is not ProcedureDef procedure)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No procedure named {s.Name}.");
        }

        EnsurePackageOf(s.Name);
        DemandExecute(procedure.Name);

        var constant = new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this);
        var supplied = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        var tables = new Dictionary<ProcedureParam, Expr>();
        foreach (var (name, expr) in s.Args)
        {
            ProcedureParam? parameter;
            if (name is null)
            {
                parameter = procedure.Params.ElementAtOrDefault(position++);
            }
            else
            {
                parameter = procedure.Params.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            }

            if (parameter is null)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.InvalidValue,
                    $"{s.Name} has no parameter {name ?? $"at position {position}"}.");
            }

            if (TableType(parameter.Type) is not null)
            {
                tables[parameter] = expr;
                continue;
            }

            // A variable that only receives an OUTPUT value need not exist yet.
            var unset = parameter.Output && expr is Parameter variable && !_parameters.ContainsKey(variable.Name);
            if (!supplied.TryAdd(parameter.Name, unset ? null : Evaluator.Eval(expr, constant)))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Parameter {parameter.Name} is supplied more than once.");
            }
        }

        var bound = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in procedure.Params)
        {
            if (TableType(parameter.Type) is not null)
            {
                continue;
            }

            if (supplied.TryGetValue(parameter.Name, out var value))
            {
                bound[parameter.Name] = value;
            }
            else if (parameter.Default is { } defaultExpr)
            {
                bound[parameter.Name] = Evaluator.Eval(defaultExpr, constant);
            }
            else if (parameter.Output)
            {
                bound[parameter.Name] = null;
            }
            else
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.InvalidValue,
                    $"No value was supplied for parameter @{parameter.Name} of {s.Name}.");
            }
        }

        if (NestingDepth >= MaxNestingDepth)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Procedures and triggers are nested too deeply.");
        }

        var inner = new Executor(_catalog, bound, _foreignKeys) { NestingDepth = NestingDepth + 1, ConnectionState = ConnectionState, DeferForeignKeys = DeferForeignKeys };
        var bindings = procedure.Params.Where(p => TableType(p.Type) is not null)
            .Select(p => BindTableParameter(p, TableType(p.Type)!, tables.GetValueOrDefault(p)))
            .ToList();
        var result = inner.Run(new BlockStmt(procedure.Body));
        DropTableVariables(bindings);
        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (s.ReturnTarget is { } returnTarget)
        {
            // EXEC @variable = procedure stores the procedure's RETURN value in the variable, as SQL Server does.
            var returnValue = inner._returnValue;
            outputs[returnTarget] = returnValue;
            ((IDictionary<string, object?>)_parameters)[returnTarget] = returnValue;
        }

        for (var i = 0; i < s.Args.Count; i++)
        {
            var (name, expr) = s.Args[i];
            var parameter = name is null ? procedure.Params[i] : procedure.Params.First(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (parameter.Output && expr is Parameter target && (s.OutputArgs?.Contains(i) == true || DialectScope.Current is not RelationalInMemoryCompatibility.SqlServer))
            {
                var value = bound[parameter.Name];
                outputs[target.Name] = value;
                ((IDictionary<string, object?>)_parameters)[target.Name] = value;
            }
        }

        // PostgreSQL returns the OUT parameters as a row when the caller passes no variable for them.
        var returned = s.Args.Count > 0 ? procedure.Params.Where((p, i) => p.Output && i < s.Args.Count && s.Args[i].Value is not Parameter).ToList() : [];
        if (result.Columns.Length == 0 && returned.Count > 0)
        {
            return new QueryResult(returned.Select(p => p.Name).ToArray(), [returned.Select(p => bound[p.Name]).ToArray()], result.RowsAffected);
        }

        return new QueryResult(result.Columns, result.Rows, result.RowsAffected) { Decimals = result.Decimals, Outputs = outputs };
    }

    private QueryResult CreateTrigger(CreateTriggerStmt s)
    {
        var definition = s.Definition;
        if (definition.Instead && _catalog.FindObject("view:" + definition.Table) is not ViewDef)
        {
            RequireInsteadOfTable(definition);
        }

        if (!definition.Instead)
        {
            _catalog.Get(definition.Table);
        }

        var key = "trigger:" + definition.Name;
        var existing = _catalog.FindObject(key);
        if (existing is not null && !s.OrReplace)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a trigger named {definition.Name}.");
        }

        var ordinal = existing is TriggerDef prior ? prior.Ordinal : _catalog.NextOrdinal();
        _catalog.SetObject(key, definition with { Ordinal = ordinal });
        return QueryResult.Empty();
    }

    private QueryResult DropTrigger(DropTriggerStmt s)
    {
        var key = "trigger:" + s.Name;
        var trigger = _catalog.FindObject(key) as TriggerDef;
        if (trigger is null || (s.Table is not null && !string.Equals(trigger.Table, s.Table, StringComparison.OrdinalIgnoreCase)))
        {
            if (s.IfExists)
            {
                return QueryResult.Empty();
            }

            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No trigger named {s.Name}.");
        }

        _catalog.SetObject(key, null);
        return QueryResult.Empty();
    }

    /// <summary>
    /// Runs the triggers of a table for one event and timing. Each row reference NEW.col or OLD.col in the trigger's
    /// condition and body is replaced by a bound parameter, so row values never become SQL text.
    /// </summary>
    private bool FireTriggers(TableData table, string @event, bool before, object?[]? oldRow, object?[]? newRow)
    {
        // A restore writes rows back as they were: what a trigger did to them is already there.
        if (ConnectionState?.IgnoreSecurityPolicies == true)
        {
            return true;
        }

        var triggers = _catalog.Objects.OfType<TriggerDef>()
            .Where(t => t.Before == before && !t.Instead && !t.PerStatement && !t.Disabled
                && t.Events.Contains(@event, StringComparer.OrdinalIgnoreCase)
                && string.Equals(t.Table, table.Def.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var trigger in triggers)
        {
            if (RunRowTrigger(trigger, table.Def, oldRow, newRow))
            {
                continue;
            }

            // The row is skipped. A change already cascaded to other rows could not be taken back.
            if (@event != "INSERT" && HasReferentialActions(table.Def.Name))
            {
                throw Unsupported($"Trigger {trigger.Name} cannot skip a row of {table.Def.Name}, which has referential actions.");
            }

            return false;
        }

        return true;
    }

    private bool HasReferentialActions(string table) => _catalog.Tables.Any(t => t.Def.ForeignKeys.Any(fk =>
        fk.PrincipalTable.Equals(table, StringComparison.OrdinalIgnoreCase)));

    /// <summary>False when a BEFORE trigger function returned NULL, which skips the row.</summary>
    private bool RunRowTrigger(TriggerDef trigger, TableDef def, object?[]? oldRow, object?[]? newRow)
    {
        if (NestingDepth >= MaxNestingDepth)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Procedures and triggers are nested too deeply.");
        }

        if (trigger.Body is [var call] && call.StartsWith("EXECUTE", StringComparison.OrdinalIgnoreCase))
        {
            return RunTriggerFunction(trigger, call, def, oldRow, newRow);
        }

        var bound = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (trigger.Condition is { } condition)
        {
            var probe = BindRowReferences("SELECT 1 WHERE " + condition, trigger, def, oldRow, newRow, bound);
            var matched = new Executor(_catalog, bound, _foreignKeys) { NestingDepth = NestingDepth + 1, ConnectionState = ConnectionState }
                .Run(Parser.ParseStatement(probe, trigger.Compatibility));
            if (matched.Rows.Count == 0)
            {
                return true;
            }
        }

        var inner = new Executor(_catalog, bound, _foreignKeys)
        {
            NestingDepth = NestingDepth + 1,
            ConnectionState = ConnectionState,
            _triggerRow = trigger.Before && newRow is not null ? (def, newRow) : null,
        };
        foreach (var body in trigger.Body)
        {
            var text = BindRowReferences(body, trigger, def, oldRow, newRow, bound);
            inner.Run(Parser.ParseStatement(text, trigger.Compatibility));
            if (inner._flow is not null)
            {
                break;
            }
        }

        return true;
    }

    /// <summary>
    /// Replaces NEW.col and OLD.col tokens with parameters, and fills <paramref name="bound"/> with the row values they name.
    /// The text is rebuilt from the token positions, so the rest of the statement is left as written.
    /// </summary>
    private static string BindRowReferences(string text, TriggerDef trigger, TableDef def, object?[]? oldRow, object?[]? newRow, Dictionary<string, object?> bound)
    {
        var tokens = new Lexer(text, trigger.Compatibility).Tokenize();
        var builder = new StringBuilder();
        var copied = 0;
        for (var i = 0; i + 2 < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind != TokenKind.Word
                || !(string.Equals(token.Text, "NEW", StringComparison.OrdinalIgnoreCase) || string.Equals(token.Text, "OLD", StringComparison.OrdinalIgnoreCase))
                || tokens[i + 1].Kind != TokenKind.Symbol
                || tokens[i + 1].Text != "."
                || tokens[i + 2].Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier)
                || (i > 0 && string.Equals(tokens[i - 1].Text, "SET", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var isNew = string.Equals(token.Text, "NEW", StringComparison.OrdinalIgnoreCase);
            var row = isNew ? newRow : oldRow;
            var column = tokens[i + 2];
            var index = def.ColumnIndex(column.Text);
            if (index < 0)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such column: {def.Name}.{column.Text}.");
            }

            if (row is null)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.InvalidValue,
                    $"{token.Text} is not available to trigger {trigger.Name} on this event.");
            }

            var name = (isNew ? "__new_" : "__old_") + index.ToString(CultureInfo.InvariantCulture);
            bound[name] = row[index];
            builder.Append(text, copied, token.Start - copied);
            builder.Append(Dialect.ParameterPrefix(trigger.Compatibility)).Append(name);
            copied = column.End;
            i += 2;
        }

        builder.Append(text, copied, text.Length - copied);
        return builder.ToString();
    }

    private QueryResult CreateSequence(CreateSequenceStmt s)
    {
        _catalog.Sequences.Create(s.Name, s.Start, s.Increment, s.IfNotExists, s.Minimum, s.Maximum, s.Cycle);
        return QueryResult.Empty();
    }

    private QueryResult AlterSequence(AlterSequenceStmt s)
    {
        if (s.Options.IfExists && !_catalog.Sequences.Contains(s.Name))
        {
            return QueryResult.Empty();
        }

        _catalog.Sequences.Configure(s.Name, s.Options, s.Increment);
        _catalog.Sequences.Alter(s.Name, s.Restart, increment: null);
        return QueryResult.Empty();
    }

    private QueryResult DropSequence(DropSequenceStmt s)
    {
        _catalog.Sequences.Drop(s.Name, s.IfExists);
        ForgetSecurity("sequence::" + s.Name);
        return QueryResult.Empty();
    }

    /// <summary>TRUNCATE TABLE. Like DROP, it is refused while rows in another table still reference the table's rows.</summary>
    private QueryResult Truncate(TruncateStmt s)
    {
        var current = _catalog.Get(s.Table);
        Demand(current.Def.Name, "TRUNCATE");
        if (HasSecurityPredicate(current.Def.Name))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Table {s.Table} has a security policy, so it cannot be truncated.");
        }

        RefuseIfAppendOnly(current.Def.Name);
        RefuseIfReadOnly(current.Def.Name);
        if (current.Def.Versioning is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"TRUNCATE is not supported on the system-versioned table {s.Table}.");
        }

        if (_foreignKeys)
        {
            var referencing = _catalog.Tables.FirstOrDefault(t =>
                !string.Equals(t.Def.Name, s.Table, StringComparison.OrdinalIgnoreCase)
                && t.Rows.Count > 0
                && t.Def.ForeignKeys.Any(fk => string.Equals(fk.PrincipalTable, s.Table, StringComparison.OrdinalIgnoreCase)));
            if (referencing is not null && s.Cascade)
            {
                Truncate(s with { Table = referencing.Def.Name });
                return Truncate(s);
            }

            if (referencing is not null)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.ForeignKeyViolation,
                    $"Cannot truncate {s.Table}: rows in {referencing.Def.Name} still reference it.");
            }
        }

        if (current.Rows.Count > 0 || s.RestartIdentity)
        {
            _catalog.GetForWrite(s.Table).Truncate(s.RestartIdentity);
        }

        return QueryResult.Empty();
    }

    /// <summary>The index of a column that a statement may write. A generated column is computed, so writing it is an error.</summary>
    private static int WritableColumnIndex(TableDef def, string column)
    {
        var index = ColumnIndex(def, column);
        if (def.Columns[index].Generated is not null || def.Columns[index].RowPeriod is not null)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"Column {def.Name}.{column} is computed by the database and cannot be written.");
        }

        return index;
    }

    /// <summary>NEXTVAL and CURRVAL, called by the evaluator for expressions in this statement.</summary>
    long ISequenceHost.NextValue(string name)
    {
        DemandSequence(name, "UPDATE");
        return _catalog.Sequences.NextValue(name);
    }

    long ISequenceHost.CurrentValue(string name)
    {
        DemandSequence(name, "SELECT");
        return _catalog.Sequences.CurrentValue(name);
    }

    /// <summary>Runs a SELECT, a set operation or a WITH clause.</summary>
    private QueryResult RunQuery(QueryStmt query, EvalContext? outer) => query switch
    {
        SelectStmt select => Select(select, outer),
        SetOpStmt operation => SetOperation(operation, outer),
        ForJsonStmt json => ForJson(json, outer),
        ForXmlStmt xml => ForXml(xml, outer),
        OptionQueryStmt option => WithRecursionLimit(option.MaxRecursion, () => RunQuery(option.Query, outer)),
        ExplainStmt explain => Explain(explain),
        WithStmt with => With(with, outer),
        WriteQuery write => Run(write.Write),
        SummarizeStmt summarize => Summarize(summarize),
        _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Query not supported here."),
    };

    /// <summary>Runs the statement's writes, then checks its foreign keys against the state the whole statement leaves.</summary>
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

    // ---- WITH, set operations and SELECT ----

    /// <summary>
    /// Runs a WITH clause. Each common table expression is bound in order, so later ones can read earlier ones. A name bound
    /// here hides a table of the same name for the query only.
    /// </summary>
    private QueryResult With(WithStmt with, EvalContext? outer)
    {
        var (name, budget) = OuterLimitBudget(with, outer);
        return BindCtes(with.Ctes, with.Recursive, outer, () => RunQuery(with.Body, outer), name, budget);
    }

    /// <summary>
    /// In SQLite, SELECT cols FROM cte LIMIT n over one recursive CTE needs only n (plus OFFSET) rows of it, so the recursion
    /// stops once it has them. Any other shape needs every row, so it gets no budget.
    /// </summary>
    private (string? Name, long? Budget) OuterLimitBudget(WithStmt with, EvalContext? outer)
    {
        if (DialectScope.Current != RelationalInMemoryCompatibility.Sqlite || with.Ctes is not [var cte]
            || with.Body is not SelectStmt body || body.Limit is null || body.From is not { Table: { } table, Subquery: null }
            || !string.Equals(table, cte.Name, StringComparison.OrdinalIgnoreCase) || body.Joins.Count > 0 || body.Where is not null
            || body.GroupBy.Count > 0 || body.GroupingSets is not null || body.Having is not null || body.OrderBy.Count > 0
            || body.Distinct || body.DistinctOn is not null || body.WithTies || body.TopPercent || body.Hierarchy is not null
            || body.Locking is not null || !body.Items.All(item => item.Star || item.Expr is ColumnRef))
        {
            return (null, null);
        }

        var take = ToLimit(body.Limit, outer);
        if (take is null or < 0)
        {
            return (null, null);
        }

        var skip = body.Offset is null ? 0L : Math.Max(0L, ToLimit(body.Offset, outer) ?? 0L);
        return (cte.Name, take.Value + skip);
    }

    /// <summary>
    /// Binds the common table expressions in order, then runs the body with them visible. A name bound here hides a table
    /// of the same name for the body only.
    /// </summary>
    private QueryResult BindCtes(IReadOnlyList<CteDef> ctes, bool recursive, EvalContext? outer, Func<QueryResult> body,
        string? budgetFor = null, long? budget = null)
    {
        var saved = _ctes;
        _ctes = new Dictionary<string, QueryResult>(saved, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var cte in ctes)
            {
                var result = (recursive || IsImplicitlyRecursive(cte)) && cte.Query is SetOpStmt { Kind: "UNION" } union
                    ? RecursiveCte(cte, union, outer, string.Equals(cte.Name, budgetFor, StringComparison.OrdinalIgnoreCase) ? budget : null)
                    : RunQuery(cte.Query, outer);
                _ctes[cte.Name] = Named(result, cte);
            }

            return body();
        }
        finally
        {
            _ctes = saved;
        }
    }

    /// <summary>Gives a common table expression its declared column names, when it declares any.</summary>
    private static QueryResult Named(QueryResult result, CteDef cte)
    {
        if (cte.Columns is null)
        {
            return result;
        }

        if (cte.Columns.Count != result.Columns.Length)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"table {cte.Name} has {cte.Columns.Count} columns named but {result.Columns.Length} values.");
        }

        return new QueryResult(cte.Columns.ToArray(), result.Rows, 0) { Decimals = result.Decimals };
    }

    /// <summary>
    /// Runs a recursive common table expression. The anchor (the left operand of UNION) runs once; the recursive term (the
    /// right operand) then runs over the rows the previous step added, until a step adds none. UNION drops a row that was
    /// already produced, which is what ends a cycle; UNION ALL keeps every row.
    /// </summary>
    private QueryResult RecursiveCte(CteDef cte, SetOpStmt union, EvalContext? outer, long? outerBudget = null)
    {
        // The anchor may not read the expression itself, so the name is bound to no rows while it runs.
        _ctes[cte.Name] = new QueryResult(cte.Columns?.ToArray() ?? [], [], 0);
        var anchor = Named(RunQuery(union.Left, outer), cte);
        var columns = anchor.Columns;
        var seen = new HashSet<object?[]>(KeyComparer.Instance);
        var produced = new List<object?[]>();
        var working = new List<object?[]>();
        foreach (var row in anchor.Rows)
        {
            if (union.All || seen.Add(row))
            {
                produced.Add(row);
                working.Add(row);
            }
        }

        // The LIMIT and OFFSET of the compound apply to the whole recursion, as in SQLite: once enough rows exist, no further
        // step runs, so an endless recursion with a LIMIT ends.
        if (union.Limit is not null && union.OrderBy.Count > 0)
        {
            throw Unsupported("A recursive common table expression cannot have both ORDER BY and LIMIT.");
        }

        long? wanted = null;
        if (union.Limit is not null)
        {
            var take = ToLimit(union.Limit, outer);
            var skip = union.Offset is null ? 0L : Math.Max(0L, ToLimit(union.Offset, outer) ?? 0L);
            wanted = take is >= 0 ? take.Value + skip : null;
        }

        // An outer LIMIT needs only its own rows, so the recursion may stop once it has them.
        if (outerBudget is { } needed)
        {
            wanted = wanted is { } own ? Math.Min(own, needed) : needed;
        }

        for (var depth = 1; working.Count > 0 && (wanted is null || produced.Count < wanted); depth++)
        {
            _ctes[cte.Name] = new QueryResult(columns, working, 0);
            var step = RunQuery(union.Right, outer);
            if (step.Columns.Length != columns.Length)
            {
                throw ColumnCountMismatch(union.Kind, columns.Length, step.Columns.Length);
            }

            var next = new List<object?[]>();
            foreach (var row in step.Rows)
            {
                if (union.All || seen.Add(row))
                {
                    next.Add(row);
                }
            }

            CheckRecursion(depth, next.Count);
            produced.AddRange(next);
            working = next;
        }

        return new QueryResult(columns, Page(produced, union.Limit, union.Offset, outer), 0);
    }

    private static RelationalInMemoryException ColumnCountMismatch(string kind, int left, int right) =>
        new(
            RelationalInMemoryErrorCode.InvalidValue,
            $"SELECTs to the left and right of {kind} do not have the same number of result columns ({left} and {right}).");

    /// <summary>UNION, INTERSECT and EXCEPT, with or without ALL. NULLs count as equal rows, as they do in DISTINCT.</summary>
    private QueryResult SetOperation(SetOpStmt op, EvalContext? outer)
    {
        var left = RunQuery(op.Left, outer);
        var right = RunQuery(op.Right, outer);
        if (left.Columns.Length != right.Columns.Length)
        {
            throw ColumnCountMismatch(op.Kind, left.Columns.Length, right.Columns.Length);
        }

        var rightRows = new HashSet<object?[]>(right.Rows, KeyComparer.Instance);
        var rows = (op.Kind, op.All) switch
        {
            ("UNION", true) => left.Rows.Concat(right.Rows).ToList(),
            ("UNION", false) => Distinct(left.Rows.Concat(right.Rows)),
            ("INTERSECT", true) => Multiset(left.Rows, right.Rows, intersect: true),
            ("INTERSECT", false) => Distinct(left.Rows).Where(rightRows.Contains).ToList(),
            ("EXCEPT", true) => Multiset(left.Rows, right.Rows, intersect: false),
            ("EXCEPT", false) => Distinct(left.Rows).Where(row => !rightRows.Contains(row)).ToList(),
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown set operation {op.Kind}."),
        };

        if (op.OrderBy.Count > 0)
        {
            // A compound query orders by its result columns: by position, or by a name the first SELECT gives them.
            var positions = ResultPositions(op.OrderBy, left.Columns);
            var terms = op.OrderBy.Select((term, k) => (Term: term, Position: positions[k])).ToList();
            rows = SqlOrdering.SortRows(rows, row => terms.Select(t => row[t.Position]).ToArray(), op.OrderBy, new bool?[op.OrderBy.Count], terms.Select(t => left.Decimals?[t.Position] == true).ToArray());
        }

        return new QueryResult(left.Columns, Page(rows, op.Limit, op.Offset, outer), 0) { Decimals = left.Decimals };
    }

    private static int[] ResultPositions(IReadOnlyList<OrderItem> order, string[] columns) =>
        order.Select(term => term.Expr switch
        {
            Literal { Value: long position } when position >= 1 && position <= columns.Length => (int)position - 1,
            Literal { Value: long } => throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                "ORDER BY position is out of range of the result columns."),
            ColumnRef { Table: null } column => IndexOfColumn(columns, column.Column),
            _ => throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                "ORDER BY of a compound query must name a result column or give its position."),
        }).ToArray();

    private static int IndexOfColumn(string[] columns, string name)
    {
        var index = Array.FindIndex(columns, c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0
            ? index
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"ORDER BY column {name} is not in the result.");
    }

    private static List<object?[]> Distinct(IEnumerable<object?[]> rows)
    {
        var seen = new HashSet<object?[]>(KeyComparer.Instance);
        return rows.Where(row => seen.Add(row)).ToList();
    }

    /// <summary>
    /// INTERSECT ALL keeps a row as often as both sides hold it; EXCEPT ALL keeps a left row as often as the right side
    /// does not cancel it.
    /// </summary>
    private static List<object?[]> Multiset(List<object?[]> left, List<object?[]> right, bool intersect)
    {
        var counts = new Dictionary<object?[], int>(KeyComparer.Instance);
        foreach (var row in right)
        {
            counts[row] = counts.GetValueOrDefault(row) + 1;
        }

        var result = new List<object?[]>();
        foreach (var row in left)
        {
            var present = counts.GetValueOrDefault(row) > 0;
            if (present)
            {
                counts[row]--;
            }

            if (present == intersect)
            {
                result.Add(row);
            }
        }

        return result;
    }

    private QueryResult Select(SelectStmt s, EvalContext? outer)
    {
        var countsFoundRows = ReferenceEquals(s, _foundRowsSelect);
        var (scope, rows) = CorrelatedSource(s, outer);
        var items = ExpandItems(s.Items, scope);
        if (s.Hierarchy is { } hierarchy)
        {
            (scope, rows) = Expand(hierarchy, scope, rows);
        }

        var baseContext = new EvalContext(scope, EvalContext.NoRow, _parameters, this, outer);

        if (s.GroupBy is [ColumnRef { Table: null } all] && all.Column.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            // GROUP BY ALL groups by every item that holds no aggregate.
            s = s with { GroupBy = items.Where(i => !Evaluator.ContainsAggregate(i.Expr)).Select(i => i.Expr).ToList() };
        }

        if (s.Where is not null)
        {
            rows = Filtered(s.Where, rows, baseContext);
        }

        if (s.GroupingSets is { } sets)
        {
            // An alias or position in ROLLUP, CUBE or GROUPING SETS names the select item, as it does in GROUP BY.
            var resolved = sets.Select(set => GroupKeys(set, items, scope)).ToList();
            s = s with { GroupingSets = resolved, GroupBy = resolved.SelectMany(set => set).Distinct().ToList() };
        }

        var aggregate = s.GroupBy.Count > 0
            || s.Having is not null
            || items.Any(i => Evaluator.ContainsAggregate(i.Expr))
            || s.OrderBy.Any(o => Evaluator.ContainsAggregate(o.Expr));

        // The units are the rows, or the groups of an aggregate query. A window function sees all of them, so every
        // unit exists before any unit is projected.
        var windows = new WindowSet();
        var units = new List<EvalContext>();
        if (aggregate)
        {
            foreach (var (group, ungrouped) in Groups(s, GroupKeys(s.GroupBy, items, scope), rows, baseContext))
            {
                var representative = group.Count > 0 ? group[0] : new object?[scope.Columns.Count];
                var groupContext = new EvalContext(scope, representative, _parameters, this, outer, group, windows, units.Count, ungrouped);
                if (s.Having is not null && Evaluator.Predicate(s.Having, groupContext) != true)
                {
                    continue;
                }

                units.Add(groupContext);
            }
        }
        else
        {
            foreach (var row in rows)
            {
                units.Add(new EvalContext(scope, row, _parameters, this, outer, null, windows, units.Count) { RowNumber = units.Count + 1 });
            }
        }

        windows.Units = units;
        // On holds the DISTINCT ON values of a unit; it is empty when the query has no DISTINCT ON.
        var outputs = new List<(object?[] Values, object?[] Keys, object?[] On)>();
        foreach (var context in units)
        {
            var values = Project(items, context);
            var on = s.DistinctOn is null ? [] : s.DistinctOn.Select(e => Evaluator.Eval(e, context)).ToArray();
            outputs.Add((values, OrderKeys(s.OrderBy, items, values, context), on));
        }

        if (s.Distinct)
        {
            var seen = new HashSet<object?[]>(KeyComparer.Instance);
            outputs = outputs.Where(o => seen.Add(o.Values)).ToList();
        }

        if (s.OrderBy.Count > 0)
        {
            var ignoreCase = s.OrderBy.Select(o => Evaluator.CollationOf(o.Expr, baseContext)).ToArray();
            var orderDecimals = s.OrderBy.Select(o => Evaluator.IsExactDecimal(OrderExpression(o.Expr, items), baseContext)).ToArray();
            outputs = SqlOrdering.SortRows(outputs, o => o.Keys, s.OrderBy, ignoreCase, orderDecimals);
        }

        // DISTINCT ON keeps the first row of each set of equal values, after the ORDER BY has put the preferred row first.
        if (s.DistinctOn is not null)
        {
            var firsts = new HashSet<object?[]>(KeyComparer.Instance);
            outputs = outputs.Where(o => firsts.Add(o.On)).ToList();
        }

        if (countsFoundRows)
        {
            RecordFoundRows(s, outputs.Count, outer);
        }

        var result = s.WithTies && s.OrderBy.Count > 0 && s.Limit is not null
            ? PageWithTies(outputs, s, outer)
            : s.TopPercent && s.Limit is not null
            ? outputs.Select(o => o.Values).Take((int)Math.Ceiling(outputs.Count * Math.Clamp(Convert.ToDouble(Evaluator.Eval(s.Limit, new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this, outer)), System.Globalization.CultureInfo.InvariantCulture), 0, 100) / 100)).ToList()
            : Page(outputs.Select(o => o.Values).ToList(), s.Limit, s.Offset, outer);
        var decimals = items.Select(i => Evaluator.IsExactDecimal(i.Expr, baseContext)).ToArray();
        return new QueryResult(items.Select(i => i.Name).ToArray(), result, 0) { Decimals = decimals.Any(d => d) ? decimals : null };
    }

    /// <summary>
    /// FETCH FIRST n ROWS WITH TIES: the rows up to the offset and the limit, plus every following row whose ORDER BY keys equal
    /// the last row taken.
    /// </summary>
    private List<object?[]> PageWithTies(List<(object?[] Values, object?[] Keys, object?[] On)> outputs, SelectStmt s, EvalContext? outer)
    {
        var skip = (int)Math.Min(int.MaxValue, Math.Max(0L, s.Offset is null ? 0L : ToLimit(s.Offset, outer) ?? 0L));
        var take = Math.Min(outputs.Count, ToLimit(s.Limit!, outer) is { } limit && limit >= 0 ? limit : outputs.Count);
        var end = Math.Min(outputs.Count, skip + (int)take);
        while (end > skip && end < outputs.Count && KeysEqual(outputs[end - 1].Keys, outputs[end].Keys))
        {
            end++;
        }

        return outputs.Skip(skip).Take(Math.Max(0, end - skip)).Select(o => o.Values).ToList();
    }

    private static bool KeysEqual(object?[] a, object?[] b) =>
        a.Length == b.Length && a.Zip(b).All(pair => SqlValue.KeyEquals(pair.First, pair.Second));

    /// <summary>
    /// Applies OFFSET then LIMIT. A NULL limit means no limit, and a negative one does too, as in SQLite; a negative offset
    /// skips nothing.
    /// </summary>
    private List<T> Page<T>(List<T> rows, Expr? limit, Expr? offset, EvalContext? outer)
    {
        var skip = offset is null ? 0L : Math.Max(0L, ToLimit(offset, outer) ?? 0L);
        var take = limit is null ? null : ToLimit(limit, outer);
        var count = take is null or < 0 ? long.MaxValue : take.Value;
        return rows.Skip((int)Math.Min(skip, int.MaxValue)).Take((int)Math.Min(count, int.MaxValue)).ToList();
    }

    private long? ToLimit(Expr expr, EvalContext? outer)
    {
        var value = Evaluator.Eval(expr, new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this, outer));
        return value is null ? null : (long)SqlValue.ToDouble(Evaluator.ToNumber(value));
    }

    /// <summary>
    /// The groups of an aggregate query, each with the grouped columns its grouping set leaves out. Without GROUP BY there is
    /// one group, even when there are no rows. A grouping set that is empty (the grand total) is one group too.
    /// </summary>
    private IEnumerable<(List<object?[]> Rows, IReadOnlySet<Expr>? Ungrouped)> Groups(SelectStmt s, IReadOnlyList<Expr> keys, List<object?[]> rows, EvalContext baseContext)
    {
        if (s.GroupingSets is null)
        {
            if (keys.Count == 0)
            {
                return new List<(List<object?[]>, IReadOnlySet<Expr>?)> { (rows, null) };
            }

            return GroupRows(keys, rows, baseContext).Select(group => (group, (IReadOnlySet<Expr>?)null));
        }

        var result = new List<(List<object?[]>, IReadOnlySet<Expr>?)>();
        foreach (var set in s.GroupingSets)
        {
            var left = new HashSet<Expr>(s.GroupBy.Where(e => !set.Contains(e)));
            var ungrouped = left.Count == 0 ? null : left;
            List<List<object?[]>> groups = set.Count == 0 ? [rows] : GroupRows(set, rows, baseContext);
            result.AddRange(groups.Select(group => (group, (IReadOnlySet<Expr>?)ungrouped)));
        }

        return s.RollupOrder ? SubtotalsAfterRows(s, result, baseContext) : result;
    }

    /// <summary>
    /// The GROUP BY keys with each select-item alias replaced by its expression. A name that an input column has is still
    /// that column. Only the dialects that accept an alias in GROUP BY (SQLite, PostgreSQL, MySQL and MariaDB) change it.
    /// </summary>
    private static IReadOnlyList<Expr> GroupKeys(IReadOnlyList<Expr> groupBy, List<Projection> items, Scope scope)
    {
        if (groupBy.Count == 0 || DialectScope.Current is not (RelationalInMemoryCompatibility.Sqlite or RelationalInMemoryCompatibility.PostgreSql
            or RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb))
        {
            return groupBy;
        }

        return groupBy.Select(key =>
        {
            // A whole number names the select item at that position.
            if (key is Literal { Value: long position } && position >= 1 && position <= items.Count)
            {
                return items[(int)position - 1].Expr;
            }

            if (key is not ColumnRef { Table: null } column || scope.Resolve(null, column.Column) >= 0)
            {
                return key;
            }

            var item = items.FirstOrDefault(i => string.Equals(i.Alias, column.Column, StringComparison.OrdinalIgnoreCase));
            return item is null ? key : item.Expr;
        }).ToList();
    }

    private static List<List<object?[]>> GroupRows(IReadOnlyList<Expr> keys, List<object?[]> rows, EvalContext baseContext)
    {
        var groups = new Dictionary<object?[], List<object?[]>>(KeyComparer.Instance);
        var order = new List<List<object?[]>>();
        foreach (var row in rows)
        {
            var context = baseContext.WithRow(row);
            var key = keys.Select(g => Evaluator.Eval(g, context)).ToArray();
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
                    // A column hidden by a USING join is not part of *.
                    if (!column.Hidden && !column.RowId && item.Except?.Contains(column.Column, StringComparer.OrdinalIgnoreCase) != true && (item.StarTable is null || string.Equals(column.Table, item.StarTable, StringComparison.OrdinalIgnoreCase)))
                    {
                        DemandColumn(column);
                        result.Add(new Projection(new ColumnRef(column.Table, column.Column), column.Column, null));
                    }
                }

                continue;
            }

            var expr = item.Expr!;
            var name = item.Alias ?? (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite && expr is not ColumnRef && item.Source is not null
                ? item.Source
                : NameOf(expr));
            result.Add(new Projection(expr, name, item.Alias));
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

    /// <summary>
    /// ORDER BY keys. A position (a bare integer) sorts by that output column, and a bare name that matches a select alias
    /// sorts by that output column.
    /// </summary>
    /// <summary>The expression an ORDER BY term sorts by: the select item it names by position or alias, or itself.</summary>
    private static Expr OrderExpression(Expr expr, List<Projection> items)
    {
        if (expr is Literal { Value: long position } && position >= 1 && position <= items.Count)
        {
            return items[(int)position - 1].Expr;
        }

        var alias = expr is ColumnRef { Table: null } column
            ? items.FindIndex(i => string.Equals(i.Alias, column.Column, StringComparison.OrdinalIgnoreCase))
            : -1;
        return alias >= 0 ? items[alias].Expr : expr;
    }

    private object?[] OrderKeys(IReadOnlyList<OrderItem> order, List<Projection> items, object?[] values, EvalContext context)
    {
        var keys = new object?[order.Count];
        for (var k = 0; k < order.Count; k++)
        {
            var expr = order[k].Expr;
            if (expr is Literal { Value: long position })
            {
                if (position < 1 || position > items.Count)
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.InvalidValue,
                        "ORDER BY position is out of range of the result columns.");
                }

                keys[k] = values[position - 1];
                continue;
            }

            var alias = expr is ColumnRef { Table: null } column
                ? items.FindIndex(i => string.Equals(i.Alias, column.Column, StringComparison.OrdinalIgnoreCase))
                : -1;
            keys[k] = alias >= 0 ? values[alias] : Evaluator.Eval(expr, context);
        }

        return keys;
    }

    /// <summary>
    /// The rows of the FROM clause. With no joins, the WHERE clause may narrow the table through an index; the caller
    /// still applies the WHERE clause to the rows that come back.
    /// </summary>
    private (Scope Scope, List<object?[]> Rows) Source(FromSource? from, IReadOnlyList<JoinClause> joins, Expr? where = null)
    {
        if (from is null)
        {
            return (new Scope([]), [EvalContext.NoRow]);
        }

        var (scope, rows) = Load(from, joins.Count == 0 ? where : null);
        foreach (var join in joins)
        {
            if (join.Source.Lateral)
            {
                (scope, rows) = LateralJoin(scope, rows, join);
                continue;
            }

            var (rightScope, rightRows) = Load(join.Source);
            var (on, shared) = JoinCondition(join, scope, rightScope);
            // The right side's USING columns are hidden: the left side's copy is the one that is shown.
            var rightColumns = rightScope.Columns
                .Select((c, i) => shared.Any(p => p.Right == i) ? c with { Hidden = true } : c);
            var combined = new Scope(scope.Columns.Concat(rightColumns).ToList());
            var leftWidth = scope.Columns.Count;
            var rightWidth = rightScope.Columns.Count;
            var keepLeft = join.Kind is "LEFT" or "FULL";
            var keepRight = join.Kind is "RIGHT" or "FULL";
            var rightMatched = new bool[rightRows.Count];

            var result = new List<object?[]>();
            foreach (var left in rows)
            {
                var matched = false;
                for (var j = 0; j < rightRows.Count; j++)
                {
                    var row = Concat(left, rightRows[j]);
                    if (on is null || Evaluator.Predicate(on, new EvalContext(combined, row, _parameters, this)) == true)
                    {
                        result.Add(row);
                        matched = true;
                        rightMatched[j] = true;
                    }
                }

                if (!matched && keepLeft)
                {
                    result.Add(Concat(left, new object?[rightWidth]));
                }
            }

            if (keepRight)
            {
                for (var j = 0; j < rightRows.Count; j++)
                {
                    if (rightMatched[j])
                    {
                        continue;
                    }

                    var row = Concat(new object?[leftWidth], rightRows[j]);
                    // A USING column of an unmatched right row takes the right side's value, as COALESCE would.
                    foreach (var (leftIndex, rightIndex) in shared)
                    {
                        row[leftIndex] = rightRows[j][rightIndex];
                    }

                    result.Add(row);
                }
            }

            scope = combined;
            rows = result;
        }

        return (scope, rows);
    }

    /// <summary>
    /// A lateral join: the subquery runs once for each row of the left side and may read that row's columns. CROSS APPLY and
    /// JOIN LATERAL keep the rows that produce results; OUTER APPLY and LEFT JOIN LATERAL also keep a left row with NULLs.
    /// </summary>
    /// <summary>
    /// The rows of JSON_TABLE: the document and root path are evaluated in the context (so they may read the left side's
    /// columns), the root must select an array or an object, and each element gives one row.
    /// </summary>
    /// <summary>The column names of JSON_TABLE or OPENJSON. Without a WITH list, OPENJSON has key, value and type.</summary>
    private static string[] JsonColumnNames(JsonTableSpec spec) =>
        spec.OpenJson && spec.Columns.Count == 0 ? ["key", "value", "type"] : Leaves(spec.Columns).Select(c => c.Name).ToArray();

    private (string[] Columns, List<object?[]> Rows) JsonTableRows(JsonTableSpec spec, EvalContext context)
    {
        var columns = JsonColumnNames(spec);
        var document = Evaluator.Eval(spec.Document, context);
        var root = Evaluator.Eval(spec.Path, context);
        if (document is null || root is null)
        {
            return (columns, []);
        }

        if (spec.OpenJson && spec.Columns.Count == 0)
        {
            return (columns, OpenJsonRows(document, root));
        }

        if (NeedsPathMatching(spec, root))
        {
            return (columns, MatchedJsonTableRows(spec, document, root, context));
        }

        var elements = ScalarFunctions.TryInvoke("JSON_QUERY", [document, root], DialectScope.Current, out var selected) && selected is string text
            ? JsonNode.Parse(text)
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "JSON_TABLE: the path must select an array or an object.");
        var items = elements is JsonArray array ? array.ToList() : [elements];

        var rows = new List<object?[]>();
        foreach (var item in items)
        {
            var itemText = item!.ToJsonString();
            var row = new object?[spec.Columns.Count];
            for (var i = 0; i < spec.Columns.Count; i++)
            {
                var column = spec.Columns[i];
                var path = column.Path ?? "$." + column.Name;
                ScalarFunctions.TryInvoke("JSON_VALUE", [itemText, path], DialectScope.Current, out var value);
                row[i] = Evaluator.Eval(new CastExpr(new Literal(value), column.Type), context);
            }

            rows.Add(row);
        }

        return (columns, rows);
    }

    /// <summary>
    /// OPENJSON without a WITH list: one row per member of an object or element of an array, with the key (member name or
    /// index), the value as text (JSON text for an object or array) and the SQL Server type code (0 null, 1 string, 2 number,
    /// 3 boolean, 4 array, 5 object).
    /// </summary>
    private static List<object?[]> OpenJsonRows(object document, object root)
    {
        var node = ScalarFunctions.JsonNavigate(ScalarFunctions.JsonRoot(document), ScalarFunctions.JsonPath(ScalarFunctions.S(root)));
        var rows = new List<object?[]>();
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    rows.Add(OpenJsonRow(key, value));
                }

                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    rows.Add(OpenJsonRow(i.ToString(CultureInfo.InvariantCulture), array[i]));
                }

                break;
        }

        return rows;
    }

    private static object?[] OpenJsonRow(string key, JsonNode? value)
    {
        var (text, type) = value switch
        {
            null => ((object?)null, 0L),
            JsonObject => (value.ToJsonString(), 5L),
            JsonArray => (value.ToJsonString(), 4L),
            JsonValue scalar when scalar.TryGetValue<bool>(out var flag) => ((object?)(flag ? "true" : "false"), 3L),
            JsonValue scalar when scalar.TryGetValue<string>(out var str) => (str, 1L),
            _ => (value.ToJsonString(), 2L),
        };
        return [key, text, type];
    }

    private (Scope Scope, List<object?[]> Rows) LateralJoin(Scope left, List<object?[]> rows, JoinClause join)
    {
        var subquery = join.Source.Subquery;
        // A subquery's columns are read from a run on a NULL row, so they are known even when the left side is empty.
        // JSON_TABLE's columns are known from its definition.
        var rightColumns = join.Source.Function is not null
            ? TableFunctionColumns(join.Source)
            : join.Source.JsonTable is { } spec
            ? JsonColumnNames(spec).Select(c => new ScopeColumn(join.Source.Alias, c)).ToList()
            : RunQuery(subquery!, new EvalContext(left, new object?[left.Columns.Count], _parameters, this))
                .Columns.Select(c => new ScopeColumn(join.Source.Alias, c)).ToList();
        var combined = new Scope(left.Columns.Concat(rightColumns).ToList());
        var keepLeft = join.Kind is "LEFT" or "FULL";
        var result = new List<object?[]>();
        foreach (var leftRow in rows)
        {
            var context = new EvalContext(left, leftRow, _parameters, this, _sourceOuter);
            var derived = join.Source.Function is not null
                ? TableFunctionRows(join.Source, context).Rows
                : join.Source.JsonTable is { } jsonSpec
                ? JsonTableRows(jsonSpec, context).Rows
                : RunQuery(subquery!, context).Rows;
            var matched = false;
            foreach (var rightRow in derived)
            {
                var row = Concat(leftRow, rightRow);
                if (join.On is null || Evaluator.Predicate(join.On, new EvalContext(combined, row, _parameters, this)) == true)
                {
                    result.Add(row);
                    matched = true;
                }
            }

            if (!matched && keepLeft)
            {
                result.Add(Concat(leftRow, new object?[rightColumns.Count]));
            }
        }

        return (combined, result);
    }

    /// <summary>
    /// The condition of a join. USING and NATURAL compare the columns the two sides share, and return the pairs of positions
    /// they compare, so the right side's copies can be hidden.
    /// </summary>
    private static (Expr? On, List<(int Left, int Right)> Shared) JoinCondition(JoinClause join, Scope left, Scope right)
    {
        if (join.On is not null || join.Using is null && !join.Natural)
        {
            return (join.On, []);
        }

        var names = join.Using ?? left.Columns
            .Where(c => !c.Hidden && !c.RowId)
            .Select(c => c.Column)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => right.Columns.Any(c => string.Equals(c.Column, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var shared = new List<(int Left, int Right)>();
        Expr? on = null;
        foreach (var name in names)
        {
            var leftIndex = left.Resolve(null, name);
            var rightIndex = right.Resolve(null, name);
            if (leftIndex < 0 || rightIndex < 0)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotFound,
                    $"cannot join using column {name} - column not present in both tables.");
            }

            shared.Add((leftIndex, rightIndex));
            var equal = new BinaryOp(
                "=",
                new ColumnRef(left.Columns[leftIndex].Table, name),
                new ColumnRef(right.Columns[rightIndex].Table, name));
            on = on is null ? equal : new BinaryOp("AND", on, equal);
        }

        return (on, shared);
    }

    private (Scope Scope, List<object?[]> Rows) Load(FromSource source, Expr? where = null)
    {
        var (scope, rows) = LoadSource(source, where);
        if (source.ColumnAliases is { } names)
        {
            var visible = scope.Columns.Where(c => !c.Hidden && !c.RowId).ToList();
            if (names.Count > visible.Count)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{source.Alias} has {visible.Count} columns but {names.Count} aliases.");
            }

            scope = new Scope(scope.Columns.Select((c, i) => i < names.Count ? c with { Column = names[i] } : c).ToList());
        }

        return (scope, source.Sample is { } sample ? Sampled(rows, sample) : rows);
    }

    private (Scope Scope, List<object?[]> Rows) LoadSource(FromSource source, Expr? where)
    {
        if (QuerySyntaxSource(source) is { } loaded)
        {
            return loaded;
        }

        if (source.Function is not null)
        {
            if (source.Ordinality)
            {
                var (functionScope, functionRows) = TableFunctionRows(source, _sourceOuter);
                return (
                    new Scope(functionScope.Columns.Append(new ScopeColumn(source.Alias, "ordinality")).ToList()),
                    functionRows.Select((r, i) => (object?[])[.. r, (long)(i + 1)]).ToList());
            }

            return TableFunctionRows(source, _sourceOuter);
        }

        if (source.Pivot is { } pivot)
        {
            return Pivoted(source.Alias, pivot);
        }

        if (source.Unpivot is { } unpivot)
        {
            return Unpivoted(source.Alias, unpivot);
        }

        if (source.Table is { } systemName && SystemView(source.Alias, systemName) is { } systemView)
        {
            return systemView;
        }

        if (source.JsonTable is { } jsonTable)
        {
            var (columns, jsonRows) = JsonTableRows(jsonTable, ConstantContext(_sourceOuter));
            return (new Scope(columns.Select(c => new ScopeColumn(source.Alias, c)).ToList()), jsonRows);
        }

        if (source.SystemTime is { } temporal)
        {
            return TemporalRows(source, temporal);
        }

        if (source.VectorSearch is { } search)
        {
            return VectorSearchRows(source, search);
        }

        if (source.Subquery is not null)
        {
            var derived = RunQuery(source.Subquery, outer: null);
            var columns = derived.Columns.Select((c, i) => new ScopeColumn(source.Alias, c, ExactDecimal: derived.Decimals?[i] == true)).ToList();
            return (new Scope(columns), derived.Rows);
        }

        if (_ctes.TryGetValue(source.Table!, out var cte))
        {
            var columns = cte.Columns.Select((c, i) => new ScopeColumn(source.Alias, c, ExactDecimal: cte.Decimals?[i] == true)).ToList();
            return (new Scope(columns), cte.Rows);
        }

        if (_catalog.FindObject("view:" + source.Table!) is ViewDef view)
        {
            if (_viewDepth >= MaxViewDepth)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"View {view.Name} is nested too deeply, or refers to itself.");
            }

            // As in PostgreSQL, a view reads its tables with its owner's rights, and the owner is the superuser.
            Demand(view.Name, "SELECT");
            _viewDepth++;
            _elevated++;
            try
            {
                var expanded = RunQuery(view.Query, outer: null);
                var names = view.Columns ?? expanded.Columns;
                return (new Scope(names.Select((c, i) => new ScopeColumn(source.Alias, c, ExactDecimal: expanded.Decimals?[i] == true)).ToList()), expanded.Rows);
            }
            finally
            {
                _elevated--;
                _viewDepth--;
            }
        }

        // SQLite's catalog: sqlite_master (and its alias sqlite_schema) lists the schema objects with their DDL.
        if (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite
            && (string.Equals(source.Table, "sqlite_master", StringComparison.OrdinalIgnoreCase) || string.Equals(source.Table, "sqlite_schema", StringComparison.OrdinalIgnoreCase)))
        {
            var catalogColumns = new[] { "type", "name", "tbl_name", "rootpage", "sql" };
            var catalogRows = InMemorySession.SchemaObjectsOf(_catalog, RelationalInMemoryCompatibility.Sqlite)
                // Entries that only replay security or a disabled trigger for a backup are not schema objects.
                .Where(o => !o.Security && !o.Replay)
                .Select(o => (object?[])[o.Type, o.Name, o.Table ?? o.Name, 0L, o.Sql])
                .ToList();
            return (new Scope(catalogColumns.Select(c => new ScopeColumn(source.Alias, c)).ToList()), catalogRows);
        }

        if (!source.Only && HierarchyRows(source) is { } hierarchy)
        {
            return hierarchy;
        }

        var table = _catalog.Get(source.Table!);
        var scope = RowEvaluator.RowIdScope(table.Def, source.Alias);
        var readable = Allowed(table.Def, "SELECT");
        // A role limited to some columns scans: an index lookup would tell it which values the other columns hold.
        var rowIds = Visible(table, (readable is null ? IndexedRowIds(table, where, source.Alias) : null) ?? table.Rows.Keys.ToList());
        var rows = rowIds.Select(id => RowEvaluator.WithRowId(table.Def, table.Rows[id], id)).ToList();
        var (read, readRows) = _tracked?.Contains(source) == true ? Tracked(source, scope, rows, rowIds) : (scope, rows);
        return readable is null ? (read, readRows) : Masked(read, readRows, readable);
    }

    private static object?[] Concat(object?[] left, object?[] right)
    {
        var row = new object?[left.Length + right.Length];
        left.CopyTo(row, 0);
        right.CopyTo(row, left.Length);
        return row;
    }

    // ---- INSERT / UPDATE / DELETE ----

    /// <summary>The error an OR FAIL statement keeps after the rows before it are written.</summary>
    internal RelationalInMemoryException? PartialFailure { get; private set; }

    /// <summary>The errors a constraint breaks: the ones an INSERT or UPDATE can fail with on a row.</summary>
    internal static bool IsConstraintViolation(RelationalInMemoryErrorCode code) => code is
        RelationalInMemoryErrorCode.UniqueViolation or RelationalInMemoryErrorCode.PrimaryKeyViolation
        or RelationalInMemoryErrorCode.NotNullViolation or RelationalInMemoryErrorCode.CheckViolation
        or RelationalInMemoryErrorCode.ForeignKeyViolation;

    private QueryResult Insert(InsertStmt s)
    {
        var table = _catalog.GetForWrite(s.Table);
        var def = table.Def;
        var insertable = Allowed(def, "INSERT");
        if (s.Upsert is { DoNothing: false })
        {
            Demand(def.Name, "UPDATE");
        }

        if (s.ReplaceConflicts)
        {
            Demand(def.Name, "DELETE");
        }

        if (s.Returning is not null || s.Upsert is { DoNothing: false })
        {
            Demand(def.Name, "SELECT");
        }
        // DEFAULT VALUES is an insert with no columns and one empty row: every column takes its default (NULL, or the next id).
        var defaultValues = s.Columns.Count == 0 && s.Rows.Count == 1 && s.Rows[0].Count == 0;
        var targets = defaultValues
            ? Array.Empty<int>()
            : s.Columns.Count == 0
            ? Enumerable.Range(0, def.Columns.Count).ToArray()
            : s.Columns.Select(c => WritableColumnIndex(def, c)).ToArray();
        DemandColumns(def, insertable, targets, "INSERT");

        using var viewChecks = Checking(def, s.ViewChecks);
        IReadOnlyList<string>? target = s.Upsert?.Constraint is { } constraint ? ConstraintColumns(table, constraint) : s.Upsert?.Target;
        if (target is not null && !table.HasUniqueKeyOn(target))
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"ON CONFLICT target does not match a primary key or unique index of table {def.Name}.");
        }

        // An INSERT ... SELECT inserts the query's rows, which are read before any of them is written.
        IEnumerable<IReadOnlyList<Expr>> source = s.Query is null
            ? s.Rows
            : RunQuery(s.Query, outer: null).Rows
                .Select(row => (IReadOnlyList<Expr>)row.Select(value => (Expr)new Literal(value)).ToList())
                .ToList();

        var constant = new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this);
        var inserted = new List<object?[]>();
        try
        {
            foreach (var values in source)
            {
                if (values.Count != targets.Length)
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.InvalidValue,
                        $"{values.Count} values for {targets.Length} columns in table {def.Name}.");
                }

                var row = NewRow(def, targets, values, constant);
                AssignRootSequence(def, row);
                table.AssignSequence(row);
                var into = Route(table, row);
                if (s.ReplaceConflicts)
                {
                    // REPLACE deletes each existing row that holds a key the new row takes, then inserts the new row.
                    while (into.FindConflict(row, null) is long replaced)
                    {
                        if (Visible(into, [replaced], "DELETE").Count == 0)
                        {
                            throw Denied($"The row to replace is hidden by the row level security policy of table {def.Name}.");
                        }

                        DeleteRow(into.Def.Name, replaced);
                    }
                }
                else if (s.Upsert is not null || s.IgnoreConflicts)
                {
                    var conflict = into.FindConflict(row, target);
                    if (conflict is long existing)
                    {
                        // DO UPDATE changes the existing row; DO NOTHING and OR IGNORE leave it, and skip the new row.
                        if (s.Upsert is { DoNothing: false } update && UpdateExisting(into, existing, row, update) is { } updated)
                        {
                            inserted.Add(updated);
                        }

                        continue;
                    }

                    // OR IGNORE also skips a row that breaks a NOT NULL or CHECK constraint.
                    if (s.IgnoreConflicts && !ConstraintsHold(into.Def, row))
                    {
                        continue;
                    }
                }

                CheckRow(into.Def, row);
                if (s.Returning is not null && Policies(def, "SELECT", newRow: false) is { } shown && !shown(row))
                {
                    throw Denied($"The new row would be hidden by the row level security policy of table {def.Name}.");
                }

                if (!WriteInsert(into, row))
                {
                    continue;
                }

                inserted.Add(row);
                _writtenRows.Add((into.Def, row));
            }
        }
        catch (RelationalInMemoryException error) when (s.ConflictAction == "FAIL" && IsConstraintViolation(error.Code))
        {
            // OR FAIL keeps the rows written before the violation, and the statement still fails with the violation.
            PartialFailure = error;
        }

        return Returning(s.Returning, def, inserted.Select(r => ((object?[]?)null, (object?[]?)r, "INSERT")), inserted.Count);
    }

    /// <summary>A row for an insert. The listed columns take their values; an unlisted column takes its default, or NULL.</summary>
    private object?[] NewRow(TableDef def, int[] targets, IReadOnlyList<Expr> values, EvalContext context)
    {
        var listed = new HashSet<int>(targets);
        var row = new object?[def.Columns.Count];
        for (var i = 0; i < def.Columns.Count; i++)
        {
            if (!listed.Contains(i) && def.Columns[i].Default is { } defaultExpr)
            {
                row[i] = SqlValue.Coerce(Evaluator.Eval(defaultExpr, context), def.Columns[i]);
            }
        }

        for (var i = 0; i < targets.Length; i++)
        {
            var column = def.Columns[targets[i]];
            row[targets[i]] = SqlValue.Coerce(Evaluator.Eval(values[i], context), column);
        }

        return row;
    }

    /// <summary>
    /// ON CONFLICT DO UPDATE: sets the listed columns of the existing row. The table's columns name the existing row, and
    /// excluded.column names the row that was proposed. Returns null when the WHERE clause leaves the row alone.
    /// </summary>
    private object?[]? UpdateExisting(TableData table, long rowId, object?[] proposed, UpsertClause update)
    {
        var def = table.Def;
        var scope = new Scope(
            def.Columns.Select(c => new ScopeColumn(def.Name, c.Name, c.Collation))
                .Concat(def.Columns.Select(c => new ScopeColumn("excluded", c.Name, c.Collation, Hidden: true)))
                .ToList());
        if (Visible(table, [rowId], "UPDATE").Count == 0)
        {
            throw Denied($"The row to update is hidden by the row level security policy of table {def.Name}.");
        }

        var old = table.Rows[rowId];
        var context = new EvalContext(scope, Concat(old, proposed), _parameters, this);
        if (update.Where is not null && Evaluator.Predicate(update.Where, context) != true)
        {
            return null;
        }

        var row = (object?[])old.Clone();
        foreach (var (column, value) in update.Sets)
        {
            var index = WritableColumnIndex(def, column);
            var definition = def.Columns[index];
            row[index] = SqlValue.Coerce(Evaluator.Eval(value, context), definition);
        }

        CheckRow(def, row);
        CheckReferencedKeyChange(def, old, row);
        table.AssignSequence(row);
        if (!WriteUpdate(table, rowId, row))
        {
            return null;
        }

        _writtenRows.Add((def, row));
        return row;
    }

    /// <summary>True when a row breaks neither its NOT NULL constraints nor its CHECK constraints.</summary>
    private bool ConstraintsHold(TableDef def, object?[] row)
    {
        try
        {
            CheckRow(def, row);
            return true;
        }
        catch (RelationalInMemoryException exception) when (exception.Code is RelationalInMemoryErrorCode.NotNullViolation or RelationalInMemoryErrorCode.CheckViolation)
        {
            return false;
        }
    }

    private QueryResult Update(UpdateStmt s)
    {
        var table = _catalog.GetForWrite(s.Table);
        var def = table.Def;
        var updatable = Allowed(def, "UPDATE");
        DemandColumns(def, updatable, s.Sets.Select(set => WritableColumnIndex(def, set.Column)), "UPDATE");
        if (s.Where is not null || s.Returning is not null)
        {
            _ = Allowed(def, "SELECT");
        }

        using var viewChecks = Checking(def, s.ViewChecks);
        if (s.ConflictAction is not null && (s.From is not null || s.Joined))
        {
            throw Unsupported($"UPDATE OR {s.ConflictAction} is not supported over joined tables.");
        }

        if (s.From is not null)
        {
            return UpdateFrom(s, table, s.From);
        }

        var scope = ReadScope(def, RowEvaluator.RowIdScope(def, s.Alias));
        var setColumns = s.Sets.Select(set => WritableColumnIndex(def, set.Column)).ToArray();

        var updated = new List<object?[]>();
        var replaced = new List<object?[]>();
        try
        {
            foreach (var rowId in Limited(table, MatchingRowIds(table, s.Where, s.Alias, "UPDATE"), s.RowLimit, s.Alias))
            {
                // A REPLACE may have deleted this row while an earlier row was written.
                if (!table.Rows.ContainsKey(rowId))
                {
                    continue;
                }

                var old = table.Rows[rowId];
                var context = new EvalContext(scope, RowEvaluator.WithRowId(def, old, rowId), _parameters, this);
                var row = (object?[])old.Clone();
                for (var k = 0; k < s.Sets.Count; k++)
                {
                    var column = def.Columns[setColumns[k]];
                    var value = Evaluator.Eval(s.Sets[k].Value, context);
                    row[setColumns[k]] = SqlValue.Coerce(value, column);
                }

                if (MoveRow(table, rowId, row))
                {
                    continue;
                }

                if (s.ConflictAction is not null && !ResolveUpdateConflict(table, rowId, row, s.ConflictAction))
                {
                    continue;
                }

                CheckRow(def, row);
                CheckReferencedKeyChange(def, old, row);
                table.AssignSequence(row);
                if (!WriteUpdate(table, rowId, row))
                {
                    continue;
                }

                updated.Add(row);
                replaced.Add(old);
                _writtenRows.Add((def, row));
            }
        }
        catch (RelationalInMemoryException error) when (s.ConflictAction == "FAIL" && IsConstraintViolation(error.Code))
        {
            // OR FAIL keeps the rows written before the violation, and the statement still fails with the violation.
            PartialFailure = error;
        }

        return Returning(s.Returning, def, updated.Select((r, i) => ((object?[]?)replaced[i], (object?[]?)r, "UPDATE")), updated.Count, s.Alias);
    }

    /// <summary>
    /// SQLite's UPDATE OR IGNORE skips a row whose new values break a NOT NULL, CHECK or unique constraint. UPDATE OR REPLACE
    /// deletes each other row that holds a key the new values take. ABORT is the default, so it changes nothing here. Returns
    /// false when the row is skipped.
    /// </summary>
    private bool ResolveUpdateConflict(TableData table, long rowId, object?[] row, string action)
    {
        switch (action)
        {
            case "IGNORE":
                if (!ConstraintsHold(table.Def, row))
                {
                    return false;
                }

                // A key held by the row itself is no conflict, since the row is replaced.
                var holder = table.FindConflict(row, null);
                return holder is null || holder == rowId;

            case "REPLACE":
                while (table.FindConflict(row, null) is long replaced && replaced != rowId)
                {
                    if (Visible(table, [replaced], "DELETE").Count == 0)
                    {
                        throw Denied($"The row to replace is hidden by the row level security policy of table {table.Def.Name}.");
                    }

                    DeleteRow(table.Def.Name, replaced);
                }

                return true;

            default:
                return true;
        }
    }

    private QueryResult Delete(DeleteStmt s)
    {
        var table = _catalog.GetForWrite(s.Table);
        var def = table.Def;
        Demand(def.Name, "DELETE");
        if (s.Where is not null || s.Returning is not null)
        {
            _ = Allowed(def, "SELECT");
        }

        if (s.Using is not null)
        {
            return DeleteUsing(s, table, s.Using);
        }

        var removed = new List<object?[]>();
        long affected = 0;
        foreach (var rowId in Limited(table, MatchingRowIds(table, s.Where, s.Alias, "DELETE"), s.RowLimit, s.Alias))
        {
            if (!table.Rows.TryGetValue(rowId, out var old))
            {
                // An earlier cascade in this statement already removed the row.
                continue;
            }

            if (DeleteRow(def.Name, rowId))
            {
                removed.Add(old);
                affected++;
            }
        }

        return Returning(s.Returning, def, removed.Select(r => ((object?[]?)r, (object?[]?)null, "DELETE")), affected, s.Alias);
    }

    /// <summary>UPDATE ... FROM: each target row is updated by the first row of the FROM tables that satisfies the WHERE clause.</summary>
    private QueryResult UpdateFrom(UpdateStmt s, TableData table, FromItems from)
    {
        var def = table.Def;
        var (fromScope, fromRows) = Source(from.First, from.Joins);
        var scope = new Scope(ReadScope(def, RowEvaluator.ScopeOf(def, s.Alias)).Columns.Concat(fromScope.Columns).ToList());
        var setColumns = s.Sets.Select(set => WritableColumnIndex(def, set.Column)).ToArray();

        var updated = new List<object?[]>();
        var replaced = new List<object?[]>();
        foreach (var rowId in Visible(table, table.Rows.Keys, "UPDATE"))
        {
            var old = table.Rows[rowId];
            foreach (var fromRow in fromRows)
            {
                var context = new EvalContext(scope, Concat(old, fromRow), _parameters, this);
                if (s.Where is not null && Evaluator.Predicate(s.Where, context) != true)
                {
                    continue;
                }

                var row = (object?[])old.Clone();
                for (var k = 0; k < s.Sets.Count; k++)
                {
                    var column = def.Columns[setColumns[k]];
                    row[setColumns[k]] = SqlValue.Coerce(Evaluator.Eval(s.Sets[k].Value, context), column);
                }

                CheckRow(def, row);
                CheckReferencedKeyChange(def, old, row);
                table.AssignSequence(row);
                if (!WriteUpdate(table, rowId, row))
                {
                    break;
                }

                updated.Add(row);
                replaced.Add(old);
                _writtenRows.Add((def, row));
                break;
            }
        }

        return Returning(s.Returning, def, updated.Select((r, i) => ((object?[]?)replaced[i], (object?[]?)r, "UPDATE")), updated.Count, s.Alias);
    }

    /// <summary>DELETE ... USING: a target row is deleted when some row of the USING tables satisfies the WHERE clause with it.</summary>
    private QueryResult DeleteUsing(DeleteStmt s, TableData table, FromItems usingItems)
    {
        var def = table.Def;
        var (usingScope, usingRows) = Source(usingItems.First, usingItems.Joins);
        var scope = new Scope(ReadScope(def, RowEvaluator.ScopeOf(def, s.Alias)).Columns.Concat(usingScope.Columns).ToList());

        var removed = new List<object?[]>();
        long affected = 0;
        foreach (var rowId in Visible(table, table.Rows.Keys, "DELETE"))
        {
            if (!table.Rows.TryGetValue(rowId, out var old))
            {
                continue;
            }

            var matched = usingRows.Any(usingRow =>
                s.Where is null || Evaluator.Predicate(s.Where, new EvalContext(scope, Concat(old, usingRow), _parameters, this)) == true);
            if (!matched)
            {
                continue;
            }

            if (DeleteRow(def.Name, rowId))
            {
                removed.Add(old);
                affected++;
            }
        }

        return Returning(s.Returning, def, removed.Select(r => ((object?[]?)r, (object?[]?)null, "DELETE")), affected, s.Alias);
    }

    /// <summary>
    /// MERGE. Each source row is matched against the target rows that satisfy the ON condition. A matched target row takes
    /// the first WHEN MATCHED clause that applies; a source row that matches nothing takes the first WHEN NOT MATCHED clause
    /// that applies, and is inserted. A target row may be matched by one source row only.
    /// </summary>
    private QueryResult Merge(MergeStmt s)
    {
        if (s.Target.Table is null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "The target of MERGE must be a table.");
        }

        var table = _catalog.GetForWrite(s.Target.Table);
        var def = table.Def;
        Demand(def.Name, "SELECT");
        var targetScope = RowEvaluator.ScopeOf(def, s.Target.Alias);
        var (sourceScope, sourceRows) = Load(s.Source);
        var scope = new Scope(targetScope.Columns.Concat(sourceScope.Columns).ToList());
        var nullTarget = new object?[def.Columns.Count];
        var nullSource = new object?[sourceScope.Columns.Count];
        var touched = new HashSet<long>();
        var returned = new List<(object?[]? Old, object?[]? New, string Action)>();
        // The target rows that existed before the merge began. Rows the merge inserts are not candidates for NOT MATCHED BY SOURCE.
        var existing = Visible(table, table.Rows.Keys);
        long affected = 0;

        // Applies an UPDATE or DELETE clause to a target row, and records the row for RETURNING.
        void Act(long rowId, object?[] old, MergeClause clause, EvalContext context)
        {
            Demand(def.Name, clause.Action == "DELETE" ? "DELETE" : "UPDATE");
            if (Visible(table, [rowId], clause.Action == "DELETE" ? "DELETE" : "UPDATE").Count == 0)
            {
                throw Denied($"The row is hidden by the row level security policy of table {def.Name}.");
            }

            if (clause.Action == "DELETE")
            {
                if (DeleteRow(def.Name, rowId))
                {
                    returned.Add((old, null, "DELETE"));
                    affected++;
                }

                return;
            }

            var row = (object?[])old.Clone();
            foreach (var (column, value) in clause.Sets)
            {
                var index = WritableColumnIndex(def, column);
                var definition = def.Columns[index];
                row[index] = SqlValue.Coerce(Evaluator.Eval(value, context), definition);
            }

            CheckRow(def, row);
            CheckReferencedKeyChange(def, old, row);
            table.AssignSequence(row);
            if (!WriteUpdate(table, rowId, row))
            {
                return;
            }

            _writtenRows.Add((def, row));
            returned.Add((old, row, "UPDATE"));
            affected++;
        }

        foreach (var sourceRow in sourceRows)
        {
            var matched = false;
            foreach (var rowId in Visible(table, table.Rows.Keys))
            {
                if (!table.Rows.TryGetValue(rowId, out var old))
                {
                    continue;
                }

                var context = new EvalContext(scope, Concat(old, sourceRow), _parameters, this);
                if (Evaluator.Predicate(s.On, context) != true)
                {
                    continue;
                }

                matched = true;
                if (!touched.Add(rowId))
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.InvalidValue,
                        "MERGE matched a target row more than once; each target row may match one source row.");
                }

                var clause = s.Clauses.FirstOrDefault(c => c.Matched && (c.Condition is null || Evaluator.Predicate(c.Condition, context) == true));
                if (clause is null)
                {
                    continue;
                }

                Act(rowId, old, clause, context);
            }

            if (matched)
            {
                continue;
            }

            var unmatched = new EvalContext(scope, Concat(nullTarget, sourceRow), _parameters, this);
            var insert = s.Clauses.FirstOrDefault(c => !c.Matched && !c.BySource && (c.Condition is null || Evaluator.Predicate(c.Condition, unmatched) == true));
            if (insert is null)
            {
                continue;
            }

            var targets = insert.Columns is null
                ? Enumerable.Range(0, def.Columns.Count).ToArray()
                : insert.Columns.Select(c => WritableColumnIndex(def, c)).ToArray();
            if (insert.Values.Count != targets.Length)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.InvalidValue,
                    $"{insert.Values.Count} values for {targets.Length} columns in table {def.Name}.");
            }

            Demand(def.Name, "INSERT");
            var newRow = NewRow(def, targets, insert.Values, unmatched);
            table.AssignSequence(newRow);
            CheckRow(def, newRow);
            if (!WriteInsert(table, newRow))
            {
                continue;
            }

            _writtenRows.Add((def, newRow));
            returned.Add((null, newRow, "INSERT"));
            affected++;
        }

        // WHEN NOT MATCHED BY SOURCE: the target rows that no source row matched.
        foreach (var rowId in existing)
        {
            if (touched.Contains(rowId) || !table.Rows.TryGetValue(rowId, out var old))
            {
                continue;
            }

            var context = new EvalContext(scope, Concat(old, nullSource), _parameters, this);
            var clause = s.Clauses.FirstOrDefault(c => c.BySource && (c.Condition is null || Evaluator.Predicate(c.Condition, context) == true));
            if (clause is not null)
            {
                Act(rowId, old, clause, context);
            }
        }

        return s.Returning is null
            ? new QueryResult(QueryResult.NoColumns, [], affected)
            : Returning(s.Returning, def, returned, affected, s.Target.Alias);
    }

    private List<long> MatchingRowIds(TableData table, Expr? where, string? alias, string command)
    {
        var scope = ReadScope(table.Def, RowEvaluator.RowIdScope(table.Def, alias));
        var masked = scope.Columns.Any(c => c.Denied);
        var rowIds = Visible(table, (masked ? null : IndexedRowIds(table, where, alias)) ?? table.Rows.Keys.ToList(), command);
        return rowIds
            .Where(id => where is null || Evaluator.Predicate(where, new EvalContext(scope, RowEvaluator.WithRowId(table.Def, table.Rows[id], id), _parameters, this)) == true)
            .ToList();
    }

    /// <summary>
    /// The row ids an equality WHERE clause reaches through an index, in row id order, or null when no index applies and the
    /// table must be scanned. Only AND-ed conjuncts of the form <c>column = constant</c> are used. A conjunct qualifies when
    /// its comparison is the same as the index key comparison: the column has no COLLATE, the constant is not NULL, and the
    /// constant has the storage type of the column. A lookup only narrows the rows; the WHERE clause is still applied to them.
    /// </summary>
    private List<long>? IndexedRowIds(TableData table, Expr? where, string? alias) =>
        IndexLookup(table, where, alias) is { } lookup ? table.RowIdsWhere(lookup.Name, lookup.Key) : null;

    /// <summary>The lookup that <see cref="IndexedRowIds"/> uses, which EXPLAIN describes; null for a scan.</summary>
    private (string Name, string[] Columns, object?[] Key)? IndexLookup(TableData table, Expr? where, string? alias)
    {
        if (where is null)
        {
            return null;
        }

        var equal = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var conjunct in Conjuncts(where))
        {
            if (conjunct is not BinaryOp { Op: "=" } comparison)
            {
                continue;
            }

            ColumnRef? column = null;
            Expr? constant = null;
            if (comparison.Left is ColumnRef left && comparison.Right is not ColumnRef)
            {
                (column, constant) = (left, comparison.Right);
            }
            else if (comparison.Right is ColumnRef right && comparison.Left is not ColumnRef)
            {
                (column, constant) = (right, comparison.Left);
            }

            if (column is null || constant is null)
            {
                continue;
            }

            // A qualified column must name this table; any other qualifier belongs to an outer query or another source.
            if (column.Table is not null
                && !string.Equals(column.Table, table.Def.Name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(column.Table, alias, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var position = table.Def.ColumnIndex(column.Column);
            if (position < 0 || equal.ContainsKey(column.Column))
            {
                continue;
            }

            var definition = table.Def.Columns[position];
            if (definition.Collation is not null)
            {
                continue;
            }

            var value = StoredConstant(constant, definition.Affinity);
            if (value is not null)
            {
                equal[definition.Name] = value;
            }
        }

        foreach (var (name, columns) in table.LookupIndexes())
        {
            if (columns.All(equal.ContainsKey))
            {
                return (name, columns, columns.Select(c => equal[c]!).ToArray());
            }
        }

        return null;
    }

    /// <summary>The value of a literal or parameter, when it has exactly the storage type of the column; otherwise null.</summary>
    private object? StoredConstant(Expr constant, ColumnAffinity affinity)
    {
        object? value;
        switch (constant)
        {
            case Literal literal:
                value = literal.Value;
                break;
            case Parameter parameter when _parameters.TryGetValue(parameter.Name, out var supplied):
                value = supplied;
                break;
            default:
                return null;
        }

        return (affinity, value) switch
        {
            (ColumnAffinity.Integer, long integer) => integer,
            (ColumnAffinity.Integer, int small) => (long)small,
            (ColumnAffinity.Real, double real) => real,
            (ColumnAffinity.Text, string text) => text,
            _ => null,
        };
    }

    private static IEnumerable<Expr> Conjuncts(Expr expr)
    {
        if (expr is BinaryOp { Op: "AND" } and)
        {
            foreach (var part in Conjuncts(and.Left).Concat(Conjuncts(and.Right)))
            {
                yield return part;
            }
        }
        else
        {
            yield return expr;
        }
    }

    private const string TemporalFormat = "yyyy-MM-dd HH:mm:ss.fffffff";
    private const string MaxTime = "9999-12-31 23:59:59.9999999";

    /// <summary>The time of this statement, read once, which is the period boundary of every row it writes.</summary>
    private string? _statementTime;

    private string StatementTime => _statementTime ??= DialectScope.Clock.GetUtcNow().UtcDateTime.ToString(TemporalFormat, CultureInfo.InvariantCulture);

    /// <summary>Replaces a row. In a system-versioned table the replaced version moves to the history table first.</summary>
    private bool WriteUpdate(TableData table, long rowId, object?[] row)
    {
        RefuseIfAppendOnly(table.Def.Name);
        RefuseIfReadOnly(table.Def.Name);
        var old = (object?[])table.Rows[rowId].Clone();
        for (var i = 0; i < table.Def.Columns.Count; i++)
        {
            var column = table.Def.Columns[i];
            if (column.OnUpdate is { } onUpdate && Equals(row[i], old[i]) && !row.SequenceEqual(old))
            {
                row[i] = SqlValue.Coerce(Value(onUpdate), column);
            }
        }

        if (!FireTriggers(table, "UPDATE", before: true, old, row))
        {
            return false;
        }

        CheckRow(table.Def, row);
        CheckViewOption(table.Def, row);
        CheckPolicies(table.Def, row, "UPDATE");
        CheckBlockPredicates(table.Def, row, "AFTER UPDATE");
        CheckBlockPredicates(table.Def, table.Rows[rowId], "BEFORE UPDATE");
        CheckExclusions(table, row, rowId);
        _capture?.Add(table.Def.Name, "UPDATE", old, row);
        ArchiveVersion(table, rowId);
        table.Update(rowId, row);
        FireTriggers(table, "UPDATE", before: false, old, row);
        return true;
    }

    /// <summary>Inserts a row, running the table's INSERT triggers before and after the write.</summary>
    private bool WriteInsert(TableData table, object?[] row)
    {
        RefuseIfReadOnly(table.Def.Name);
        if (!FireTriggers(table, "INSERT", before: true, oldRow: null, row))
        {
            return false;
        }

        CheckRow(table.Def, row);
        CheckViewOption(table.Def, row);
        CheckPolicies(table.Def, row, "INSERT");
        CheckBlockPredicates(table.Def, row, "AFTER INSERT");
        CheckExclusions(table, row, null);
        _capture?.Add(table.Def.Name, "INSERT", null, row);
        var rowId = table.Insert(row);
        if (ConnectionState is { } state)
        {
            // last_insert_rowid() is the rowid of the row, which is its integer primary key when it has one.
            var stored = RowEvaluator.WithRowId(table.Def, table.Rows[rowId], rowId);
            state.LastInsertRowId = stored[^1] is long last ? last : rowId;
        }

        FireTriggers(table, "INSERT", before: false, oldRow: null, row);
        return true;
    }

    /// <summary>Deletes a row. In a system-versioned table the deleted version moves to the history table.</summary>
    private bool WriteDelete(TableData table, long rowId)
    {
        CheckBlockPredicates(table.Def, table.Rows[rowId], "BEFORE DELETE");
        RefuseIfAppendOnly(table.Def.Name);
        RefuseIfReadOnly(table.Def.Name);
        var old = (object?[])table.Rows[rowId].Clone();
        if (!FireTriggers(table, "DELETE", before: true, old, newRow: null))
        {
            return false;
        }

        _capture?.Add(table.Def.Name, "DELETE", old, null);
        ArchiveVersion(table, rowId);
        table.Delete(rowId);
        FireTriggers(table, "DELETE", before: false, old, newRow: null);
        return true;
    }

    private void ArchiveVersion(TableData table, long rowId)
    {
        if (table.Def.Versioning is not { } versioning)
        {
            return;
        }

        var old = (object?[])table.Rows[rowId].Clone();
        // A version that began in this same statement was never visible, so it leaves no history.
        if (string.Equals(old[table.Def.ColumnIndex(versioning.StartColumn)] as string, StatementTime, StringComparison.Ordinal))
        {
            return;
        }

        old[table.Def.ColumnIndex(versioning.EndColumn)] = StatementTime;
        _catalog.GetForWrite(versioning.HistoryTable).Insert(old);
    }

    /// <summary>
    /// The rows of FOR SYSTEM_TIME: the current versions and the history, filtered by each version's period. The
    /// history table has the same column layout, so both read the same way.
    /// </summary>
    private (Scope Scope, List<object?[]> Rows) TemporalRows(FromSource source, TemporalSpec spec)
    {
        var table = _catalog.Get(source.Table!);
        var versioning = table.Def.Versioning
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"{source.Table} is not a system-versioned table.");
        var constant = new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this);
        var from = spec.From is null ? (DateTime?)null : TimeArgument(spec.From, constant);
        var to = spec.To is null ? (DateTime?)null : TimeArgument(spec.To, constant);
        var startIndex = table.Def.ColumnIndex(versioning.StartColumn);
        var endIndex = table.Def.ColumnIndex(versioning.EndColumn);

        Demand(table.Def.Name, "SELECT");
        var readable = Policies(table.Def, "SELECT", newRow: false);
        var filtered = FilterPredicates(table.Def);
        var versions = table.Rows.Select(kv => kv.Value)
            .Concat(_catalog.Get(versioning.HistoryTable).Rows.OrderBy(kv => kv.Key).Select(kv => kv.Value))
            .Where(row => readable is null || readable(row))
            .Where(row => filtered is null || filtered(row));
        var rows = versions
            .Where(row => Visible(spec.Kind, PeriodTime(row[startIndex]), PeriodTime(row[endIndex]), from, to))
            .ToList();
        return (RowEvaluator.ScopeOf(table.Def, source.Alias), rows);
    }

    private static bool Visible(string kind, DateTime start, DateTime end, DateTime? from, DateTime? to) => kind switch
    {
        "ALL" => true,
        "AS OF" => start <= from!.Value && from.Value < end,
        "FROM" => start < to!.Value && end > from!.Value,
        "BETWEEN" => start <= to!.Value && end > from!.Value,
        _ => start >= from!.Value && end <= to!.Value,
    };

    private static DateTime PeriodTime(object? value) =>
        value is string text
            ? DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "A system-versioned period holds no time.");

    private static DateTime TimeArgument(Expr expr, EvalContext context) =>
        Evaluator.Eval(expr, context) switch
        {
            string text => PeriodTime(text),
            DateTime time => time,
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "FOR SYSTEM_TIME needs a time."),
        };

    /// <summary>
    /// VECTOR_SEARCH: an exact search. Every row's vector is scored against the query, and the TOP_N nearest rows come back
    /// in order, with a distance column. Rows whose vector is NULL are skipped.
    /// </summary>
    private (Scope Scope, List<object?[]> Rows) VectorSearchRows(FromSource source, VectorSearchSpec spec)
    {
        var table = _catalog.Get(spec.Table);
        Demand(table.Def.Name, "SELECT");
        var column = table.Def.ColumnIndex(spec.Column);
        if (column < 0)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such column: {spec.Table}.{spec.Column}.");
        }

        var constant = new EvalContext(new Scope([]), EvalContext.NoRow, _parameters, this);
        var query = ScalarFunctions.FormatVector(ScalarFunctions.ParseVectorText(ScalarFunctions.S(Evaluator.Eval(spec.SimilarTo, constant))));
        var metric = ScalarFunctions.S(Evaluator.Eval(spec.Metric, constant));
        var top = Convert.ToInt64(Evaluator.ToNumber(Evaluator.Eval(spec.TopN, constant)!), CultureInfo.InvariantCulture);

        var scored = new List<(object?[] Row, double Distance)>();
        foreach (var row in Visible(table, table.Rows.Keys).Select(id => table.Rows[id]))
        {
            if (row[column] is not string stored)
            {
                continue;
            }

            ScalarFunctions.TryInvoke("VECTOR_DISTANCE", [metric, stored, query], DialectScope.Current, out var distance);
            scored.Add((row, Convert.ToDouble(distance, CultureInfo.InvariantCulture)));
        }

        var rows = scored
            .OrderBy(s => s.Distance)
            .Take((int)Math.Max(0, top))
            .Select(s => s.Row.Append(s.Distance).ToArray())
            .ToList();
        var scope = new Scope(
            RowEvaluator.ScopeOf(table.Def, source.Alias).Columns
                .Append(new ScopeColumn(source.Alias, "distance"))
                .ToList());
        return (scope, rows);
    }

    /// <summary>Deletes a row, applying the delete action of every foreign key that refers to it.</summary>
    private bool DeleteRow(string tableName, long rowId)
    {
        var table = _catalog.GetForWrite(tableName);
        var row = table.Rows[rowId];

        if (_foreignKeys)
        {
            foreach (var child in _catalog.Tables.Select(t => t.Def.Name).ToList())
            {
                foreach (var fk in _catalog.Get(child).Def.ForeignKeys)
                {
                    if (fk.Disabled || fk.ParentUnchecked || !string.Equals(fk.PrincipalTable, tableName, StringComparison.OrdinalIgnoreCase))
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

                        case ReferentialAction.SetDefault:
                            SetDependents(child, fk, dependents, (childDef, i) => DefaultValueOf(childDef, childDef.Columns[fk.ColumnPosition(childDef, i)]));
                            break;

                        case ReferentialAction.NoAction when fk.Deferred && DeferForeignKeys:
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
        return !table.Rows.ContainsKey(rowId) || WriteDelete(table, rowId);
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

    private void SetDependentsNull(string child, ForeignKeyDef fk, List<long> dependents) =>
        SetDependents(child, fk, dependents, (_, _) => null);

    /// <summary>Writes new foreign key values into the dependent rows, then applies the actions of keys that refer to them.</summary>
    private void SetDependents(string child, ForeignKeyDef fk, List<long> dependents, Func<TableDef, int, object?> value)
    {
        var childTable = _catalog.GetForWrite(child);
        var columns = fk.Columns.Select(c => ColumnIndex(childTable.Def, c)).ToArray();
        foreach (var dependent in dependents)
        {
            var old = childTable.Rows[dependent];
            var row = (object?[])old.Clone();
            for (var i = 0; i < columns.Length; i++)
            {
                row[columns[i]] = value(childTable.Def, i);
            }

            CheckRow(childTable.Def, row);
            CheckReferencedKeyChange(childTable.Def, old, row);
            Elevated(() => WriteUpdate(childTable, dependent, row));
            _writtenRows.Add((childTable.Def, row));
        }
    }

    private object? DefaultValueOf(TableDef def, ColumnDef column)
    {
        if (column.Default is not { } expression)
        {
            return null;
        }

        var value = Evaluator.Eval(expression, new EvalContext(RowEvaluator.ScopeOf(def), EvalContext.NoRow, _parameters, this));
        return SqlValue.Coerce(value, column);
    }

    /// <summary>
    /// The checks a commit makes for the keys declared DEFERRABLE INITIALLY DEFERRED: every row of their tables must have
    /// its principal row.
    /// </summary>
    internal void CheckDeferredForeignKeys()
    {
        foreach (var table in _catalog.Tables)
        {
            if (table.Def.ForeignKeys.Any(fk => fk.Deferred))
            {
                foreach (var row in table.Rows.Values)
                {
                    CheckForeignKeys(table.Def, row, deferredOnly: true);
                }
            }
        }
    }

    /// <summary>Checks that the foreign keys of a written row have a principal row in the state the statement leaves.</summary>
    private void CheckForeignKeys(TableDef def, object?[] row, bool deferredOnly = false)
    {
        foreach (var fk in def.ForeignKeys)
        {
            if ((fk.Deferred ? DeferForeignKeys && !deferredOnly : deferredOnly) || Unenforced(fk.Disabled || fk.ChildUnchecked, fk.NotValidated))
            {
                continue;
            }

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
                if (fk.Disabled || fk.ParentUnchecked || !string.Equals(fk.PrincipalTable, def.Name, StringComparison.OrdinalIgnoreCase))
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

                switch (fk.OnUpdate)
                {
                    case ReferentialAction.Cascade:
                        SetDependents(child, fk, DependentRowIds(child, fk, oldKey), (_, i) => newKey[i]);
                        continue;

                    case ReferentialAction.SetNull:
                        SetDependentsNull(child, fk, DependentRowIds(child, fk, oldKey));
                        continue;

                    case ReferentialAction.SetDefault:
                        SetDependents(child, fk, DependentRowIds(child, fk, oldKey), (childDef, i) => DefaultValueOf(childDef, childDef.Columns[fk.ColumnPosition(childDef, i)]));
                        continue;
                }

                if (fk.OnUpdate == ReferentialAction.NoAction)
                {
                    if (fk.Deferred && DeferForeignKeys)
                    {
                        continue;
                    }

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
        ApplyTableKind(def, row);
        // A system-versioned row's period starts now and is open-ended until it is replaced or deleted.
        if (def.Versioning is { } versioning)
        {
            row[def.ColumnIndex(versioning.StartColumn)] = StatementTime;
            row[def.ColumnIndex(versioning.EndColumn)] = MaxTime;
        }

        // Generated columns are computed first, from the other values of the row, so the checks below see them.
        for (var i = 0; i < def.Columns.Count; i++)
        {
            if (def.Columns[i].Generated is { } generated)
            {
                var scope = RowEvaluator.ScopeOf(def);
                row[i] = SqlValue.Coerce(Evaluator.Eval(generated, new EvalContext(scope, row, _parameters, this)), def.Columns[i]);
            }
        }

        // A vector column stores the canonical text of its vector, and its dimension must match the declared one.
        for (var i = 0; i < def.Columns.Count; i++)
        {
            var store = def.Columns[i].StoreType;
            if (row[i] is string text && StoreTypes.BaseName(store).Equals("vector", StringComparison.OrdinalIgnoreCase))
            {
                var vector = ScalarFunctions.ParseVectorText(text);
                var dimensions = StoreTypes.Arguments(store);
                if (dimensions.Count == 1 && vector.Length != dimensions[0])
                {
                    throw new RelationalInMemoryException(
                        RelationalInMemoryErrorCode.InvalidValue,
                        $"Column {def.Name}.{def.Columns[i].Name} holds {dimensions[0]} dimensions, but the value has {vector.Length}.");
                }

                row[i] = ScalarFunctions.FormatVector(vector);
            }
        }

        for (var i = 0; i < def.Columns.Count; i++)
        {
            var store = def.Columns[i].StoreType;
            if (row[i] is long number && StoreTypes.IntegerRange(store) is var (low, high) && (number < low || number > high))
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.InvalidValue,
                    $"Arithmetic overflow: {number} is out of range for column {def.Name}.{def.Columns[i].Name} of type {store}.");
            }

            if (row[i] is string fixedText && StoreTypes.PaddedLength(store) is { } length && fixedText.Length < length)
            {
                row[i] = fixedText.PadRight(length);
            }
        }

        for (var i = 0; i < def.Columns.Count; i++)
        {
            if (def.Columns[i].NotNull && row[i] is null)
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotNullViolation,
                    $"NOT NULL constraint failed: {def.Name}.{def.Columns[i].Name}.");
            }
        }

        var context = new EvalContext(RowEvaluator.ScopeOf(def), row, _parameters, this);
        // Redshift and Snowflake do not enforce CHECK constraints: they are declared, and a row that breaks one is accepted.
        var checks = Dialect.EnforcesChecks(DialectScope.Current) ? def.Checks : Array.Empty<CheckDef>();
        foreach (var check in checks)
        {
            if (check.Expression is not null && !Unenforced(check.Disabled, check.NotValidated) && Evaluator.Predicate(check.Expression, context) == false)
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

    private QueryResult Returning(
        IReadOnlyList<SelectItem>? items, TableDef def, IEnumerable<(object?[]? Old, object?[]? New, string Action)> changes, long affected, string? alias = null)
    {
        if (items is null)
        {
            return QueryResult.Empty(affected);
        }

        // OUTPUT reads inserted.* and deleted.*; RETURNING reads the new row, or the old one of a delete. Both can read the action.
        var output = items is OutputList;
        var table = ReadScope(def, RowEvaluator.ScopeOf(def, alias)).Columns;
        var scope = new Scope(output
            ? ReadScope(def, RowEvaluator.ScopeOf(def, "inserted")).Columns.Concat(ReadScope(def, RowEvaluator.ScopeOf(def, "deleted")).Columns).ToList()
            : table);
        var extended = new Scope(scope.Columns.Append(new ScopeColumn(string.Empty, "$action", null)).ToList());
        var projections = ExpandItems(items, scope);
        var context = new EvalContext(extended, EvalContext.NoRow, _parameters, this);
        var empty = new object?[def.Columns.Count];
        var projected = changes.Select(change =>
        {
            var current = output ? Concat(change.New ?? empty, change.Old ?? empty) : change.New ?? change.Old!;
            return Project(projections, context.WithRow([.. current, change.Action]));
        }).ToList();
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

        var definition = Validate(s.Like.Count > 0 ? ExpandLike(s) : s.Definition);
        if (definition.Versioning is { } versioning)
        {
            if (_catalog.Contains(versioning.HistoryTable))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Table {versioning.HistoryTable} already exists.");
            }

            // The history table has the same columns, without the constraints, so an old version always fits.
            var historyColumns = definition.Columns
                .Select(c => new ColumnDef(c.Name, c.Affinity, false, false, c.StoreType, c.MaxLength) { Collation = c.Collation })
                .ToList();
            _catalog.Add(new TableData(new TableDef(versioning.HistoryTable, historyColumns, null, [], [], [])));
        }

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

        foreach (var column in s.Definition.ReferencedColumns)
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
            def.Indexes.Append(s.Definition).ToList())
        {
            Versioning = def.Versioning, WithoutRowId = def.WithoutRowId,
            PrimaryKeyTiming = def.PrimaryKeyTiming,
        };

        _catalog.Replace(current.WithDefinition(definition));
        return QueryResult.Empty();
    }

    private QueryResult DropTable(DropTableStmt s)
    {
        if (HasSecurityPredicate(s.Table))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Table {s.Table} is used by a security policy.");
        }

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

        if (_catalog.Find(s.Table)?.Def.Versioning is { } dropping)
        {
            _catalog.Remove(dropping.HistoryTable);
        }

        Recycle(s);
        _catalog.Remove(s.Table);

        ForgetTableObjects(s.Table);

        // The triggers on a dropped table go with it.
        foreach (var key in _catalog.Objects.OfType<TriggerDef>()
            .Where(t => string.Equals(t.Table, s.Table, StringComparison.OrdinalIgnoreCase))
            .Select(t => "trigger:" + t.Name)
            .ToList())
        {
            _catalog.SetObject(key, null);
        }

        return QueryResult.Empty();
    }

    private QueryResult AlterTable(AlterTableStmt s)
    {
        if (s.Actions is [AddExclusionAction add])
        {
            return CreateExclusion(add.Create);
        }

        if (s.IfExists && !_catalog.Contains(s.Table))
        {
            return QueryResult.Empty();
        }

        RefuseUnsafeAlter(s);
        RefuseUnsafeMove(s);
        var tableName = _catalog.Get(s.Table).Def.Name;
        new AlterTableRunner(_catalog, _foreignKeys).Run(s);
        foreach (var action in s.Actions)
        {
            switch (action)
            {
                case SwapAction swap: SwapPrivileges(tableName, _catalog.Get(swap.Other).Def.Name); break;
                case ReadOnlyAction state: SetReadOnly(_catalog.Get(tableName).Def.Name, state.ReadOnly); break;
                case RenameColumnAction column: MoveColumnGrants(tableName, column.From, column.To); break;
                case DropColumnAction column: MoveColumnGrants(tableName, column.Column, null); break;
                case RenameTableAction table: tableName = table.To; break;
                case OwnerAction owner: SetOwner(_catalog.Get(tableName).Def.Name, owner.Owner); break;
            }
        }

        var name = s.Table;
        foreach (var rename in s.Actions.OfType<RenameTableAction>())
        {
            MoveGrants(name, rename.To);
            MoveRowSecurity(name, rename.To);
            name = rename.To;
        }

        return QueryResult.Empty();
    }

    private QueryResult RenameIndex(RenameIndexStmt s)
    {
        var owner = _catalog.Tables.FirstOrDefault(t => t.Def.Indexes.Any(i => string.Equals(i.Name, s.Name, StringComparison.OrdinalIgnoreCase)));
        // An expression index is kept apart from the table's column indexes.
        var table = owner?.Def.Name ?? (_catalog.FindObject("exclusion:" + s.Name) as ExclusionDef)?.Table;
        if (table is null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such index: {s.Name}.");
        }

        new AlterTableRunner(_catalog, _foreignKeys).Run(
            new AlterTableStmt(table, [new RenameIndexAction(s.Name, s.NewName)]));
        return QueryResult.Empty();
    }

    private QueryResult DropIndex(DropIndexStmt s)
    {
        if (_catalog.FindObject("exclusion:" + s.Name) is not null)
        {
            _catalog.SetObject("exclusion:" + s.Name, null);
            return QueryResult.Empty();
        }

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
            def.Indexes.Where(i => !ReferenceEquals(i, owner.Index)).ToList())
        {
            Versioning = def.Versioning, WithoutRowId = def.WithoutRowId,
            PrimaryKeyTiming = def.PrimaryKeyTiming,
        };

        _catalog.Replace(owner.Table.WithDefinition(definition));
        return QueryResult.Empty();
    }

    /// <summary>True when the name is already used by an index, or by a table, in this catalog.</summary>
    private bool IndexNameTaken(string name) =>
        _catalog.Contains(name)
        || _catalog.FindObject("exclusion:" + name) is not null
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

        return new TableDef(def.Name, def.Columns, def.PrimaryKey, foreignKeys, def.Checks, def.Indexes) { Versioning = def.Versioning, WithoutRowId = def.WithoutRowId, PrimaryKeyTiming = def.PrimaryKeyTiming };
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
                            ActionText(fk.OnUpdate),
                            ActionText(fk.OnDelete),
                            "NONE",
                        });
                    }
                }

                return new QueryResult(columns, rows, 0);
            }
        }
    }

    /// <summary>
    /// PRAGMA index_info(name) lists the key columns of an index in order. index_xinfo adds the sort order, the collation,
    /// and the INCLUDE columns, which are not keys. An unknown index gives no rows, as in SQLite.
    /// </summary>
    private QueryResult IndexInfo(bool extended, string indexName)
    {
        var owner = _catalog.Tables
            .Select(t => (Table: t, Index: t.Def.Indexes.FirstOrDefault(i => string.Equals(i.Name, indexName, StringComparison.OrdinalIgnoreCase))))
            .FirstOrDefault(pair => pair.Index is not null);
        var columns = extended
            ? new[] { "seqno", "cid", "name", "desc", "coll", "key" }
            : new[] { "seqno", "cid", "name" };
        if (owner.Index is null)
        {
            return new QueryResult(columns, new List<object?[]>(), 0);
        }

        var index = owner.Index;
        var rows = new List<object?[]>();
        for (var seq = 0; seq < index.Columns.Length; seq++)
        {
            var name = index.Columns[seq];
            rows.Add(extended
                ? [(long)seq, (long)owner.Table.Def.ColumnIndex(name), name, index.IsDescendingColumn(seq) ? 1L : 0L, "BINARY", 1L]
                : [(long)seq, (long)owner.Table.Def.ColumnIndex(name), name]);
        }

        if (extended)
        {
            var include = index.IncludeColumns ?? [];
            for (var j = 0; j < include.Length; j++)
            {
                rows.Add([(long)(index.Columns.Length + j), (long)owner.Table.Def.ColumnIndex(include[j]), include[j], 0L, "BINARY", 0L]);
            }
        }

        return new QueryResult(columns, rows, 0);
    }

    private static string ActionText(ReferentialAction action) => action switch
    {
        ReferentialAction.Cascade => "CASCADE",
        ReferentialAction.SetNull => "SET NULL",
        ReferentialAction.SetDefault => "SET DEFAULT",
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

        if (name is "index_info" or "index_xinfo")
        {
            return IndexInfo(name == "index_xinfo", Convert.ToString(pragma.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
        }

        // SQLite's user_version is stored with the database. Setting it returns no rows; reading it returns the value.
        if (name == "user_version")
        {
            if (pragma.Value is null)
            {
                return new QueryResult(["user_version"], [[_catalog.UserVersion]], 0);
            }

            if (!long.TryParse(Convert.ToString(pragma.Value, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var version))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "PRAGMA user_version takes an integer.");
            }

            _catalog.UserVersion = version;
            return QueryResult.Empty();
        }

        // The checks read every table: NOT NULL columns, unique keys, and whether each index agrees with the rows.
        if (name is "integrity_check" or "quick_check")
        {
            var problems = _catalog.Tables
                .OrderBy(table => table.Def.Name, StringComparer.OrdinalIgnoreCase)
                .SelectMany(table => table.IntegrityProblems())
                .Select(problem => new object?[] { problem })
                .ToList();
            List<object?[]> results = problems.Count == 0 ? [new object?[] { "ok" }] : problems;
            return new QueryResult([name], results, 0);
        }

        // SQLite's encoding can be chosen only before the database has a table; later settings are ignored.
        if (name == "encoding")
        {
            if (pragma.Value is not null)
            {
                var requested = Convert.ToString(pragma.Value, System.Globalization.CultureInfo.InvariantCulture)?.ToUpperInvariant();
                var encoding = requested switch
                {
                    "UTF-8" or "UTF8" => "UTF-8",
                    "UTF-16" or "UTF-16LE" or "UTF16LE" => "UTF-16le",
                    "UTF-16BE" or "UTF16BE" => "UTF-16be",
                    _ => null,
                };
                if (encoding is not null && !_catalog.Tables.Any())
                {
                    _catalog.Encoding = encoding;
                }

                return QueryResult.Empty();
            }

            return new QueryResult(["encoding"], [[_catalog.Encoding]], 0);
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
                if (fk.Disabled || fk.NotValidated || fk.ChildUnchecked)
                {
                    fkIndex++;
                    continue;
                }

                var columns = fk.Columns.Select(c => ColumnIndex(table.Def, c)).ToArray();
                foreach (var (rowId, row) in table.Rows)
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
