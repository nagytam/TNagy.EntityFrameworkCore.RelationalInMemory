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

    /// <summary>The package prefix of the procedure or function being read, such as "billing.".</summary>
    private string _package = "";

    private bool _bulk;

    /// <summary>The variables of the package being read, from their own name to package.name.</summary>
    private readonly Dictionary<string, string> _packageVariables = new(StringComparer.OrdinalIgnoreCase);

    private void UsePackage(string package)
    {
        if (_find?.Invoke("package:" + package) is PackageDef definition)
        {
            foreach (var (variable, _) in definition.Variables)
            {
                _packageVariables[variable] = package + "." + variable;
            }
        }
    }

    /// <summary>
    /// CREATE PACKAGE [BODY]. The specification only lists names, so it changes nothing. Each procedure and function of the
    /// body is created as package.name. Package variables and initialisation blocks are not supported.
    /// </summary>
    private Statement Package(bool orReplace)
    {
        var body = AcceptWord("BODY");
        var name = Identifier();
        _ = AcceptWord("AS") || AcceptWord("IS");
        var members = new List<Statement>();
        var variables = new List<(string Name, Expr? Default)>();
        _packageVariables.Clear();
        while (body && Peek().Kind == TokenKind.Word && !IsWord("PROCEDURE") && !IsWord("FUNCTION") && !IsWord("END"))
        {
            if (IsWord("TYPE") || IsWord("CURSOR"))
            {
                throw NotSupported("Package types and cursors are not supported.");
            }

            var variable = Advance().Text;
            _ = AcceptWord("CONSTANT");
            while (Peek().Kind != TokenKind.End && !IsSymbol(";") && !IsSymbol(":") && !IsWord("DEFAULT"))
            {
                _index++;
            }

            var assigned = AcceptSymbol(":");
            var value = AcceptSymbol("=") || AcceptWord("DEFAULT") ? Expression() : assigned ? throw Error("Expected := value") : null;
            ExpectSymbol(";");
            variables.Add((variable, value));
            _packageVariables[variable] = name + "." + variable;
        }

        if (body)
        {
            members.Add(new PackageVariablesStmt(name, variables));
        }

        while (!IsWord("END"))
        {
            var start = Peek().Start;
            if (Peek().Kind == TokenKind.End)
            {
                throw Error("Expected END to close the package");
            }

            if (!body)
            {
                _index++;
                continue;
            }

            _variables.Clear();
            _cursors.Clear();
            _package = name + ".";
            if (AcceptWord("PROCEDURE"))
            {
                var procedure = CreateProcedure(Peek().Start, orReplace: true);
                members.Add(procedure with { Sql = $"CREATE OR REPLACE PROCEDURE {name}.{_source(start + "PROCEDURE".Length, _tokens[_index - 1].End).TrimStart()}" });
            }
            else if (AcceptWord("FUNCTION"))
            {
                var function = CreateFunction(Peek().Start, orReplace: true);
                members.Add(function with { Sql = $"CREATE OR REPLACE FUNCTION {name}.{_source(start + "FUNCTION".Length, _tokens[_index - 1].End).TrimStart()}" });
            }
            else
            {
                throw NotSupported("Only procedures and functions are supported in a package body.");
            }

            _package = "";
            AcceptSymbol(";");
        }

        ExpectWord("END");
        _ = AcceptWord(name);
        _packageVariables.Clear();
        return new BlockStmt(members);
    }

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
            return new Parameter(name + "%" + Identifier());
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
                if (method == "EXISTS")
                {
                    ExpectSymbol("(");
                    var index = Expression();
                    ExpectSymbol(")");
                    return new Call("COLLECTION_EXISTS", [new Parameter(name), index], false, false);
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
            names.Add(Advance().Text);
        }
        while (AcceptSymbol(","));
        return names;
    }

    /// <summary>A block at the top level: DECLARE name, or BEGIN followed by something other than a transaction word.</summary>
    private bool StartsBlock()
    {
        if (IsWord("DECLARE"))
        {
            return Peek(1).Kind == TokenKind.Word && !IsWord("CURSOR", 2) && !IsWord("GLOBAL", 1);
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
                var conditions = new List<string> { Identifier() };
                while (AcceptWord("OR"))
                {
                    conditions.Add(Identifier());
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
            var statement = IsBareCall() ? Exec(keyword: false) : Statement();
            if (_intoVariables is { } targets && statement is QueryStmt query)
            {
                statement = new SelectIntoStmt(targets, query) { Bulk = _bulk };
                _intoVariables = null;
                _bulk = false;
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

        // TYPE name IS TABLE OF type [INDEX BY type], or VARRAY(n) OF type.
        if (IsWord("TYPE") && IsWord("IS", 2))
        {
            _index++;
            _collectionTypes.Add(Advance().Text);
            _index++;
            if (!(IsWord("TABLE") || IsWord("VARRAY")))
            {
                throw NotSupported("Only TABLE OF and VARRAY types can be declared in a block.");
            }

            while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
            {
                _index++;
            }

            return new NoOpStmt("TYPE");
        }

        // Oracle: CURSOR name IS query.
        if (AcceptWord("CURSOR"))
        {
            var cursor = Identifier();
            _ = AcceptWord("IS") || AcceptWord("FOR");
            _cursors.Add(cursor);
            return new DeclareCursorStmt(cursor, Query());
        }

        var names = new List<string> { Advance().Text };
        while (AcceptSymbol(","))
        {
            names.Add(Advance().Text);
        }

        if (AcceptWord("CURSOR"))
        {
            _ = AcceptWord("FOR") || AcceptWord("IS");
            _cursors.Add(names[0]);
            return new DeclareCursorStmt(names[0], Query());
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
        if (_collectionTypes.Contains(type.ToString().Trim()))
        {
            _collections.UnionWith(names);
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
            if (method == "DELETE")
            {
                throw NotSupported("Deleting single collection elements is not supported.");
            }

            count = Expression();
            ExpectSymbol(")");
        }

        return new SetVariableStmt(name, method == "DELETE"
            ? new Call("COLLECTION_NEW", [], false, false)
            : new Call("COLLECTION_" + method, [current, count ?? new Literal(1L)], false, false));
    }

    private Statement? PlStatement()
    {
        if (CollectionStatement() is { } changed)
        {
            return changed;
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
            return new CursorStmt(kind, Advance().Text);
        }

        if (AcceptWord("FETCH"))
        {
            _ = AcceptWord("NEXT");
            _ = AcceptWord("FROM");
            var cursor = Advance().Text;
            ExpectWord("INTO");
            var (targets, bulk) = (VariableList(), _bulk);
            _bulk = false;
            return new FetchStmt(cursor, targets) { Bulk = bulk };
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
        _ = !quiet && AcceptWord("EXCEPTION");
        Expr? message = null;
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
            message = new Literal(Advance().Text);
        }

        return quiet ? new NoOpStmt("RAISE") : new RaiseStmt(message);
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
