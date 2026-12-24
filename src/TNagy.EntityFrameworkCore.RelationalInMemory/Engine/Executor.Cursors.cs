using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Cursors: those of a block or procedure, those of the connection, and those of a package.</summary>
internal sealed partial class Executor
{
    private readonly Dictionary<string, CursorState> _cursors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when DECLARE makes a cursor of the connection, which later statements see.</summary>
    internal bool SessionCursors { get; init; }

    private static RelationalInMemoryException CursorError(string condition, string message) =>
        new(RelationalInMemoryErrorCode.InvalidValue, message) { Condition = condition };

    private CursorState Cursor(string name)
    {
        if (name.Contains('.'))
        {
            return PackageCursor(name);
        }

        // A SQL Server procedure also sees the cursors its connection declared.
        return _cursors.TryGetValue(name, out var cursor)
            || (ConnectionState is { } state && (SessionCursors || Dialect.IsSqlServerFamily(DialectScope.Current)) && state.Cursors.TryGetValue(name, out cursor))
            ? cursor
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No cursor named {name}.") { Condition = "invalid_cursor" };
    }

    private CursorState PackageCursor(string name)
    {
        var dot = name.LastIndexOf('.');
        EnsureInitialised(name[..dot]);
        DeclareCursorStmt? declaration = null;
        (_catalog.FindObject("package:" + name[..dot]) as PackageDef)?.Symbols?.Cursors.TryGetValue(name[(dot + 1)..], out declaration);
        if (declaration is null || ConnectionState is not { } state)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No cursor named {name}.");
        }

        if (!state.PackageCursors.TryGetValue(name, out var cursor) || (cursor.Rows is null && !ReferenceEquals(cursor.Declaration, declaration)))
        {
            state.PackageCursors[name] = cursor = new CursorState(declaration);
        }

        return cursor;
    }

    private QueryResult DeclareCursor(DeclareCursorStmt s)
    {
        var target = SessionCursors && ConnectionState is { } state ? state.Cursors : _cursors;
        if (ReferenceEquals(target, ConnectionState?.Cursors) && target.ContainsKey(s.Name))
        {
            throw CursorError("duplicate_cursor", $"A cursor named {s.Name} already exists.");
        }

        var cursor = new CursorState(s);
        if (s.Open)
        {
            var inTransaction = ConnectionState?.HasOpenTransaction == true;
            if (!inTransaction && !s.Hold)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported,
                    "DECLARE CURSOR without WITH HOLD can only be used in a transaction.");
            }

            Open(cursor, [], null);
            cursor.EndsWithTransaction = !s.Hold;
            cursor.Uncommitted = inTransaction;
        }

        target[s.Name] = cursor;
        return QueryResult.Empty();
    }

    private void Open(CursorState cursor, IReadOnlyList<Expr> args, QueryStmt? query)
    {
        var declaration = cursor.Declaration;
        if (cursor.Rows is not null)
        {
            throw CursorError("cursor_already_open", $"Cursor {declaration.Name} is already open.");
        }

        query ??= declaration.Query ?? throw CursorError("invalid_cursor", $"Cursor {declaration.Name} has no query: use OPEN ... FOR.");
        if (args.Count != declaration.Parameters.Count)
        {
            throw CursorError("invalid_cursor", $"Cursor {declaration.Name} takes {declaration.Parameters.Count} argument(s).");
        }

        var values = args.Select(Value).ToList();
        var variables = (IDictionary<string, object?>)_parameters;
        var hidden = new List<(string Name, bool Existed, object? Value)>();
        for (var i = 0; i < values.Count; i++)
        {
            var name = declaration.Parameters[i];
            hidden.Add((name, variables.TryGetValue(name, out var previous), previous));
            variables[name] = values[i];
        }

        try
        {
            cursor.Rows = RunQuery(query, outer: null);
        }
        finally
        {
            foreach (var (name, existed, value) in hidden)
            {
                if (existed)
                {
                    variables[name] = value;
                }
                else
                {
                    variables.Remove(name);
                }
            }
        }

        cursor.Position = -1;
        cursor.Fetched = 0;
        cursor.Found = null;
    }

    private static void Close(CursorState cursor)
    {
        if (cursor.Rows is null)
        {
            throw CursorError("invalid_cursor", $"Cursor {cursor.Declaration.Name} is not open.");
        }

        cursor.Rows = null;
    }

    private QueryResult CursorStatement(CursorStmt s)
    {
        // CLOSE ALL.
        if (s.Name.Length == 0)
        {
            ConnectionState?.Cursors.Clear();
            return QueryResult.Empty();
        }

        var cursor = Cursor(s.Name);
        switch (s.Kind)
        {
            case "OPEN":
                Open(cursor, s.Args, s.Query);
                break;
            case "CLOSE":
                Close(cursor);
                // CLOSE of a cursor that DECLARE opened removes it.
                if (cursor.Declaration.Open)
                {
                    ConnectionState?.Cursors.Remove(s.Name);
                }

                break;
            default:
                if (!_cursors.Remove(s.Name))
                {
                    ConnectionState?.Cursors.Remove(s.Name);
                }

                break;
        }

        return QueryResult.Empty();
    }

    /// <summary>Moves the cursor and returns the indexes of the rows the fetch reads.</summary>
    private List<int> Move(CursorState cursor, string direction, long? count, bool all)
    {
        var total = cursor.Rows!.Rows.Count;
        var position = cursor.Position;
        var backwards = direction is "PRIOR" or "FIRST" or "LAST" or "ABSOLUTE" or "BACKWARD"
            || (direction is "RELATIVE" or "FORWARD" && count <= 0);
        if (backwards && cursor.Declaration.Scroll == false)
        {
            throw CursorError("invalid_cursor", $"Cursor {cursor.Declaration.Name} can only scan forward.");
        }

        if (direction is "FORWARD" or "BACKWARD")
        {
            var step = (direction == "FORWARD") == (all || (count ?? 1) >= 0) ? 1 : -1;
            var wanted = all ? long.MaxValue : Math.Abs(count ?? 1);
            var read = new List<int>();
            if (wanted == 0)
            {
                if (position >= 0 && position < total)
                {
                    read.Add(position);
                }

                return read;
            }

            while (read.Count < wanted)
            {
                position = Math.Clamp(position + step, -1, total);
                if (position < 0 || position >= total)
                {
                    break;
                }

                read.Add(position);
            }

            cursor.Position = position;
            return read;
        }

        long target = direction switch
        {
            "PRIOR" => position - 1,
            "FIRST" => 0,
            "LAST" => total - 1,
            "ABSOLUTE" => count > 0 ? count.Value - 1 : count < 0 ? total + count.Value : -1,
            "RELATIVE" => position + (count ?? 0),
            _ => position + 1L,
        };
        cursor.Position = (int)Math.Clamp(target, -1, total);
        return cursor.Position >= 0 && cursor.Position < total ? [cursor.Position] : [];
    }

    private QueryResult Fetch(FetchStmt s)
    {
        var cursor = Cursor(s.Cursor);
        if (cursor.Rows is not { } result)
        {
            throw CursorError("invalid_cursor", $"Cursor {s.Cursor} is not open.");
        }

        List<int> read;
        if (s.Bulk)
        {
            read = Move(cursor, "FORWARD", s.Limit is null ? null : Whole(s.Limit), all: s.Limit is null);
            for (var i = 0; i < s.Into.Count; i++)
            {
                Assign(s.Into[i], read.Select(r => result.Rows[r][i]).ToArray());
            }
        }
        else
        {
            read = Move(cursor, s.Direction, s.Count is null ? null : Whole(s.Count), s.All);
            if (s.Into.Count > 0)
            {
                if (read.Count > 1)
                {
                    throw CursorError("invalid_cursor", "FETCH INTO reads one row.");
                }

                // PL/pgSQL sets the targets to NULL when there is no row; the others leave them as they were.
                if (read.Count == 1 || DialectScope.Current == RelationalInMemoryCompatibility.PostgreSql)
                {
                    AssignRow(s.Into, result.Columns, read.Count == 1 ? result.Rows[read[0]] : null);
                }
            }
        }

        var found = read.Count > 0;
        cursor.Found = found;
        cursor.Fetched += read.Count;
        if (ConnectionState is { } state)
        {
            state.FetchStatus = found ? 0 : -1;
        }

        if (s.Into.Count > 0)
        {
            Found(found);
            return QueryResult.Empty();
        }

        if (s.Move)
        {
            return QueryResult.Empty(read.Count);
        }

        return new QueryResult(result.Columns, read.Select(r => result.Rows[r]).ToList(), 0) { Decimals = result.Decimals };
    }

    /// <summary>Gives the targets of INTO the values of a row; record.* takes a value for each column, by name.</summary>
    private void AssignRow(IReadOnlyList<string> targets, IReadOnlyList<string> columns, object?[]? row)
    {
        if (targets is [var record] && record.EndsWith(".*", StringComparison.Ordinal))
        {
            for (var i = 0; i < columns.Count; i++)
            {
                Assign(record[..^1] + columns[i], row?[i]);
            }

            return;
        }

        if (row is not null && targets.Count > row.Length)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "INTO has more variables than the row has columns.");
        }

        for (var i = 0; i < targets.Count; i++)
        {
            Assign(targets[i], row?[i]);
        }
    }

    private object? CursorAttribute(string name, string attribute)
    {
        var cursor = Cursor(name);
        if (attribute.Equals("ISOPEN", StringComparison.OrdinalIgnoreCase))
        {
            return cursor.Rows is null ? 0L : 1L;
        }

        if (cursor.Rows is null)
        {
            throw CursorError("invalid_cursor", $"Cursor {name} is not open.");
        }

        return attribute.ToUpperInvariant() switch
        {
            "FOUND" => cursor.Found is { } found ? found ? 1L : 0L : null,
            "NOTFOUND" => cursor.Found is { } found ? found ? 0L : 1L : null,
            "ROWCOUNT" => cursor.Fetched,
            _ => throw Unsupported($"Cursor attribute %{attribute} is not supported."),
        };
    }

    private QueryResult ForCursor(ForCursorStmt s)
    {
        var cursor = Cursor(s.Cursor);
        Open(cursor, s.Args, null);
        try
        {
            return Iterate(
                () =>
                {
                    var read = Move(cursor, "NEXT", null, false);
                    if (read.Count == 0)
                    {
                        return false;
                    }

                    cursor.Found = true;
                    cursor.Fetched++;
                    AssignRow([s.Record + ".*"], cursor.Rows!.Columns, cursor.Rows.Rows[read[0]]);
                    return true;
                },
                s.Body);
        }
        finally
        {
            cursor.Rows = null;
        }
    }
}
