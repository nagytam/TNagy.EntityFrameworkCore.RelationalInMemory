namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Query clauses: named windows, table functions, sampling, pivots, FOR JSON, hints and no-effect statements.</summary>
internal sealed partial class Parser
{
    private readonly List<(WindowCall Call, string Name, List<Expr> Partition, List<OrderItem> Order)> _pendingWindows = [];
    private readonly Dictionary<string, WindowSpec> _windowDefinitions = new(StringComparer.OrdinalIgnoreCase);

    private sealed record WindowSpec(string? Base, List<Expr> Partition, List<OrderItem> Order, WindowFrame? Frame);

    /// <summary>Drops a default schema (dbo, public, main) before a table name, and joins any other schema to the name.</summary>
    private static List<Token> MergeSchemaNames(List<Token> tokens)
    {
        static bool IsName(Token t) => t.Kind is TokenKind.Word or TokenKind.QuotedIdentifier;
        for (var i = 1; i + 2 < tokens.Count; i++)
        {
            var before = tokens[i - 1];
            if (before.Kind != TokenKind.Word || !IsName(tokens[i]) || tokens[i + 1] is not { Kind: TokenKind.Symbol, Text: "." } || !IsName(tokens[i + 2]))
            {
                continue;
            }

            var word = before.Text.ToUpperInvariant();
            var introducesTable = word is "FROM" or "JOIN" or "INTO" or "UPDATE" or "TABLE" or "VIEW" or "REFERENCES" or "TRUNCATE" or "EXISTS" or "FUNCTION" or "PROCEDURE" or "EXEC" or "CALL"
                || word == "ON" && i + 3 < tokens.Count && tokens[i + 3] is { Kind: TokenKind.Symbol, Text: "(" };
            if (!introducesTable)
            {
                continue;
            }

            var schema = tokens[i].Text;
            var name = tokens[i + 2];
            if (schema.Equals("dbo", StringComparison.OrdinalIgnoreCase) || schema.Equals("public", StringComparison.OrdinalIgnoreCase)
                || schema.Equals("main", StringComparison.OrdinalIgnoreCase))
            {
                tokens.RemoveRange(i, 2);
            }
            else
            {
                tokens[i] = new Token(TokenKind.QuotedIdentifier, schema + "." + name.Text, null, tokens[i].Start, name.End);
                tokens.RemoveRange(i + 1, 2);
            }
        }

        return tokens;
    }

    private static string DefaultAlias(string table) => table[(table.LastIndexOf('.') + 1)..];

    // ---- windows ----

    /// <summary>OVER (...) or OVER name. A name is resolved when the WINDOW clause has been read.</summary>
    private Expr WindowOver(Call call)
    {
        if (!IsSymbol("("))
        {
            var reference = Identifier();
            var partition = new List<Expr>();
            var order = new List<OrderItem>();
            var named = new WindowCall(call, partition, order, null);
            _pendingWindows.Add((named, reference, partition, order));
            return named;
        }

        ExpectSymbol("(");
        var spec = WindowSpecification();
        ExpectSymbol(")");
        var window = new WindowCall(call, spec.Partition, spec.Order, spec.Frame);
        if (spec.Base is not null)
        {
            _pendingWindows.Add((window, spec.Base, spec.Partition, spec.Order));
        }

        return window;
    }

    private WindowSpec WindowSpecification()
    {
        string? reference = null;
        if (Peek().Kind == TokenKind.Word && !IsWord("PARTITION") && !IsWord("ORDER") && !IsWord("ROWS") && !IsWord("RANGE") && !IsWord("GROUPS"))
        {
            reference = Identifier();
        }

        var partition = new List<Expr>();
        if (AcceptWord("PARTITION"))
        {
            ExpectWord("BY");
            partition.AddRange(ExpressionList());
        }

        var order = new List<OrderItem>();
        if (AcceptWord("ORDER"))
        {
            ExpectWord("BY");
            order = OrderItems();
        }

        WindowFrame? frame = null;
        if (IsWord("ROWS") || IsWord("RANGE") || IsWord("GROUPS"))
        {
            var unit = Advance().Text.ToUpperInvariant();
            var rows = unit == "ROWS";
            var groups = unit == "GROUPS";
            if (groups && (IsSqlServerDialect || IsMySqlDialect))
            {
                throw NotSupported("GROUPS window frames are not available in this dialect.");
            }
            if (AcceptWord("BETWEEN"))
            {
                var start = FrameBound(start: true);
                ExpectWord("AND");
                frame = new WindowFrame(rows, start, FrameBound(start: false));
            }
            else
            {
                frame = new WindowFrame(rows, FrameBound(start: true), new WindowFrameBound("CURRENT", null));
            }

            if (AcceptWord("EXCLUDE"))
            {
                var kind = Advance().Text.ToUpperInvariant();
                if (kind == "CURRENT")
                {
                    ExpectWord("ROW");
                }
                else if (kind == "NO")
                {
                    ExpectWord("OTHERS");
                }

                frame = kind == "NO" ? frame : frame! with { Exclude = kind };
            }

            frame = frame! with { Groups = groups };
        }

        return new WindowSpec(reference, partition, order, frame);
    }

    /// <summary>WINDOW name AS (...), ...</summary>
    private void WindowClause(int firstPending)
    {
        if (IsWord("WINDOW") && IsWord("AS", 2))
        {
            _index++;
            do
            {
                var name = Identifier();
                ExpectWord("AS");
                ExpectSymbol("(");
                _windowDefinitions[name] = WindowSpecification();
                ExpectSymbol(")");
            }
            while (AcceptSymbol(","));
        }

        ResolveNamedWindows(firstPending, final: false);
    }

    private void ResolveNamedWindows(int first, bool final)
    {
        for (var i = _pendingWindows.Count - 1; i >= first; i--)
        {
            var (call, name, partition, order) = _pendingWindows[i];
            if (!_windowDefinitions.ContainsKey(name))
            {
                if (final)
                {
                    throw Error($"No such window: {name}");
                }

                continue;
            }

            WindowFrame? frame = call.Frame;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (string? next = name; next is not null;)
            {
                if (!seen.Add(next) || !_windowDefinitions.TryGetValue(next, out var spec))
                {
                    throw Error($"No such window: {next}");
                }

                if (partition.Count == 0)
                {
                    partition.AddRange(spec.Partition);
                }

                if (order.Count == 0)
                {
                    order.AddRange(spec.Order);
                }

                frame ??= spec.Frame;
                next = spec.Base;
            }

            call.Frame = frame;
            _pendingWindows.RemoveAt(i);
        }
    }

    // ---- FROM clause additions ----

    private static readonly HashSet<string> TableFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "GENERATE_SERIES", "STRING_SPLIT", "UNNEST", "REGEXP_SPLIT_TO_TABLE", "JSON_ARRAY_ELEMENTS", "JSONB_ARRAY_ELEMENTS",
        "JSON_ARRAY_ELEMENTS_TEXT", "JSONB_ARRAY_ELEMENTS_TEXT", "REGEXP_MATCHES", "JSONB_PATH_QUERY",
    };

    private FromSource? TableFunction(bool lateral)
    {
        var user = Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier && IsSymbol("(", 1)
            && _find?.Invoke("function:" + Peek().Text) is FunctionDef { Columns: not null };
        if (!user && (Peek().Kind != TokenKind.Word || !(TableFunctionNames.Contains(Peek().Text) || IsDialectTableFunction(Peek().Text)) || !IsSymbol("(", 1)))
        {
            return null;
        }

        var name = user ? Advance().Text : Advance().Text.ToUpperInvariant();
        ExpectSymbol("(");
        var args = IsSymbol(")") ? [] : ExpressionList();
        ExpectSymbol(")");
        var ordinality = IsWord("WITH") && IsWord("ORDINALITY", 1);
        if (ordinality)
        {
            _index += 2;
        }

        var alias = name.ToLowerInvariant();
        var hasAs = AcceptWord("AS");
        // json_to_record(...) AS x(a int, b text), or AS (a int, b text).
        var record = name.EndsWith("_TO_RECORD", StringComparison.Ordinal) || name.EndsWith("_TO_RECORDSET", StringComparison.Ordinal);
        if (record)
        {
            if (!IsSymbol("("))
            {
                alias = Identifier();
            }

            return new FromSource(null, null, alias, lateral, Function: new Call(name, args, false, false)) { ColumnDefinitions = ColumnDefinitions() };
        }

        if (hasAs || Peek().Kind == TokenKind.QuotedIdentifier || Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text) && !StartsNextBatchStatement())
        {
            alias = Identifier();
        }

        return new FromSource(null, null, alias, lateral, Function: new Call(name, args, false, false), ColumnAliases: AliasColumns()) { Ordinality = ordinality };
    }

    private IReadOnlyList<string>? AliasColumns() => IsSymbol("(") ? IdentifierList() : null;

    /// <summary>Words after a table name that begin a clause, so they are not an implicit alias.</summary>
    private bool StartsSourceClause() =>
        IsWord("WINDOW") && IsWord("AS", 2)
        || IsWord("TABLESAMPLE")
        || IsDialectClause()
        || (IsWord("SAMPLE") && IsSymbol("(", 1))
        || ((IsWord("PIVOT") || IsWord("UNPIVOT")) && (IsSymbol("(", 1) || IsWord("INCLUDE", 1)))
        || (IsWord("WITH") && IsSymbol("(", 1))
        || (IsWord("WITH") && (IsWord("CHECK", 1) || IsWord("CASCADED", 1) || IsWord("LOCAL", 1)))
        || (IsWord("START") && IsWord("WITH", 1))
        || ((IsWord("USE") || IsWord("FORCE") || IsWord("IGNORE")) && (IsWord("INDEX", 1) || IsWord("KEY", 1)));

    /// <summary>SQL Server's WITH (NOLOCK) and MySQL's index hints change no result here.</summary>
    private void TableHints()
    {
        while (true)
        {
            if (IsWord("WITH") && IsSymbol("(", 1))
            {
                _index++;
                SkipParentheses();
            }
            else if ((IsWord("USE") || IsWord("FORCE") || IsWord("IGNORE")) && (IsWord("INDEX", 1) || IsWord("KEY", 1)))
            {
                _index += 2;
                if (AcceptWord("FOR"))
                {
                    _index += IsWord("JOIN") ? 1 : 2;
                }

                SkipParentheses();
            }
            else
            {
                return;
            }
        }
    }

    private void SkipParentheses()
    {
        ExpectSymbol("(");
        for (var depth = 1; depth > 0;)
        {
            if (Peek().Kind == TokenKind.End)
            {
                throw Error("Expected ')'");
            }

            var token = Advance();
            if (token.Kind == TokenKind.Symbol)
            {
                depth += token.Text == "(" ? 1 : token.Text == ")" ? -1 : 0;
            }
        }
    }

    private SampleSpec? Sample()
    {
        var tableSample = AcceptWord("TABLESAMPLE");
        if (!tableSample && !(IsWord("SAMPLE") && IsSymbol("(", 1) && AcceptWord("SAMPLE")))
        {
            return null;
        }

        if (tableSample && !AcceptWord("BERNOULLI"))
        {
            AcceptWord("SYSTEM");
        }

        ExpectSymbol("(");
        var amount = Expression();
        var rows = AcceptWord("ROWS");
        if (!rows)
        {
            AcceptWord("PERCENT");
        }

        ExpectSymbol(")");
        Expr? seed = null;
        if (AcceptWord("REPEATABLE") || AcceptWord("SEED"))
        {
            ExpectSymbol("(");
            seed = Expression();
            ExpectSymbol(")");
        }

        return new SampleSpec(amount, rows, seed);
    }

    private FromSource PivotClauses(FromSource source)
    {
        while ((IsWord("PIVOT") && IsSymbol("(", 1)) || (IsWord("UNPIVOT") && (IsSymbol("(", 1) || IsWord("INCLUDE", 1))))
        {
            var unpivot = Advance().Text.Equals("UNPIVOT", StringComparison.OrdinalIgnoreCase);
            var includeNulls = false;
            if (AcceptWord("INCLUDE"))
            {
                ExpectWord("NULLS");
                includeNulls = true;
            }

            ExpectSymbol("(");
            PivotSpec? pivot = null;
            UnpivotSpec? unpivoted = null;
            if (unpivot)
            {
                var value = Identifier();
                ExpectWord("FOR");
                var name = Identifier();
                ExpectWord("IN");
                var columns = IdentifierList();
                unpivoted = new UnpivotSpec(source, value, name, columns, includeNulls);
            }
            else
            {
                if (Primary() is not Call aggregate)
                {
                    throw Error("PIVOT needs an aggregate function");
                }

                ExpectWord("FOR");
                var column = Identifier();
                ExpectWord("IN");
                ExpectSymbol("(");
                var values = new List<(Expr, string)>();
                do
                {
                    var value = Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier
                        ? new Literal(Identifier())
                        : Primary();
                    var label = value is Literal { Value: { } v } ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)! : "value";
                    if (AcceptWord("AS"))
                    {
                        label = Identifier();
                    }

                    values.Add((value, label));
                }
                while (AcceptSymbol(","));
                ExpectSymbol(")");
                pivot = new PivotSpec(source, aggregate, column, values);
            }

            ExpectSymbol(")");
            var alias = source.Alias;
            if (AcceptWord("AS") || Peek().Kind == TokenKind.QuotedIdentifier || Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text) && !StartsNextBatchStatement())
            {
                alias = Identifier();
            }

            source = new FromSource(null, null, alias, Pivot: pivot, Unpivot: unpivoted);
        }

        return source;
    }

    private Func<QueryStmt, QueryStmt>? ForClauseJson()
    {
        if (!(IsWord("FOR") && IsWord("JSON", 1)))
        {
            return null;
        }

        _index += 2;
        if (!AcceptWord("PATH"))
        {
            ExpectWord("AUTO");
        }

        string? root = null;
        var includeNulls = false;
        var withoutWrapper = false;
        while (AcceptSymbol(","))
        {
            if (AcceptWord("ROOT"))
            {
                root = "root";
                if (AcceptSymbol("("))
                {
                    root = (string)Advance().Value!;
                    ExpectSymbol(")");
                }
            }
            else if (AcceptWord("INCLUDE_NULL_VALUES"))
            {
                includeNulls = true;
            }
            else
            {
                ExpectWord("WITHOUT_ARRAY_WRAPPER");
                withoutWrapper = true;
            }
        }

        return query => new ForJsonStmt(query, root, includeNulls, withoutWrapper);
    }

    // ---- expressions ----

    private static bool IsKeyValueFunction(string name) =>
        name.Equals("JSON_OBJECT", StringComparison.OrdinalIgnoreCase) || name.Equals("JSON_OBJECTAGG", StringComparison.OrdinalIgnoreCase);

    /// <summary>The arguments of JSON_OBJECT and JSON_OBJECTAGG: k, v; k : v; or [KEY] k VALUE v.</summary>
    private List<Expr> KeyValueArguments()
    {
        var args = new List<Expr>();
        do
        {
            AcceptWord("KEY");
            args.Add(Expression());
            if (AcceptSymbol(":") || AcceptWord("VALUE") || AcceptSymbol(","))
            {
                args.Add(Expression());
            }
        }
        while (AcceptSymbol(","));

        while (IsWord("NULL") || IsWord("ABSENT"))
        {
            _index++;
            ExpectWord("ON");
            ExpectWord("NULL");
        }

        return args;
    }

    private List<OrderItem> InnerOrder()
    {
        _index += 2;
        return OrderItems();
    }

    /// <summary>SQL Server's CONVERT(type, value [, style]) and MySQL's CONVERT(value, type) or CONVERT(value USING charset).</summary>
    private Expr ConvertCall(string word)
    {
        var tried = word == "TRY_CONVERT";
        _index += 2;
        if (_compatibility is RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse
            or RelationalInMemoryCompatibility.Sybase)
        {
            var type = TypeName();
            ExpectSymbol(",");
            var value = Expression();
            var style = AcceptSymbol(",") ? Expression() : null;
            ExpectSymbol(")");
            return style is null ? new CastExpr(value, type, tried) : new Call("CONVERT_STYLE", [new Literal(type), value, style], false, false);
        }

        var operand = Expression();
        if (AcceptWord("USING"))
        {
            Identifier();
            ExpectSymbol(")");
            return operand;
        }

        ExpectSymbol(",");
        var target = TypeName();
        ExpectSymbol(")");
        return new CastExpr(operand, target, tried);
    }

    // ---- other statements ----

    private Statement? OtherStatement()
    {
        if (AcceptWord("EXPLAIN") || AcceptWord("DESCRIBE"))
        {
            AcceptWord("ANALYZE");
            AcceptWord("VERBOSE");
            if (AcceptWord("QUERY"))
            {
                ExpectWord("PLAN");
            }

            return new ExplainStmt(Statement());
        }

        if (AcceptWord("SUMMARIZE"))
        {
            return new SummarizeStmt(Identifier());
        }

        if (IsWord("SHOW") && IsWord("TABLES", 1))
        {
            _index += 2;
            return ParseStatement("SELECT table_name FROM information_schema.tables", _compatibility);
        }

        foreach (var word in new[] { "VACUUM", "ANALYZE", "REINDEX", "CHECKPOINT", "COMMENT", "SET", "USE", "LOCK", "UNLOCK", "DISCARD", "OPTIMIZE" })
        {
            if (AcceptWord(word))
            {
                // T-SQL needs no semicolon after SET NOCOUNT ON, so the next statement ends it.
                while (Peek().Kind != TokenKind.End && !IsSymbol(";") && !(word == "SET" && !IsWord("SET", -1) && StartsNextBatchStatement()))
                {
                    _index++;
                }

                return new NoOpStmt(word);
            }
        }

        return null;
    }
}
