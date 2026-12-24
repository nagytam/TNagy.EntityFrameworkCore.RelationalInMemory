namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Variables, IF, WHILE, blocks and errors (the T-SQL forms), and SQL Server's OUTPUT clause.</summary>
internal sealed partial class Parser
{
    private (string Table, string[]? Columns)? _outputInto;

    /// <summary>EXECUTE IMMEDIATE, PL/pgSQL's EXECUTE 'text', EXEC (text) and sp_executesql. Null for a procedure call.</summary>
    private DynamicStmt? DynamicSql()
    {
        if (!(IsWord("EXEC") || IsWord("EXECUTE")))
        {
            return null;
        }

        var procedure = IsWord("sp_executesql", 1);
        var immediate = IsWord("IMMEDIATE", 1);
        if (!(procedure || immediate || IsSymbol("(", 1) || Peek(1).Kind == TokenKind.String || (IsWord("format", 1) && IsSymbol("(", 2))))
        {
            return null;
        }

        _index += procedure || immediate ? 2 : 1;
        var text = Expression();
        var args = new List<(string Name, Expr Value)>();
        if (procedure && AcceptSymbol(","))
        {
            // The parameter declarations, then the values as @name = value.
            Expression();
            while (AcceptSymbol(","))
            {
                var argument = Argument();
                args.Add((argument.Name ?? throw NotSupported("sp_executesql values must be named."), argument.Value));
            }
        }

        var into = AcceptWord("INTO") ? VariableList() : null;
        if (AcceptWord("USING"))
        {
            do
            {
                _ = AcceptWord("IN");
                args.Add(("", Expression()));
            }
            while (AcceptSymbol(","));
        }

        return new DynamicStmt(text, args, into);
    }

    private OutputList? Output()
    {
        if (!AcceptWord("OUTPUT"))
        {
            return null;
        }

        var items = new OutputList { SelectItem() };
        while (AcceptSymbol(","))
        {
            items.Add(SelectItem());
        }

        if (AcceptWord("INTO"))
        {
            // A table variable or temporary table name may carry a prefix the lexer reads as part of the name.
            var table = Identifier();
            string[]? columns = null;
            if (IsSymbol("(") && !StartsQuery(1))
            {
                columns = IdentifierList();
            }

            _outputInto = (table, columns);
        }

        return items;
    }

    private Statement? Procedural()
    {
        if (IsWord("DECLARE") && Peek(1).Kind == TokenKind.Parameter)
        {
            _index++;
            var variables = new List<(string Name, string Type, Expr? Value)>();
            do
            {
                var name = Advance().Text;
                AcceptWord("AS");
                var type = TypeName();
                variables.Add((name, type, AcceptSymbol("=") || AcceptWord("DEFAULT") ? Expression() : null));
            }
            while (AcceptSymbol(","));
            return new DeclareStmt(variables);
        }

        if (IsMySqlDialect && IsWord("SET") && Peek(1).Kind == TokenKind.Parameter && _sql[Peek(1).Start] == '@')
        {
            return SetUserVariables();
        }

        if (IsWord("SET") && Peek(1).Kind == TokenKind.Parameter && IsSymbol("=", 2))
        {
            _index++;
            var name = Advance().Text;
            _index++;
            return new SetVariableStmt(name, Expression());
        }

        if (IsWord("SET") && IsWord("NEW", 1) && IsSymbol(".", 2))
        {
            _index += 3;
            var column = Identifier();
            ExpectSymbol("=");
            return new SetRowStmt(column, Expression());
        }

        if (IsWord("SELECT") && Peek(1).Kind == TokenKind.Parameter && IsSymbol("=", 2))
        {
            var query = Query();
            if (query is not SelectStmt select || !select.Items.All(i => i.Expr is BinaryOp { Op: "=", Left: Parameter }))
            {
                throw Error("Every item of an assigning SELECT must be @variable = expression");
            }

            var assignments = select.Items.Select(i => (BinaryOp)i.Expr!).ToList();
            return new AssignSelectStmt(
                assignments.Select(a => ((Parameter)a.Left).Name).ToList(),
                select with { Items = assignments.Select(a => new SelectItem(a.Right, null, false, null)).ToList() });
        }

        if (PlStatement() is { } pl)
        {
            return pl;
        }

        if (IsWord("BEGIN") && IsWord("TRY", 1))
        {
            _index += 2;
            var attempt = BlockUntil("TRY");
            ExpectWord("BEGIN");
            ExpectWord("CATCH");
            return new TryStmt(attempt, BlockUntil("CATCH"));
        }

        if (AcceptWord("IF"))
        {
            return If();
        }

        if (AcceptWord("WHILE"))
        {
            var condition = Expression();
            if (!(AcceptWord("LOOP") || AcceptWord("DO")))
            {
                return new WhileStmt(condition, BodyStatement());
            }

            var body = StatementsUntil("END");
            ExpectWord("END");
            _ = AcceptWord("LOOP") || AcceptWord("WHILE");
            return new WhileStmt(condition, body);
        }

        if (AcceptWord("BREAK"))
        {
            return new FlowStmt("BREAK");
        }

        if (AcceptWord("CONTINUE"))
        {
            return new FlowStmt("CONTINUE");
        }

        if (AcceptWord("RETURN"))
        {
            if (Peek().Kind == TokenKind.End || IsSymbol(";") || IsWord("END") || StartsNextBatchStatement())
            {
                return new FlowStmt("RETURN");
            }

            if (AcceptWord("QUERY"))
            {
                return new ReturnRowsStmt(Query(), null);
            }

            if (AcceptWord("NEXT"))
            {
                return new ReturnRowsStmt(null, Peek().Kind == TokenKind.End || IsSymbol(";") ? null : Expression());
            }

            // A trigger function returns NEW or OLD to let the write go ahead, and NULL to skip the row.
            if (AcceptWord("NEW") || AcceptWord("OLD"))
            {
                return new FlowStmt("RETURN");
            }

            return new ReturnStmt(Expression());
        }

        if (AcceptWord("THROW"))
        {
            // THROW number, message, state.
            if (Peek().Kind == TokenKind.End || IsSymbol(";"))
            {
                return new RaiseStmt(null);
            }

            Expression();
            ExpectSymbol(",");
            var message = Expression();
            ExpectSymbol(",");
            Expression();
            return new RaiseStmt(message);
        }

        if (AcceptWord("RAISERROR"))
        {
            ExpectSymbol("(");
            var message = Expression();
            while (AcceptSymbol(","))
            {
                Expression();
            }

            ExpectSymbol(")");
            return new RaiseStmt(message);
        }

        if (AcceptWord("SIGNAL"))
        {
            ExpectWord("SQLSTATE");
            AcceptWord("VALUE");
            var message = Expression();
            if (AcceptWord("SET"))
            {
                ExpectWord("MESSAGE_TEXT");
                ExpectSymbol("=");
                message = Expression();
            }

            return new RaiseStmt(message);
        }

        return null;
    }

    /// <summary>The statements up to END TRY or END CATCH.</summary>
    private List<Statement> BlockUntil(string kind)
    {
        var statements = new List<Statement>();
        while (!(IsWord("END") && IsWord(kind, 1)))
        {
            if (Peek().Kind == TokenKind.End)
            {
                throw Error($"Expected END {kind}");
            }

            statements.Add(Statement());
            AcceptSymbol(";");
        }

        _index += 2;
        return statements;
    }

    /// <summary>The body of IF or WHILE: one statement, or BEGIN statements END.</summary>
    private Statement BodyStatement()
    {
        if (!AcceptWord("BEGIN"))
        {
            return Statement();
        }

        var statements = new List<Statement>();
        while (!AcceptWord("END"))
        {
            if (Peek().Kind == TokenKind.End)
            {
                throw Error("Expected END to close the block");
            }

            statements.Add(Statement());
            AcceptSymbol(";");
        }

        return new BlockStmt(statements);
    }
}
