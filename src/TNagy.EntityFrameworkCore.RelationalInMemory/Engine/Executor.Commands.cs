using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Prepared statements, LISTEN and NOTIFY, PRINT, WAITFOR, SHOW and the utility commands.</summary>
internal sealed partial class Executor
{
    /// <summary>A table DROP TABLE moved to Oracle's recycle bin, with its triggers.</summary>
    private sealed record RecycledTable(TableData Table, IReadOnlyList<TriggerDef> Triggers);

    private SqliteConnectionState Connection => ConnectionState ?? throw Unsupported("This statement needs a connection.");

    private QueryResult Command(Statement statement) => statement switch
    {
        ForCursorStmt loop => ForCursor(loop),
        PrepareStmt prepare => Prepare(prepare),
        ExecutePreparedStmt execute => ExecutePrepared(execute),
        DeallocateStmt deallocate => Deallocate(deallocate),
        DiscardStmt => Discard(),
        ListenStmt listen => Signalled(new Signal(listen.Listen ? "LISTEN" : "UNLISTEN", listen.Channel)),
        NotifyStmt notify => Signalled(new Signal("NOTIFY", notify.Channel, notify.Payload)),
        PrintStmt print => Print(print),
        WaitForStmt wait => WaitFor(wait),
        ShowSettingStmt show => ShowSetting(show),
        DescribeStmt describe => Describe(describe),
        ShowCreateTableStmt show => ShowCreateTable(show),
        TableHandlerStmt handler => TableHandler(handler),
        RenameTablesStmt rename => RenameTables(rename),
        FlashbackStmt flashback => Flashback(flashback),
        PurgeStmt purge => Purge(purge),
        ReseedStmt reseed => Reseed(reseed),
        CheckTableStmt check => CheckTable(check),
        PackageSpecStmt spec => DefinePackageSpec(spec),
        ObjectTypeStmt type => ChangeObjectType(type),
        _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "Statement not supported here."),
    };

    // ---- prepared statements ----

    private QueryResult Prepare(PrepareStmt s)
    {
        var (body, count) = (s.Body, s.Parameters);
        if (s.Text is { } expression)
        {
            var text = Convert.ToString(Value(expression), CultureInfo.InvariantCulture)
                ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "The statement to prepare is NULL.");
            // MySQL's ? placeholders are numbered, outside strings, quoted names and comments.
            text = Regex.Replace(text, @"'(?:[^'\\]|\\.|'')*'|""(?:[^""\\]|\\.|"""")*""|`[^`]*`|--[^\n]*|/\*[\s\S]*?\*/|\?",
                m => m.Value == "?" ? "$" + (++count).ToString(CultureInfo.InvariantCulture) : m.Value);
            body = Parser.ParseStatement(text, DialectScope.Current, find: _catalog.FindObject);
        }
        else if (Connection.Prepared.ContainsKey(s.Name))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Prepared statement {s.Name} already exists.");
        }

        if (body is PrepareStmt or ExecutePreparedStmt or DeallocateStmt)
        {
            throw Unsupported("A prepared statement cannot prepare or execute another.");
        }

        Connection.Prepared[s.Name] = (body!, count);
        return QueryResult.Empty();
    }

    /// <summary>The statement an EXECUTE runs, and the values of its placeholders.</summary>
    internal (Statement Statement, Dictionary<string, object?> Parameters) Bind(ExecutePreparedStmt s)
    {
        if (!Connection.Prepared.TryGetValue(s.Name, out var prepared))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No prepared statement named {s.Name}.");
        }

        if (s.Args.Count != prepared.Parameters)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue,
                $"Prepared statement {s.Name} takes {prepared.Parameters} value(s), not {s.Args.Count}.");
        }

        var bound = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < s.Args.Count; i++)
        {
            bound[(i + 1).ToString(CultureInfo.InvariantCulture)] = Value(s.Args[i]);
        }

        return (prepared.Statement, bound);
    }

    private QueryResult ExecutePrepared(ExecutePreparedStmt s)
    {
        var (statement, bound) = Bind(s);
        return Nested(bound).Run(statement);
    }

    private QueryResult Deallocate(DeallocateStmt s)
    {
        if (s.Name is null)
        {
            Connection.Prepared.Clear();
        }
        else if (!Connection.Prepared.Remove(s.Name))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No prepared statement named {s.Name}.");
        }

        return QueryResult.Empty();
    }

    private QueryResult Discard()
    {
        Connection.Prepared.Clear();
        Connection.Cursors.Clear();
        return Signalled(new Signal("UNLISTEN", null));
    }

    // ---- LISTEN, NOTIFY, PRINT and WAITFOR ----

    private QueryResult Signalled(Signal signal)
    {
        if (signal.Payload.Length >= 8000)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "The NOTIFY payload is too long.");
        }

        Connection.Signals.Add(signal);
        return QueryResult.Empty();
    }

    private QueryResult Print(PrintStmt s)
    {
        Connection.Messages.Add(Convert.ToString(Value(s.Message), CultureInfo.InvariantCulture) ?? "");
        return QueryResult.Empty();
    }

    private QueryResult WaitFor(WaitForStmt s)
    {
        var text = Convert.ToString(Value(s.Value), CultureInfo.InvariantCulture);
        if (!TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var delay) || text?.Contains(':') != true
            || delay < TimeSpan.Zero || delay >= TimeSpan.FromDays(1))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"WAITFOR takes a time such as '00:00:05', not '{text}'.");
        }

        if (s.Time)
        {
            delay -= DialectScope.Clock.GetUtcNow().TimeOfDay;
            delay += delay < TimeSpan.Zero ? TimeSpan.FromDays(1) : TimeSpan.Zero;
        }

        var limit = TimeSpan.FromSeconds(ConnectionState?.CommandTimeout ?? 0);
        var timesOut = limit > TimeSpan.Zero && delay > limit;
        Task.Delay(timesOut ? limit : delay, DialectScope.Clock).GetAwaiter().GetResult();
        return timesOut
            ? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.CommandTimeout, "WAITFOR ran past the command timeout.")
            : QueryResult.Empty();
    }

    // ---- SHOW and DESCRIBE ----

    private static readonly (string Name, string Value)[] SettingDefaults =
    [
        ("application_name", ""), ("client_encoding", "UTF8"), ("client_min_messages", "notice"), ("DateStyle", "ISO, MDY"),
        ("extra_float_digits", "1"), ("idle_in_transaction_session_timeout", "0"), ("integer_datetimes", "on"),
        ("IntervalStyle", "postgres"), ("lock_timeout", "0"), ("search_path", "\"$user\", public"), ("server_encoding", "UTF8"),
        ("server_version", "17.0"), ("standard_conforming_strings", "on"), ("statement_timeout", "0"), ("TimeZone", "UTC"),
        ("transaction_isolation", "read committed"), ("work_mem", "4MB"),
    ];

    private string SettingValue(string name, string fallback)
    {
        if (name == "transaction_isolation" && ConnectionState is { HasOpenTransaction: true } open)
        {
            return open.Isolation switch
            {
                System.Data.IsolationLevel.ReadUncommitted => "read uncommitted",
                System.Data.IsolationLevel.ReadCommitted => "read committed",
                System.Data.IsolationLevel.Snapshot => "repeatable read",
                _ => "serializable",
            };
        }

        return Connection.Get(name, out var found) is { } value && found ? value : fallback;
    }

    private QueryResult ShowSetting(ShowSettingStmt s)
    {
        if (s.Name is null)
        {
            return new QueryResult(["name", "setting"],
                SettingDefaults.Select(d => new object?[] { d.Name, SettingValue(d.Name, d.Value) }).ToList(), 0);
        }

        var known = SettingDefaults.FirstOrDefault(d => d.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase));
        if (known.Name is not null)
        {
            return new QueryResult([known.Name], [[SettingValue(known.Name, known.Value)]], 0);
        }

        var value = Connection.Get(s.Name, out var found);
        return found
            ? new QueryResult([s.Name], [[value ?? ""]], 0)
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No setting named {s.Name}.");
    }

    private QueryResult Describe(DescribeStmt s)
    {
        var def = _catalog.Get(s.Table).Def;
        Demand(def.Name, "SELECT");
        var like = s.Like is null ? null : Convert.ToString(Value(s.Like), CultureInfo.InvariantCulture);
        var pattern = like is null ? null : "^" + Regex.Escape(like).Replace("%", ".*", StringComparison.Ordinal).Replace("_", ".", StringComparison.Ordinal) + "$";
        var rows = def.Columns
            .Where(c => pattern is null || Regex.IsMatch(c.Name, pattern, RegexOptions.IgnoreCase))
            .Select(c =>
            {
                bool Is(string name) => name.Equals(c.Name, StringComparison.OrdinalIgnoreCase);
                var key = def.PrimaryKey?.Any(Is) == true ? "PRI"
                    : def.Indexes.Any(i => i.Unique && i.Columns is [var only] && Is(only)) ? "UNI"
                    : def.Indexes.Any(i => i.Columns.Length > 0 && Is(i.Columns[0])) ? "MUL"
                    : "";
                var type = string.IsNullOrEmpty(c.StoreType) ? Dialect.TypeName(DialectScope.Current, Ddl.StoreKindOf(c.Affinity)) : c.StoreType;
                var fallback = c.DefaultSql ?? (c.Default is { } expr ? Convert.ToString(Value(expr), CultureInfo.InvariantCulture) : null);
                return new object?[] { c.Name, type, c.NotNull || key == "PRI" ? "NO" : "YES", key, fallback, c.Autoincrement ? "auto_increment" : "" };
            })
            .ToList();
        return new QueryResult(["Field", "Type", "Null", "Key", "Default", "Extra"], rows, 0);
    }

    private QueryResult ShowCreateTable(ShowCreateTableStmt s)
    {
        var def = _catalog.Get(s.Table).Def;
        Demand(def.Name, "SELECT");
        var dialect = DialectScope.Current;
        var sql = Ddl.CreateTable(def, dialect);
        var keys = def.Indexes.Where(i => i.FilterSql is null).Select(i =>
            $"{(i.Unique ? "UNIQUE KEY" : "KEY")} {Dialect.Quote(dialect, i.Name)} ({string.Join(", ", i.Columns.Select(c => Dialect.Quote(dialect, c)))})");
        foreach (var key in keys)
        {
            sql = sql[..^1] + ", " + key + ")";
        }

        return new QueryResult(["Table", "Create Table"], [[def.Name, sql]], 0);
    }

    // ---- MySQL HANDLER and RENAME TABLE ----

    private QueryResult TableHandler(TableHandlerStmt s)
    {
        var handlers = Connection.Handlers;
        if (s.Kind == "OPEN")
        {
            var table = _catalog.Get(s.Table!).Def.Name;
            Demand(table, "SELECT");
            return handlers.TryAdd(s.Name, new OpenHandler(table))
                ? QueryResult.Empty()
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"A handler named {s.Name} is already open.");
        }

        if (!handlers.TryGetValue(s.Name, out var handler))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No handler named {s.Name} is open.");
        }

        if (s.Kind == "CLOSE")
        {
            handlers.Remove(s.Name);
            return QueryResult.Empty();
        }

        var all = RunQuery((QueryStmt)Parser.ParseStatement("SELECT * FROM " + Dialect.Quote(DialectScope.Current, handler.Table), DialectScope.Current), outer: null);
        var scope = new Scope(all.Columns.Select(c => new ScopeColumn(handler.Table, c)).ToList());
        var limit = s.Limit is null ? 1 : Whole(s.Limit);
        var rows = new List<object?[]>();
        var next = s.Kind == "FIRST" ? 0 : handler.Next;
        for (; next < all.Rows.Count && rows.Count < limit; next++)
        {
            if (s.Where is null || Evaluator.Predicate(s.Where, new EvalContext(scope, all.Rows[next], _parameters, this)) == true)
            {
                rows.Add(all.Rows[next]);
            }
        }

        handler.Next = next;
        return new QueryResult(all.Columns, rows, 0) { Decimals = all.Decimals };
    }

    private QueryResult RenameTables(RenameTablesStmt s)
    {
        foreach (var (from, to) in s.Renames)
        {
            Run(new AlterTableStmt(from, [new RenameTableAction(to)]));
        }

        return QueryResult.Empty();
    }

    // ---- Oracle's recycle bin ----

    /// <summary>Keeps a table that DROP TABLE removes. Its foreign keys are not kept, as in Oracle.</summary>
    private void Recycle(DropTableStmt s)
    {
        if (DialectScope.Current != RelationalInMemoryCompatibility.Oracle || s.Table is "inserted" or "deleted"
            || _catalog.FindObject("temporary:" + s.Table) is not null)
        {
            return;
        }

        var table = _catalog.Get(s.Table);
        var key = "recyclebin:" + table.Def.Name;
        _catalog.SetObject(key, s.Purge || table.Def.Versioning is not null
            ? null
            : new RecycledTable(table, TriggersOn(table.Def.Name).ToList()));
    }

    private QueryResult Flashback(FlashbackStmt s)
    {
        var key = "recyclebin:" + s.Table;
        var recycled = _catalog.FindObject(key) as RecycledTable
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"Table {s.Table} is not in the recycle bin.");
        var old = recycled.Table.Def;
        var name = s.NewName ?? old.Name;
        if (_catalog.Contains(name) || _catalog.FindObject("view:" + name) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"'{name}' is already in use: add RENAME TO.");
        }

        var indexes = old.Indexes.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_catalog.Tables.Any(t => t.Def.Indexes.Any(i => indexes.Contains(i.Name))))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"An index of {s.Table} has the name of a newer index.");
        }

        _catalog.Add(recycled.Table.WithDefinition(new TableDef(name, old.Columns, old.PrimaryKey, [], old.Checks, old.Indexes)));
        foreach (var trigger in recycled.Triggers.Where(t => _catalog.FindObject("trigger:" + t.Name) is null))
        {
            _catalog.SetObject("trigger:" + trigger.Name, trigger with { Table = name });
        }

        _catalog.SetObject(key, null);
        return QueryResult.Empty();
    }

    private QueryResult Purge(PurgeStmt s)
    {
        var keys = s.Table is null
            ? _catalog.ObjectKeys.Where(k => k.StartsWith("recyclebin:", StringComparison.OrdinalIgnoreCase)).ToList()
            : ["recyclebin:" + s.Table];
        foreach (var key in keys)
        {
            _catalog.SetObject(key, null);
        }

        return QueryResult.Empty();
    }

    // ---- DBCC ----

    private QueryResult Reseed(ReseedStmt s)
    {
        var table = _catalog.GetForWrite(s.Table);
        if (!table.Def.Columns.Any(c => c.Autoincrement))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Table {s.Table} has no identity column.");
        }

        // The counter holds the last value given: a table that never had a row takes the new value itself next.
        var value = Whole(s.Value);
        table.ReplaceSequence(table.Sequence == 0 ? value - 1 : value);
        return QueryResult.Empty();
    }

    private QueryResult CheckTable(CheckTableStmt s)
    {
        _catalog.Get(s.Table);
        return QueryResult.Empty();
    }

    // ---- package specifications, initialisation and object types ----

    private QueryResult DefinePackageSpec(PackageSpecStmt s)
    {
        _catalog.SetObject("packagespec:" + s.Package, s.Symbols.IsEmpty ? null : new PackageSpecDef(s.Package, s.Symbols));
        return QueryResult.Empty();
    }

    /// <summary>Runs a package's initialisation block the first time the connection uses the package.</summary>
    private void EnsureInitialised(string package)
    {
        if (_catalog.FindObject("package:" + package) is not PackageDef { Init.Count: > 0 } definition || ConnectionState is not { } state)
        {
            return;
        }

        var key = "init:" + package + "#" + definition.Ordinal;
        if (!state.PackageValues.TryAdd(key, null))
        {
            return;
        }

        try
        {
            Nested(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)).RunBlock(definition.Init);
        }
        catch
        {
            state.PackageValues.Remove(key);
            throw;
        }
    }

    private void EnsurePackageOf(string routine)
    {
        var dot = routine.LastIndexOf('.');
        if (dot > 0)
        {
            EnsureInitialised(routine[..dot]);
        }
    }

    private QueryResult ChangeObjectType(ObjectTypeStmt s)
    {
        var key = "objecttype:" + s.Type.Name;
        if (!s.Drop && !s.OrReplace && _catalog.FindObject(key) is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"There is already a type named {s.Type.Name}.");
        }

        _catalog.SetObject(key, s.Drop ? null : s.Type);
        return QueryResult.Empty();
    }

    private CreateTableStmt WithoutObjectColumns(CreateTableStmt create) =>
        create.Definition.Columns.FirstOrDefault(c => _catalog.FindObject("objecttype:" + c.StoreType) is not null) is { } column
            ? throw Unsupported($"Column {column.Name}: columns of an object type are not supported.")
            : create;

    /// <summary>The associative arrays with string keys: sorted by key, and replaced rather than changed.</summary>
    private static object? Map(string name, ImmutableSortedDictionary<string, object?> map, object?[] args)
    {
        string? Key() => Convert.ToString(args[1], CultureInfo.InvariantCulture);
        string Required() => Key()
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "A collection key is NULL.") { Condition = "conversion" };

        return name switch
        {
            "COLLECTION_AT" => map.TryGetValue(Required(), out var value)
                ? value
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"Collection has no element {Key()}.") { Condition = "no_data_found" },
            "COLLECTION_SET" => map.SetItem(Required(), args[2]),
            "COLLECTION_EXISTS" => map.ContainsKey(Required()) ? 1L : 0L,
            "COLLECTION_DELETE" => map.Remove(Required()),
            "COLLECTION_COUNT" => (long)map.Count,
            "COLLECTION_FIRST" => map.Keys.FirstOrDefault(),
            "COLLECTION_LAST" => map.Keys.LastOrDefault(),
            "COLLECTION_NEXT" => map.Keys.FirstOrDefault(k => string.CompareOrdinal(k, Required()) > 0),
            "COLLECTION_PRIOR" => map.Keys.LastOrDefault(k => string.CompareOrdinal(k, Required()) < 0),
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "This collection method needs an array indexed by number."),
        };
    }
}
