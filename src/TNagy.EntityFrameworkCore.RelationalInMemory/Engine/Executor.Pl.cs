using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Loops, cursors, SELECT INTO, RETURN and trigger functions of the procedural languages.</summary>
internal sealed partial class Executor
{
    private string? _flowLabel;
    private string? _loopLabel;
    private object? _returnValue;
    private bool _returnedNull;
    private IReadOnlyList<string>? _resultColumns;
    private readonly List<object?[]> _resultRows = [];
    private Statement? _notFoundHandler;
    private readonly Dictionary<string, (QueryStmt Query, List<object?[]>? Rows, int Position)> _cursors = new(StringComparer.OrdinalIgnoreCase);

    private static RelationalInMemoryException Unsupported(string message) => new(RelationalInMemoryErrorCode.NotSupported, message);

    private QueryResult Return(ReturnStmt s)
    {
        _returnValue = Value(s.Value);
        _returnedNull = _returnValue is null;
        _flow = "RETURN";
        return QueryResult.Empty();
    }

    private QueryResult ReturnRows(ReturnRowsStmt s)
    {
        if (s.Query is { } query)
        {
            _resultRows.AddRange(RunQuery(query, outer: null).Rows);
        }
        else if (s.Value is { } value)
        {
            _resultRows.Add([Value(value)]);
        }
        else
        {
            _resultRows.Add((_resultColumns ?? throw Unsupported("RETURN NEXT is only allowed in a set-returning function."))
                .Select(c => _parameters.TryGetValue(c, out var v) ? v : null).ToArray());
        }

        return QueryResult.Empty();
    }

    /// <summary>Runs the body while <paramref name="next"/> allows it, honouring BREAK, CONTINUE, RETURN and labels.</summary>
    private QueryResult Iterate(Func<bool> next, Statement body)
    {
        var label = _loopLabel;
        _loopLabel = null;
        QueryResult? resultSet = null;
        long affected = 0;
        for (var i = 0; next(); i++)
        {
            if (i >= MaxIterations)
            {
                throw Unsupported($"A loop ran more than {MaxIterations} times.");
            }

            var result = Run(body);
            affected += result.RowsAffected;
            resultSet = result.Columns.Length > 0 ? result : resultSet;
            if (_flow is null)
            {
                continue;
            }

            // RETURN, and a BREAK or CONTINUE that names an outer loop, pass through.
            if (_flow == "RETURN" || (_flowLabel is not null && !_flowLabel.Equals(label, StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            var stop = _flow == "BREAK";
            _flow = null;
            _flowLabel = null;
            if (stop)
            {
                break;
            }
        }

        return new QueryResult(resultSet?.Columns ?? QueryResult.NoColumns, resultSet?.Rows ?? [], affected) { Decimals = resultSet?.Decimals };
    }

    private QueryResult Labelled(LabelStmt s)
    {
        _loopLabel = s.Label;
        return Run(s.Loop);
    }

    private QueryResult Loop(LoopStmt s)
    {
        var first = true;
        return Iterate(
            () =>
            {
                var go = first || s.Until is null || !Holds(s.Until);
                first = false;
                return go;
            },
            s.Body);
    }

    private long Whole(Expr expr) => Convert.ToInt64(Value(expr), System.Globalization.CultureInfo.InvariantCulture);

    private QueryResult ForRange(ForRangeStmt s)
    {
        // As PL/SQL writes it, REVERSE low..high counts down from high; PL/pgSQL writes REVERSE high..low.
        var (from, to) = (Whole(s.From), Whole(s.To));
        if (s.Reverse && DialectScope.Current == RelationalInMemoryCompatibility.Oracle)
        {
            (from, to) = (to, from);
        }

        var next = from;
        var step = s.Reverse ? -1 : 1;
        return Iterate(
            () =>
            {
                if (s.Reverse ? next < to : next > to)
                {
                    return false;
                }

                Assign(s.Variable, next);
                next += step;
                return true;
            },
            s.Body);
    }

    private QueryResult ForQuery(ForQueryStmt s)
    {
        var result = RunQuery(s.Query, outer: null);
        var position = 0;
        return Iterate(
            () =>
            {
                if (position >= result.Rows.Count)
                {
                    return false;
                }

                for (var i = 0; i < result.Columns.Length; i++)
                {
                    Assign(s.Record + "." + result.Columns[i], result.Rows[position][i]);
                }

                position++;
                return true;
            },
            s.Body);
    }

    private QueryResult DeclareCursor(DeclareCursorStmt s)
    {
        _cursors[s.Name] = (s.Query, null, 0);
        return QueryResult.Empty();
    }

    private (QueryStmt Query, List<object?[]>? Rows, int Position) Cursor(string name) =>
        _cursors.TryGetValue(name, out var cursor)
            ? cursor
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No cursor named {name}.");

    private QueryResult CursorStatement(CursorStmt s)
    {
        var cursor = Cursor(s.Name);
        switch (s.Kind)
        {
            case "OPEN":
                _cursors[s.Name] = (cursor.Query, RunQuery(cursor.Query, outer: null).Rows, 0);
                break;
            case "CLOSE":
                _cursors[s.Name] = (cursor.Query, null, 0);
                break;
            default:
                _cursors.Remove(s.Name);
                break;
        }

        return QueryResult.Empty();
    }

    private QueryResult Fetch(FetchStmt s)
    {
        var (query, rows, position) = Cursor(s.Cursor);
        if (rows is null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Cursor {s.Cursor} is not open.");
        }

        var found = position < rows.Count;
        if (s.Bulk)
        {
            for (var i = 0; i < s.Into.Count; i++)
            {
                Assign(s.Into[i], rows.Skip(position).Select(r => r[i]).ToArray());
            }

            _cursors[s.Cursor] = (query, rows, rows.Count);
        }
        else if (found)
        {
            for (var i = 0; i < s.Into.Count; i++)
            {
                Assign(s.Into[i], rows[position][i]);
            }

            _cursors[s.Cursor] = (query, rows, position + 1);
        }

        Found(found);
        Assign("@@fetch_status", found ? 0L : -1L);
        Assign(s.Cursor + "%notfound", found ? 0L : 1L);
        Assign(s.Cursor + "%found", found ? 1L : 0L);
        return QueryResult.Empty();
    }

    private void Found(bool found)
    {
        Assign("found", found ? 1L : 0L);
        if (!found && _notFoundHandler is { } handler)
        {
            Run(handler);
        }
    }

    private QueryResult Handle(HandlerStmt s)
    {
        _notFoundHandler = s.Handler;
        return QueryResult.Empty();
    }

    private QueryResult SelectInto(SelectIntoStmt s)
    {
        var rows = RunQuery(s.Query, outer: null).Rows;
        if (s.Bulk)
        {
            for (var i = 0; i < s.Names.Count; i++)
            {
                Assign(s.Names[i], rows.Select(r => r[i]).ToArray());
            }

            Found(rows.Count > 0);
            return QueryResult.Empty();
        }

        if (rows.Count == 0 && DialectScope.Current == RelationalInMemoryCompatibility.Oracle)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, "SELECT INTO found no row.");
        }

        for (var i = 0; i < s.Names.Count; i++)
        {
            Assign(s.Names[i], rows.Count > 0 ? rows[0][i] : null);
        }

        Found(rows.Count > 0);
        return QueryResult.Empty();
    }

    private Executor Nested(Dictionary<string, object?> parameters) => NestingDepth >= MaxNestingDepth
        ? throw Unsupported("Procedures, triggers and dynamic SQL are nested too deeply.")
        : new Executor(_catalog, parameters, _foreignKeys)
        {
            NestingDepth = NestingDepth + 1,
            ConnectionState = ConnectionState,
            _readsTransitionTables = _readsTransitionTables,
            _elevated = _elevated,
            _inPredicate = _inPredicate,
        };

    private QueryResult Dynamic(DynamicStmt s)
    {
        var text = Convert.ToString(Value(s.Sql), System.Globalization.CultureInfo.InvariantCulture)
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "Dynamic SQL text is NULL.");
        // USING values have no name: they fill the placeholders in the order these first appear in the text.
        var placeholders = System.Text.RegularExpressions.Regex.Matches(text, @"'(?:[^']|'')*'|(?<![:\w])[:$](\w+)")
            .Where(m => m.Groups[1].Success).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var bound = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < s.Args.Count; i++)
        {
            var (name, expr) = s.Args[i];
            if (name.Length == 0)
            {
                var digits = placeholders.Count > 0 && placeholders.All(p => int.TryParse(p, out _));
                name = digits ? (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : i < placeholders.Count ? placeholders[i]
                    : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "USING has more values than the text has placeholders.");
            }

            bound[name] = Value(expr);
        }
        var result = Nested(bound).Run(Parser.ParseStatement(text, DialectScope.Current));
        if (s.Into is null)
        {
            return result;
        }

        for (var i = 0; i < s.Into.Count; i++)
        {
            Assign(s.Into[i], result.Rows.Count > 0 ? result.Rows[0][i] : null);
        }

        return QueryResult.Empty(result.RowsAffected);
    }

    private QueryResult OutputInto(OutputIntoStmt s)
    {
        var result = Run(s.Write);
        var columns = s.Columns is null ? "" : " (" + string.Join(", ", s.Columns) + ")";
        var values = string.Join(", ", Enumerable.Range(0, result.Columns.Length).Select(i => "@o" + i));
        var insert = Parser.ParseStatement($"INSERT INTO {s.Table}{columns} VALUES ({values})", DialectScope.Current);
        foreach (var row in result.Rows)
        {
            Nested(Enumerable.Range(0, row.Length).ToDictionary(i => "o" + i, i => row[i])).Run(insert);
        }

        return QueryResult.Empty(result.RowsAffected);
    }

    // ---- trigger functions ----

    /// <summary>EXECUTE FUNCTION name(): runs the function's block with NEW and OLD as records.</summary>
    private bool RunTriggerFunction(TriggerDef trigger, string call, TableDef def, object?[]? oldRow, object?[]? newRow)
    {
        var name = call.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1];
        name = name.Split('(')[0];
        if (_catalog.FindObject("function:" + name) is not FunctionDef function)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No function named {name}.");
        }

        var bound = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["tg_op"] = oldRow is null ? "INSERT" : newRow is null ? "DELETE" : "UPDATE",
            ["tg_table_name"] = def.Name,
        };
        for (var i = 0; i < def.Columns.Count; i++)
        {
            bound["new." + def.Columns[i].Name] = newRow?[i];
            bound["old." + def.Columns[i].Name] = oldRow?[i];
        }

        var inner = new Executor(_catalog, bound, _foreignKeys)
        {
            NestingDepth = NestingDepth + 1,
            ConnectionState = ConnectionState,
            _triggerRow = trigger.Before && newRow is not null ? (def, newRow) : null,
        };
        inner.Run(Parser.ParseStatement(function.Body.Trim(), function.Compatibility, variables: ["tg_op", "tg_table_name"], records: ["new", "old"]));

        // RETURN NULL in a BEFORE trigger skips the row, as in PostgreSQL. After the write it means nothing.
        return !(inner._returnedNull && trigger.Before);
    }
}
