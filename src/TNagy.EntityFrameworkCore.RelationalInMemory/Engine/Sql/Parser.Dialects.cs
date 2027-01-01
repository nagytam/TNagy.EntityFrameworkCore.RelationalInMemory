namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Dialect syntax: hierarchical queries, QUALIFY, INSERT ALL, FINAL TABLE, intervals and keyword function forms.</summary>
internal sealed partial class Parser
{
    private bool _inConnectBy;

    /// <summary>INTERVAL 'n unit ...'. It only shifts a date, so it never reaches the evaluator.</summary>
    private sealed record IntervalExpr(IReadOnlyList<(Expr Count, string Unit)> Parts) : Expr;

    private static readonly HashSet<string> IntervalUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        "YEAR", "QUARTER", "MONTH", "WEEK", "DAY", "HOUR", "MINUTE", "SECOND",
    };

    private bool IsCosineOperator() =>
        Peek().Text == "<=>" && _compatibility is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb;

    private static Expr Shift(Expr date, IntervalExpr interval, int sign) =>
        interval.Parts.Aggregate(date, (value, part) => new Call(
            "DATEADD",
            [new Literal(part.Unit), sign < 0 ? new UnaryOp("-", part.Count) : part.Count, value],
            false,
            false));

    private string IntervalUnit(string word)
    {
        var unit = word.TrimEnd('s', 'S');
        return IntervalUnits.Contains(unit) ? unit.ToLowerInvariant() : throw NotSupported($"Interval unit '{word}' is not supported.");
    }

    private IntervalExpr Interval()
    {
        _index++;
        var token = Advance();
        var parts = new List<(Expr Count, string Unit)>();
        if (token.Kind == TokenKind.Parameter)
        {
            parts.Add((new Parameter(token.Text), IntervalUnit(Identifier())));
            return new IntervalExpr(parts);
        }

        if (token.Kind == TokenKind.Number)
        {
            parts.Add((new Literal(token.Value), IntervalUnit(Identifier())));
            return new IntervalExpr(parts);
        }

        var words = token.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 1)
        {
            words = [words[0], Identifier()];
        }

        for (var i = 0; i + 1 < words.Length; i += 2)
        {
            var count = long.TryParse(words[i], System.Globalization.CultureInfo.InvariantCulture, out var number)
                ? number
                : throw NotSupported($"Interval '{token.Text}' is not supported.");
            parts.Add((new Literal(count), IntervalUnit(words[i + 1])));
        }

        return parts.Count > 0 ? new IntervalExpr(parts) : throw NotSupported($"Interval '{token.Text}' is not supported.");
    }

    /// <summary>The functions written with keywords between their arguments, and keywords that act as values.</summary>
    private Expr? KeywordCall()
    {
        if (BuiltinKeywordCall() is { } builtin)
        {
            return builtin;
        }

        if (IsWord("INTERVAL") && (Peek(1).Kind is TokenKind.String or TokenKind.Number
            || (Peek(1).Kind == TokenKind.Parameter && Peek(2).Kind == TokenKind.Word && IntervalUnits.Contains(Peek(2).Text.TrimEnd('s', 'S')))))
        {
            return Interval();
        }

        if (SqlServerSyntax && IsWord("MATCH") && IsSymbol("(", 1))
        {
            return GraphMatch();
        }

        if (Peek().Text.StartsWith("@@", StringComparison.Ordinal))
        {
            return new Call(Advance().Text, [], false, false);
        }

        if (_compatibility == RelationalInMemoryCompatibility.Oracle && (IsWord("SYSDATE") || IsWord("SYSTIMESTAMP")) && !IsSymbol("(", 1))
        {
            _index++;
            return new Call("CURRENT_TIMESTAMP", [], false, false);
        }

        if (OracleOuterColumn() is { } outer)
        {
            return outer;
        }

        if (!IsSymbol("(", 1))
        {
            return null;
        }

        if (IsWord("ERROR_MESSAGE") && IsSymbol(")", 2))
        {
            _index += 3;
            return new Parameter("error_message");
        }

        var start = _index;
        if (IsWord("MATCH") && IsSymbol("(", 1))
        {
            _index += 2;
            var columns = ExpressionList();
            ExpectSymbol(")");
            if (AcceptWord("AGAINST"))
            {
                ExpectSymbol("(");
                var query = Primary();
                var boolean = false;
                while (!IsSymbol(")"))
                {
                    boolean |= Advance().Text.Equals("BOOLEAN", StringComparison.OrdinalIgnoreCase);
                }

                ExpectSymbol(")");
                return new Call(boolean ? "MATCH_BOOLEAN" : "MATCH_NATURAL", [query, .. columns], false, false);
            }
        }
        else if (IsWord("SUBSTRING"))
        {
            _index += 2;
            var text = Expression();
            if (AcceptWord("FROM"))
            {
                var args = new List<Expr> { text, Expression() };
                if (AcceptWord("FOR"))
                {
                    args.Add(Expression());
                }

                ExpectSymbol(")");
                return new Call("SUBSTRING", args, false, false);
            }
        }
        else if (IsWord("POSITION"))
        {
            _index += 2;
            var needle = Other();
            if (AcceptWord("IN"))
            {
                var haystack = Expression();
                ExpectSymbol(")");
                return new Call("POSITION", [haystack, needle], false, false);
            }
        }
        else if (IsWord("OVERLAY"))
        {
            _index += 2;
            var text = Expression();
            if (AcceptWord("PLACING"))
            {
                var replacement = Expression();
                ExpectWord("FROM");
                var from = Expression();
                var length = AcceptWord("FOR") ? Expression() : new Call("LENGTH", [replacement], false, false);
                ExpectSymbol(")");
                return new Call("STUFF", [text, from, length, replacement], false, false);
            }
        }
        else if (IsWord("TRIM"))
        {
            _index += 2;
            var side = AcceptWord("LEADING") ? "LTRIM" : AcceptWord("TRAILING") ? "RTRIM" : "TRIM";
            var explicitSide = side != "TRIM" || AcceptWord("BOTH");
            Expr? characters = IsWord("FROM") ? null : Expression();
            if (AcceptWord("FROM"))
            {
                var text = Expression();
                ExpectSymbol(")");
                return new Call(side, characters is null ? [text] : [text, characters], false, false);
            }

            if (explicitSide)
            {
                throw Error("Expected FROM in TRIM");
            }
        }

        // The ordinary call form: read it again from the name.
        _index = start;
        return null;
    }

    private Hierarchy? HierarchyClause()
    {
        Expr? startWith = null;
        if (IsWord("START") && IsWord("WITH", 1))
        {
            _index += 2;
            startWith = Expression();
        }

        if (!(IsWord("CONNECT") && IsWord("BY", 1)))
        {
            return startWith is null ? null : throw Error("START WITH needs CONNECT BY");
        }

        _index += 2;
        var noCycle = AcceptWord("NOCYCLE");

        _inConnectBy = true;
        var connect = Expression();
        _inConnectBy = false;
        if (IsWord("START") && IsWord("WITH", 1))
        {
            _index += 2;
            startWith = Expression();
        }

        var siblings = new List<OrderItem>();
        if (IsWord("ORDER") && IsWord("SIBLINGS", 1))
        {
            _index += 2;
            ExpectWord("BY");
            siblings = OrderItems();
        }

        return new Hierarchy(startWith, connect, noCycle, siblings);
    }

    /// <summary>QUALIFY filters on window functions: it becomes a column of an inner query that the outer one filters and drops.</summary>
    private static SelectStmt Qualified(SelectStmt query, Expr condition)
    {
        const string column = "__qualify";
        var inner = query with { Items = [.. query.Items, new SelectItem(condition, column, false, null)] };
        var all = new SelectItem(null, null, Star: true, StarTable: null) { Except = [column] };
        return new SelectStmt(false, [all], new FromSource(null, inner, "__qualified"), [], new ColumnRef(null, column), [], null, [], null, null);
    }

    /// <summary>MySQL's table options, such as ENGINE=InnoDB and DEFAULT CHARSET=utf8mb4, which change no result here.</summary>
    private void SkipTableOptions()
    {
        if (_compatibility is not (RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb))
        {
            return;
        }

        while (IsWord("ENGINE") || IsWord("DEFAULT") || IsWord("CHARSET") || IsWord("CHARACTER") || IsWord("COLLATE") || IsWord("COMMENT")
            || IsWord("AUTO_INCREMENT") || IsWord("ROW_FORMAT"))
        {
            AcceptWord("DEFAULT");
            if (Advance().Text.Equals("CHARACTER", StringComparison.OrdinalIgnoreCase))
            {
                ExpectWord("SET");
            }

            AcceptSymbol("=");
            Advance();
            AcceptSymbol(",");
        }
    }

    private BlockStmt InsertAll()
    {
        _index += 2;
        var inserts = new List<Statement>();
        while (AcceptWord("INTO"))
        {
            var table = Identifier();
            var columns = IsSymbol("(") ? IdentifierList() : [];
            ExpectWord("VALUES");
            ExpectSymbol("(");
            var values = ExpressionList();
            ExpectSymbol(")");
            inserts.Add(new InsertStmt(table, columns, [values], null));
        }

        // The query that drives INSERT ALL: only the one-row form is supported.
        ExpectWord("SELECT");
        ExpectSymbol("*");
        ExpectWord("FROM");
        ExpectWord("DUAL");
        return new BlockStmt(inserts);
    }

    private RowLimit? RowLimitClause()
    {
        var order = new List<OrderItem>();
        if (AcceptWord("ORDER"))
        {
            ExpectWord("BY");
            order = OrderItems();
        }

        if (AcceptWord("LIMIT"))
        {
            return new RowLimit(order, Expression());
        }

        return order.Count == 0 ? null : throw Error("ORDER BY in UPDATE or DELETE needs LIMIT");
    }

    /// <summary>Db2's FINAL TABLE, NEW TABLE and OLD TABLE of a data change statement.</summary>
    private FromSource? DataChangeTable()
    {
        if (!((IsWord("FINAL") || IsWord("NEW") || IsWord("OLD")) && IsWord("TABLE", 1) && IsSymbol("(", 2)))
        {
            return null;
        }

        var old = IsWord("OLD");
        _index += 3;
        var statement = Statement();
        ExpectSymbol(")");
        IReadOnlyList<SelectItem> all = [new SelectItem(null, null, Star: true, StarTable: null)];
        IReadOnlyList<SelectItem> deleted = new OutputList { new SelectItem(null, null, Star: true, StarTable: "deleted") };
        statement = statement switch
        {
            InsertStmt s when !old => s with { Returning = all },
            UpdateStmt s => s with { Returning = old ? deleted : all },
            DeleteStmt s when old => s with { Returning = all },
            _ => throw Error("This data change table does not apply to the statement"),
        };
        var alias = AcceptWord("AS") || (Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text)) ? Identifier() : "changed";
        return new FromSource(null, new WriteQuery(statement), alias);
    }
}
