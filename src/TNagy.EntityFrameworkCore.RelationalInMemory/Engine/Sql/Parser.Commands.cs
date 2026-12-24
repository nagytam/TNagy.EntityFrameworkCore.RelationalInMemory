namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// Cursor declarations outside blocks, prepared statements, LISTEN and NOTIFY, PRINT, WAITFOR, SHOW, and the utility
/// commands of MySQL, SQL Server, SQLite and Oracle.
/// </summary>
internal sealed partial class Parser
{
    private bool IsPostgresFamily => _compatibility is RelationalInMemoryCompatibility.PostgreSql
        or RelationalInMemoryCompatibility.CockroachDb or RelationalInMemoryCompatibility.Redshift;

    private bool IsMySqlSyntax => _compatibility is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb
        or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris;

    private bool IsTransactSqlSyntax => Dialect.IsSqlServerFamily(_compatibility) || _compatibility == RelationalInMemoryCompatibility.Sybase;

    private static readonly HashSet<string> CursorOptionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "BINARY", "INSENSITIVE", "ASENSITIVE", "NO", "SCROLL", "LOCAL", "GLOBAL", "FORWARD_ONLY", "STATIC", "KEYSET", "DYNAMIC",
        "FAST_FORWARD", "READ_ONLY", "SCROLL_LOCKS", "OPTIMISTIC", "TYPE_WARNING",
    };

    /// <summary>The settings SET keeps for SHOW to report. Setting them changes nothing else.</summary>
    private static readonly HashSet<string> PostgresSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "application_name", "client_encoding", "client_min_messages", "datestyle", "extra_float_digits", "idle_in_transaction_session_timeout",
        "intervalstyle", "lock_timeout", "search_path", "standard_conforming_strings", "statement_timeout", "timezone", "work_mem",
    };

    private Statement? CommandStatement()
    {
        if (Peek().Kind != TokenKind.Word)
        {
            return null;
        }

        return Peek().Text.ToUpperInvariant() switch
        {
            "DECLARE" => TopLevelCursor(),
            "CREATE" or "DROP" when ObjectTypeStatement() is { } objectType => objectType,
            "CLOSE" when IsPostgresFamily && IsWord("ALL", 1) => Skip(2, new CursorStmt("CLOSE", "")),
            "FETCH" => FetchStatement(move: false),
            "MOVE" when IsPostgresFamily && _index == 0 => FetchStatement(move: true),
            "PREPARE" => Prepare(),
            "EXECUTE" => ExecutePrepared(),
            "DEALLOCATE" when IsPostgresFamily || IsMySqlSyntax => Deallocate(1),
            "DROP" when IsMySqlSyntax && IsWord("PREPARE", 1) => Deallocate(1),
            "DISCARD" when IsPostgresFamily && IsWord("ALL", 1) => Skip(2, new DiscardStmt()),
            "LISTEN" or "UNLISTEN" or "NOTIFY" when _index == 0 || IsPostgresFamily => Notification(),
            "PRINT" => Print(),
            "WAITFOR" => WaitFor(),
            "SHOW" => Show(),
            "SET" when IsPostgresFamily => Setting(),
            "RESET" when IsPostgresFamily && PostgresSettings.Contains(Peek(1).Text) => Skip(2, new SetSettingStmt(_tokens[_index + 1].Text, new Literal(null), false)),
            "DESCRIBE" or "DESC" or "EXPLAIN" when IsMySqlSyntax => Describe(),
            "RENAME" => RenameTables(),
            "HANDLER" => TableHandler(),
            "ATTACH" or "DETACH" when IsSqliteSyntax => throw NotSupported(
                "ATTACH and DETACH are not supported: a connection has one database. Open another connection for another database."),
            "BACKUP" when IsTransactSqlSyntax || _compatibility is RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.H2
                => BackupOrRestore(),
            "RESTORE" when IsTransactSqlSyntax || _compatibility == RelationalInMemoryCompatibility.TiDb => BackupOrRestore(),
            "BACKUP" or "RESTORE" => throw NotSupported(
                $"{_compatibility} has no such statement. Use the BackupToXml and RestoreFromXml methods."),
            "VACUUM" when IsSqliteSyntax && (IsWord("INTO", 1) || IsWord("INTO", 2)) => VacuumInto(),
            "KILL" when IsTransactSqlSyntax || IsMySqlSyntax => throw NotSupported("KILL is not supported: connections have no process ids."),
            "DBCC" => Dbcc(),
            "FLASHBACK" => FlashbackTable(),
            "PURGE" => Purge(),
            _ => null,
        };
    }

    private Statement Skip(int tokens, Statement statement)
    {
        _index += tokens;
        return statement;
    }

    private void Only(bool supported, string what)
    {
        if (!supported)
        {
            throw NotSupported($"{what} is not supported by the {_compatibility} dialect.");
        }
    }

    // ---- cursors ----

    private bool CursorWordAhead(int offset)
    {
        while (Peek(offset).Kind == TokenKind.Word && CursorOptionWords.Contains(Peek(offset).Text))
        {
            offset++;
        }

        return IsWord("CURSOR", offset);
    }

    // A block's BEGIN follows the declaration and has a statement after it. "BEGIN;" starts a transaction.
    private bool HasBegin => Enumerable.Range(_index, _tokens.Count - _index).Any(i => _tokens[i].Kind == TokenKind.Word
        && _tokens[i].Text.Equals("BEGIN", StringComparison.OrdinalIgnoreCase)
        && _tokens[i + 1].Kind != TokenKind.End && _tokens[i + 1].Text is not (";" or "TRANSACTION" or "WORK"));

    /// <summary>
    /// DECLARE name ... CURSOR as a statement of its own. A PL block may start the same way, and then it has a BEGIN.
    /// </summary>
    private DeclareCursorStmt? TopLevelCursor()
    {
        if ((_index != 0 && Peek().Start != _statementStart) || Peek(1).Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier) || !CursorWordAhead(2)
            || !(IsPostgresFamily || IsTransactSqlSyntax)
            || (IsPostgresFamily && HasBegin))
        {
            return null;
        }

        _index++;
        var cursor = CursorDeclaration(Identifier());
        return cursor with { Open = IsPostgresFamily };
    }

    /// <summary>What follows the name of a cursor: [options] CURSOR [options] [(parameters)] [WITH HOLD] FOR | IS query.</summary>
    private DeclareCursorStmt CursorDeclaration(string name)
    {
        bool? scroll = null;
        var sensitive = false;

        void Options()
        {
            while (Peek().Kind == TokenKind.Word && CursorOptionWords.Contains(Peek().Text))
            {
                var word = Advance().Text.ToUpperInvariant();
                if (word == "NO")
                {
                    ExpectWord("SCROLL");
                    scroll = false;
                }
                else if (word is "SCROLL" or "STATIC")
                {
                    scroll = true;
                }
                else if (word is "FORWARD_ONLY" or "FAST_FORWARD")
                {
                    scroll = false;
                }

                sensitive |= word is "KEYSET" or "DYNAMIC";
            }
        }

        Options();
        ExpectWord("CURSOR");
        Options();
        if (sensitive)
        {
            throw NotSupported("KEYSET and DYNAMIC cursors are not supported: a cursor reads the rows as they were when it opened.");
        }

        return CursorBody(name, scroll);
    }

    /// <summary>The part after CURSOR: [(parameters)] [WITH HOLD] [FOR | IS query].</summary>
    private DeclareCursorStmt CursorBody(string name, bool? scroll)
    {
        var parameters = new List<string>();
        var added = new List<string>();
        if (AcceptSymbol("("))
        {
            do
            {
                var parameter = Identifier();
                _ = AcceptWord("IN");
                while (Peek().Kind != TokenKind.End && !IsSymbol(",") && !IsSymbol(")"))
                {
                    if (AcceptSymbol("("))
                    {
                        while (Peek().Kind != TokenKind.End && !AcceptSymbol(")"))
                        {
                            _index++;
                        }

                        continue;
                    }

                    _index++;
                }

                parameters.Add(parameter);
                if (_variables.Add(parameter))
                {
                    added.Add(parameter);
                }
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
        }

        var hold = false;
        if (AcceptWord("WITH"))
        {
            ExpectWord("HOLD");
            hold = true;
        }
        else if (AcceptWord("WITHOUT"))
        {
            ExpectWord("HOLD");
        }

        _cursors.Add(name);
        QueryStmt? query = null;
        if (AcceptWord("FOR") || AcceptWord("IS"))
        {
            query = Query();
            if (IsWord("FOR") && IsWord("READ", 1))
            {
                _index += 3;
            }
        }

        _variables.ExceptWith(added);
        return new DeclareCursorStmt(name, query)
        {
            Parameters = parameters,
            Hold = hold,
            Scroll = scroll ?? (IsTransactSqlSyntax ? false : null),
        };
    }

    private FetchStmt FetchStatement(bool move)
    {
        _index++;
        var direction = "NEXT";
        Expr? count = null;
        var all = false;
        var word = Peek().Kind == TokenKind.Word ? Peek().Text.ToUpperInvariant() : "";
        // A cursor may itself be called next, first and so on, so a direction needs something after it.
        var followed = Peek(1).Kind != TokenKind.End && !IsSymbol(";", 1) && !IsWord("INTO", 1) && !IsWord("BULK", 1) && !IsWord("LIMIT", 1);
        if (followed && word is "NEXT" or "PRIOR" or "FIRST" or "LAST" or "ABSOLUTE" or "RELATIVE" or "FORWARD" or "BACKWARD")
        {
            _index++;
            direction = word;
            if (word is "ABSOLUTE" or "RELATIVE")
            {
                count = FetchCount() ?? throw Error("Expected a number");
            }
            else if (word is "FORWARD" or "BACKWARD")
            {
                all = AcceptWord("ALL");
                count = all ? null : FetchCount();
            }
        }
        else if (IsWord("ALL") && followed)
        {
            _index++;
            (direction, all) = ("FORWARD", true);
        }
        else if (FetchCount() is { } rows)
        {
            (direction, count) = ("FORWARD", rows);
        }

        _ = AcceptWord("FROM") || AcceptWord("IN");
        var cursor = CursorName();
        var into = new List<string>();
        var bulk = false;
        if (AcceptWord("INTO"))
        {
            into = VariableList();
            (bulk, _bulk) = (_bulk, false);
        }

        var limit = bulk && AcceptWord("LIMIT") ? Expression() : null;
        return new FetchStmt(cursor, into) { Bulk = bulk, Direction = direction, Count = count, All = all, Move = move, Limit = limit };
    }

    /// <summary>A number of rows: a literal or a parameter, perhaps negative. IN after it starts the cursor name.</summary>
    private Expr? FetchCount()
    {
        var negative = IsSymbol("-");
        if (Peek(negative ? 1 : 0).Kind is not (TokenKind.Number or TokenKind.Parameter))
        {
            return null;
        }

        _index += negative ? 1 : 0;
        var token = Advance();
        Expr value = token.Kind == TokenKind.Parameter ? new Parameter(token.Text) : new Literal(token.Value);
        return negative ? new BinaryOp("-", new Literal(0L), value) : value;
    }

    // ---- prepared statements ----

    private Statement? Prepare()
    {
        if (!(IsPostgresFamily || IsMySqlSyntax))
        {
            return null;
        }

        _index++;
        if (IsPostgresFamily && IsWord("TRANSACTION"))
        {
            throw NotSupported("Two-phase commit is not supported.");
        }

        var name = Identifier();
        if (IsMySqlSyntax)
        {
            ExpectWord("FROM");
            return new PrepareStmt(name, null, Expression());
        }

        if (AcceptSymbol("("))
        {
            // The parameter types are not needed: the values keep the types they are given.
            for (var depth = 1; depth > 0 && Peek().Kind != TokenKind.End; _index++)
            {
                depth += IsSymbol("(") ? 1 : IsSymbol(")") ? -1 : 0;
            }
        }

        ExpectWord("AS");
        if (!(StartsQuery() || IsWriteStart() || IsWord("VALUES") || IsSymbol("(")))
        {
            throw Error("PREPARE takes a SELECT, INSERT, UPDATE, DELETE, MERGE or VALUES statement");
        }

        var values = _tokens.Skip(_index)
            .Where(t => t.Kind == TokenKind.Parameter && t.Text.All(char.IsDigit))
            .Select(t => int.Parse(t.Text, System.Globalization.CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0)
            .Max();
        return new PrepareStmt(name, Statement(), null) { Parameters = values };
    }

    private ExecutePreparedStmt? ExecutePrepared()
    {
        // PostgreSQL's EXECUTE inside a PL/pgSQL block runs dynamic SQL, so only a statement of its own runs a prepared one.
        if (!(IsMySqlSyntax || (IsPostgresFamily && _index == 0)) || Peek(1).Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier)
            || IsWord("IMMEDIATE", 1) || IsWord("sp_executesql", 1) || IsWord("AS", 1) || (IsWord("format", 1) && IsSymbol("(", 2)))
        {
            return null;
        }

        _index++;
        var name = Identifier();
        var args = new List<Expr>();
        if (IsMySqlSyntax && AcceptWord("USING"))
        {
            args = ExpressionList();
        }
        else if (IsPostgresFamily && AcceptSymbol("("))
        {
            args = ExpressionList();
            ExpectSymbol(")");
        }

        return new ExecutePreparedStmt(name, args);
    }

    private DeallocateStmt Deallocate(int skip)
    {
        _index += skip;
        _ = AcceptWord("PREPARE");
        return new DeallocateStmt(IsPostgresFamily && AcceptWord("ALL") ? null : Identifier());
    }

    // ---- LISTEN, NOTIFY, PRINT and WAITFOR ----

    private Statement Notification()
    {
        var kind = Advance().Text.ToUpperInvariant();
        Only(_compatibility == RelationalInMemoryCompatibility.PostgreSql, kind);
        if (kind == "UNLISTEN" && AcceptSymbol("*"))
        {
            return new ListenStmt(null, false);
        }

        // An unquoted channel name folds to lower case, as every PostgreSQL identifier does.
        var channel = Peek().Kind == TokenKind.Word ? Identifier().ToLowerInvariant() : Identifier();
        if (kind != "NOTIFY")
        {
            return new ListenStmt(channel, kind == "LISTEN");
        }

        var payload = AcceptSymbol(",")
            ? Peek().Kind == TokenKind.String ? Advance().Text : throw Error("The NOTIFY payload is a string literal")
            : "";
        return new NotifyStmt(channel, payload);
    }

    private PrintStmt Print()
    {
        Only(IsTransactSqlSyntax, "PRINT");
        _index++;
        return new PrintStmt(Expression());
    }

    private WaitForStmt WaitFor()
    {
        Only(IsTransactSqlSyntax, "WAITFOR");
        _index++;
        var time = AcceptWord("TIME");
        if (!time && !AcceptWord("DELAY"))
        {
            throw NotSupported("Only WAITFOR DELAY and WAITFOR TIME are supported.");
        }

        return new WaitForStmt(Expression(), time);
    }

    // ---- SHOW, SET and DESCRIBE ----

    private Statement? Show()
    {
        if (IsMySqlSyntax)
        {
            if (IsWord("CREATE", 1) && IsWord("TABLE", 2))
            {
                _index += 3;
                return new ShowCreateTableStmt(Identifier());
            }

            if (IsWord("COLUMNS", 1) || IsWord("FIELDS", 1))
            {
                _index += 2;
                if (!(AcceptWord("FROM") || AcceptWord("IN")))
                {
                    throw Error("Expected FROM");
                }

                var table = Identifier();
                return new DescribeStmt(table, AcceptWord("LIKE") ? Expression() : null);
            }
        }

        if (!IsPostgresFamily || IsWord("TABLES", 1) || Peek(1).Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier))
        {
            return null;
        }

        _index++;
        if (AcceptWord("ALL"))
        {
            return new ShowSettingStmt(null);
        }

        if (IsWord("TIME") && IsWord("ZONE", 1))
        {
            _index += 2;
            return new ShowSettingStmt("TimeZone");
        }

        if (IsWord("TRANSACTION") && IsWord("ISOLATION", 1) && IsWord("LEVEL", 2))
        {
            _index += 3;
            return new ShowSettingStmt("transaction_isolation");
        }

        var name = Advance().Text;
        while (AcceptSymbol("."))
        {
            name += "." + Advance().Text;
        }

        return new ShowSettingStmt(name);
    }

    private SetSettingStmt? Setting()
    {
        var start = _index;
        _index++;
        var local = AcceptWord("LOCAL");
        _ = !local && AcceptWord("SESSION");
        string? name = null;
        if (IsWord("TIME") && IsWord("ZONE", 1))
        {
            _index += 2;
            name = "TimeZone";
        }
        else if (PostgresSettings.Contains(Peek().Text) && (IsSymbol("=", 1) || IsWord("TO", 1)))
        {
            name = Advance().Text;
            _index++;
        }

        if (name is null)
        {
            _index = start;
            return null;
        }

        var values = new List<string>();
        var reset = IsWord("DEFAULT");
        while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
        {
            var token = Advance();
            if (!(token.Kind == TokenKind.Symbol && token.Text == ","))
            {
                values.Add(token.Text);
            }
        }

        return new SetSettingStmt(name, new Literal(reset ? null : string.Join(", ", values)), local);
    }

    /// <summary>MySQL's DESCRIBE table [column]. Before a statement, DESCRIBE and EXPLAIN stay the plan.</summary>
    private DescribeStmt? Describe()
    {
        if (Peek(1).Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier)
            || IsWord("SELECT", 1) || IsWord("INSERT", 1) || IsWord("UPDATE", 1) || IsWord("DELETE", 1) || IsWord("REPLACE", 1)
            || IsWord("WITH", 1) || IsWord("ANALYZE", 1) || IsWord("VERBOSE", 1) || IsWord("QUERY", 1) || IsWord("FORMAT", 1)
            || IsWord("TABLE", 1))
        {
            return null;
        }

        _index++;
        var table = Identifier();
        Expr? like = Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier or TokenKind.String ? new Literal(Advance().Text) : null;
        return new DescribeStmt(table, like);
    }

    // ---- MySQL RENAME TABLE and HANDLER ----

    private RenameTablesStmt? RenameTables()
    {
        if (!IsWord("TABLE", 1))
        {
            return null;
        }

        Only(IsMySqlSyntax, "RENAME TABLE");
        _index += 2;
        var renames = new List<(string, string)>();
        do
        {
            var from = Identifier();
            ExpectWord("TO");
            renames.Add((from, Identifier()));
        }
        while (AcceptSymbol(","));
        return new RenameTablesStmt(renames);
    }

    private TableHandlerStmt TableHandler()
    {
        Only(_compatibility is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb, "HANDLER");
        _index++;
        var name = Identifier();
        if (AcceptWord("OPEN"))
        {
            _ = AcceptWord("AS");
            var alias = Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier ? Identifier() : name;
            return new TableHandlerStmt(alias, "OPEN", name, null, null);
        }

        if (AcceptWord("CLOSE"))
        {
            return new TableHandlerStmt(name, "CLOSE", null, null, null);
        }

        ExpectWord("READ");
        var kind = AcceptWord("FIRST") ? "FIRST" : AcceptWord("NEXT") ? "NEXT"
            : throw NotSupported("HANDLER reads only FIRST and NEXT in the table's own order, not through an index.");
        var where = AcceptWord("WHERE") ? Expression() : null;
        return new TableHandlerStmt(name, kind, null, where, AcceptWord("LIMIT") ? Expression() : null);
    }

    // ---- DBCC and Oracle's recycle bin ----

    /// <summary>
    /// The DBCC commands that only check or clear caches have nothing to do in memory. CHECKIDENT with RESEED sets the
    /// identity counter.
    /// </summary>
    private Statement Dbcc()
    {
        Only(IsTransactSqlSyntax, "DBCC");
        _index++;
        var command = Identifier().ToUpperInvariant();
        var args = new List<Token>();
        if (AcceptSymbol("("))
        {
            while (!AcceptSymbol(")"))
            {
                if (Peek().Kind == TokenKind.End)
                {
                    throw Error("Expected ')'");
                }

                var token = Advance();
                if (!(token.Kind == TokenKind.Symbol && token.Text == ","))
                {
                    args.Add(token);
                }
            }
        }

        if (AcceptWord("WITH"))
        {
            do
            {
                Identifier();
            }
            while (AcceptSymbol(","));
        }

        switch (command)
        {
            case "CHECKDB" or "CHECKALLOC" or "CHECKCATALOG" or "FREEPROCCACHE" or "DROPCLEANBUFFERS" or "FREESYSTEMCACHE"
                or "FREESESSIONCACHE" or "UPDATEUSAGE":
                return new NoOpStmt("DBCC");
            case "CHECKTABLE" when args.Count > 0:
                return new CheckTableStmt(args[0].Text);
            case "CHECKIDENT" when args.Count > 1 && args[1].Text.Equals("NORESEED", StringComparison.OrdinalIgnoreCase):
                return new CheckTableStmt(args[0].Text);
            case "CHECKIDENT" when args.Count == 3 && args[1].Text.Equals("RESEED", StringComparison.OrdinalIgnoreCase):
                return new ReseedStmt(args[0].Text, new Literal(args[2].Value));
            default:
                throw NotSupported($"DBCC {command} is not supported in this form.");
        }
    }

    private FlashbackStmt FlashbackTable()
    {
        Only(_compatibility == RelationalInMemoryCompatibility.Oracle, "FLASHBACK");
        _index++;
        if (!AcceptWord("TABLE"))
        {
            throw NotSupported("Only FLASHBACK TABLE ... TO BEFORE DROP is supported.");
        }

        var table = Identifier();
        ExpectWord("TO");
        if (!AcceptWord("BEFORE"))
        {
            throw NotSupported("Only FLASHBACK TABLE ... TO BEFORE DROP is supported.");
        }

        ExpectWord("DROP");
        if (!AcceptWord("RENAME"))
        {
            return new FlashbackStmt(table, null);
        }

        ExpectWord("TO");
        return new FlashbackStmt(table, Identifier());
    }

    private PurgeStmt Purge()
    {
        Only(_compatibility == RelationalInMemoryCompatibility.Oracle, "PURGE");
        _index++;
        if (AcceptWord("RECYCLEBIN"))
        {
            return new PurgeStmt(null);
        }

        ExpectWord("TABLE");
        return new PurgeStmt(Identifier());
    }
}
