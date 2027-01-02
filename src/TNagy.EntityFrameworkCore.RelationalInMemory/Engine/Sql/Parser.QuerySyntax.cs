namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// Dialect query syntax: array slices, record functions, FOR XML, OPTION hints, MySQL select modifiers and user variables,
/// Oracle's (+) joins and flashback clause, and SQLite's INDEXED BY.
/// </summary>
internal sealed partial class Parser
{
    private bool IsMySqlDialect => _compatibility is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb
        or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris;

    private bool IsSqlServerDialect => Dialect.IsSqlServerFamily(_compatibility);

    private bool IsOracleDialect => _compatibility == RelationalInMemoryCompatibility.Oracle;

    /// <summary>True at a clause of the dialect that must not be taken as an implicit alias.</summary>
    private bool IsDialectClause() =>
        (IsSqlServerDialect && IsWord("OPTION") && IsSymbol("(", 1))
        || (IsMySqlDialect && IsWord("STRAIGHT_JOIN"))
        || (IsSqliteSyntax && ((IsWord("INDEXED") && IsWord("BY", 1)) || (IsWord("NOT") && IsWord("INDEXED", 1))))
        || (IsOracleDialect && IsWord("MODEL") && (IsWord("DIMENSION", 1) || IsWord("PARTITION", 1) || IsWord("RETURN", 1)))
        || (IsOracleDialect && IsWord("VERSIONS") && IsWord("BETWEEN", 1))
        || (IsWord("MATCH_RECOGNIZE") && IsSymbol("(", 1));

    // ---- array slices ----

    /// <summary>The rest of expr[...]: a subscript, a PostgreSQL slice, or a cell reference in MODEL rules.</summary>
    private Expr Bracket(Expr operand)
    {
        if (_modelDimensions is not null && operand is ColumnRef { Table: null } or Call)
        {
            return CellReference(operand);
        }

        var slicing = _compatibility is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.DuckDb;
        Expr? low = slicing && IsSliceColon() ? null : Expression();
        if (!(slicing && IsSliceColon()))
        {
            ExpectSymbol("]");
            return new SubscriptExpr(operand, low!);
        }

        // In arr[1:n] the lexer reads ":n" as a parameter, so it is split back into the colon and the name.
        var colon = Peek();
        if (colon.Kind == TokenKind.Parameter)
        {
            _tokens[_index] = new Token(TokenKind.Word, colon.Text, null, colon.Start + 1, colon.End);
            _tokens.Insert(_index, new Token(TokenKind.Symbol, ":", null, colon.Start, colon.Start + 1));
        }

        ExpectSymbol(":");
        var high = IsSymbol("]") ? null : Expression();
        ExpectSymbol("]");
        return new Call("#SLICE", [operand, Flag(low is not null), low ?? new Literal(null), Flag(high is not null), high ?? new Literal(null)], false, false);

        static Expr Flag(bool value) => new Literal(value ? 1L : 0L);
    }

    private bool IsSliceColon() => IsSymbol(":") || (Peek().Kind == TokenKind.Parameter && _sql[Peek().Start] == ':');

    // ---- record functions ----

    private bool IsDialectTableFunction(string name) => name.ToUpperInvariant() switch
    {
        "JSON_EACH" => _compatibility is RelationalInMemoryCompatibility.Sqlite or RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb,
        "JSON_TREE" => IsSqliteSyntax,
        "PRAGMA_TABLE_INFO" or "PRAGMA_INDEX_LIST" or "PRAGMA_FOREIGN_KEY_LIST" => IsSqliteSyntax,
        "JSONB_EACH" or "JSON_EACH_TEXT" or "JSONB_EACH_TEXT" or "JSON_OBJECT_KEYS" or "JSONB_OBJECT_KEYS"
            or "JSON_TO_RECORD" or "JSONB_TO_RECORD" or "JSON_TO_RECORDSET" or "JSONB_TO_RECORDSET"
            or "JSON_POPULATE_RECORD" or "JSONB_POPULATE_RECORD" or "JSON_POPULATE_RECORDSET" or "JSONB_POPULATE_RECORDSET"
            => _compatibility is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb,
        _ => false,
    };

    /// <summary>The column definition list of json_to_record and its relatives: [alias] (name type, ...).</summary>
    private List<(string Name, string Type)> ColumnDefinitions()
    {
        ExpectSymbol("(");
        var columns = new List<(string, string)>();
        do
        {
            columns.Add((Identifier(), TypeName()));
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        return columns;
    }

    // ---- FOR XML ----

    private Func<QueryStmt, QueryStmt>? ForClauseXml()
    {
        if (!(IsWord("FOR") && IsWord("XML", 1)))
        {
            return null;
        }

        if (!IsSqlServerDialect)
        {
            throw NotSupported("FOR XML is SQL Server syntax.");
        }

        _index += 2;
        var mode = Advance().Text.ToUpperInvariant();
        if (mode is not ("RAW" or "AUTO" or "PATH"))
        {
            throw NotSupported($"FOR XML {mode} is not supported; use RAW, AUTO or PATH.");
        }

        string? element = null;
        if (mode != "AUTO" && AcceptSymbol("("))
        {
            element = Advance().Value as string ?? throw Error("The row element name must be a string");
            ExpectSymbol(")");
        }

        string? root = null;
        bool elements = false, xsiNil = false, type = false;
        while (AcceptSymbol(","))
        {
            var directive = Advance().Text.ToUpperInvariant();
            switch (directive)
            {
                case "ROOT":
                    root = "root";
                    if (AcceptSymbol("("))
                    {
                        root = Advance().Value as string ?? throw Error("The root element name must be a string");
                        ExpectSymbol(")");
                    }

                    break;
                case "ELEMENTS":
                    elements = true;
                    if (!(xsiNil = AcceptWord("XSINIL")))
                    {
                        AcceptWord("ABSENT");
                    }

                    break;
                case "TYPE":
                    type = true;
                    break;
                case "BINARY":
                    ExpectWord("BASE64");
                    break;
                default:
                    throw NotSupported($"The FOR XML directive {directive} is not supported.");
            }
        }

        return query => new ForXmlStmt(query, mode, element, root, elements, xsiNil, type);
    }

    // ---- OPTION (query hints) ----

    private static readonly HashSet<string> QueryHints = new(StringComparer.OrdinalIgnoreCase)
    {
        "RECOMPILE", "MAXDOP", "MAXRECURSION", "FORCE", "HASH", "MERGE", "LOOP", "CONCAT", "ORDER", "FAST", "KEEP", "KEEPFIXED",
        "ROBUST", "EXPAND", "OPTIMIZE", "USE", "QUERYTRACEON", "MIN_GRANT_PERCENT", "MAX_GRANT_PERCENT", "NO_PERFORMANCE_SPOOL",
        "IGNORE_NONCLUSTERED_COLUMNSTORE_INDEX", "PARAMETERIZATION", "LABEL", "TABLE", "DISABLE",
    };

    /// <summary>Reads OPTION (...) when it follows. Returns the MAXRECURSION value, 0 when there is none, or null without the clause.</summary>
    private int? OptionClause()
    {
        if (!(IsSqlServerDialect && IsWord("OPTION") && IsSymbol("(", 1)))
        {
            return null;
        }

        _index += 2;
        var recursion = 0;
        do
        {
            var hint = Peek().Text;
            if (!QueryHints.Contains(hint))
            {
                throw Error($"Unknown query hint '{hint}'");
            }

            _index++;
            if (hint.Equals("MAXRECURSION", StringComparison.OrdinalIgnoreCase))
            {
                recursion = Advance().Value is long n and >= 0 and <= 32767 ? (int)n : throw Error("MAXRECURSION takes a number from 0 to 32767");
            }

            for (var depth = 0; depth > 0 || !(IsSymbol(",") || IsSymbol(")"));)
            {
                if (Peek().Kind == TokenKind.End)
                {
                    throw Error("Expected ')'");
                }

                var token = Advance();
                depth += token.Kind != TokenKind.Symbol ? 0 : token.Text == "(" ? 1 : token.Text == ")" ? -1 : 0;
            }
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        return recursion;
    }

    private QueryStmt Query()
    {
        var query = QueryExpression();
        return OptionClause() is > 0 and { } recursion ? new OptionQueryStmt(query, recursion) : query;
    }

    /// <summary>OPTION after UPDATE, DELETE or MERGE; a MAXRECURSION read by an INSERT's query is lifted over its WITH clause.</summary>
    private Statement StatementOptions(Statement statement)
    {
        if (statement is WithWriteStmt { Body: InsertStmt { Query: OptionQueryStmt inner } })
        {
            return new OptionStmt(statement, inner.MaxRecursion);
        }

        return statement is not QueryStmt && OptionClause() is > 0 and { } recursion ? new OptionStmt(statement, recursion) : statement;
    }

    // ---- MySQL ----

    /// <summary>The words MySQL allows between SELECT and the select list. True when SQL_CALC_FOUND_ROWS is among them.</summary>
    private bool SelectModifiers()
    {
        var calc = false;
        while (IsMySqlDialect && Peek().Kind == TokenKind.Word && !IsSymbol(",", 1) && !IsSymbol(".", 1) && !IsWord("FROM", 1) && Peek(1).Kind != TokenKind.End)
        {
            var word = Peek().Text.ToUpperInvariant();
            if (word == "SQL_CALC_FOUND_ROWS")
            {
                calc = true;
            }
            else if (word is not ("STRAIGHT_JOIN" or "HIGH_PRIORITY" or "SQL_SMALL_RESULT" or "SQL_BIG_RESULT" or "SQL_BUFFER_RESULT" or "SQL_NO_CACHE" or "SQL_CACHE"))
            {
                break;
            }

            _index++;
        }

        return calc;
    }

    /// <summary>SET @a = expression [, @b := expression] in the MySQL family.</summary>
    private Statement SetUserVariables()
    {
        _index++;
        var assignments = new List<(string, Expr)>();
        do
        {
            if (Peek().Kind != TokenKind.Parameter)
            {
                throw NotSupported("SET cannot mix user variables with system settings.");
            }

            var name = Advance().Text;
            AcceptSymbol(":");
            ExpectSymbol("=");
            assignments.Add((name, Expression()));
        }
        while (AcceptSymbol(","));
        return new SetUserVariablesStmt(assignments);
    }

    /// <summary>MySQL's @name := expression, or null when the parameter at the cursor is not assigned.</summary>
    private Expr? Assignment()
    {
        if (!(IsMySqlDialect && _sql[Peek().Start] == '@' && IsSymbol(":", 1) && IsSymbol("=", 2)))
        {
            return null;
        }

        var name = Advance().Text;
        _index += 2;
        return new Call("#ASSIGN", [new Literal(name), Expression()], false, false);
    }

    // ---- SQLite ----

    /// <summary>INDEXED BY name, or NOT INDEXED. Returns the index named, which must exist.</summary>
    private string? IndexedBy()
    {
        if (!IsSqliteSyntax)
        {
            return null;
        }

        if (IsWord("INDEXED") && IsWord("BY", 1))
        {
            _index += 2;
            return Identifier();
        }

        if (IsWord("NOT") && IsWord("INDEXED", 1))
        {
            _index += 2;
        }

        return null;
    }

    // ---- Oracle ----

    private const string OuterMarker = "#outer.";

    /// <summary>Reads column(+) or table.column(+), which marks the optional side of an Oracle outer join.</summary>
    private Expr? OracleOuterColumn()
    {
        if (!IsOracleDialect || Peek().Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier))
        {
            return null;
        }

        var at = IsSymbol(".", 1) ? 3 : 1;
        if (!(IsSymbol("(", at) && IsSymbol("+", at + 1) && IsSymbol(")", at + 2)))
        {
            return null;
        }

        var first = Identifier();
        var reference = AcceptSymbol(".") ? new ColumnRef(first, OuterMarker + Identifier()) : new ColumnRef(null, OuterMarker + first);
        _index += 3;
        return reference;
    }

    /// <summary>Turns the (+) predicates of a comma-joined query into left joins.</summary>
    private SelectStmt OracleOuterJoins(SelectStmt stmt)
    {
        if (!IsOracleDialect || stmt.Where is null)
        {
            return stmt;
        }

        static List<ColumnRef> References(Expr expr)
        {
            var found = new List<ColumnRef>();
            Expressions.Rewrite(expr, c =>
            {
                found.Add(c);
                return c;
            });
            return found;
        }

        static IEnumerable<Expr> Conjuncts(Expr expr) =>
            expr is BinaryOp { Op: "AND" } and ? Conjuncts(and.Left).Concat(Conjuncts(and.Right)) : [expr];

        static bool Marked(ColumnRef c) => c.Column.StartsWith(OuterMarker, StringComparison.Ordinal);

        var conjuncts = Conjuncts(stmt.Where).ToList();
        if (!conjuncts.Any(c => References(c).Any(Marked)))
        {
            return stmt;
        }

        if (stmt.From is null || stmt.Joins.Any(j => j.Kind != "CROSS" || j.On is not null || j.Source.Lateral))
        {
            throw NotSupported("The (+) operator cannot be combined with ANSI joins.");
        }

        var sources = new List<FromSource> { stmt.From };
        sources.AddRange(stmt.Joins.Select(j => j.Source));
        var conditions = new Dictionary<string, List<Expr>>(StringComparer.OrdinalIgnoreCase);
        Expr? where = null;
        foreach (var conjunct in conjuncts)
        {
            var marked = References(conjunct).Where(Marked).ToList();
            if (marked.Count == 0)
            {
                where = where is null ? conjunct : new BinaryOp("AND", where, conjunct);
                continue;
            }

            if (conjunct is BinaryOp { Op: "OR" or "XOR" })
            {
                throw Error("The (+) operator is not allowed in an operand of OR");
            }

            if (marked.Any(c => c.Table is null))
            {
                throw NotSupported("Qualify the column marked with (+) by its table.");
            }

            var tables = marked.Select(c => c.Table!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (tables.Count != 1 || !sources.Any(s => s.Alias.Equals(tables[0], StringComparison.OrdinalIgnoreCase)))
            {
                throw Error("A predicate may reference only one outer-joined table with (+)");
            }

            if (!conditions.TryGetValue(tables[0], out var list))
            {
                conditions[tables[0]] = list = [];
            }

            list.Add(Expressions.Rewrite(conjunct, c => Marked(c) ? c with { Column = c.Column[OuterMarker.Length..] } : c));
        }

        var placed = sources.Where(s => !conditions.ContainsKey(s.Alias)).ToList();
        if (placed.Count == 0)
        {
            throw Error("Tables cannot be outer-joined to each other");
        }

        var joins = placed.Skip(1).Select(s => new JoinClause("CROSS", s, null)).ToList();
        var first = placed[0];
        var waiting = sources.Where(s => conditions.ContainsKey(s.Alias)).ToList();
        while (waiting.Count > 0)
        {
            var next = waiting.FirstOrDefault(w => !conditions[w.Alias].SelectMany(References).Any(r =>
                    r.Table is { } table && !table.Equals(w.Alias, StringComparison.OrdinalIgnoreCase)
                    && waiting.Any(o => o.Alias.Equals(table, StringComparison.OrdinalIgnoreCase))))
                ?? throw Error("Tables cannot be outer-joined to each other");
            waiting.Remove(next);
            joins.Add(new JoinClause("LEFT", next, conditions[next.Alias].Aggregate((l, r) => new BinaryOp("AND", l, r))));
        }

        // SELECT * keeps the order of the FROM clause.
        var items = stmt.Items.SelectMany(item => item is { Star: true, StarTable: null }
            ? sources.Select(s => new SelectItem(null, null, Star: true, StarTable: s.Alias) { Except = item.Except })
            : [item]).ToList();
        return stmt with { From = first, Joins = joins, Where = where, Items = items };
    }

    /// <summary>Oracle's AS OF TIMESTAMP expression after a table name. It reads row history, which only versioned tables keep.</summary>
    private TemporalSpec? Flashback()
    {
        if (!IsOracleDialect)
        {
            return null;
        }

        if (IsWord("VERSIONS") && IsWord("BETWEEN", 1))
        {
            throw NotSupported("Flashback version queries (VERSIONS BETWEEN) are not supported.");
        }

        if (!(IsWord("AS") && IsWord("OF", 1)))
        {
            return null;
        }

        _index += 2;
        if (AcceptWord("SCN"))
        {
            throw NotSupported("AS OF SCN is not supported: system change numbers are not kept.");
        }

        ExpectWord("TIMESTAMP");
        return new TemporalSpec("AS OF", Additive(), null);
    }
}
