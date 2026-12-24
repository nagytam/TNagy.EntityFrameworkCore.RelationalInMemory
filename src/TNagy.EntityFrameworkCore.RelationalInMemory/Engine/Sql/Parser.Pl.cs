namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// The procedural languages: PL/pgSQL, PL/SQL and MySQL compound statements. Declared names are variables while the block is
/// read, and become parameters, so the rest of the engine sees ordinary SQL.
/// </summary>
internal sealed partial class Parser
{
    private readonly HashSet<string> _variables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Variables with fields: a FOR loop's row, and NEW and OLD in a trigger function.</summary>
    private readonly HashSet<string> _records = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _cursors = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _collectionTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collections = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _cursorTypes = new(StringComparer.OrdinalIgnoreCase) { "refcursor", "SYS_REFCURSOR" };

    /// <summary>The package prefix of the procedure or function being read, such as "billing.".</summary>
    private string _package = "";

    private bool _bulk;

    /// <summary>The variables of the package being read, from their own name to package.name.</summary>
    private readonly Dictionary<string, string> _packageVariables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A procedure called by name alone inside a block: p; or p(1);</summary>
    private bool IsBareCall() =>
        Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier
        && !StatementWords.Contains(Peek().Text)
        && (IsSymbol("(", 1) || IsSymbol(";", 1) || (IsSymbol(".", 1) && (IsSymbol("(", 3) || IsSymbol(";", 3))))
        && !_collections.Contains(Peek().Text);

    private static readonly HashSet<string> StatementWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "WITH", "VALUES", "SET", "IF", "WHILE", "BEGIN", "END", "COMMIT", "ROLLBACK",
        "RETURN", "RAISE", "RAISE_APPLICATION_ERROR", "EXIT", "CONTINUE", "NULL", "LEAVE", "ITERATE", "BREAK", "CLOSE", "OPEN",
        "FETCH", "PERFORM", "EXEC", "EXECUTE", "CALL", "PRINT", "THROW", "LOOP", "REPEAT", "DECLARE", "SAVEPOINT", "FORALL",
    };

    /// <summary>The variables of SELECT ... INTO, once read.</summary>
    private List<string>? _intoVariables;

    private void DeclareVariables(IEnumerable<string> names) => _variables.UnionWith(names.Select(n => n.TrimStart('@')));

    private Expr? VariableReference(string name)
    {
        if (_records.Contains(name) && IsSymbol("."))
        {
            _index++;
            return new Parameter(name + "." + Identifier());
        }

        if (_cursors.Contains(name) && IsSymbol("%"))
        {
            _index++;
            return new Call("CURSOR_ATTR", [new Literal(_packageCursors.GetValueOrDefault(name, name)), new Literal(Identifier())], false, false);
        }

        if (_packageVariables.TryGetValue(name, out var shared) && !_variables.Contains(name) && !IsSymbol(".") && !IsSymbol("("))
        {
            return new Call("PACKAGE_VAR", [new Literal(shared)], false, false);
        }

        if (_collections.Contains(name))
        {
            if (AcceptSymbol("("))
            {
                var index = Expression();
                ExpectSymbol(")");
                return new Call("COLLECTION_AT", [new Parameter(name), index], false, false);
            }

            if (AcceptSymbol("."))
            {
                var method = Identifier().ToUpperInvariant();
                if (method is "EXISTS" or "NEXT" or "PRIOR")
                {
                    ExpectSymbol("(");
                    var index = Expression();
                    ExpectSymbol(")");
                    return new Call("COLLECTION_" + method, [new Parameter(name), index], false, false);
                }

                return method is "COUNT" or "FIRST" or "LAST"
                    ? new Call("COLLECTION_" + method, [new Parameter(name)], false, false)
                    : throw NotSupported($"Collection method {method} is not supported.");
            }
        }

        return _variables.Contains(name) && !IsSymbol(".") && !IsSymbol("(") ? new Parameter(name) : null;
    }

    private bool IsVariableAhead() => Peek().Kind == TokenKind.Parameter || _variables.Contains(Peek().Text)
        || (_packageVariables.ContainsKey(Peek().Text) ? throw NotSupported("Assign a package variable with :=, not with INTO.") : false);

    private List<string> VariableList()
    {
        var names = new List<string>();
        do
        {
            var name = Advance().Text;
            if (!_declaredRecords.Contains(name))
            {
                names.Add(name);
            }
            else if (AcceptSymbol("."))
            {
                names.Add(name + "." + Identifier());
            }
            else if (_recordFields.TryGetValue(name, out var fields))
            {
                names.AddRange(fields.Select(f => name + "." + f.Name));
            }
            else
            {
                // A record without declared fields takes the columns of the row it receives.
                names.Add(name + ".*");
            }
        }
        while (AcceptSymbol(","));
        return names;
    }

    /// <summary>A block at the top level: DECLARE name, or BEGIN followed by something other than a transaction word.</summary>
    private bool StartsBlock()
    {
        if (IsWord("DECLARE"))
        {
            // A block may declare a cursor first; without BEGIN that is a statement of its own.
            return Peek(1).Kind == TokenKind.Word && !IsWord("GLOBAL", 1) && (!IsWord("CURSOR", 2) || (!IsTransactSqlSyntax && HasBegin));
        }

        if (!IsWord("BEGIN") || Peek(1).Kind == TokenKind.End || IsSymbol(";", 1))
        {
            return false;
        }

        return !(IsWord("DEFERRED", 1) || IsWord("IMMEDIATE", 1) || IsWord("EXCLUSIVE", 1) || IsWord("TRANSACTION", 1) || IsWord("TRAN", 1)
            || IsWord("ISOLATION", 1) || IsWord("WORK", 1) || IsWord("TRY", 1) || IsWord("READ", 1));
    }

    /// <summary>[DECLARE declarations] BEGIN statements [EXCEPTION WHEN ... THEN statements] END.</summary>
    private Statement Block()
    {
        var statements = new List<Statement>();
        // PL/pgSQL's FOUND is false until a statement of the outermost block sets it.
        if (IsPostgresFamily && _variables.Add("found"))
        {
            statements.Add(new DeclareStmt([("found", "boolean", new Literal(0L))]));
        }

        if (AcceptWord("DECLARE"))
        {
            while (!IsWord("BEGIN"))
            {
                _ = AcceptWord("DECLARE");
                statements.Add(Declaration());
                ExpectSymbol(";");
            }
        }

        ExpectWord("BEGIN");
        _ = AcceptWord("ATOMIC");
        var body = StatementList(() => IsWord("END") || IsWord("EXCEPTION"));
        if (AcceptWord("EXCEPTION"))
        {
            var handlers = new List<(IReadOnlyList<string> Conditions, IReadOnlyList<Statement> Body)>();
            while (AcceptWord("WHEN"))
            {
                var conditions = new List<string> { Condition() };
                while (AcceptWord("OR"))
                {
                    conditions.Add(Condition());
                }

                ExpectWord("THEN");
                handlers.Add((conditions, StatementList(() => IsWord("END") || IsWord("WHEN"))));
            }

            body = [new TryStmt(body, []) { Handlers = handlers }];
        }

        ExpectWord("END");
        // PL/SQL may repeat the procedure's name after END.
        if (Peek().Kind == TokenKind.Word && !IsWord("IF") && !IsWord("LOOP") && (IsSymbol(";", 1) || Peek(1).Kind == TokenKind.End))
        {
            _index++;
        }

        statements.AddRange(body);
        return new BlockStmt(statements);
    }

    /// <summary>Takes BULK COLLECT out of the next statement and remembers it, so the statement reads as a plain INTO.</summary>
    private void RemoveBulkCollect()
    {
        for (var i = _index; i + 2 < _tokens.Count && !(_tokens[i].Kind == TokenKind.Symbol && _tokens[i].Text == ";"); i++)
        {
            if (_tokens[i].Text.Equals("BULK", StringComparison.OrdinalIgnoreCase) && _tokens[i + 1].Text.Equals("COLLECT", StringComparison.OrdinalIgnoreCase)
                && _tokens[i + 2].Text.Equals("INTO", StringComparison.OrdinalIgnoreCase))
            {
                _tokens.RemoveRange(i, 2);
                _bulk = true;
                return;
            }
        }
    }

    private List<Statement> StatementList(Func<bool> ends)
    {
        var statements = new List<Statement>();
        while (!ends())
        {
            if (Peek().Kind == TokenKind.End)
            {
                throw Error("Expected END");
            }

            if (AcceptSymbol(";"))
            {
                continue;
            }

            RemoveBulkCollect();
            var statement = IsBareCall() ? PackageCall(Exec(keyword: false)) : Statement();
            if (_intoVariables is { } targets && statement is QueryStmt query)
            {
                statement = new SelectIntoStmt(targets, query) { Bulk = _bulk, Strict = _intoStrict };
                _intoVariables = null;
                _bulk = false;
                _intoStrict = false;
            }

            statements.Add(statement);
            AcceptSymbol(";");
        }

        return statements;
    }

    private BlockStmt StatementsUntil(params string[] words) => new(StatementList(() => words.Any(w => IsWord(w))));

    /// <summary>One declaration: a variable, a cursor, or MySQL's NOT FOUND handler.</summary>
    private Statement Declaration()
    {
        if (IsWord("CONTINUE") && IsWord("HANDLER", 1))
        {
            _index += 2;
            ExpectWord("FOR");
            if (!(AcceptWord("NOT") && AcceptWord("FOUND")))
            {
                throw NotSupported("Only the NOT FOUND handler is supported.");
            }

            return new HandlerStmt(Statement());
        }

        if (IsWord("TYPE") && IsWord("IS", 2))
        {
            DeclareType();
            return new NoOpStmt("TYPE");
        }

        if (IsWord("PRAGMA"))
        {
            throw NotSupported("PRAGMA is not supported.");
        }

        // Oracle: CURSOR name [(parameters)] IS query.
        if (AcceptWord("CURSOR"))
        {
            return CursorBody(Identifier(), scroll: null);
        }

        var names = new List<string> { Advance().Text };
        while (AcceptSymbol(","))
        {
            names.Add(Advance().Text);
        }

        if (CursorWordAhead(0))
        {
            return CursorDeclaration(names[0]);
        }

        if (AcceptWord("EXCEPTION"))
        {
            _exceptions.UnionWith(names);
            return new NoOpStmt("EXCEPTION");
        }

        if (_cursorTypes.Contains(Peek().Text))
        {
            _index++;
            _cursors.Add(names[0]);
            return new DeclareCursorStmt(names[0], null);
        }

        if (_recordTypes.TryGetValue(Peek().Text, out var recordFields))
        {
            _index++;
            return DeclareRecord(names, recordFields, null);
        }

        if (ObjectType(Peek().Text) is { } objectType)
        {
            _index++;
            return DeclareRecord(names, objectType.Fields, objectType);
        }

        var type = new System.Text.StringBuilder();
        var depth = 0;
        while (Peek().Kind != TokenKind.End && !(depth == 0 && (IsSymbol(";") || IsSymbol(":") || IsSymbol("=") || IsWord("DEFAULT") || IsWord("NOT"))))
        {
            depth += IsSymbol("(") ? 1 : IsSymbol(")") ? -1 : 0;
            type.Append(Advance().Text).Append(' ');
        }

        if (AcceptWord("NOT"))
        {
            ExpectWord("NULL");
        }

        var assigned = AcceptSymbol(":");
        var value = AcceptSymbol("=") || AcceptWord("DEFAULT") ? Expression() : assigned ? throw Error("Expected := value") : null;
        DeclareVariables(names);
        var typeName = type.ToString().Trim();
        if (_collectionTypes.Contains(typeName))
        {
            _collections.UnionWith(names);
            if (_mapTypes.Contains(typeName))
            {
                _maps.UnionWith(names);
                value ??= new Call("COLLECTION_MAP", [], false, false);
            }
        }

        if (typeName.Equals("record", StringComparison.OrdinalIgnoreCase) || typeName.EndsWith("% ROWTYPE", StringComparison.OrdinalIgnoreCase))
        {
            _records.UnionWith(names);
            _declaredRecords.UnionWith(names);
        }

        return new DeclareStmt(names.Select(n => (n, type.ToString().Trim(), value)).ToList());
    }

    private Statement If()
    {
        var condition = Expression();
        if (!AcceptWord("THEN"))
        {
            // T-SQL: IF condition statement [ELSE statement].
            var then = BodyStatement();
            AcceptSymbol(";");
            return new IfStmt(condition, then, AcceptWord("ELSE") ? BodyStatement() : null);
        }

        var result = ThenBranch(condition);
        ExpectWord("END");
        ExpectWord("IF");
        return result;
    }

    private IfStmt ThenBranch(Expr condition)
    {
        var then = StatementsUntil("END", "ELSE", "ELSIF", "ELSEIF");
        if (AcceptWord("ELSIF") || AcceptWord("ELSEIF"))
        {
            var next = Expression();
            ExpectWord("THEN");
            return new IfStmt(condition, then, ThenBranch(next));
        }

        return new IfStmt(condition, then, AcceptWord("ELSE") ? StatementsUntil("END") : null);
    }

    private Statement LoopBody()
    {
        ExpectWord("LOOP");
        var body = StatementsUntil("END");
        ExpectWord("END");
        ExpectWord("LOOP");
        return body;
    }

    private Statement For()
    {
        var name = Advance().Text;
        ExpectWord("IN");
        var reverse = AcceptWord("REVERSE");
        if (_cursors.Contains(Peek().Text) && (IsWord("LOOP", 1) || IsSymbol("(", 1)))
        {
            var cursor = CursorName();
            var args = new List<Expr>();
            if (AcceptSymbol("("))
            {
                args = ExpressionList();
                ExpectSymbol(")");
            }

            _records.Add(name);
            return new ForCursorStmt(name, cursor, args, LoopBody());
        }

        if (StartsQuery() || (IsSymbol("(") && StartsQuery(1)))
        {
            var query = Query();
            _records.Add(name);
            return new ForQueryStmt(name, query, LoopBody());
        }

        var from = Expression();
        ExpectSymbol(".");
        ExpectSymbol(".");
        var to = Expression();
        _variables.Add(name);
        return new ForRangeStmt(name, from, to, reverse, LoopBody());
    }

    /// <summary>EXIT, LEAVE, CONTINUE and ITERATE, with an optional label and WHEN condition.</summary>
    private FlowStmt LoopControl(string kind)
    {
        var label = Peek().Kind == TokenKind.Word && !IsWord("WHEN") && !IsWord("END") ? Advance().Text : null;
        return new FlowStmt(kind) { Label = label, When = AcceptWord("WHEN") ? Expression() : null };
    }

    /// <summary>v(i) := value, v.EXTEND[(n)], v.TRIM[(n)] and v.DELETE: each one gives the variable a new array.</summary>
    private SetVariableStmt? CollectionStatement()
    {
        if (Peek().Kind != TokenKind.Word || !_collections.Contains(Peek().Text))
        {
            return null;
        }

        var name = Peek().Text;
        Expr current = new Parameter(name);
        if (IsSymbol("(", 1))
        {
            _index += 2;
            var index = Expression();
            ExpectSymbol(")");
            _ = AcceptSymbol(":");
            ExpectSymbol("=");
            return new SetVariableStmt(name, new Call("COLLECTION_SET", [current, index, Expression()], false, false));
        }

        if (!IsSymbol(".", 1) || !(IsWord("EXTEND", 2) || IsWord("TRIM", 2) || IsWord("DELETE", 2)))
        {
            return null;
        }

        _index += 2;
        var method = Advance().Text.ToUpperInvariant();
        Expr? count = null;
        if (AcceptSymbol("("))
        {
            if (method == "DELETE" && !_maps.Contains(name))
            {
                throw NotSupported("Deleting single collection elements is not supported.");
            }

            count = Expression();
            ExpectSymbol(")");
        }

        return new SetVariableStmt(name, method != "DELETE"
            ? new Call("COLLECTION_" + method, [current, count ?? new Literal(1L)], false, false)
            : count is not null ? new Call("COLLECTION_DELETE", [current, count], false, false)
            : new Call(_maps.Contains(name) ? "COLLECTION_MAP" : "COLLECTION_NEW", [], false, false));
    }

    private Statement? PlStatement()
    {
        if (CollectionStatement() is { } changed)
        {
            return changed;
        }

        if (RecordAssignment() is { } assignment)
        {
            return assignment;
        }

        if (Peek().Kind == TokenKind.Word && _packageVariables.TryGetValue(Peek().Text, out var shared) && !_variables.Contains(Peek().Text)
            && IsSymbol(":", 1) && IsSymbol("=", 2))
        {
            _index += 3;
            return new PackageSetStmt(shared, Expression());
        }

        if (Peek().Kind == TokenKind.Word && IsSymbol(":", 1) && (IsWord("LOOP", 2) || IsWord("WHILE", 2) || IsWord("REPEAT", 2)))
        {
            var label = Advance().Text;
            _index++;
            var loop = Statement();
            _ = Peek().Text.Equals(label, StringComparison.OrdinalIgnoreCase) && AcceptWord(label);
            return new LabelStmt(label, loop);
        }

        // variable := value, variable = value and NEW.column := value.
        var record = Peek().Kind == TokenKind.Word && _records.Contains(Peek().Text) && IsSymbol(".", 1);
        var width = record ? 3 : 1;
        if ((record || (Peek().Kind == TokenKind.Word && _variables.Contains(Peek().Text)))
            && (IsSymbol("=", width) || (IsSymbol(":", width) && IsSymbol("=", width + 1))))
        {
            var target = Advance().Text;
            string? field = null;
            if (record)
            {
                _index++;
                field = Identifier();
            }

            _ = AcceptSymbol(":");
            ExpectSymbol("=");
            if (field is not null && _declaredRecords.Contains(target))
            {
                return new SetVariableStmt(target + "." + field, Expression());
            }

            return field is null ? new SetVariableStmt(target, Expression()) : new SetRowStmt(field, Expression());
        }

        // MySQL: SET variable = value.
        if (IsWord("SET") && _variables.Contains(Peek(1).Text) && IsSymbol("=", 2))
        {
            _index++;
            var target = Advance().Text;
            _index++;
            return new SetVariableStmt(target, Expression());
        }

        // At the start of the text, DECLARE opens a whole block, which StartsBlock reads.
        if (_index > 0 && IsWord("DECLARE") && Peek(1).Kind == TokenKind.Word)
        {
            _index++;
            return Declaration();
        }

        if (IsWord("LOOP"))
        {
            return new LoopStmt(LoopBody(), null);
        }

        if (AcceptWord("REPEAT"))
        {
            var body = StatementsUntil("UNTIL");
            ExpectWord("UNTIL");
            var until = Expression();
            ExpectWord("END");
            ExpectWord("REPEAT");
            return new LoopStmt(body, until);
        }

        if (IsWord("FOR") && Peek(1).Kind == TokenKind.Word && IsWord("IN", 2))
        {
            _index++;
            return For();
        }

        // FORALL i IN from..to statement.
        if (AcceptWord("FORALL"))
        {
            var variable = Advance().Text;
            ExpectWord("IN");
            var from = Expression();
            ExpectSymbol(".");
            ExpectSymbol(".");
            var to = Expression();
            _variables.Add(variable);
            return new ForRangeStmt(variable, from, to, false, Statement());
        }

        if (AcceptWord("EXIT") || AcceptWord("LEAVE"))
        {
            return LoopControl("BREAK");
        }

        if (AcceptWord("ITERATE"))
        {
            return LoopControl("CONTINUE");
        }

        if (IsWord("CONTINUE") && (IsWord("WHEN", 1) || (Peek(1).Kind == TokenKind.Word && IsSymbol(";", 2))))
        {
            _index++;
            return LoopControl("CONTINUE");
        }

        if (IsWord("NULL") && (IsSymbol(";", 1) || Peek(1).Kind == TokenKind.End))
        {
            _index++;
            return new NoOpStmt("NULL");
        }

        if (AcceptWord("PERFORM"))
        {
            _index--;
            _tokens[_index] = _tokens[_index] with { Text = "SELECT" };
            return Query();
        }

        if (IsWord("OPEN") || IsWord("CLOSE") || IsWord("DEALLOCATE"))
        {
            var kind = Advance().Text.ToUpperInvariant();
            _ = AcceptWord("GLOBAL") || AcceptWord("LOCAL");
            var cursor = new CursorStmt(kind, CursorName());
            if (kind != "OPEN")
            {
                return cursor;
            }

            if (AcceptSymbol("("))
            {
                cursor = cursor with { Args = ExpressionList() };
                ExpectSymbol(")");
            }

            return AcceptWord("FOR") ? cursor with { Query = Query() } : cursor;
        }

        if (AcceptWord("RAISE_APPLICATION_ERROR"))
        {
            ExpectSymbol("(");
            Expression();
            ExpectSymbol(",");
            var message = Expression();
            ExpectSymbol(")");
            return new RaiseStmt(message);
        }

        return AcceptWord("RAISE") ? Raise() : null;
    }

    /// <summary>PL/pgSQL's RAISE level 'format', values. Only EXCEPTION fails; the other levels are messages nobody reads.</summary>
    private Statement Raise()
    {
        var quiet = AcceptWord("NOTICE") || AcceptWord("WARNING") || AcceptWord("INFO") || AcceptWord("LOG") || AcceptWord("DEBUG");
        var explicitError = !quiet && AcceptWord("EXCEPTION");
        if (!quiet && IsWord("SQLSTATE") && Peek(1).Kind == TokenKind.String)
        {
            var state = Condition();
            return new RaiseStmt(new Literal(state)) { Condition = state };
        }
        Expr? message = null;
        string? condition = explicitError ? "raise_exception" : null;
        if (Peek().Kind == TokenKind.String)
        {
            var parts = Advance().Text.Split('%');
            message = new Literal(parts[0]);
            for (var i = 1; i < parts.Length; i++)
            {
                ExpectSymbol(",");
                message = new Call("CONCAT", [message, Expression(), new Literal(parts[i])], false, false);
            }
        }
        else if (Peek().Kind == TokenKind.Word)
        {
            var name = Advance().Text;
            message = new Literal(name);
            condition = _exceptions.Contains(name) ? "user:" + name : name;
        }

        return quiet ? new NoOpStmt("RAISE") : new RaiseStmt(message) { Condition = condition };
    }

    /// <summary>One condition of WHEN or RAISE: a name, a declared exception, or SQLSTATE 'code'.</summary>
    private string Condition()
    {
        if (IsWord("SQLSTATE") && Peek(1).Kind == TokenKind.String)
        {
            _index++;
            return "SQLSTATE:" + Advance().Text;
        }

        var name = Identifier();
        return _exceptions.Contains(name) ? "user:" + name : name;
    }

    /// <summary>A bare call of a member of the package being read is a call of package.member.</summary>
    private ExecStmt PackageCall(ExecStmt call)
    {
        if (!_members.TryGetValue(call.Name, out var qualified))
        {
            return call;
        }

        _usedMember = true;
        return call with { Name = qualified };
    }

    /// <summary>
    /// The body of CREATE PROCEDURE: a $$ block (PL/pgSQL), [AS | IS] [declarations] BEGIN ... END (PL/SQL, MySQL, T-SQL), or
    /// AS followed by one statement.
    /// </summary>
    private List<Statement> ProcedureBody(List<ProcedureParam> parameters)
    {
        while (AcceptWord("LANGUAGE"))
        {
            Identifier();
        }

        var introduced = AcceptWord("AS") || AcceptWord("IS");
        if (introduced && Peek().Kind == TokenKind.String)
        {
            var source = Advance().Text;
            while (AcceptWord("LANGUAGE"))
            {
                Identifier();
            }

            return [ParseStatement(source, _compatibility, _userTypes, parameters.Select(p => p.Name))];
        }

        var tsql = Dialect.IsSqlServerFamily(_compatibility);
        if (!tsql)
        {
            DeclareVariables(parameters.Select(p => p.Name));
        }

        // PL/SQL writes its declarations between IS and BEGIN, without the word DECLARE.
        var declarations = new List<Statement>();
        while (introduced && !tsql && Peek().Kind == TokenKind.Word && !IsWord("BEGIN") && !IsStatementStart())
        {
            declarations.Add(Declaration());
            ExpectSymbol(";");
        }

        if (IsWord("BEGIN") || IsWord("DECLARE"))
        {
            declarations.Add(Block());
            return declarations;
        }

        return introduced ? [Statement()] : throw Error("Expected AS or BEGIN before the procedure body");
    }

    private bool IsStatementStart() =>
        StartsQuery() || IsWriteStart() || IsWord("SET") || IsWord("IF") || IsWord("EXEC") || IsWord("CALL") || IsWord("CREATE") || IsWord("DROP");
}
