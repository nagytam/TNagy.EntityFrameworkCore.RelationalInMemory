namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Recursive-descent parser for the SQL dialect the engine executes.</summary>
internal sealed partial class Parser
{
    // Words that end an expression or a select item, so they are never taken as an implicit alias.
    private static readonly HashSet<string> ClauseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "OFFSET", "JOIN", "INNER", "LEFT", "RIGHT",
        "CROSS", "OUTER", "FULL", "NATURAL", "USING", "ON", "UNION", "INTERSECT", "EXCEPT", "RETURNING", "AND", "OR",
        "NOT", "THEN", "WHEN", "ELSE", "END", "SET", "VALUES", "AS", "ESCAPE", "IS", "IN", "LIKE", "BETWEEN", "ASC",
        "DESC", "COLLATE", "FETCH", "ROWS", "NULLS", "CONFLICT", "DO", "FOR", "INTO", "QUALIFY", "MINUS", "CONNECT", "SEPARATOR",
    };

    private readonly List<Token> _tokens;
    private readonly string _sql;
    private readonly RelationalInMemoryCompatibility _compatibility;

    // The TOP clause of each SELECT that has one, keyed by the SELECT itself. Query() applies it after the ORDER BY.
    private readonly Dictionary<SelectStmt, (Expr Count, bool WithTies)> _tops = new(ReferenceEqualityComparer.Instance);
    private int _index;
    // True while the SET list of ON DUPLICATE KEY UPDATE is read, where VALUES(column) means the proposed row.
    private bool _duplicateKeyUpdate;

    private bool IsSqliteSyntax => _compatibility == RelationalInMemoryCompatibility.Sqlite;

    /// <summary>The column types a SQLite STRICT table may declare.</summary>
    private static readonly HashSet<string> StrictColumnTypes = new(["INT", "INTEGER", "REAL", "TEXT", "BLOB", "ANY"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Looks up a type made by CREATE TYPE or CREATE DOMAIN; null when the parser has no catalog.</summary>
    private Func<string, UserTypeDef?>? _userTypes;

    // The table named by SELECT ... INTO, if the statement has one.
    private string? _selectInto;

    private Parser(string sql, RelationalInMemoryCompatibility compatibility)
    {
        _sql = sql;
        _compatibility = compatibility;
        _tokens = MergeSchemaNames(new Lexer(sql, compatibility).Tokenize());
    }

    /// <summary>Parses one statement written in the dialect. A trailing semicolon is allowed.</summary>
    public static Statement ParseStatement(
        string sql,
        RelationalInMemoryCompatibility compatibility,
        Func<string, UserTypeDef?>? userTypes = null,
        IEnumerable<string>? variables = null,
        IEnumerable<string>? records = null,
        Func<string, object?>? find = null,
        string? package = null)
    {
        var parser = new Parser(sql, compatibility) { _userTypes = userTypes, _find = find };
        if (package is not null)
        {
            parser.UsePackage(package);
        }

        parser.DeclareVariables(variables ?? []);
        parser._records.UnionWith(records ?? []);
        var statement = parser.StatementOptions(parser.Statement());
        parser.AcceptSymbol(";");
        parser.ExpectEnd();
        return parser.Finish(statement);
    }

    /// <summary>Applies what the parser noted while it read the statement: windows, INTO targets and temporary names.</summary>
    private Statement Finish(Statement statement)
    {
        var parser = this;
        parser.ResolveNamedWindows(0, final: true);
        if (statement is QueryStmt selected && parser._intoVariables is { } targets)
        {
            return new SelectIntoStmt(targets, selected) { Strict = parser._intoStrict };
        }

        if (statement is QueryStmt query && parser._selectInto is { } into)
        {
            statement = new CreateTableAsStmt(into, query, false);
        }

        if (parser._outputInto is { } output)
        {
            statement = new OutputIntoStmt(statement, output.Table, output.Columns);
        }

        // SQL Server: a table named #name is temporary.
        return statement switch
        {
            CreateTableStmt { Definition.Name: ['#', ..] name } create => new CreateTempStmt(create, name, "PRESERVE", false),
            CreateTableAsStmt { Name: ['#', ..] name } create => new CreateTempStmt(create, name, "PRESERVE", false),
            _ => statement,
        };
    }

    /// <summary>Parses a standalone expression, such as a check constraint or an index filter.</summary>
    public static Expr ParseExpression(string sql, RelationalInMemoryCompatibility compatibility)
    {
        var parser = new Parser(sql, compatibility);
        var expr = parser.Expression();
        parser.ExpectEnd();
        return expr;
    }

    private Token Peek(int offset = 0) => _tokens[Math.Min(_index + offset, _tokens.Count - 1)];

    private Token Advance() => _tokens[_index < _tokens.Count - 1 ? _index++ : _index];

    private bool IsWord(string word, int offset = 0)
    {
        var token = Peek(offset);
        return token.Kind == TokenKind.Word && string.Equals(token.Text, word, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsSymbol(string symbol, int offset = 0)
    {
        var token = Peek(offset);
        return token.Kind == TokenKind.Symbol && token.Text == symbol;
    }

    private bool AcceptWord(string word)
    {
        if (IsWord(word))
        {
            _index++;
            return true;
        }

        return false;
    }

    private void ExpectWord(string word)
    {
        if (!AcceptWord(word))
        {
            throw Error($"Expected {word}");
        }
    }

    private bool AcceptSymbol(string symbol)
    {
        if (IsSymbol(symbol))
        {
            _index++;
            return true;
        }

        return false;
    }

    private void ExpectSymbol(string symbol)
    {
        if (!AcceptSymbol(symbol))
        {
            throw Error($"Expected '{symbol}'");
        }
    }

    private void ExpectEnd()
    {
        if (Peek().Kind != TokenKind.End)
        {
            throw Error($"Unexpected '{Peek().Text}'");
        }
    }

    private string Identifier()
    {
        var token = Peek();
        if (token.Kind == TokenKind.Parameter && _tableVariables.Contains("@" + token.Text))
        {
            _index++;
            return "@" + token.Text;
        }

        if (token.Kind == TokenKind.QuotedIdentifier || (token.Kind == TokenKind.Word && !ClauseWords.Contains(token.Text)))
        {
            _index++;
            return token.Text;
        }

        throw Error($"Expected an identifier but found '{token.Text}'");
    }

    private RelationalInMemoryException Error(string message)
    {
        var token = Peek();
        return new RelationalInMemoryException(
            RelationalInMemoryErrorCode.SyntaxError,
            $"{message} (at position {token.Start}).");
    }

    // ---- statements ----

    private Statement Statement()
    {
        if (SchemaObjectStatement() is { } schemaObject)
        {
            return schemaObject;
        }

        if (CommandStatement() is { } command)
        {
            return command;
        }

        if (Procedural() is { } procedural)
        {
            return procedural;
        }

        if (IsWord("WITH"))
        {
            // A WITH clause before a write belongs to the write; otherwise it starts a query.
            var start = _index;
            var (ctes, recursive) = CteList();
            if (IsWriteStart())
            {
                return new WithWriteStmt(ctes, recursive, Statement());
            }

            _index = start;
        }

        if (StartsQuery() || IsSymbol("(") || StartsTableConstructor())
        {
            return Query();
        }

        if (IsWord("MERGE"))
        {
            return Merge();
        }

        if (IsWord("INSERT") && IsWord("ALL", 1))
        {
            return InsertAll();
        }

        if (IsWord("INSERT") || IsWord("REPLACE"))
        {
            return Insert();
        }

        if (IsWord("UPDATE"))
        {
            return Update();
        }

        if (IsWord("DELETE"))
        {
            return Delete();
        }

        if (Limits() is { } limit)
        {
            return limit;
        }

        if (Security() is { } security)
        {
            return security;
        }

        if (BulkLoad() is { } bulk)
        {
            return bulk;
        }

        if (IsWord("CREATE"))
        {
            return Create();
        }

        if (AcceptWord("REFRESH"))
        {
            ExpectWord("MATERIALIZED");
            ExpectWord("VIEW");
            AcceptWord("CONCURRENTLY");
            return new RefreshMaterializedViewStmt(Identifier());
        }

        if (IsWord("DROP") && SchemaDrop() is { } dropped)
        {
            return dropped;
        }

        if (IsWord("DROP"))
        {
            return Drop();
        }

        if (IsWord("ALTER"))
        {
            return Alter();
        }

        if (IsWord("TRUNCATE"))
        {
            return Truncate();
        }

        if (AcceptWord("COPY"))
        {
            return Copy();
        }

        if (DynamicSql() is { } dynamic)
        {
            return dynamic;
        }

        if (IsWord("EXEC") || IsWord("EXECUTE") || IsWord("CALL"))
        {
            return Exec();
        }

        if (IsWord("PRAGMA"))
        {
            return Pragma();
        }

        if (IsWord("ALTER") && IsWord("TABLE", 1) && IsWord("ENABLE", 3) && IsWord("APPEND_ONLY", 4))
        {
            var from = Peek().Start;
            _index += 2;
            var table = Identifier();
            _index += 2;
            return new AppendOnlyStmt(table, TextFrom(from));
        }

        if (IsWord("DO") && (Peek(1).Kind == TokenKind.String || IsWord("LANGUAGE", 1)))
        {
            _index++;
            if (AcceptWord("LANGUAGE"))
            {
                Identifier();
            }

            var block = Advance().Text;
            if (AcceptWord("LANGUAGE"))
            {
                Identifier();
            }

            return ParseStatement(block, _compatibility, _userTypes);
        }

        if (StartsBlock())
        {
            return Block();
        }

        if (AcceptWord("BEGIN"))
        {
            AcceptWord("DEFERRED");
            AcceptWord("IMMEDIATE");
            AcceptWord("EXCLUSIVE");
            _ = AcceptWord("TRANSACTION") || AcceptWord("TRAN");
            string? isolation = null;
            if (AcceptWord("ISOLATION"))
            {
                ExpectWord("LEVEL");
                isolation = Advance().Text.ToUpperInvariant();
                if (isolation == "READ")
                {
                    isolation = "READ UNCOMMITTED";
                    Advance();
                }
            }

            return new TransactionStmt("BEGIN", null, isolation);
        }

        if (AcceptWord("COMMIT") || AcceptWord("END"))
        {
            _ = AcceptWord("TRANSACTION") || AcceptWord("TRAN");
            return new TransactionStmt("COMMIT", null, null);
        }

        if (AcceptWord("ROLLBACK"))
        {
            _ = AcceptWord("TRANSACTION") || AcceptWord("TRAN");
            if (AcceptWord("TO"))
            {
                AcceptWord("SAVEPOINT");
                return new TransactionStmt("ROLLBACK TO", Identifier(), null);
            }

            return new TransactionStmt("ROLLBACK", null, null);
        }

        if (AcceptWord("SAVEPOINT"))
        {
            return new TransactionStmt("SAVEPOINT", Identifier(), null);
        }

        if (AcceptWord("RELEASE"))
        {
            AcceptWord("SAVEPOINT");
            return new TransactionStmt("RELEASE", Identifier(), null);
        }

        if (OtherStatement() is { } other)
        {
            return other;
        }

        throw Error($"Unsupported statement starting with '{Peek().Text}'");
    }

    /// <summary>True when a query starts at the given token: SELECT or WITH.</summary>
    private bool StartsQuery(int offset = 0) => IsWord("SELECT", offset) || IsWord("WITH", offset);

    /// <summary>
    /// A query: one or more SELECTs joined by UNION, INTERSECT or EXCEPT, then the ORDER BY, LIMIT and OFFSET that apply
    /// to the whole result. Set operations associate to the left.
    /// </summary>
    private QueryStmt QueryExpression()
    {
        var query = QueryTerm();
        while (IsWord("UNION") || IsWord("INTERSECT") || IsWord("EXCEPT") || IsWord("MINUS"))
        {
            var kind = Advance().Text.ToUpperInvariant();
            kind = kind == "MINUS" ? "EXCEPT" : kind;
            var all = AcceptWord("ALL");
            if (!all)
            {
                AcceptWord("DISTINCT");
            }

            var right = QueryTerm();
            query = new SetOpStmt(query, kind, all, right, [], null, null);
        }

        var (orderBy, limit, offset, withTies) = OrderAndLimit();
        if (query is SelectStmt single && _tops.TryGetValue(single, out var top))
        {
            if (limit is not null || offset is not null)
            {
                throw NotSupported("TOP cannot be combined with LIMIT or OFFSET in the same SELECT.");
            }

            limit = top.Count;
            withTies |= top.WithTies;
        }

        var forJson = ForClauseJson() ?? ForClauseXml();
        var locking = forJson is null ? LockingClause() : null;
        if (orderBy.Count == 0 && limit is null && offset is null && !withTies && locking is null)
        {
            return forJson is null ? query : forJson(query);
        }

        if (query is SetOpStmt && (withTies || locking is not null))
        {
            throw NotSupported("FETCH WITH TIES and FOR UPDATE are not supported after a set operation.");
        }

        QueryStmt ordered = query switch
        {
            SetOpStmt op => op with { OrderBy = orderBy, Limit = limit, Offset = offset },
            SelectStmt select => select with { OrderBy = orderBy, Limit = limit, Offset = offset, WithTies = withTies, Locking = locking },
            _ => throw Error("ORDER BY, LIMIT and OFFSET must follow a SELECT or a set operation."),
        };
        return forJson is null ? ordered : forJson(ordered);
    }

    /// <summary>One operand of a query: a parenthesised query, a WITH clause, or a single SELECT without its ORDER BY or LIMIT.</summary>
    private QueryStmt QueryTerm()
    {
        if (AcceptSymbol("("))
        {
            var inner = Query();
            ExpectSymbol(")");
            return inner;
        }

        if (IsWord("WITH"))
        {
            return With();
        }

        if (StartsTableConstructor())
        {
            return TableConstructor();
        }

        return SelectCore();
    }

    /// <summary>
    /// VALUES (a, b) or VALUES ROW(a, b) starts a table constructor. The bare form is refused by MySQL and MariaDB, which spell a
    /// row as ROW(...); every dialect accepts the ROW form. A bare list is a query in the other dialects.
    /// </summary>
    private bool StartsTableConstructor() =>
        IsWord("VALUES") && ((_compatibility == RelationalInMemoryCompatibility.Db2 && Peek(1).Kind is TokenKind.Number or TokenKind.String)
            || (IsSymbol("(", 1) && _compatibility is not (RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris))
            || (IsWord("ROW", 1) && IsSymbol("(", 2)));

    /// <summary>
    /// VALUES (a, b), (c, d) as a query: one SELECT without FROM for each row, joined by UNION ALL. The columns are named
    /// column1, column2, ... as SQLite names them.
    /// </summary>
    private QueryStmt TableConstructor()
    {
        ExpectWord("VALUES");
        QueryStmt? query = null;
        do
        {
            AcceptWord("ROW");
            // Db2 writes a one-column row without parentheses: VALUES 1, 2.
            var parenthesised = AcceptSymbol("(");
            var values = parenthesised ? ExpressionList() : [Expression()];
            if (parenthesised)
            {
                ExpectSymbol(")");
            }
            var items = values.Select((value, i) => new SelectItem(value, $"column{i + 1}", false, null)).ToList();
            var row = new SelectStmt(false, items, null, [], null, [], null, [], null, null);
            query = query is null ? row : new SetOpStmt(query, "UNION", true, row, [], null, null);
        }
        while (AcceptSymbol(","));

        return query!;
    }

    /// <summary>WITH [RECURSIVE] name [(columns)] AS (query), ...: the common table expressions and whether RECURSIVE was given.</summary>
    private (List<CteDef> Ctes, bool Recursive) CteList()
    {
        ExpectWord("WITH");
        var recursive = AcceptWord("RECURSIVE");
        var ctes = new List<CteDef>();
        do
        {
            var name = Identifier();
            List<string>? columns = null;
            if (AcceptSymbol("("))
            {
                columns = [Identifier()];
                while (AcceptSymbol(","))
                {
                    columns.Add(Identifier());
                }

                ExpectSymbol(")");
            }

            ExpectWord("AS");
            // SQLite and PostgreSQL's AS [NOT] MATERIALIZED choose how the query runs, not what it returns.
            if ((IsWord("NOT") && IsWord("MATERIALIZED", 1)) || IsWord("MATERIALIZED"))
            {
                AcceptWord("NOT");
                ExpectWord("MATERIALIZED");
            }

            ExpectSymbol("(");
            var query = IsWriteStart() ? new WriteQuery(Statement()) : Query();
            ExpectSymbol(")");
            ctes.Add(new CteDef(name, columns, query));
        }
        while (AcceptSymbol(","));

        return (ctes, recursive);
    }

    /// <summary>A WITH clause followed by the query that reads the common table expressions.</summary>
    private QueryStmt With()
    {
        var (ctes, recursive) = CteList();
        var body = Query();
        // The recursion limit of the body's OPTION clause bounds the common table expressions too.
        return body is OptionQueryStmt option
            ? new OptionQueryStmt(new WithStmt(ctes, recursive, option.Query), option.MaxRecursion)
            : new WithStmt(ctes, recursive, body);
    }

    private bool IsWriteStart() => IsWord("INSERT") || IsWord("UPDATE") || IsWord("DELETE") || IsWord("MERGE") || IsWord("REPLACE");

    /// <summary>
    /// The one-row source of a SELECT with no table: DUAL (Oracle) or SYSIBM.SYSDUMMY1 (Db2). It is read when the FROM clause is
    /// that source alone, and then the query has no FROM.
    /// </summary>
    private bool AcceptDualSource()
    {
        if (IsWord("DUAL") && !IsSymbol(".", 1) && !IsSymbol("(", 1) && (Peek(1).Kind == TokenKind.End || Peek(1).Kind == TokenKind.Symbol || ClauseWords.Contains(Peek(1).Text)))
        {
            _index++;
            return true;
        }

        if (IsWord("SYSIBM") && IsSymbol(".", 1) && IsWord("SYSDUMMY1", 2))
        {
            _index += 3;
            return true;
        }

        return false;
    }

    /// <summary>SELECT through HAVING. The ORDER BY, LIMIT and OFFSET of a query are read by <see cref="Query"/>.</summary>
    private SelectStmt SelectCore()
    {
        ExpectWord("SELECT");
        var calcFoundRows = SelectModifiers();
        var distinct = AcceptWord("DISTINCT") || (IsMySqlDialect && AcceptWord("DISTINCTROW"));
        IReadOnlyList<Expr>? distinctOn = null;
        if (distinct && AcceptWord("ON"))
        {
            ExpectSymbol("(");
            distinctOn = ExpressionList();
            ExpectSymbol(")");
            distinct = false;
        }

        if (!distinct && distinctOn is null)
        {
            AcceptWord("ALL");
        }

        calcFoundRows |= SelectModifiers();

        // SQL Server's TOP (n) or TOP n, with WITH TIES. It limits the rows after the ORDER BY, so Query() applies it.
        Expr? top = null;
        var topWithTies = false;
        var topPercent = false;
        if (IsWord("TOP") && (Peek(1).Kind == TokenKind.Number || Peek(1).Kind == TokenKind.Parameter || IsSymbol("(", 1)))
        {
            _index++;
            top = Expression();
            topPercent = AcceptWord("PERCENT");

            if (AcceptWord("WITH"))
            {
                ExpectWord("TIES");
                topWithTies = true;
            }
        }

        var windowStart = _pendingWindows.Count;
        var items = new List<SelectItem> { SelectItem() };
        while (AcceptSymbol(","))
        {
            items.Add(SelectItem());
        }

        // SELECT ... INTO new_table FROM ... creates the table from the query's rows.
        if (AcceptWord("INTO"))
        {
            _intoStrict |= _variables.Count > 0 && AcceptWord("STRICT");
            if (IsVariableAhead())
            {
                _intoVariables = VariableList();
            }
            else
            {
                _selectInto = Identifier();
            }
        }

        FromSource? from = null;
        var joins = new List<JoinClause>();
        if (AcceptWord("FROM") && !AcceptDualSource())
        {
            (from, joins) = FromAndJoins();
        }

        Expr? where = AcceptWord("WHERE") ? Expression() : null;

        var groupBy = new List<Expr>();
        IReadOnlyList<IReadOnlyList<Expr>>? groupingSets = null;
        var withRollup = false;
        if (AcceptWord("GROUP"))
        {
            ExpectWord("BY");
            if ((IsWord("ROLLUP") || IsWord("CUBE")) && IsSymbol("(", 1))
            {
                var kind = Advance().Text.ToUpperInvariant();
                ExpectSymbol("(");
                var items0 = ExpressionList();
                ExpectSymbol(")");
                groupingSets = kind == "ROLLUP" ? Rollup(items0) : Cube(items0);
            }
            else if (IsWord("GROUPING") && IsWord("SETS", 1))
            {
                _index += 2;
                ExpectSymbol("(");
                var sets = new List<IReadOnlyList<Expr>>();
                do
                {
                    if (AcceptSymbol("("))
                    {
                        sets.Add(AcceptSymbol(")") ? [] : CloseList(ExpressionList()));
                    }
                    else
                    {
                        sets.Add([Expression()]);
                    }
                }
                while (AcceptSymbol(","));
                ExpectSymbol(")");
                groupingSets = sets;
            }
            else
            {
                groupBy.Add(Expression());
                while (AcceptSymbol(","))
                {
                    groupBy.Add(Expression());
                }
            }

            if (groupingSets is null && (IsMySqlDialect || IsSqlServerDialect) && IsWord("WITH") && (IsWord("ROLLUP", 1) || IsWord("CUBE", 1)) && !IsSymbol("(", 2))
            {
                var cube = IsWord("CUBE", 1);
                if (cube && IsMySqlDialect)
                {
                    throw NotSupported("MySQL has no WITH CUBE.");
                }

                _index += 2;
                groupingSets = cube ? Cube(groupBy) : Rollup(groupBy);
                // MySQL returns each subtotal after the rows it totals.
                withRollup = IsMySqlDialect;
            }

            if (groupingSets is not null)
            {
                // GroupBy holds every expression of every set, so the query is an aggregate query and the columns are known.
                groupBy = groupingSets.SelectMany(set => set).Distinct().ToList();
            }
        }

        var hierarchy = HierarchyClause();
        Expr? having = AcceptWord("HAVING") ? Expression() : null;
        WindowClause(windowStart);
        var qualify = AcceptWord("QUALIFY") ? Expression() : null;

        var stmt = new SelectStmt(distinct, items, from, joins, where, groupBy, having, [], null, null, distinctOn, groupingSets, TopPercent: topPercent) { Hierarchy = hierarchy, CalcFoundRows = calcFoundRows, RollupOrder = withRollup };
        stmt = OracleOuterJoins(stmt);
        if (qualify is not null)
        {
            stmt = Qualified(stmt, qualify);
        }

        stmt = ModelClause(stmt);

        if (top is not null)
        {
            _tops[stmt] = (top, topWithTies);
        }

        return stmt;
    }

    private List<Expr> ExpressionList()
    {
        var list = new List<Expr> { Expression() };
        while (AcceptSymbol(","))
        {
            list.Add(Expression());
        }

        return list;
    }

    /// <summary>Consumes the closing parenthesis of a list already read, and returns the list.</summary>
    private List<Expr> CloseList(List<Expr> list)
    {
        ExpectSymbol(")");
        return list;
    }

    /// <summary>ROLLUP(a, b) is the sets (a, b), (a) and the empty set.</summary>
    private static List<IReadOnlyList<Expr>> Rollup(List<Expr> items)
    {
        var sets = new List<IReadOnlyList<Expr>>();
        for (var length = items.Count; length >= 0; length--)
        {
            sets.Add(items.Take(length).ToList());
        }

        return sets;
    }

    /// <summary>CUBE(a, b) is every subset of the expressions, from the full set down to the empty set.</summary>
    private static List<IReadOnlyList<Expr>> Cube(List<Expr> items)
    {
        var sets = new List<IReadOnlyList<Expr>>();
        for (var mask = (1 << items.Count) - 1; mask >= 0; mask--)
        {
            sets.Add(items.Where((_, i) => (mask & (1 << (items.Count - 1 - i))) != 0).ToList());
        }

        return sets;
    }

    /// <summary>ORDER BY, then LIMIT or the SQL-standard OFFSET and FETCH clauses.</summary>
    private (List<OrderItem> OrderBy, Expr? Limit, Expr? Offset, bool WithTies) OrderAndLimit()
    {
        var withTies = false;
        var orderBy = new List<OrderItem>();
        if (AcceptWord("ORDER"))
        {
            ExpectWord("BY");
            orderBy = OrderItems();
        }

        Expr? limit = null;
        Expr? offset = null;
        if (AcceptWord("LIMIT"))
        {
            limit = Expression();
            if (AcceptWord("OFFSET"))
            {
                offset = Expression();
            }
            else if (AcceptSymbol(","))
            {
                // LIMIT offset, count
                offset = limit;
                limit = Expression();
            }
        }
        else
        {
            // OFFSET n ROWS [FETCH FIRST|NEXT m ROWS ONLY]: SQL Server, Oracle and Db2.
            if (AcceptWord("OFFSET"))
            {
                offset = Expression();
                if (!AcceptWord("ROWS"))
                {
                    ExpectWord("ROW");
                }
            }

            if (AcceptWord("FETCH"))
            {
                if (!AcceptWord("FIRST"))
                {
                    ExpectWord("NEXT");
                }

                limit = Expression();
                if (!AcceptWord("ROWS"))
                {
                    ExpectWord("ROW");
                }

                if (AcceptWord("WITH"))
                {
                    ExpectWord("TIES");
                    withTies = true;
                }
                else
                {
                    ExpectWord("ONLY");
                }
            }
        }

        return (orderBy, limit, offset, withTies);
    }

    /// <summary>FOR UPDATE or FOR SHARE, with an optional OF list and NOWAIT or SKIP LOCKED. Returns the mode, or null when there is none.</summary>
    private string? LockingClause()
    {
        if (!AcceptWord("FOR"))
        {
            return null;
        }

        string mode;
        if (AcceptWord("UPDATE"))
        {
            mode = "UPDATE";
        }
        else if (AcceptWord("SHARE"))
        {
            mode = "SHARE";
        }
        else
        {
            throw Error("Expected UPDATE or SHARE after FOR");
        }

        if (AcceptWord("OF"))
        {
            IdentifierList();
        }

        if (AcceptWord("NOWAIT"))
        {
            return mode + " NOWAIT";
        }

        if (AcceptWord("SKIP"))
        {
            ExpectWord("LOCKED");
            return mode + " SKIP LOCKED";
        }

        return mode;
    }

    /// <summary>
    /// Reads the start of a join: a comma, or NATURAL, then the kind. Returns a null kind when no join follows.
    /// </summary>
    /// <summary>A FROM list: the first table, then the joins, commas and NATURAL joins that follow it.</summary>
    private (FromSource First, List<JoinClause> Joins) FromAndJoins()
    {
        var first = MatchRecognizeClause(PivotClauses(Source()));
        var joins = new List<JoinClause>();
        while (true)
        {
            var (kind, natural, apply) = JoinHead();
            if (kind is null)
            {
                break;
            }

            // CROSS APPLY and OUTER APPLY take a lateral subquery and no condition, as do JOIN LATERAL forms with ON.
            var source = MatchRecognizeClause(PivotClauses(Source(apply || AcceptWord("LATERAL"))));
            // A table function in a join may read the columns of the tables before it.
            if (source.Function is not null)
            {
                source = source with { Lateral = true };
            }

            Expr? on = null;
            IReadOnlyList<string>? usingColumns = null;
            // MySQL's STRAIGHT_JOIN is an inner join, or a cross join when it has no condition.
            if (kind == "STRAIGHT")
            {
                on = AcceptWord("ON") ? Expression() : null;
                kind = on is null ? "CROSS" : "INNER";
            }
            else if (!apply && kind != "CROSS" && !natural)
            {
                if (AcceptWord("USING"))
                {
                    usingColumns = IdentifierList();
                }
                else
                {
                    ExpectWord("ON");
                    on = Expression();
                }
            }

            joins.Add(new JoinClause(kind, source, on, usingColumns, natural));
        }

        return (first, joins);
    }

    /// <summary>The tables after FROM in UPDATE or USING in DELETE.</summary>
    private FromItems ParseFromItems()
    {
        var (first, joins) = FromAndJoins();
        return new FromItems(first, joins);
    }

    /// <summary>The start of a join: its kind, whether it is NATURAL, and whether it is an APPLY (CROSS APPLY or OUTER APPLY).</summary>
    private (string? Kind, bool Natural, bool Apply) JoinHead()
    {
        if (AcceptSymbol(","))
        {
            return ("CROSS", false, false);
        }

        if (IsMySqlDialect && AcceptWord("STRAIGHT_JOIN"))
        {
            return ("STRAIGHT", false, false);
        }

        var natural = AcceptWord("NATURAL");
        if (AcceptWord("JOIN"))
        {
            return ("INNER", natural, false);
        }

        if (AcceptWord("INNER"))
        {
            ExpectWord("JOIN");
            return ("INNER", natural, false);
        }

        if (!natural && AcceptWord("CROSS"))
        {
            if (AcceptWord("APPLY"))
            {
                return ("CROSS", false, true);
            }

            ExpectWord("JOIN");
            return ("CROSS", false, false);
        }

        if (!natural && AcceptWord("OUTER"))
        {
            ExpectWord("APPLY");
            return ("LEFT", false, true);
        }

        foreach (var kind in new[] { "LEFT", "RIGHT", "FULL" })
        {
            if (AcceptWord(kind))
            {
                AcceptWord("OUTER");
                ExpectWord("JOIN");
                return (kind, natural, false);
            }
        }

        if (natural)
        {
            throw Error("Expected JOIN after NATURAL.");
        }

        return (null, false, false);
    }

    private SelectItem SelectItem()
    {
        if (AcceptSymbol("*"))
        {
            IReadOnlyList<string>? except = null;
            if ((IsWord("EXCLUDE") || IsWord("EXCEPT")) && IsSymbol("(", 1) && !IsWord("SELECT", 2))
            {
                _index++;
                except = IdentifierList();
            }

            return new SelectItem(null, null, Star: true, StarTable: null) { Except = except };
        }

        if ((Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier) && IsSymbol(".", 1) && IsSymbol("*", 2))
        {
            var table = Identifier();
            _index += 2;
            return new SelectItem(null, null, Star: true, StarTable: table);
        }

        var startToken = _index;
        var expr = Expression();
        // The text of the expression as written: SQLite names an unaliased result column with it.
        var source = _sql[_tokens[startToken].Start.._tokens[_index - 1].End];
        string? alias = null;
        if (AcceptWord("AS"))
        {
            alias = Identifier();
        }
        else if (Peek().Kind == TokenKind.QuotedIdentifier || (Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text) && !StartsNextBatchStatement() && !IsDialectClause()))
        {
            alias = Identifier();
        }

        return new SelectItem(expr, alias, Star: false, StarTable: null, Source: source);
    }

    private FromSource Source(bool lateral = false)
    {
        if (DataChangeTable() is { } changed)
        {
            return changed;
        }

        if (IsWord("GRAPH_TABLE") && IsSymbol("(", 1))
        {
            return GraphTable();
        }

        if (IsWord("VECTOR_SEARCH") && IsSymbol("(", 1))
        {
            _index += 2;
            string? searchTable = null;
            string? column = null;
            Expr? similar = null;
            Expr? metric = null;
            Expr? topN = null;
            do
            {
                var argument = Identifier().ToUpperInvariant();
                ExpectSymbol("=");
                switch (argument)
                {
                    case "TABLE":
                        searchTable = Identifier();
                        // The alias of the table inside the call is not needed: the columns are read through the outer alias.
                        if (AcceptWord("AS"))
                        {
                            Identifier();
                        }

                        break;
                    case "COLUMN":
                        column = Identifier();
                        break;
                    case "SIMILAR_TO":
                        similar = Additive();
                        break;
                    case "METRIC":
                        metric = Additive();
                        break;
                    case "TOP_N":
                        topN = Additive();
                        break;
                    default:
                        throw Error($"Unknown VECTOR_SEARCH argument {argument}");
                }
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
            if (searchTable is null || column is null || similar is null || metric is null || topN is null)
            {
                throw Error("VECTOR_SEARCH needs TABLE, COLUMN, SIMILAR_TO, METRIC and TOP_N");
            }

            AcceptWord("AS");
            var searchAlias = Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text) ? Identifier() : "vector_search";
            return new FromSource(null, null, searchAlias, VectorSearch: new VectorSearchSpec(searchTable, column, similar, metric, topN));
        }

        if ((IsWord("JSON_TABLE") || IsWord("OPENJSON")) && IsSymbol("(", 1))
        {
            var isOpenJson = IsWord("OPENJSON");
            var spec = isOpenJson ? OpenJson() : JsonTable();
            AcceptWord("AS");
            var tableAlias = Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text) || Peek().Kind == TokenKind.QuotedIdentifier
                ? Identifier()
                : isOpenJson ? "openjson" : "json_table";
            return new FromSource(null, null, tableAlias, true, spec);
        }

        if (AcceptSymbol("("))
        {
            var subquery = Query();
            ExpectSymbol(")");
            var hasAs = AcceptWord("AS");
            var startsAlias = Peek().Kind == TokenKind.QuotedIdentifier || Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text);
            // SQLite accepts a derived table without an alias. Its columns are then reached without a table name only.
            if (!hasAs && !startsAlias && _compatibility is RelationalInMemoryCompatibility.Sqlite or RelationalInMemoryCompatibility.Oracle)
            {
                return new FromSource(null, subquery, string.Empty, lateral);
            }

            var derivedAlias = Identifier();
            return new FromSource(null, subquery, derivedAlias, lateral, ColumnAliases: AliasColumns());
        }

        if (TableFunction(lateral) is { } function)
        {
            return function;
        }

        if (lateral)
        {
            throw NotSupported("LATERAL and APPLY need a parenthesised subquery or a table function.");
        }

        var only = PostgresSyntax && IsWord("ONLY") && Peek(1).Kind is TokenKind.Word or TokenKind.QuotedIdentifier
            && !ClauseWords.Contains(Peek(1).Text);
        if (only)
        {
            _index++;
        }

        var table = Identifier();
        TemporalSpec? systemTime = null;
        if (IsWord("FOR") && IsWord("SYSTEM_TIME", 1))
        {
            _index += 2;
            systemTime = SystemTimeClause();
        }

        var flashback = Flashback();
        systemTime ??= flashback;
        string alias = DefaultAlias(table);
        if (AcceptWord("AS"))
        {
            alias = Identifier();
        }
        else if (!StartsSourceClause() && !StartsNextBatchStatement() && !IsDialectClause() && (Peek().Kind == TokenKind.QuotedIdentifier || (Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text))))
        {
            alias = Identifier();
        }

        var index = IndexedBy();
        TableHints();
        var sample = Sample();
        TableHints();
        return new FromSource(table, null, alias, SystemTime: systemTime, Sample: sample) { Only = only, Flashback = flashback is not null, IndexedBy = index };
    }

    /// <summary>
    /// The clause after FOR SYSTEM_TIME: ALL, AS OF t, FROM a TO b, BETWEEN a AND b, or CONTAINED IN (a, b). The bounds are
    /// additive expressions, so BETWEEN's AND is not read as a boolean operator.
    /// </summary>
    private TemporalSpec SystemTimeClause()
    {
        if (AcceptWord("ALL"))
        {
            return new TemporalSpec("ALL", null, null);
        }

        if (AcceptWord("AS"))
        {
            ExpectWord("OF");
            return new TemporalSpec("AS OF", Additive(), null);
        }

        if (AcceptWord("FROM"))
        {
            var from = Additive();
            ExpectWord("TO");
            return new TemporalSpec("FROM", from, Additive());
        }

        if (AcceptWord("BETWEEN"))
        {
            var from = Additive();
            ExpectWord("AND");
            return new TemporalSpec("BETWEEN", from, Additive());
        }

        if (AcceptWord("CONTAINED"))
        {
            ExpectWord("IN");
            ExpectSymbol("(");
            var from = Additive();
            ExpectSymbol(",");
            var to = Additive();
            ExpectSymbol(")");
            return new TemporalSpec("CONTAINED IN", from, to);
        }

        throw Error("Expected ALL, AS OF, FROM, BETWEEN or CONTAINED IN after FOR SYSTEM_TIME");
    }

    /// <summary>JSON_TABLE(document, 'path' COLUMNS (name type [PATH 'path'], ...)).</summary>
    private JsonTableSpec JsonTable()
    {
        ExpectWord("JSON_TABLE");
        ExpectSymbol("(");
        var document = Expression();
        ExpectSymbol(",");
        var path = Expression();
        ExpectWord("COLUMNS");
        ExpectSymbol("(");
        var columns = JsonColumnList();
        ExpectSymbol(")");
        ExpectSymbol(")");
        return new JsonTableSpec(document, path, columns);
    }

    /// <summary>OPENJSON(document [, path]) [WITH (name type ['path'] [AS JSON], ...)].</summary>
    private JsonTableSpec OpenJson()
    {
        ExpectWord("OPENJSON");
        ExpectSymbol("(");
        var document = Expression();
        Expr path = new Literal("$");
        if (AcceptSymbol(","))
        {
            path = Expression();
        }

        ExpectSymbol(")");
        if (!AcceptWord("WITH"))
        {
            return new JsonTableSpec(document, path, [], OpenJson: true);
        }

        ExpectSymbol("(");
        var columns = JsonColumnList();
        ExpectSymbol(")");
        return new JsonTableSpec(document, path, columns);
    }

    /// <summary>
    /// The columns of JSON_TABLE or OPENJSON: a name, a type and an optional path; FOR ORDINALITY; EXISTS PATH; ON EMPTY and
    /// ON ERROR; and NESTED PATH 'path' COLUMNS (...).
    /// </summary>
    private List<JsonTableColumn> JsonColumnList()
    {
        var columns = new List<JsonTableColumn>();
        do
        {
            if (IsWord("NESTED") && (Peek(1).Kind == TokenKind.String || IsWord("PATH", 1)))
            {
                _index++;
                AcceptWord("PATH");
                var nestedPath = JsonColumnPath();
                if (AcceptWord("AS"))
                {
                    Identifier();
                }

                ExpectWord("COLUMNS");
                ExpectSymbol("(");
                columns.Add(new JsonTableColumn(string.Empty, string.Empty, nestedPath) { Nested = JsonColumnList() });
                ExpectSymbol(")");
                continue;
            }

            var name = Identifier();
            if (IsWord("FOR") && IsWord("ORDINALITY", 1))
            {
                _index += 2;
                columns.Add(new JsonTableColumn(name, "int", null) { Ordinality = true });
                continue;
            }

            var type = TypeName();
            // TypeName reads the words of a type, so the column's own keywords are taken back from its end.
            var exists = type.EndsWith(" EXISTS", StringComparison.OrdinalIgnoreCase);
            type = exists ? type[..^7] : type;
            var formatted = type.IndexOf(" FORMAT JSON", StringComparison.OrdinalIgnoreCase);
            type = formatted > 0 ? type[..formatted] : type;
            var column = new JsonTableColumn(name, type, Peek().Kind == TokenKind.String || AcceptWord("PATH") ? JsonColumnPath() : null) { Exists = exists };
            while (IsWord("NULL") || IsWord("ERROR") || IsWord("DEFAULT"))
            {
                var word = Advance().Text.ToUpperInvariant();
                var action = word == "DEFAULT" ? new JsonOnClause("DEFAULT", Unary()) : new JsonOnClause(word, null);
                ExpectWord("ON");
                if (AcceptWord("EMPTY"))
                {
                    column = column with { OnEmpty = action };
                }
                else
                {
                    ExpectWord("ERROR");
                    column = column with { OnError = action };
                }
            }

            if (AcceptWord("AS"))
            {
                ExpectWord("JSON");
            }

            columns.Add(column);
        }
        while (AcceptSymbol(","));
        return columns;
    }

    private string JsonColumnPath() =>
        Advance() is { Kind: TokenKind.String } token ? token.Text : throw Error("A column path must be a string literal");

    private InsertStmt Insert()
    {
        // REPLACE INTO is the SQLite and MySQL spelling of INSERT OR REPLACE.
        var replace = AcceptWord("REPLACE");
        var ignore = false;
        string? conflictAction = null;
        if (!replace)
        {
            ExpectWord("INSERT");
            ignore = AcceptWord("IGNORE");
            if (AcceptWord("OR"))
            {
                if (AcceptWord("IGNORE"))
                {
                    ignore = true;
                }
                else if (AcceptWord("REPLACE"))
                {
                    replace = true;
                }
                else if (AcceptWord("ABORT"))
                {
                    // ABORT is the default: the statement stops at the first conflict and changes nothing.
                }
                else if (AcceptWord("FAIL"))
                {
                    conflictAction = "FAIL";
                }
                else if (AcceptWord("ROLLBACK"))
                {
                    conflictAction = "ROLLBACK";
                }
                else
                {
                    throw Error("Expected IGNORE, REPLACE, ABORT, FAIL or ROLLBACK after INSERT OR.");
                }
            }
        }

        ExpectWord("INTO");
        var table = Identifier();
        if (IsMySqlFamily && AcceptWord("SET"))
        {
            return InsertSet(table, ignore, replace);
        }

        var columns = new List<string>();
        if (AcceptSymbol("("))
        {
            columns.Add(Identifier());
            while (AcceptSymbol(","))
            {
                columns.Add(Identifier());
            }

            ExpectSymbol(")");
        }

        var output = Output();

        if (AcceptWord("DEFAULT"))
        {
            ExpectWord("VALUES");
            return new InsertStmt(table, columns, [[]], output ?? Returning(), ReplaceConflicts: replace) { ConflictAction = conflictAction };
        }

        if (StartsQuery() || IsSymbol("(") && StartsQuery(1))
        {
            var query = Query();
            var queryUpsert = Upsert();
            return new InsertStmt(table, columns, [], output ?? Returning(), query, queryUpsert, ignore, replace) { ConflictAction = conflictAction };
        }

        ExpectWord("VALUES");
        var rows = new List<IReadOnlyList<Expr>>();
        do
        {
            ExpectSymbol("(");
            var values = new List<Expr> { Expression() };
            while (AcceptSymbol(","))
            {
                values.Add(Expression());
            }

            ExpectSymbol(")");
            rows.Add(values);
        }
        while (AcceptSymbol(","));

        var upsert = Upsert();
        return new InsertStmt(table, columns, rows, output ?? Returning(), null, upsert, ignore, replace) { ConflictAction = conflictAction };
    }

    /// <summary>ON CONFLICT [(target)] DO NOTHING | DO UPDATE SET column = value, ... [WHERE condition]. Null when absent.</summary>
    private UpsertClause? Upsert()
    {
        if (IsWord("ON") && IsWord("DUPLICATE", 1))
        {
            // MySQL: no conflict target; any unique key counts, and VALUES(column) is the proposed value.
            ExpectWord("ON");
            ExpectWord("DUPLICATE");
            ExpectWord("KEY");
            ExpectWord("UPDATE");
            _duplicateKeyUpdate = true;
            try
            {
                return new UpsertClause(null, DoNothing: false, AssignmentList(), null);
            }
            finally
            {
                _duplicateKeyUpdate = false;
            }
        }

        if (!AcceptWord("ON"))
        {
            return null;
        }

        ExpectWord("CONFLICT");
        IReadOnlyList<string>? target = IsSymbol("(") ? IdentifierList() : null;
        var constraint = target is null ? ConflictConstraint() : null;

        ExpectWord("DO");
        if (AcceptWord("NOTHING"))
        {
            return new UpsertClause(target, DoNothing: true, Sets: [], Where: null) { Constraint = constraint };
        }

        ExpectWord("UPDATE");
        ExpectWord("SET");
        var sets = AssignmentList();
        var where = AcceptWord("WHERE") ? Expression() : null;
        return new UpsertClause(target, DoNothing: false, sets, where) { Constraint = constraint };
    }

    /// <summary>
    /// MERGE INTO target [AS alias] USING source ON condition, then one or more WHEN [NOT] MATCHED [AND condition] THEN
    /// UPDATE SET ... | DELETE | INSERT [(columns)] VALUES (...) clauses.
    /// </summary>
    private MergeStmt Merge()
    {
        ExpectWord("MERGE");
        ExpectWord("INTO");
        var target = Source();
        ExpectWord("USING");
        var source = Source();
        ExpectWord("ON");
        var on = Expression();

        var clauses = new List<MergeClause>();
        while (AcceptWord("WHEN"))
        {
            var matched = !AcceptWord("NOT");
            ExpectWord("MATCHED");
            var bySource = false;
            if (!matched && AcceptWord("BY"))
            {
                if (AcceptWord("SOURCE"))
                {
                    bySource = true;
                }
                else
                {
                    ExpectWord("TARGET");
                }
            }

            var condition = AcceptWord("AND") ? Expression() : null;
            ExpectWord("THEN");
            if (matched && AcceptWord("UPDATE"))
            {
                ExpectWord("SET");
                clauses.Add(new MergeClause(true, condition, "UPDATE", AssignmentList(), null, []));
            }
            else if (matched && AcceptWord("DELETE"))
            {
                clauses.Add(new MergeClause(true, condition, "DELETE", [], null, []));
            }
            else if (bySource && AcceptWord("UPDATE"))
            {
                ExpectWord("SET");
                clauses.Add(new MergeClause(false, condition, "UPDATE", AssignmentList(), null, [], true));
            }
            else if (bySource && AcceptWord("DELETE"))
            {
                clauses.Add(new MergeClause(false, condition, "DELETE", [], null, [], true));
            }
            else if (!matched && !bySource && AcceptWord("INSERT"))
            {
                IReadOnlyList<string>? columns = IsSymbol("(") ? IdentifierList() : null;
                ExpectWord("VALUES");
                ExpectSymbol("(");
                var values = new List<Expr> { Expression() };
                while (AcceptSymbol(","))
                {
                    values.Add(Expression());
                }

                ExpectSymbol(")");
                clauses.Add(new MergeClause(false, condition, "INSERT", [], columns, values));
            }
            else
            {
                throw Error("Expected UPDATE, DELETE or INSERT in a WHEN clause of MERGE");
            }
        }

        if (clauses.Count == 0)
        {
            throw Error("MERGE needs at least one WHEN clause");
        }

        return new MergeStmt(target, source, on, clauses, Output() ?? Returning());
    }

    private IReadOnlyList<SelectItem>? Returning()
    {
        if (!AcceptWord("RETURNING"))
        {
            return null;
        }

        var items = new List<SelectItem> { SelectItem() };
        while (AcceptSymbol(","))
        {
            items.Add(SelectItem());
        }

        return items;
    }

    private Statement Create()
    {
        var startToken = Peek().Start;
        ExpectWord("CREATE");
        var orReplace = false;
        if (IsWord("OR") && IsWord("REPLACE", 1))
        {
            _index += 2;
            orReplace = true;
        }

        if (AcceptWord("VIEW"))
        {
            return CreateView(startToken, orReplace);
        }

        if (SchemaCreate(startToken, orReplace) is { } schema)
        {
            return schema;
        }

        if (AcceptWord("PROCEDURE") || AcceptWord("PROC"))
        {
            return CreateProcedure(startToken, orReplace);
        }

        if (IsWord("XML") && IsWord("SCHEMA", 1) && IsWord("COLLECTION", 2))
        {
            _index += 3;
            var collection = Identifier();
            ExpectWord("AS");
            var xsd = Expression();
            return new CreateXmlSchemaStmt(collection, xsd, TextFrom(startToken));
        }

        if (IsWord("PROPERTY") && IsWord("GRAPH", 1))
        {
            _index += 2;
            return PropertyGraph(startToken);
        }

        if (AcceptWord("PACKAGE"))
        {
            return Package(orReplace);
        }

        if (AcceptWord("TRIGGER"))
        {
            return CreateTrigger(startToken, orReplace);
        }

        if (orReplace)
        {
            throw Error("OR REPLACE applies to VIEW, PROCEDURE and TRIGGER");
        }

        // Full-text, spatial and vector indexes speed a search up without changing its result.
        if ((IsWord("FULLTEXT") || IsWord("SPATIAL") || IsWord("VECTOR")) && IsWord("INDEX", 1))
        {
            _index++;
        }

        var unique = AcceptWord("UNIQUE");
        if (AcceptWord("INDEX"))
        {
            return CreateIndex(unique);
        }

        if (unique)
        {
            throw Error("Expected INDEX after UNIQUE");
        }

        if (TempTable() is { } temporary)
        {
            return temporary;
        }

        if (IsWord("VIRTUAL") && IsWord("TABLE", 1) && IsFts5Ahead())
        {
            return Fts5Table();
        }

        if (IsWord("VIRTUAL"))
        {
            throw NotSupported($"CREATE {Peek().Text.ToUpperInvariant()} is not supported.");
        }

        if ((IsWord("IMMUTABLE") || IsWord("BLOCKCHAIN")) && IsWord("TABLE", 1))
        {
            _index++;
        }

        if (AcceptWord("SEQUENCE"))
        {
            return CreateSequence(AcceptIfNotExists());
        }

        ExpectWord("TABLE");
        var ifNotExists = AcceptIfNotExists();
        if (CreateTableAs(ifNotExists) is { } fromQuery)
        {
            return fromQuery;
        }

        // SQL Server: WITH (LEDGER = ON (APPEND_ONLY = ON)). Oracle: CREATE IMMUTABLE TABLE and CREATE BLOCKCHAIN TABLE.
        var immutable = IsOracleImmutable(startToken);
        Statement created = CreateTable(ifNotExists);
        var ledger = IsWord("WITH") && IsWord("LEDGER", 2);
        if (ledger)
        {
            _index++;
            SkipParentheses();
        }

        if (ledger && !AppendOnlyOption(startToken))
        {
            throw NotSupported("Only append-only ledger tables are supported.");
        }

        if (immutable || ledger)
        {
            var table = ((CreateTableStmt)created).Definition.Name;
            created = new BlockStmt([created, new AppendOnlyStmt(table, $"ALTER TABLE {table} ENABLE APPEND_ONLY")]);
        }

        created = TableSuffix(created);
        return _exclusions.Count == 0 ? created : new BlockStmt([created, .. _exclusions]);
    }

    /// <summary>The source text from a start position to the last token read.</summary>
    private string TextFrom(int start) => _sql[start.._tokens[_index - 1].End];

    /// <summary>CREATE VIEW, after its keywords: name [(columns)] AS query.</summary>
    private CreateViewStmt CreateView(int startToken, bool orReplace)
    {
        var name = Identifier();
        string[]? columns = null;
        if (IsSymbol("("))
        {
            columns = IdentifierList();
        }

        ExpectWord("AS");
        var query = Query();
        var check = CheckOption();
        return new CreateViewStmt(name, columns, query, TextFrom(startToken), orReplace) { CheckOption = check };
    }

    /// <summary>
    /// CREATE PROCEDURE, after its keywords: name [(@p type [= default], ...)] AS BEGIN statements; END, or AS statement.
    /// Parameters are read as @name in the body. OUT parameters are not supported.
    /// </summary>
    private CreateProcedureStmt CreateProcedure(int startToken, bool orReplace)
    {
        var name = _package + Identifier();
        var parameters = new List<ProcedureParam>();
        // The parameter list may be written without parentheses (T-SQL), and then ends at AS.
        var parenthesised = AcceptSymbol("(");
        if (parenthesised || Peek().Kind == TokenKind.Parameter)
        {
            while (parenthesised ? !AcceptSymbol(")") : !IsWord("AS") && !IsWord("IS"))
            {
                if (Peek().Kind != TokenKind.Parameter && Peek().Kind != TokenKind.Word)
                {
                    throw Error("Expected a parameter name");
                }

                var parameter = Advance().Text;
                var output = false;
                if (parameter.Equals("OUT", StringComparison.OrdinalIgnoreCase) || parameter.Equals("INOUT", StringComparison.OrdinalIgnoreCase)
                    || parameter.Equals("IN", StringComparison.OrdinalIgnoreCase))
                {
                    output = !parameter.Equals("IN", StringComparison.OrdinalIgnoreCase);
                    parameter = Advance().Text;
                }

                // Oracle writes the mode after the name: p IN OUT NUMBER.
                _ = AcceptWord("IN");
                output |= AcceptWord("OUT");

                if (IsWord("dbo") && IsSymbol(".", 1))
                {
                    _index += 2;
                }

                var type = TypeName();
                if (type.EndsWith(" READONLY", StringComparison.OrdinalIgnoreCase))
                {
                    type = type[..type.LastIndexOf(' ')];
                }

                DeclareTableParameter(parameter, type);
                if (type.EndsWith(" OUTPUT", StringComparison.OrdinalIgnoreCase) || type.EndsWith(" OUT", StringComparison.OrdinalIgnoreCase))
                {
                    output = true;
                    type = type[..type.LastIndexOf(' ')];
                }

                Expr? defaultValue = null;
                if (AcceptSymbol("="))
                {
                    defaultValue = Expression();
                }

                output |= AcceptWord("OUTPUT") || AcceptWord("OUT");
                parameters.Add(new ProcedureParam(parameter, type, defaultValue, output));
                AcceptSymbol(",");
            }
        }

        var body = ProcedureBody(parameters);
        return new CreateProcedureStmt(name, parameters, body, TextFrom(startToken), orReplace);
    }

    /// <summary>
    /// CREATE TRIGGER, after its keyword: name BEFORE|AFTER INSERT|UPDATE|DELETE [OR ...] ON table [FOR EACH ROW]
    /// [WHEN (condition)] followed by one statement or BEGIN statements; END. Triggers are row-level, so NEW and OLD name the row.
    /// </summary>
    private CreateTriggerStmt CreateTrigger(int startToken, bool orReplace)
    {
        var name = Identifier();
        string? table = null;
        var sqlServer = AcceptWord("ON");
        if (sqlServer)
        {
            table = Identifier();
        }

        var instead = AcceptWord("INSTEAD");
        var before = false;
        if (instead)
        {
            ExpectWord("OF");
        }
        else if (!(sqlServer && AcceptWord("FOR")))
        {
            before = AcceptWord("BEFORE");
            if (!before)
            {
                ExpectWord("AFTER");
            }
        }

        var events = new List<string>();
        do
        {
            var word = Peek().Text.ToUpperInvariant();
            if (word is not ("INSERT" or "UPDATE" or "DELETE"))
            {
                throw Error("Expected INSERT, UPDATE or DELETE");
            }

            _index++;
            events.Add(word);
        }
        while (AcceptWord("OR") || (sqlServer && AcceptSymbol(",")));

        var perStatement = sqlServer;
        if (sqlServer)
        {
            ExpectWord("AS");
        }
        else
        {
            ExpectWord("ON");
            table = Identifier();
            if (AcceptWord("FOR"))
            {
                ExpectWord("EACH");
                perStatement = AcceptWord("STATEMENT");
                if (!perStatement)
                {
                    ExpectWord("ROW");
                }
            }
        }

        string? condition = null;
        if (AcceptWord("WHEN"))
        {
            ExpectSymbol("(");
            var start = Peek().Start;
            Expression();
            condition = TextFrom(start);
            ExpectSymbol(")");
        }

        var body = new List<string>();
        if (IsWord("EXECUTE"))
        {
            var start = Peek().Start;
            _index++;
            _ = AcceptWord("FUNCTION") || AcceptWord("PROCEDURE");
            Identifier();
            SkipParenthesized();
            body.Add(TextFrom(start));
        }
        else if (AcceptWord("BEGIN"))
        {
            while (!IsWord("END"))
            {
                if (Peek().Kind == TokenKind.End)
                {
                    throw Error("Expected END to close the trigger body");
                }

                var start = Peek().Start;
                Statement();
                body.Add(TextFrom(start));
                AcceptSymbol(";");
            }

            ExpectWord("END");
        }
        else
        {
            var start = Peek().Start;
            Statement();
            body.Add(TextFrom(start));
        }

        var definition = new TriggerDef(name, table!, before, events, condition, body, _compatibility, TextFrom(startToken), 0)
        {
            Instead = instead,
            PerStatement = perStatement,
        };
        return new CreateTriggerStmt(definition, orReplace);
    }

    /// <summary>EXEC name [@p = value | value, ...] or CALL name(value, ...), with the keyword already read.</summary>
    private ExecStmt Exec(bool keyword = true)
    {
        if (keyword)
        {
            Advance();
        }

        // EXEC @variable = procedure stores the RETURN value in the variable.
        string? returnTarget = null;
        if (keyword && Peek().Kind == TokenKind.Parameter && IsSymbol("=", 1))
        {
            returnTarget = Advance().Text;
            _index++;
        }

        var name = Identifier();
        while (AcceptSymbol("."))
        {
            name += "." + Identifier();
        }

        var args = new List<(string? Name, Expr Value)>();
        var outputs = new HashSet<int>();
        if (AcceptSymbol("("))
        {
            while (!AcceptSymbol(")"))
            {
                args.Add(Argument());
                if (AcceptWord("OUTPUT") || AcceptWord("OUT"))
                {
                    outputs.Add(args.Count - 1);
                }

                AcceptSymbol(",");
            }
        }
        else if (Peek().Kind != TokenKind.End && !IsSymbol(";") && !StartsNextBatchStatement())
        {
            do
            {
                args.Add(Argument());
                if (AcceptWord("OUTPUT") || AcceptWord("OUT"))
                {
                    outputs.Add(args.Count - 1);
                }
            }
            while (AcceptSymbol(","));
        }

        return new ExecStmt(name, args, outputs) { ReturnTarget = returnTarget };
    }

    private (string? Name, Expr Value) Argument()
    {
        if (Peek().Kind == TokenKind.Parameter && IsSymbol("=", 1))
        {
            var name = Advance().Text;
            _index++;
            return (name, Expression());
        }

        return (null, Expression());
    }

    /// <summary>CREATE SEQUENCE name [START [WITH] n] [INCREMENT [BY] n] [CACHE n | NOCACHE]. Other options are not supported.</summary>
    private CreateSequenceStmt CreateSequence(bool ifNotExists)
    {
        var name = Identifier();
        long? start = null;
        long increment = 1;
        long? minimum = null;
        long? maximum = null;
        var cycle = false;
        while (true)
        {
            if (AcceptWord("START"))
            {
                AcceptWord("WITH");
                start = SignedInteger();
            }
            else if (AcceptWord("INCREMENT"))
            {
                AcceptWord("BY");
                increment = SignedInteger();
            }
            else if (AcceptWord("CACHE"))
            {
                SignedInteger();
            }
            else if (AcceptWord("NOCACHE") || AcceptWord("NOCYCLE") || AcceptWord("NOMINVALUE") || AcceptWord("NOMAXVALUE") || AcceptWord("ORDER") || AcceptWord("NOORDER"))
            {
            }
            else if (AcceptWord("MINVALUE"))
            {
                minimum = SignedInteger();
            }
            else if (AcceptWord("MAXVALUE"))
            {
                maximum = SignedInteger();
            }
            else if (AcceptWord("CYCLE"))
            {
                cycle = true;
            }
            else if (AcceptWord("NO"))
            {
                _index++;
            }
            else if (AcceptWord("AS"))
            {
                TypeName();
            }
            else
            {
                break;
            }
        }

        // A descending sequence starts at its maximum; an ascending one at its minimum, else 1.
        var first = start ?? (increment < 0 ? maximum ?? -1 : minimum ?? 1);
        return new CreateSequenceStmt(name, first, increment, ifNotExists, minimum, maximum, cycle);
    }

    private long SignedInteger()
    {
        var negative = AcceptSymbol("-");
        if (Peek().Kind != TokenKind.Number || Peek().Value is not long value)
        {
            throw Error("Expected an integer");
        }

        _index++;
        return negative ? -value : value;
    }

    /// <summary>TRUNCATE [TABLE] name [RESTART IDENTITY | CONTINUE IDENTITY].</summary>
    private TruncateStmt Truncate()
    {
        ExpectWord("TRUNCATE");
        AcceptWord("TABLE");
        var table = Identifier();
        var restart = false;
        if (AcceptWord("RESTART"))
        {
            ExpectWord("IDENTITY");
            restart = true;
        }
        else if (AcceptWord("CONTINUE"))
        {
            ExpectWord("IDENTITY");
        }

        var cascade = AcceptWord("CASCADE");
        AcceptWord("RESTRICT");
        return new TruncateStmt(table, restart, cascade);
    }

    private static RelationalInMemoryException NotSupported(string message) =>
        new(RelationalInMemoryErrorCode.NotSupported, message);

    /// <summary>Accepts IF NOT EXISTS. The statement then does nothing when the object is already there.</summary>
    private bool AcceptIfNotExists()
    {
        if (!AcceptWord("IF"))
        {
            return false;
        }

        ExpectWord("NOT");
        ExpectWord("EXISTS");
        return true;
    }

    /// <summary>Accepts IF EXISTS. The statement then does nothing when the object is missing.</summary>
    private bool AcceptIfExists()
    {
        if (!AcceptWord("IF"))
        {
            return false;
        }

        ExpectWord("EXISTS");
        return true;
    }

    private Statement CreateIndex(bool unique)
    {
        // PostgreSQL: CREATE INDEX CONCURRENTLY name ... Building without locking changes nothing in this engine.
        AcceptWord("CONCURRENTLY");
        var ifNotExists = AcceptIfNotExists();
        var name = Identifier();
        ExpectWord("ON");
        var table = Identifier();

        // PostgreSQL puts the method before the columns, MySQL after them. Both are accepted; the engine has one structure.
        AcceptIndexMethod();
        if (IsExpressionIndex())
        {
            return ExpressionIndex(name, table, unique, ifNotExists);
        }

        var columns = IndexColumnList(out var descending);
        AcceptIndexMethod();
        string[]? include = null;
        if (AcceptWord("INCLUDE"))
        {
            include = IdentifierList();
        }

        string? filterSql = null;
        Expr? filter = null;
        if (AcceptWord("WHERE"))
        {
            var start = Peek().Start;
            filter = Expression();
            filterSql = SourceSince(start);
        }

        return new CreateIndexStmt(
            new IndexDef(name, columns, unique, filterSql, descending.Any(d => d) ? descending : null)
            {
                Filter = filter,
                IncludeColumns = include,
            },
            table,
            ifNotExists);
    }

    /// <summary>USING method (BTREE, HASH, ...). The method does not change what the index enforces, so it is read and dropped.</summary>
    private void AcceptIndexMethod()
    {
        if (AcceptWord("USING"))
        {
            Identifier();
        }
    }

    /// <summary>The INDEX or KEY keyword of a MySQL index definition. KEY is a synonym for INDEX.</summary>
    private bool AcceptIndexKeyword() => AcceptWord("INDEX") || AcceptWord("KEY");

    /// <summary>The optional name before the column list of a MySQL index definition, which is absent when the next token is the list.</summary>
    private string? OptionalIndexName() => IsSymbol("(") || IsWord("USING") ? null : Identifier();

    /// <summary>
    /// The rest of a MySQL index definition, after INDEX or KEY (and after UNIQUE): an optional name, the key columns with
    /// their order, and an optional USING method. The default name is built from the table and the columns.
    /// </summary>
    private IndexDef KeyedIndex(string table, bool unique)
    {
        var name = OptionalIndexName();
        var columns = IndexColumnList(out var descending);
        AcceptIndexMethod();
        return new IndexDef(
            name ?? (unique ? "UQ_" : "IX_") + table + "_" + string.Join("_", columns),
            columns,
            unique,
            null,
            descending.Any(d => d) ? descending : null);
    }

    /// <summary>
    /// The key columns of a CREATE INDEX, each optionally followed by ASC or DESC. Returns the names, and one flag per
    /// name that is true for DESC.
    /// </summary>
    private string[] IndexColumnList(out bool[] descending)
    {
        ExpectSymbol("(");
        var names = new List<string>();
        var flags = new List<bool>();
        do
        {
            names.Add(Identifier());
            // PostgreSQL's operator class, such as vector_cosine_ops or gin_trgm_ops, changes how an index searches only.
            if (Peek().Kind == TokenKind.Word && Peek().Text.EndsWith("_ops", StringComparison.OrdinalIgnoreCase))
            {
                _index++;
            }

            flags.Add(AcceptWord("DESC"));
            if (!flags[^1])
            {
                AcceptWord("ASC");
            }
        }
        while (AcceptSymbol(","));

        ExpectSymbol(")");
        descending = flags.ToArray();
        return names.ToArray();
    }

    /// <summary>The clauses of a CREATE TABLE statement, collected while they are read.</summary>
    private sealed class TableParts(string name)
    {
        public string Name { get; } = name;

        public List<ColumnDef> Columns { get; } = [];

        public string[]? PrimaryKey { get; set; }

        public List<ForeignKeyDef> ForeignKeys { get; } = [];

        public List<CheckDef> Checks { get; } = [];

        public KeyTiming PrimaryKeyTiming { get; set; }

        public List<IndexDef> Indexes { get; } = [];

        /// <summary>The columns of a PERIOD FOR SYSTEM_TIME clause, in the order written, or null when there is none.</summary>
        public string[]? Period { get; set; }

        /// <summary>The application-time periods, by name.</summary>
        public Dictionary<string, string[]> Periods { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private CreateTableStmt CreateTable(bool ifNotExists)
    {
        var parts = new TableParts(Identifier());
        // MySQL: CREATE TABLE name LIKE other.
        if (AcceptWord("LIKE"))
        {
            return new CreateTableStmt(new TableDef(parts.Name, [], null, [], [], []), ifNotExists) { Like = [Like(0)] };
        }

        var likes = new List<LikeClause>();
        ExpectSymbol("(");

        do
        {
            string? constraintName = null;
            if (AcceptWord("CONSTRAINT"))
            {
                constraintName = Identifier();
            }

            var before = Mark(parts);
            if (AcceptWord("LIKE"))
            {
                likes.Add(Like(parts.Columns.Count));
            }
            else if (AcceptWord("PRIMARY"))
            {
                ExpectWord("KEY");
                if (!TemporalKey(parts, constraintName))
                {
                    SetPrimaryKey(parts, IdentifierList());
                }
            }
            else if (AcceptWord("FOREIGN"))
            {
                ExpectWord("KEY");
                var fkColumns = IdentifierList();
                ExpectWord("REFERENCES");
                var foreignKey = References(fkColumns);
                if (_notEnforced)
                {
                    continue;
                }

                parts.ForeignKeys.Add(constraintName is null ? foreignKey : foreignKey with { Name = constraintName });
            }
            else if (AcceptWord("UNIQUE"))
            {
                // MySQL: UNIQUE [KEY | INDEX] [name] (columns). A name after the keyword is the index name.
                if (AcceptWord("NULLS"))
                {
                    _ = AcceptWord("NOT");
                    ExpectWord("DISTINCT");
                }

                var keyName = AcceptIndexKeyword() ? OptionalIndexName() : null;
                if (!TemporalKey(parts, constraintName ?? keyName))
                {
                    parts.Indexes.Add(new IndexDef(constraintName ?? keyName ?? UniqueName(parts), IdentifierList(), true, null));
                }
            }
            else if ((IsWord("FULLTEXT") || IsWord("SPATIAL") || IsWord("VECTOR")) && (IsWord("KEY", 1) || IsWord("INDEX", 1)))
            {
                _index += 2;
                parts.Indexes.Add(KeyedIndex(parts.Name, unique: false));
            }
            else if (AcceptIndexKeyword())
            {
                // MySQL: INDEX | KEY [name] (columns), a plain index declared with the table.
                parts.Indexes.Add(KeyedIndex(parts.Name, unique: false));
            }
            else if (IsWord("PERIOD") && IsWord("FOR", 1))
            {
                _index += 2;
                var period = Identifier();
                if (period.Equals("SYSTEM_TIME", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Period = IdentifierList();
                }
                else
                {
                    parts.Periods[period] = IdentifierList();
                }
            }
            else if (AcceptWord("CHECK"))
            {
                AddCheck(parts, constraintName);
            }
            else if (IsWord("EXCLUDE"))
            {
                _exclusions.Add(Exclusion(constraintName ?? $"{parts.Name}_excl{_exclusions.Count + 1}", parts.Name, constraintStart: _index));
            }
            else if (constraintName is not null)
            {
                throw Error("Expected PRIMARY KEY, FOREIGN KEY, UNIQUE or CHECK after CONSTRAINT");
            }
            else
            {
                ColumnDefinition(parts);
            }
            SkipConstraintTiming();
            ApplyTiming(parts, before);
        }
        while (AcceptSymbol(","));

        ExpectSymbol(")");

        // SQLite WITHOUT ROWID: the table needs a primary key, whose columns cannot be NULL. No column is the rowid alias,
        // so an INTEGER primary key does not generate a missing value.
        // SQLite's table options, WITHOUT ROWID and STRICT, separated by commas.
        var withoutRowId = false;
        var strict = false;
        if (_compatibility == RelationalInMemoryCompatibility.Sqlite)
        {
            while (true)
            {
                if (AcceptWord("WITHOUT"))
                {
                    ExpectWord("ROWID");
                    withoutRowId = true;
                }
                else if (AcceptWord("STRICT"))
                {
                    strict = true;
                }
                else
                {
                    break;
                }

                if (!AcceptSymbol(","))
                {
                    break;
                }
            }
        }

        if (withoutRowId)
        {
            if (parts.PrimaryKey is null)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.SyntaxError, $"PRIMARY KEY missing on table {parts.Name}");
            }

            for (var i = 0; i < parts.Columns.Count; i++)
            {
                if (parts.PrimaryKey.Any(k => string.Equals(k, parts.Columns[i].Name, StringComparison.OrdinalIgnoreCase)))
                {
                    parts.Columns[i] = parts.Columns[i] with { NotNull = true };
                }
            }
        }

        // SQLite emulation: a single primary key declared with exactly the type INTEGER is the rowid alias, so a missing value is generated.
        if (_compatibility == RelationalInMemoryCompatibility.Sqlite && !withoutRowId && parts.PrimaryKey is [var keyColumn])
        {
            var position = parts.Columns.FindIndex(c => string.Equals(c.Name, keyColumn, StringComparison.OrdinalIgnoreCase));
            if (position >= 0 && string.Equals(parts.Columns[position].StoreType, "INTEGER", StringComparison.OrdinalIgnoreCase))
            {
                parts.Columns[position] = parts.Columns[position] with { Autoincrement = true };
            }
        }

        SkipStorageOptions();
        var versioning = SystemVersioningClause(parts);
        SkipTableOptions();
        SkipStorageOptions();
        IReadOnlyList<ColumnDef> columns = parts.Columns;
        if (strict)
        {
            // A STRICT table gives every column one of SQLite's six types, and its values are checked against it on write.
            foreach (var column in parts.Columns)
            {
                if (column.StoreType.Length == 0)
                {
                    throw Error($"missing datatype for {parts.Name}.{column.Name}");
                }

                if (!StrictColumnTypes.Contains(column.StoreType))
                {
                    throw Error($"unknown datatype for {parts.Name}.{column.Name}: \"{column.StoreType}\"");
                }
            }

            columns = parts.Columns.Select(c => c with { Strict = true }).ToList();
        }

        var definition = new TableDef(parts.Name, columns, parts.PrimaryKey, parts.ForeignKeys, parts.Checks, parts.Indexes)
        {
            PrimaryKeyTiming = parts.PrimaryKeyTiming,
            Versioning = versioning,
            WithoutRowId = withoutRowId,
        };
        return new CreateTableStmt(definition, ifNotExists) { Like = likes };
    }

    /// <summary>
    /// WITH (SYSTEM_VERSIONING = ON [(HISTORY_TABLE = name)]). The table needs one ROW START and one ROW END column, which
    /// the PERIOD clause, when written, must name in that order.
    /// </summary>
    private SystemVersioning? SystemVersioningClause(TableParts parts)
    {
        if (!(IsWord("WITH") && IsSymbol("(", 1) && IsWord("SYSTEM_VERSIONING", 2)))
        {
            return null;
        }

        _index++;
        ExpectSymbol("(");
        ExpectWord("SYSTEM_VERSIONING");
        ExpectSymbol("=");
        if (IsWord("OFF"))
        {
            throw NotSupported("SYSTEM_VERSIONING = OFF is not supported.");
        }

        ExpectWord("ON");
        string? history = null;
        if (AcceptSymbol("("))
        {
            ExpectWord("HISTORY_TABLE");
            ExpectSymbol("=");
            history = Identifier();
            ExpectSymbol(")");
        }

        ExpectSymbol(")");

        var starts = parts.Columns.Where(c => c.RowPeriod == "START").ToList();
        var ends = parts.Columns.Where(c => c.RowPeriod == "END").ToList();
        if (starts.Count != 1 || ends.Count != 1)
        {
            throw Error("A system-versioned table needs one column GENERATED ALWAYS AS ROW START and one GENERATED ALWAYS AS ROW END");
        }

        if (parts.Period is { } period
            && (period.Length != 2
                || !string.Equals(period[0], starts[0].Name, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(period[1], ends[0].Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw Error("PERIOD FOR SYSTEM_TIME must name the ROW START column and then the ROW END column");
        }

        return new SystemVersioning(history ?? $"MSSQL_TemporalHistoryFor_{parts.Name}", starts[0].Name, ends[0].Name);
    }

    private void ColumnDefinition(TableParts parts)
    {
        var name = Identifier();
        IReadOnlyList<string>? labels = null;
        if (IsWord("ENUM") && IsSymbol("(", 1))
        {
            _index += 2;
            var list = new List<string>();
            do
            {
                var token = Advance();
                list.Add("'" + token.Text.Replace("'", "''", StringComparison.Ordinal) + "'");
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
            labels = list;
        }

        var typeText = labels is null ? TypeName() : "varchar(255)";
        if (_xmlCollection is { } collection)
        {
            _xmlCollection = null;
            var call = new Call("XML_VALID", [new ColumnRef(null, name), new Literal(collection)], false, false);
            parts.Checks.Add(new CheckDef($"CK_{name}_{collection}", $"XML_VALID({name}, '{collection}')") { Expression = call });
        }
        var userType = typeText.Length > 0 && !StoreTypes.IsKnown(typeText) || typeText.Length > 0 && _userTypes?.Invoke(typeText) is not null
            ? _userTypes?.Invoke(typeText)
            : null;
        if (userType is not null)
        {
            typeText = userType.BaseType;
        }

        if (!StoreTypes.IsKnown(typeText))
        {
            throw NotSupported($"Column type '{typeText}' is not supported.");
        }

        if (userType?.CheckSql is { } domainCheck)
        {
            var sqlText = System.Text.RegularExpressions.Regex.Replace(domainCheck, @"\bVALUE\b(?=(?:[^']*'[^']*')*[^']*$)", name, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            parts.Checks.Add(new CheckDef($"{parts.Name}_{name}_check", sqlText) { Expression = ParseExpression(sqlText, _compatibility), DomainColumn = name });
        }

        if (labels is not null)
        {
            var condition = $"{name} IN ({string.Join(", ", labels)})";
            parts.Checks.Add(new CheckDef($"{parts.Name}_{name}_check", condition) { Expression = ParseExpression(condition, _compatibility) });
        }

        Expr? onUpdate = null;
        var notNull = userType?.NotNull ?? false;
        var declaredNotNull = false;
        var autoincrement = false;
        var isPrimaryKey = false;
        Expr? defaultExpr = userType?.DefaultSql is { } domainDefault ? ParseExpression(domainDefault, _compatibility) : null;
        string? defaultSql = userType?.DefaultSql;
        string? collation = null;
        Expr? generated = null;
        string? generatedSql = null;
        string? rowPeriod = null;
        string? defaultName = null;
        while (true)
        {
            string? constraintName = null;
            if (AcceptWord("CONSTRAINT"))
            {
                constraintName = Identifier();
            }

            if (AcceptWord("NOT"))
            {
                ExpectWord("NULL");
                declaredNotNull = true;
                notNull = true;
            }
            else if (AcceptWord("NULL"))
            {
                notNull = false;
            }
            else if (AcceptWord("PRIMARY"))
            {
                ExpectWord("KEY");
                isPrimaryKey = true;
                AcceptWord("ASC");
                AcceptWord("DESC");
            }
            else if (AcceptWord("IDENTITY"))
            {
                // SQL Server: IDENTITY or IDENTITY(seed, increment).
                SkipParenthesized();
                autoincrement = true;
            }
            else if (AcceptWord("AUTO_INCREMENT") || AcceptWord("AUTOINCREMENT"))
            {
                // MySQL and MariaDB: AUTO_INCREMENT. SQLite: AUTOINCREMENT, after PRIMARY KEY.
                autoincrement = true;
            }
            else if (AcceptWord("GENERATED"))
            {
                // Oracle, Db2 and PostgreSQL: GENERATED {ALWAYS | BY DEFAULT} AS IDENTITY [(options)],
                // or GENERATED ALWAYS AS (expression) [STORED | VIRTUAL] for a generated column.
                if (!AcceptWord("ALWAYS"))
                {
                    ExpectWord("BY");
                    ExpectWord("DEFAULT");
                }

                ExpectWord("AS");
                if (AcceptWord("ROW"))
                {
                    // SQL Server: the period columns of a system-versioned table, which the engine sets on each write.
                    if (AcceptWord("START"))
                    {
                        rowPeriod = "START";
                    }
                    else
                    {
                        ExpectWord("END");
                        rowPeriod = "END";
                    }

                    AcceptWord("HIDDEN");
                }
                else if (IsSymbol("("))
                {
                    generated = GeneratedExpression(out generatedSql);
                    AcceptStoredKind();
                }
                else
                {
                    ExpectWord("IDENTITY");
                    SkipParenthesized();
                    autoincrement = true;
                }
            }
            else if (IsWord("AS") && IsSymbol("(", 1))
            {
                // MySQL, MariaDB and SQLite: col type AS (expression) [STORED | VIRTUAL].
                _index++;
                generated = GeneratedExpression(out generatedSql);
                AcceptStoredKind();
            }
            else if (AcceptWord("CHECK"))
            {
                AddCheck(parts, constraintName);
            }
            else if (AcceptWord("UNIQUE"))
            {
                parts.Indexes.Add(new IndexDef(constraintName ?? UniqueName(parts), [name], true, null));
            }
            else if (AcceptWord("REFERENCES"))
            {
                var reference = References([name]);
                if (!_notEnforced)
                {
                    parts.ForeignKeys.Add(reference);
                }
            }
            else if (AcceptWord("COLLATE"))
            {
                collation = Identifier();
            }
            else if (AcceptWord("COMMENT"))
            {
                StringLiteral();
            }
            else if (IsWord("ON") && IsWord("UPDATE", 1))
            {
                _index += 2;
                onUpdate = Primary();
            }
            else if (AcceptWord("DEFAULT"))
            {
                defaultName = constraintName;
                // The text is kept as written, so a backup can write the default back out unchanged.
                var start = Peek().Start;
                defaultExpr = Expression();
                defaultSql = _sql[start.._tokens[_index - 1].End];
                if (IsWord("WITH") && IsWord("VALUES", 1))
                {
                    // SQL Server fills the existing rows with the default, which adding a column does anyway.
                    _index += 2;
                }
            }
            else if (constraintName is not null)
            {
                throw Error("Expected a column constraint after CONSTRAINT");
            }
            else
            {
                break;
            }
        }

        if (parts.Columns.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw Error($"Duplicate column name: {name}");
        }

        if (isPrimaryKey)
        {
            notNull = true;
            SetPrimaryKey(parts, [name]);
        }

        // SERIAL types are an integer column that generates its values.
        var baseName = StoreTypes.BaseName(typeText);
        if (baseName is "serial" or "bigserial" or "smallserial")
        {
            autoincrement = true;
            typeText = baseName switch
            {
                "serial" => "integer",
                "bigserial" => "bigint",
                _ => "smallint",
            };
        }

        var affinity = StoreTypes.AffinityOf(typeText);
        if (autoincrement && affinity != ColumnAffinity.Integer)
        {
            throw Error($"Column {name} generates its values, so it must be an integer type");
        }

        // The period columns of a system-versioned table are always set, so they are never NULL.
        if (rowPeriod is not null)
        {
            notNull = true;
        }

        if (generated is not null && (defaultExpr is not null || autoincrement))
        {
            throw Error($"Generated column {name} cannot also have a DEFAULT or generate its values");
        }

        parts.Columns.Add(new ColumnDef(name, affinity, notNull, autoincrement, typeText, StoreTypes.MaxLengthOf(typeText))
        {
            OnUpdate = onUpdate, Default = defaultExpr,
            DefaultSql = defaultSql,
            Collation = collation,
            Generated = generated,
            GeneratedSql = generatedSql,
            RowPeriod = rowPeriod, DefaultName = defaultName, Domain = userType?.Name, DeclaredNotNull = declaredNotNull,
        });
    }

    /// <summary>Reads the parenthesised expression of a generated column, keeping its text for the DDL of a backup.</summary>
    private Expr GeneratedExpression(out string sql)
    {
        ExpectSymbol("(");
        var start = Peek().Start;
        var expression = Expression();
        sql = _sql[start.._tokens[_index - 1].End];
        ExpectSymbol(")");
        return expression;
    }

    /// <summary>The optional storage keyword of a generated column. Both kinds are computed when read.</summary>
    private void AcceptStoredKind()
    {
        if (!AcceptWord("STORED"))
        {
            AcceptWord("VIRTUAL");
        }
    }

    /// <summary>
    /// Reads the type of a column: one or more words (INTEGER, DOUBLE PRECISION, TIMESTAMP WITH TIME ZONE) and an
    /// optional argument list. The result is the type as written, with the arguments in one form: nvarchar(max).
    /// An empty string means the column has no type.
    /// </summary>
    private string? _xmlCollection;

    private string TypeName()
    {
        // XML(collection) and XML(DOCUMENT collection) name the schema collection that values are validated against.
        if (IsWord("XML") && IsSymbol("(", 1))
        {
            _index += 2;
            _ = AcceptWord("DOCUMENT") || AcceptWord("CONTENT");
            _xmlCollection = Identifier();
            ExpectSymbol(")");
            return "XML";
        }

        var words = new List<string>();
        while (Peek().Kind == TokenKind.Word && !IsColumnConstraintWord() && !(words.Count > 0 && StartsNextBatchStatement()))
        {
            words.Add(Advance().Text);
        }

        if (words.Count == 0)
        {
            return string.Empty;
        }

        var text = string.Join(' ', words);
        if (AcceptSymbol("("))
        {
            var args = new List<string>();
            while (!AcceptSymbol(")"))
            {
                if (Peek().Kind == TokenKind.End)
                {
                    throw Error("Expected ')'");
                }

                if (AcceptSymbol(","))
                {
                    continue;
                }

                args.Add(Advance().Text);
            }

            text += "(" + string.Join(", ", args) + ")";
        }

        while (AcceptSymbol("["))
        {
            ExpectSymbol("]");
            text += "[]";
        }

        // Qualifiers that follow the size: TIMESTAMP(6) WITH TIME ZONE, CHAR(36) FOR BIT DATA, INT(10) UNSIGNED.
        while (Peek().Kind == TokenKind.Word && TypeQualifiers.Contains(Peek().Text))
        {
            text += " " + Advance().Text;
        }

        return text;
    }

    private static readonly HashSet<string> TypeQualifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "WITH", "WITHOUT", "TIME", "ZONE", "LOCAL", "FOR", "BIT", "DATA", "VARYING", "UNSIGNED", "ZEROFILL",
    };

    /// <summary>True when the word starts a column constraint rather than a type name.</summary>
    private bool IsColumnConstraintWord() =>
        IsWord("NOT") || IsWord("NULL") || IsWord("PRIMARY") || IsWord("CHECK") || IsWord("CONSTRAINT")
        || IsWord("UNIQUE") || IsWord("REFERENCES") || IsWord("DEFAULT") || IsWord("IDENTITY")
        || IsWord("AUTO_INCREMENT") || IsWord("AUTOINCREMENT") || IsWord("GENERATED") || IsWord("COLLATE") || IsWord("AS") || IsWord("COMMENT") || IsWord("USING")
        // PATH starts a JSON_TABLE column's path, after its type.
        || IsWord("PATH") || (IsWord("ON") && IsWord("UPDATE", 1));

    /// <summary>Skips a parenthesised option list, if one follows.</summary>
    private void SkipParenthesized()
    {
        if (!AcceptSymbol("("))
        {
            return;
        }

        var depth = 1;
        while (depth > 0)
        {
            if (Peek().Kind == TokenKind.End)
            {
                throw Error("Expected ')'");
            }

            var token = Advance();
            if (token.Kind == TokenKind.Symbol && token.Text == "(")
            {
                depth++;
            }
            else if (token.Kind == TokenKind.Symbol && token.Text == ")")
            {
                depth--;
            }
        }
    }

    private void SetPrimaryKey(TableParts parts, string[] columns)
    {
        if (parts.PrimaryKey is not null)
        {
            throw Error($"Table {parts.Name} has more than one primary key");
        }

        parts.PrimaryKey = columns;
    }

    /// <summary>The name of an unnamed UNIQUE constraint. The index is named after its table and position.</summary>
    private static string UniqueName(TableParts parts) => $"UQ_{parts.Name}_{parts.Indexes.Count}";

    /// <summary>
    /// REFERENCES principal [(columns)] [ON DELETE action] [ON UPDATE action], after the referencing columns.
    /// Without a column list the foreign key refers to the principal's primary key; the executor resolves it.
    /// </summary>
    private bool _notEnforced;

    private ForeignKeyDef References(string[] columns)
    {
        var principal = Identifier();
        var principalColumns = IsSymbol("(") ? IdentifierList() : Array.Empty<string>();
        _notEnforced = false;
        var (onDelete, onUpdate, deferred) = ForeignKeyAction();
        return new ForeignKeyDef(columns, principal, principalColumns, onDelete) { OnUpdate = onUpdate, Deferred = deferred };
    }

    private void AddCheck(TableParts parts, string? name)
    {
        ExpectSymbol("(");
        var start = Peek().Start;
        var expr = Expression();
        var sql = SourceSince(start).TrimEnd();
        ExpectSymbol(")");
        if (IsWord("NOT") && IsWord("ENFORCED", 1))
        {
            // The constraint keeps its name, so it can be dropped, but lets every row through.
            _index += 2;
            (sql, expr) = ("1 = 1", new BinaryOp("=", new Literal(1L), new Literal(1L)));
        }
        else
        {
            _ = AcceptWord("ENFORCED");
        }

        parts.Checks.Add(new CheckDef(name ?? $"CK_{parts.Checks.Count}", sql) { Expression = expr });
    }

    private string SourceSince(int start)
    {
        // The text runs from the first token of the expression up to the last consumed token.
        var last = _tokens[Math.Max(_index - 1, 0)];
        var end = last.End;
        var text = _source(start, end);
        return text;
    }

    private string _source(int start, int end)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var token in _tokens)
        {
            if (token.Start >= start && token.End <= end && token.Kind != TokenKind.End)
            {
                if (builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(token.Kind switch
                {
                    TokenKind.QuotedIdentifier => Dialect.Quote(_compatibility, token.Text),
                    TokenKind.String => "'" + token.Text.Replace("'", "''") + "'",
                    TokenKind.Parameter => Dialect.ParameterPrefix(_compatibility) + token.Text,
                    _ => token.Text,
                });
            }
        }

        return builder.ToString();
    }

    private (ReferentialAction OnDelete, ReferentialAction OnUpdate, bool Deferred) ForeignKeyAction()
    {
        var onDelete = ReferentialAction.NoAction;
        var onUpdate = ReferentialAction.NoAction;
        var deferred = false;
        while (true)
        {
            if (AcceptWord("ON"))
            {
                var kind = Advance().Text.ToUpperInvariant();
                if (kind == "DELETE")
                {
                    onDelete = ReadAction();
                }
                else if (kind == "UPDATE")
                {
                    onUpdate = ReadAction();
                }
                else
                {
                    throw Error("Expected DELETE or UPDATE after ON");
                }
            }
            else if (AcceptWord("MATCH"))
            {
                _index++;
            }
            else if (IsWord("NOT") && IsWord("ENFORCED", 1))
            {
                _index += 2;
                _notEnforced = true;
            }
            else if (IsWord("NOT") && (IsWord("DEFERRABLE", 1) || IsWord("VALID", 1)))
            {
                _notValid |= IsWord("VALID", 1);
                _index += 2;
            }
            else if (AcceptWord("DEFERRABLE") || AcceptWord("ENFORCED"))
            {
            }
            else if (AcceptWord("INITIALLY"))
            {
                deferred = AcceptWord("DEFERRED");
                if (!deferred)
                {
                    ExpectWord("IMMEDIATE");
                }
            }
            else
            {
                return (onDelete, onUpdate, deferred);
            }
        }
    }

    private ReferentialAction ReadAction()
    {
        if (AcceptWord("CASCADE"))
        {
            return ReferentialAction.Cascade;
        }

        if (AcceptWord("RESTRICT"))
        {
            return ReferentialAction.Restrict;
        }

        if (AcceptWord("SET"))
        {
            if (AcceptWord("NULL"))
            {
                return ReferentialAction.SetNull;
            }

            ExpectWord("DEFAULT");
            return ReferentialAction.SetDefault;
        }

        if (AcceptWord("NO"))
        {
            ExpectWord("ACTION");
            return ReferentialAction.NoAction;
        }

        throw Error("Unknown referential action");
    }

    /// <summary>The terms of an ORDER BY list, after the BY keyword.</summary>
    private List<OrderItem> OrderItems()
    {
        var orderBy = new List<OrderItem>();
        do
        {
            var expr = Expression();
            var desc = AcceptWord("DESC");
            if (!desc)
            {
                AcceptWord("ASC");
            }

            bool? nullsFirst = null;
            if (AcceptWord("NULLS"))
            {
                if (AcceptWord("FIRST"))
                {
                    nullsFirst = true;
                }
                else
                {
                    ExpectWord("LAST");
                    nullsFirst = false;
                }
            }

            orderBy.Add(new OrderItem(expr, desc, nullsFirst));
        }
        while (AcceptSymbol(","));

        return orderBy;
    }

    /// <summary>A comma-separated list of column = value pairs, as in SET.</summary>
    private List<(string Column, Expr Value)> AssignmentList(List<string?>? qualifiers = null)
    {
        var sets = new List<(string Column, Expr Value)>();
        do
        {
            if (IsSymbol("("))
            {
                RowAssignment(sets, qualifiers);
                continue;
            }

            var column = Identifier();
            if (qualifiers is not null)
            {
                string? qualifier = null;
                if (AcceptSymbol("."))
                {
                    (qualifier, column) = (column, Identifier());
                }

                qualifiers.Add(qualifier);
            }

            ExpectSymbol("=");
            sets.Add((column, Expression()));
        }
        while (AcceptSymbol(","));

        return sets;
    }

    private string[] IdentifierList()
    {
        ExpectSymbol("(");
        var names = new List<string> { Identifier() };
        while (AcceptSymbol(","))
        {
            names.Add(Identifier());
        }

        ExpectSymbol(")");
        return names.ToArray();
    }

    /// <summary>ALTER TABLE name action [, action ...], after the keywords ALTER TABLE.</summary>
    private Statement Alter()
    {
        ExpectWord("ALTER");
        ExpectWord("TABLE");
        var ifExists = AcceptIfExists();
        _ = AcceptWord("ONLY");
        var table = ObjectName();
        // PostgreSQL: name * includes the child tables, which is the default.
        _ = AcceptSymbol("*");
        var actions = new List<AlterAction>();
        do
        {
            var first = actions.Count;
            ResetTiming();
            if (!MoreAlterActions(table, actions) && !FurtherAlterAction(table, actions))
            {
                AlterActions(table, actions);
            }

            SkipConstraintTiming();
            ApplyTiming(actions, first);
        }
        while (AcceptSymbol(",") || IsWord("ADD") || IsWord("CHECK"));

        return new AlterTableStmt(table, actions) { IfExists = ifExists };
    }

    /// <summary>One action of ALTER TABLE. A column definition may carry inline constraints, which become actions too.</summary>
    private void AlterActions(string table, List<AlterAction> actions)
    {
        if (AcceptWord("ADD"))
        {
            // Oracle: ADD (column, ...). Otherwise the list may go on without repeating ADD.
            if (AcceptSymbol("("))
            {
                do
                {
                    AddItem(table, actions);
                }
                while (AcceptSymbol(","));
                ExpectSymbol(")");
                return;
            }

            do
            {
                var first = actions.Count;
                ResetTiming();
                AddItem(table, actions);
                SkipConstraintTiming();
                ApplyTiming(actions, first);
            }
            while (AcceptListItem());
            return;
        }

        if (AcceptWord("DROP"))
        {
            if (IsWord("PRIMARY") && IsWord("KEY", 1))
            {
                _index += 2;
                actions.Add(new DropPrimaryKeyAction());
            }
            else if (AcceptWord("CONSTRAINT"))
            {
                var ifConstraintExists = AcceptIfExists();
                do
                {
                    actions.Add(new DropConstraintAction(Identifier(), ifConstraintExists));
                }
                while (AcceptListItem());
                AcceptWord("CASCADE");
                AcceptWord("RESTRICT");
                return;
            }

            // MySQL: DROP FOREIGN KEY name and DROP CHECK name.
            if ((IsWord("FOREIGN") && IsWord("KEY", 1)) || IsWord("CHECK"))
            {
                _index += IsWord("CHECK") ? 1 : 2;
                actions.Add(new DropConstraintAction(Identifier(), false));
                return;
            }

            // MySQL: DROP INDEX | KEY name. Drops a plain or a unique index.
            if (AcceptIndexKeyword())
            {
                var ifIndexExists = AcceptIfExists();
                actions.Add(new DropIndexAction(Identifier(), ifIndexExists));
                return;
            }

            _ = AcceptWord("COLUMN");
            var parenthesised = AcceptSymbol("(");
            do
            {
                _ = AcceptWord("COLUMN");
                var ifColumnExists = AcceptIfExists();
                var column = Identifier();
                var cascade = AcceptWord("CASCADE");
                _ = AcceptWord("CONSTRAINTS") || AcceptWord("RESTRICT");
                actions.Add(new DropColumnAction(column, ifColumnExists) { Cascade = cascade });
            }
            while (parenthesised ? AcceptSymbol(",") : AcceptListItem());
            if (parenthesised)
            {
                ExpectSymbol(")");
            }

            return;
        }

        if (AcceptWord("RENAME"))
        {
            if (AcceptWord("TO"))
            {
                actions.Add(new RenameTableAction(Identifier()));
                return;
            }

            // MySQL and MariaDB form: RENAME INDEX from TO to (KEY is a synonym).
            if (AcceptWord("INDEX") || AcceptWord("KEY"))
            {
                var indexFrom = Identifier();
                ExpectWord("TO");
                actions.Add(new RenameIndexAction(indexFrom, Identifier()));
                return;
            }

            if (AcceptWord("CONSTRAINT"))
            {
                var constraint = Identifier();
                ExpectWord("TO");
                actions.Add(new RenameConstraintAction(constraint, Identifier()));
                return;
            }

            AcceptWord("COLUMN");
            var from = Identifier();
            ExpectWord("TO");
            actions.Add(new RenameColumnAction(from, Identifier()));
            return;
        }

        if (AcceptWord("ALTER"))
        {
            AcceptWord("COLUMN");
            var altered = Identifier();
            actions.Add(IdentityOrStorageChange(altered) ?? AlterColumnAction(altered));
            return;
        }

        throw Error("Expected ADD, DROP, RENAME or ALTER after ALTER TABLE");
    }

    /// <summary>
    /// The change to one column: SET/DROP NOT NULL, SET/DROP DEFAULT, [SET DATA] TYPE, or the SQL Server form
    /// ALTER COLUMN name type [NULL | NOT NULL].
    /// </summary>
    /// <summary>One column or constraint of ADD.</summary>
    private void AddItem(string table, List<AlterAction> actions)
    {
        if (AcceptWord("CONSTRAINT"))
        {
            var name = Identifier();
            actions.Add(ConstraintAction(table, name));
            return;
        }

        if (IsWord("PRIMARY") || IsWord("FOREIGN") || IsWord("UNIQUE") || IsWord("CHECK") || IsWord("EXCLUDE"))
        {
            actions.Add(ConstraintAction(table, null));
            return;
        }

        // MySQL: ADD INDEX | KEY [name] (columns).
        if (AcceptIndexKeyword())
        {
            actions.Add(new AddIndexAction(KeyedIndex(table, unique: false)));
            return;
        }

        AcceptWord("COLUMN");
        var ifNotExists = AcceptIfNotExists();
        var parts = new TableParts(table);
        ColumnDefinition(parts);
        actions.Add(new AddColumnAction(parts.Columns[0], ifNotExists));
        actions.AddRange(parts.ForeignKeys.Select(fk => (AlterAction)new AddForeignKeyAction(fk)));
        actions.AddRange(parts.Indexes.Select(index => (AlterAction)new AddUniqueAction(index)));
        actions.AddRange(parts.Checks.Select(check => (AlterAction)new AddCheckAction(check)));
        if (parts.PrimaryKey is { } primaryKey)
        {
            actions.Add(new AddPrimaryKeyAction(primaryKey));
        }
    }

    private AlterAction AlterColumnAction(string column)
    {
        if (AcceptWord("SET"))
        {
            if (AcceptWord("NOT"))
            {
                ExpectWord("NULL");
                return new SetNotNullAction(column, true);
            }

            if (AcceptWord("NULL"))
            {
                return new SetNotNullAction(column, false);
            }

            if (AcceptWord("DEFAULT"))
            {
                var start = Peek().Start;
                var expr = Expression();
                return new SetDefaultAction(column, expr, _sql[start.._tokens[_index - 1].End]);
            }

            AcceptWord("DATA");
            ExpectWord("TYPE");
            return TypeChange(column);
        }

        if (AcceptWord("DROP"))
        {
            if (AcceptWord("NOT"))
            {
                ExpectWord("NULL");
                return new SetNotNullAction(column, false);
            }

            ExpectWord("DEFAULT");
            return new SetDefaultAction(column, null, null);
        }

        if (AcceptWord("TYPE"))
        {
            return TypeChange(column);
        }

        // SQL Server: ALTER COLUMN name type [NULL | NOT NULL]. A type name is required here.
        var typeText = TypeName();
        if (typeText.Length == 0)
        {
            throw Error("Expected SET, DROP or TYPE after ALTER COLUMN");
        }

        if (!StoreTypes.IsKnown(typeText))
        {
            throw NotSupported($"Column type '{typeText}' is not supported.");
        }

        if (AcceptWord("COLLATE"))
        {
            Identifier();
        }

        if (AcceptWord("NOT"))
        {
            ExpectWord("NULL");
            return new SetTypeAction(column, typeText, NotNull: true);
        }

        AcceptWord("NULL");
        return new SetTypeAction(column, typeText, NotNull: false);
    }

    /// <summary>[SET DATA] TYPE type [COLLATE name] [USING expression] [NULL | NOT NULL].</summary>
    private AlterAction TypeChange(string column)
    {
        var typeText = TypeName();
        if (!StoreTypes.IsKnown(typeText))
        {
            throw NotSupported($"Column type '{typeText}' is not supported.");
        }

        if (AcceptWord("COLLATE"))
        {
            Identifier();
        }

        var converted = AcceptWord("USING") ? Expression() : null;
        return new SetTypeAction(column, typeText, NotNull: null) { Using = converted };
    }

    /// <summary>The constraint of ADD [CONSTRAINT name] ..., after the optional name.</summary>
    private AlterAction ConstraintAction(string table, string? name)
    {
        // SQL Server: ADD [CONSTRAINT name] DEFAULT value FOR column.
        if (AcceptWord("DEFAULT"))
        {
            var start = Peek().Start;
            var value = Expression();
            var text = _sql[start.._tokens[_index - 1].End];
            ExpectWord("FOR");
            return new SetDefaultAction(Identifier(), value, text) { ConstraintName = name };
        }

        // PostgreSQL: ADD CONSTRAINT name UNIQUE USING INDEX index.
        if (IsWord("UNIQUE") && IsWord("USING", 1) && IsWord("INDEX", 2))
        {
            _index += 3;
            return new UsingIndexAction(Identifier(), name, Primary: false);
        }

        if (IsWord("EXCLUDE"))
        {
            return new AddExclusionAction(Exclusion(name ?? $"{table}_excl", table, _index));
        }

        if (AcceptWord("PRIMARY"))
        {
            ExpectWord("KEY");
            if (IsWord("USING") && IsWord("INDEX", 1))
            {
                _index += 2;
                return new UsingIndexAction(Identifier(), name, Primary: true);
            }

            _ = AcceptWord("CLUSTERED") || AcceptWord("NONCLUSTERED");
            return new AddPrimaryKeyAction(IdentifierList());
        }

        if (AcceptWord("FOREIGN"))
        {
            ExpectWord("KEY");
            var columns = IdentifierList();
            ExpectWord("REFERENCES");
            var foreignKey = References(columns);
            return new AddForeignKeyAction(name is null ? foreignKey : foreignKey with { Name = name });
        }

        if (AcceptWord("UNIQUE"))
        {
            // MySQL: UNIQUE [KEY | INDEX] [index_name] (columns).
            var keyName = AcceptIndexKeyword() ? OptionalIndexName() : null;
            var columns = IdentifierList();
            return new AddUniqueAction(new IndexDef(name ?? keyName ?? $"UQ_{table}_{string.Join("_", columns)}", columns, true, null));
        }

        if (AcceptWord("CHECK"))
        {
            ExpectSymbol("(");
            var start = Peek().Start;
            var expr = Expression();
            var sql = SourceSince(start).TrimEnd();
            ExpectSymbol(")");
            var generated = sql.Aggregate(0u, (hash, ch) => unchecked(hash * 31 + ch));
            return new AddCheckAction(new CheckDef(name ?? $"CK_{table}_{generated:x}", sql) { Expression = expr });
        }

        throw Error("Expected PRIMARY KEY, FOREIGN KEY, UNIQUE or CHECK after ADD");
    }

    private Statement Drop()
    {
        ExpectWord("DROP");
        if (AcceptWord("VIEW"))
        {
            var ifViewExists = AcceptIfExists();
            return new DropViewStmt(Identifier(), ifViewExists);
        }

        if (AcceptWord("PROCEDURE") || AcceptWord("PROC"))
        {
            var ifProcedureExists = AcceptIfExists();
            return new DropProcedureStmt(Identifier(), ifProcedureExists);
        }

        if (AcceptWord("TRIGGER"))
        {
            var ifTriggerExists = AcceptIfExists();
            var triggerName = Identifier();
            // MySQL and PostgreSQL name the table too: DROP TRIGGER name ON table.
            var triggerTable = AcceptWord("ON") ? Identifier() : null;
            return new DropTriggerStmt(triggerName, triggerTable, ifTriggerExists);
        }

        if (AcceptWord("TEMPORARY"))
        {
            // MySQL: DROP TEMPORARY TABLE drops an ordinary table name here too.
        }

        if (AcceptWord("INDEX"))
        {
            var ifIndexExists = AcceptIfExists();
            var indexName = Identifier();
            // SQL Server and MySQL name the table too: DROP INDEX name ON table.
            if (AcceptWord("ON"))
            {
                Identifier();
            }

            return new DropIndexStmt(indexName, ifIndexExists);
        }

        if (AcceptWord("SEQUENCE"))
        {
            var ifSequenceExists = AcceptIfExists();
            return new DropSequenceStmt(Identifier(), ifSequenceExists);
        }

        ExpectWord("TABLE");
        var ifExists = AcceptIfExists();
        var dropped = new DropTableStmt(Identifier(), ifExists);
        return _compatibility == RelationalInMemoryCompatibility.Oracle && AcceptWord("PURGE") ? dropped with { Purge = true } : dropped;
    }

    private PragmaStmt Pragma()
    {
        ExpectWord("PRAGMA");
        var name = Identifier();
        object? value = null;
        if (AcceptSymbol("="))
        {
            value = PragmaValue();
        }
        else if (AcceptSymbol("("))
        {
            value = PragmaValue();
            ExpectSymbol(")");
        }

        return new PragmaStmt(name, value);
    }

    private object PragmaValue()
    {
        var token = Advance();
        return token.Kind switch
        {
            TokenKind.Number => token.Value!,
            TokenKind.String => token.Text,
            TokenKind.Word => token.Text.ToUpperInvariant() switch
            {
                "ON" or "TRUE" => 1L,
                "OFF" or "FALSE" => 0L,
                _ => token.Text,
            },
            _ => throw Error("Unsupported PRAGMA value"),
        };
    }

    // ---- expressions ----

    /// <summary>Parses an expression: OR and XOR are the loosest operators.</summary>
    internal Expr Expression() => Or();

    private Expr Or()
    {
        var left = And();
        while (IsWord("OR") || IsWord("XOR"))
        {
            var op = Advance().Text.ToUpperInvariant();
            left = new BinaryOp(op, left, And());
        }

        return left;
    }

    private Expr And()
    {
        var left = Not();
        while (AcceptWord("AND"))
        {
            left = new BinaryOp("AND", left, Not());
        }

        return left;
    }

    private Expr Not()
    {
        if (AcceptWord("NOT"))
        {
            return new UnaryOp("NOT", Not());
        }

        return Comparison();
    }

    private Expr Comparison()
    {
        var left = Other();
        while (true)
        {
            if (AcceptWord("ISNULL"))
            {
                left = new IsNull(left, false);
                continue;
            }

            if (AcceptWord("NOTNULL"))
            {
                left = new IsNull(left, true);
                continue;
            }

            if (AcceptWord("IS"))
            {
                left = IsTail(left);
                continue;
            }

            var negatedForm = false;
            if (IsWord("NOT") && IsNegatableOperatorAhead())
            {
                _index++;
                negatedForm = true;
            }

            if (AcceptWord("IN"))
            {
                left = InTail(left, negatedForm);
                continue;
            }

            // SQLite's FTS5: table MATCH 'query' searches every column of the virtual table.
            if (left is ColumnRef matched && IsWord("MATCH") && _find?.Invoke("fts:" + matched.Column) is FtsDef fts)
            {
                _index++;
                var text = new Call("CONCAT_WS", [new Literal(" "), .. fts.Columns.Select(c => (Expr)new ColumnRef(null, c))], false, false);
                Expr found = new Call("CONTAINS", [text, Other()], false, false);
                left = negatedForm ? new UnaryOp("NOT", found) : found;
                continue;
            }

            if (AcceptWord("BETWEEN"))
            {
                var low = Other();
                ExpectWord("AND");
                var high = Other();
                left = new Between(left, low, high, negatedForm);
                continue;
            }

            if (TryPatternKeyword(out var kind))
            {
                var pattern = Other();
                Expr? escape = null;
                if (kind is not ("GLOB" or "REGEXP" or "REGEXP_CI") && AcceptWord("ESCAPE"))
                {
                    escape = Other();
                }

                left = new Like(left, pattern, escape, negatedForm, kind);
                continue;
            }

            if (AcceptWord("OVERLAPS"))
            {
                left = new BinaryOp("OVERLAPS", left, Other());
                continue;
            }

            if (negatedForm)
            {
                throw Error("Expected IN, BETWEEN or a pattern operator after NOT");
            }

            var op = Peek().Kind == TokenKind.Symbol ? Peek().Text : null;
            if (op is "~" or "~*" or "!~" or "!~*")
            {
                _index++;
                left = new Like(left, Other(), null, op.StartsWith('!'), op.EndsWith('*') ? "REGEXP_CI" : "REGEXP");
                continue;
            }

            if (op is "=" or "==" or "<>" or "!=" or "<" or "<=" or ">" or ">=" or "<=>")
            {
                _index++;
                if (op == "<=>")
                {
                    left = new BinaryOp("IS NOT DISTINCT FROM", left, Other());
                    continue;
                }

                var normalized = op switch { "==" => "=", "!=" => "<>", _ => op };
                if ((IsWord("ANY") || IsWord("SOME") || IsWord("ALL")) && IsSymbol("(", 1))
                {
                    var all = Advance().Text.Equals("ALL", StringComparison.OrdinalIgnoreCase);
                    ExpectSymbol("(");
                    if (StartsQuery())
                    {
                        var select = Query();
                        ExpectSymbol(")");
                        left = new Quantified(left, normalized, all, select, null);
                    }
                    else
                    {
                        var array = Expression();
                        ExpectSymbol(")");
                        left = new Quantified(left, normalized, all, null, array);
                    }

                    continue;
                }

                left = new BinaryOp(normalized, left, Other());
                continue;
            }

            return left;
        }
    }

    /// <summary>True when the word after NOT starts a negatable IN, BETWEEN or pattern operator.</summary>
    private bool IsNegatableOperatorAhead() =>
        IsWord("IN", 1) || IsWord("BETWEEN", 1) || IsWord("LIKE", 1) || IsWord("ILIKE", 1) || IsWord("GLOB", 1)
        || IsWord("REGEXP", 1) || IsWord("RLIKE", 1) || (IsWord("SIMILAR", 1) && IsWord("TO", 2));

    /// <summary>Consumes LIKE, ILIKE, GLOB, RLIKE, REGEXP or SIMILAR TO and returns the pattern kind.</summary>
    private bool TryPatternKeyword(out string kind)
    {
        if (AcceptWord("LIKE")) { kind = "LIKE"; return true; }
        if (AcceptWord("ILIKE")) { kind = "ILIKE"; return true; }
        if (AcceptWord("GLOB")) { kind = "GLOB"; return true; }

        // MySQL REGEXP and RLIKE match ignoring case under the default collation.
        if (AcceptWord("REGEXP") || AcceptWord("RLIKE")) { kind = "REGEXP_CI"; return true; }

        if (IsWord("SIMILAR") && IsWord("TO", 1))
        {
            _index += 2;
            kind = "SIMILAR";
            return true;
        }

        kind = string.Empty;
        return false;
    }

    /// <summary>The tail of IS: NULL, DISTINCT FROM, TRUE, FALSE or UNKNOWN, each optionally negated.</summary>
    private Expr IsTail(Expr left)
    {
        var negated = AcceptWord("NOT");
        if (AcceptWord("NULL"))
        {
            return new IsNull(left, negated);
        }

        if (AcceptWord("DISTINCT"))
        {
            ExpectWord("FROM");
            return new BinaryOp(negated ? "IS NOT DISTINCT FROM" : "IS DISTINCT FROM", left, Other());
        }

        if (AcceptWord("TRUE")) return new TruthTest(left, true, negated);
        if (AcceptWord("FALSE")) return new TruthTest(left, false, negated);
        if (AcceptWord("UNKNOWN")) return new TruthTest(left, null, negated);

        // SQLite: x IS y is a null-safe equality with any expression, and x IS NOT y its negation.
        if (IsSqliteSyntax)
        {
            return new BinaryOp(negated ? "IS DISTINCT FROM" : "IS NOT DISTINCT FROM", left, Other());
        }

        throw Error("Expected NULL, DISTINCT FROM, TRUE, FALSE or UNKNOWN after IS");
    }

    private Expr InTail(Expr operand, bool negated)
    {
        ExpectSymbol("(");
        if (StartsQuery() || StartsTableConstructor())
        {
            var subquery = Query();
            ExpectSymbol(")");
            return new InExpr(operand, null, subquery, negated);
        }

        var items = new List<Expr>();
        if (!IsSymbol(")"))
        {
            items.Add(Expression());
            while (AcceptSymbol(","))
            {
                items.Add(Expression());
            }
        }

        ExpectSymbol(")");
        if (operand is RowExpr row && items.Count > 0 && items.All(i => i is RowExpr other && other.Items.Count == row.Items.Count))
        {
            var any = items
                .Select(i => row.Items.Zip(((RowExpr)i).Items, (l, r) => (Expr)new BinaryOp("=", l, r)).Aggregate((l, r) => new BinaryOp("AND", l, r)))
                .Aggregate((l, r) => new BinaryOp("OR", l, r));
            return negated ? new UnaryOp("NOT", any) : any;
        }

        return new InExpr(operand, items, null, negated);
    }

    /// <summary>The operators that bind between comparisons and +/-: concatenation, bitwise, array and JSON operators.</summary>
    private static readonly HashSet<string> OtherOperators =
    [
        "||", "|", "&", "^", "#", "<<", ">>", "&&", "->", "->>", "#>", "#>>", "@>", "<@", "?", "?|", "?&", "@@",
    ];

    /// <summary>Concatenation and bitwise operators: looser than + and -, tighter than comparisons (PostgreSQL order).</summary>
    private Expr Other()
    {
        var left = Additive();
        while (Peek().Kind == TokenKind.Symbol && (OtherOperators.Contains(Peek().Text) || Peek().Text is "<->" or "<#>" || IsCosineOperator()))
        {
            var op = Advance().Text;
            // pgvector's distance operators.
            var metric = op switch { "<->" => "EUCLIDEAN", "<#>" => "DOT", "<=>" => "COSINE", _ => null };
            left = op == "@@" ? new Call("TS_MATCH", [left, Additive()], false, false)
                : metric is null ? new BinaryOp(op, left, Additive()) : new Call("VEC_DISTANCE_" + metric, [left, Additive()], false, false);
        }

        return left;
    }

    private Expr Additive()
    {
        var left = Multiplicative();
        while (IsSymbol("+") || IsSymbol("-"))
        {
            var op = Advance().Text;
            var right = Multiplicative();
            left = right is IntervalExpr later ? Shift(left, later, op == "-" ? -1 : 1)
                : left is IntervalExpr earlier && op == "+" ? Shift(right, earlier, 1)
                : new BinaryOp(op, left, right);
        }

        return left;
    }

    private Expr Multiplicative()
    {
        var left = Unary();
        while (IsSymbol("*") || IsSymbol("/") || IsSymbol("%") || IsWord("DIV") || IsWord("MOD"))
        {
            var token = Advance();
            var op = token.Kind == TokenKind.Word ? token.Text.ToUpperInvariant() : token.Text;
            left = new BinaryOp(op == "MOD" ? "%" : op, left, Unary());
        }

        return left;
    }

    private Expr Unary()
    {
        if (_inConnectBy && AcceptWord("PRIOR"))
        {
            return Unary() is ColumnRef prior ? new ColumnRef(null, "#prior." + prior.Column) : throw Error("PRIOR applies to a column");
        }

        if (AcceptSymbol("-"))
        {
            return new UnaryOp("-", Unary());
        }

        if (AcceptSymbol("+"))
        {
            return Unary();
        }

        if (AcceptSymbol("~"))
        {
            return new UnaryOp("~", Unary());
        }

        if (AcceptSymbol("!"))
        {
            return new UnaryOp("NOT", Unary());
        }

        return Postfix();
    }

    /// <summary>The PostgreSQL cast suffix: <c>value::type</c>.</summary>
    private Expr Postfix()
    {
        var expr = Primary();
        while (true)
        {
            if (IsWord("AT") && IsWord("TIME", 1) && IsWord("ZONE", 2))
            {
                _index += 3;
                expr = new Call("AT_TIME_ZONE", [expr, Primary()], false, false);
            }
            else if (AcceptSymbol("::"))
            {
                expr = new CastExpr(expr, TypeName());
            }
            else if (AcceptSymbol("["))
            {
                expr = Bracket(expr);
            }
            else if (AcceptWord("COLLATE"))
            {
                expr = new CollateExpr(expr, Identifier());
            }
            else if (IsXmlMethod())
            {
                // SQL Server's XML methods: xml.value(path, type), xml.query(path) and xml.exist(path).
                _index++;
                var method = Advance().Text.ToUpperInvariant();
                ExpectSymbol("(");
                var path = Expression();
                if (method == "VALUE")
                {
                    ExpectSymbol(",");
                    if (Expression() is not Literal { Value: string type })
                    {
                        throw Error("The type of .value() must be a string literal");
                    }

                    ExpectSymbol(")");
                    expr = new CastExpr(new Call("XML_VALUE", [expr, path], false, false), type);
                }
                else
                {
                    ExpectSymbol(")");
                    expr = new Call(method == "QUERY" ? "XML_QUERY" : "XML_EXISTS", [expr, path], false, false);
                }
            }
            else
            {
                return expr;
            }
        }
    }

    private bool IsXmlMethod() =>
        IsSymbol(".") && (IsWord("VALUE", 1) || IsWord("QUERY", 1) || IsWord("EXIST", 1)) && IsSymbol("(", 2);

    /// <summary>
    /// The target type of a CAST. The MySQL family casts to SIGNED [INTEGER] and UNSIGNED [INTEGER], which are read as
    /// BIGINT, and has no INT or INTEGER target: CAST(x AS INTEGER) is a syntax error there.
    /// </summary>
    private string CastTypeName()
    {
        var mysql = Dialect.IsMySqlFamily(_compatibility);
        if (mysql && (IsWord("SIGNED") || IsWord("UNSIGNED")))
        {
            var unsigned = Advance().Text.Equals("UNSIGNED", StringComparison.OrdinalIgnoreCase);
            AcceptWord("INTEGER");
            return unsigned ? "BIGINT UNSIGNED" : "BIGINT";
        }

        var name = TypeName();
        if (mysql && name.Split('(')[0].Trim().ToUpperInvariant() is "INT" or "INTEGER")
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.SyntaxError, "You have an error in your SQL syntax near 'INTEGER' in CAST. Use SIGNED or UNSIGNED.");
        }

        return name;
    }

    /// <summary>The exact value of a fractional number token such as 0.1, or null for an integer or a number too large for a decimal.</summary>
    private static decimal? ExactDecimalOf(Token token) =>
        token.Value is double && decimal.TryParse(token.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var exact)
            ? exact
            : null;

    private Expr Primary()
    {
        var token = Peek();
        switch (token.Kind)
        {
            case TokenKind.Number:
                _index++;
                return new Literal(token.Value, ExactDecimalOf(token));

            case TokenKind.String:
                _index++;
                return new Literal(token.Value);

            case TokenKind.Blob:
                _index++;
                return new Literal(token.Value);

            case TokenKind.Parameter:
                if (Assignment() is { } assignment)
                {
                    return assignment;
                }

                _index++;
                return new Parameter(token.Text);

            case TokenKind.Symbol when token.Text == "(":
                _index++;
                if (StartsQuery())
                {
                    var subquery = Query();
                    ExpectSymbol(")");
                    return new ScalarSubquery(subquery);
                }

                var inner = Expression();
                if (AcceptSymbol(","))
                {
                    var items = new List<Expr> { inner, Expression() };
                    while (AcceptSymbol(","))
                    {
                        items.Add(Expression());
                    }

                    ExpectSymbol(")");
                    return new RowExpr(items);
                }

                ExpectSymbol(")");
                // PostgreSQL reads a field of a composite value as (value).field.
                if (PostgresSyntax && IsSymbol(".") && Peek(1).Kind is TokenKind.Word or TokenKind.QuotedIdentifier)
                {
                    _index++;
                    return new Call("#FIELD", [inner, new Literal(Advance().Text)], false, false);
                }

                return inner;

            case TokenKind.Word:
                return UserAggregate(WordPrimary());

            case TokenKind.QuotedIdentifier:
                return ColumnOrCall();

            default:
                throw Error($"Unexpected '{token.Text}'");
        }
    }

    private Expr WordPrimary()
    {
        if (KeywordCall() is { } special)
        {
            return special;
        }

        var word = Peek().Text.ToUpperInvariant();
        switch (word)
        {
            case "ROW" when IsSymbol("(", 1):
                _index++;
                return RowConstructor();

            case "NULL":
                _index++;
                return new Literal(null);

            case "ARRAY" when IsSymbol("[", 1):
            {
                _index += 2;
                var items = new List<Expr>();
                if (!IsSymbol("]"))
                {
                    items.Add(Expression());
                    while (AcceptSymbol(","))
                    {
                        items.Add(Expression());
                    }
                }

                ExpectSymbol("]");
                return new ArrayExpr(items);
            }

            case "TRUE":
                _index++;
                return new Literal(1L);

            case "FALSE":
                _index++;
                return new Literal(0L);

            case "EXISTS":
                _index++;
                ExpectSymbol("(");
                var select = Query();
                ExpectSymbol(")");
                return new Exists(select, false);

            case "CASE":
                _index++;
                return Case();

            // Keywords that take no parentheses. With parentheses they are ordinary calls, read by ColumnOrCall.
            case "CURRENT_TIMESTAMP" or "CURRENT_DATE" or "CURRENT_TIME" or "LOCALTIMESTAMP" or "LOCALTIME" or "CURRENT_USER" or "SESSION_USER" or "CURRENT_ROLE" when !IsSymbol("(", 1):
                _index++;
                return new Call(word, [], false, false);

            // NEXT VALUE FOR sequence, the SQL standard form of NEXTVAL.
            case "NEXT" when IsWord("VALUE", 1) && IsWord("FOR", 2):
                _index += 3;
                return new Call("NEXTVAL", [new Literal(Identifier())], false, false);

            // EXTRACT(field FROM value), the SQL standard form of DATEPART.
            case "EXTRACT" when IsSymbol("(", 1):
            {
                _index += 2;
                var field = Identifier();
                ExpectWord("FROM");
                var source = Expression();
                ExpectSymbol(")");
                return new Call("EXTRACT", [new Literal(field), source], false, false);
            }

            // Typed literals: DATE '2024-01-31', TIME '10:00' and TIMESTAMP '2024-01-31 10:00:00'.
            case "DATE" or "TIME" or "TIMESTAMP" when Peek(1).Kind == TokenKind.String:
                _index++;
                return new Literal(Advance().Value);

            case "TRY_CAST" when IsSymbol("(", 1):
            {
                _index += 2;
                var tried = Expression();
                ExpectWord("AS");
                var triedType = TypeName();
                ExpectSymbol(")");
                return new CastExpr(tried, triedType, Try: true);
            }

            case "CONVERT" or "TRY_CONVERT" when IsSymbol("(", 1):
                return ConvertCall(word);

            case "CAST":
                _index++;
                ExpectSymbol("(");
                var operand = Expression();
                ExpectWord("AS");
                var typeName = CastTypeName();
                ExpectSymbol(")");
                return new CastExpr(operand, typeName);
        }

        return ColumnOrCall();
    }

    /// <summary>One frame bound: UNBOUNDED PRECEDING or FOLLOWING, CURRENT ROW, or an offset with PRECEDING or FOLLOWING.</summary>
    private WindowFrameBound FrameBound(bool start)
    {
        if (AcceptWord("UNBOUNDED"))
        {
            if (AcceptWord("PRECEDING"))
            {
                return start ? new WindowFrameBound("UNBOUNDED_PRECEDING", null) : throw Error("A frame cannot end at UNBOUNDED PRECEDING");
            }

            ExpectWord("FOLLOWING");
            return start ? throw Error("A frame cannot start at UNBOUNDED FOLLOWING") : new WindowFrameBound("UNBOUNDED_FOLLOWING", null);
        }

        if (AcceptWord("CURRENT"))
        {
            ExpectWord("ROW");
            return new WindowFrameBound("CURRENT", null);
        }

        var offset = Expression();
        if (AcceptWord("PRECEDING"))
        {
            return new WindowFrameBound("PRECEDING", offset);
        }

        ExpectWord("FOLLOWING");
        return new WindowFrameBound("FOLLOWING", offset);
    }

    /// <summary>Functions whose first argument is a date part written as a bare word, such as DATEADD(day, 1, d).</summary>
    private static readonly HashSet<string> DatePartFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "TIMESTAMPADD", "TIMESTAMPDIFF", "DATEPART", "DATE_PART", "DATE_TRUNC", "DATENAME", "DATETRUNC", "DATE_BUCKET",
    };

    private Expr ColumnOrCall()
    {
        if (OracleOuterColumn() is { } outer)
        {
            return outer;
        }

        // Inside ON DUPLICATE KEY UPDATE, VALUES(column) is a function call, though VALUES is otherwise a reserved word.
        // LEFT and RIGHT are join words, but followed by ( in an expression they are the string functions.
        // SQLite's like(pattern, text) and glob(pattern, text) are functions with the names of the operators.
        var name = _duplicateKeyUpdate && IsWord("VALUES") && IsSymbol("(", 1) ? Advance().Text
            : (IsWord("LEFT") || IsWord("RIGHT") || (IsSqliteSyntax && (IsWord("LIKE") || IsWord("GLOB")))) && IsSymbol("(", 1) ? Advance().Text
            : Identifier();
        // schema.function(...) and package.function(...). The XML methods keep their column, so they are left alone.
        if (IsSymbol(".") && IsSymbol("(", 2) && !_records.Contains(name)
            && !(IsWord("value", 1) || IsWord("query", 1) || IsWord("exist", 1) || IsWord("nodes", 1) || IsWord("modify", 1)) && !_collections.Contains(name))
        {
            _index++;
            var member = Identifier();
            name = name.ToUpperInvariant() is "DBO" or "PUBLIC" or "PG_CATALOG" or "SYS" ? member : name + "." + member;
        }

        name = Member(name);
        if (_collectionTypes.Contains(name) && AcceptSymbol("("))
        {
            var items = IsSymbol(")") ? [] : ExpressionList();
            ExpectSymbol(")");
            return new Call("COLLECTION_NEW", items, false, false);
        }

        if (VariableReference(name) is { } variable)
        {
            return variable;
        }

        if (AcceptSymbol("("))
        {
            if (XmlKeywordFunctions.Contains(name.ToUpperInvariant()))
            {
                return XmlCall(name.ToUpperInvariant());
            }

            var distinct = AcceptWord("DISTINCT");
            if (AcceptSymbol("*"))
            {
                ExpectSymbol(")");
                return FinishCall(new Call(name, [], distinct, Star: true));
            }

            // SQLite's count() with no argument counts the rows, as count(*) does.
            if (!distinct && _compatibility == RelationalInMemoryCompatibility.Sqlite && name.Equals("COUNT", StringComparison.OrdinalIgnoreCase) && IsSymbol(")"))
            {
                ExpectSymbol(")");
                return FinishCall(new Call(name, [], distinct, Star: true));
            }

            var args = new List<Expr>();
            if (!IsSymbol(")"))
            {
                if (IsKeyValueFunction(name))
                {
                    args = KeyValueArguments();
                }
                else
                {
                    args.Add(Expression());
                    while (AcceptSymbol(","))
                    {
                        args.Add(Expression());
                    }
                }
            }

            // STRING_AGG(x, ',' ORDER BY y) and ARRAY_AGG(x ORDER BY y), the PostgreSQL forms of WITHIN GROUP.
            var inner = IsWord("ORDER") && IsWord("BY", 1) && Evaluator.IsAggregateName(name) ? InnerOrder() : null;
            if (AcceptWord("SEPARATOR"))
            {
                args.Add(Expression());
            }

            ExpectSymbol(")");
            StrideAsText(name, args);
            if (_duplicateKeyUpdate && string.Equals(name, "VALUES", StringComparison.OrdinalIgnoreCase)
                && args is [ColumnRef { Table: null } proposed])
            {
                return new ColumnRef("excluded", proposed.Column);
            }

            if (DateArithmetic(name, args) is { } shifted)
            {
                return shifted;
            }

            if (DatePartFunctions.Contains(name) && args.Count > 0 && args[0] is ColumnRef { Table: null } part
                && !(args.Count == 2 && name.Equals("DATEDIFF", StringComparison.OrdinalIgnoreCase)))
            {
                args[0] = new Literal(part.Column);
            }

            return FinishCall(new Call(name, args, distinct, Star: false, WithinGroup: inner));
        }

        if (IsXmlMethod())
        {
            return new ColumnRef(null, name);
        }

        if (AcceptSymbol("."))
        {
            return new ColumnRef(name, Identifier());
        }

        return new ColumnRef(null, name);
    }

    /// <summary>The XML functions whose arguments use keywords (DOCUMENT, NAME, AS, PASSING) rather than plain expressions.</summary>
    private static readonly HashSet<string> XmlKeywordFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "XMLPARSE", "XMLSERIALIZE", "XMLELEMENT", "XMLFOREST", "XMLEXISTS", "XMLQUERY",
    };

    /// <summary>
    /// Reads the arguments of an XML function whose keywords the generic argument list cannot read. The opening parenthesis is
    /// already consumed. XMLELEMENT's attributes become marker-led triples that XmlFunctions reads back.
    /// </summary>
    private Expr XmlCall(string name)
    {
        var args = new List<Expr>();
        switch (name)
        {
            case "XMLPARSE" or "XMLSERIALIZE":
                if (!AcceptWord("DOCUMENT"))
                {
                    AcceptWord("CONTENT");
                }

                args.Add(Expression());
                if (name == "XMLSERIALIZE" && AcceptWord("AS"))
                {
                    TypeName();
                }

                break;

            case "XMLELEMENT":
                ExpectWord("NAME");
                args.Add(new Literal(Identifier()));
                while (AcceptSymbol(","))
                {
                    if (IsWord("XMLATTRIBUTES") && IsSymbol("(", 1))
                    {
                        _index += 2;
                        do
                        {
                            var value = Expression();
                            ExpectWord("AS");
                            args.Add(new Literal(XmlFunctions.AttributeMarker));
                            args.Add(new Literal(Identifier()));
                            args.Add(value);
                        }
                        while (AcceptSymbol(","));
                        ExpectSymbol(")");
                    }
                    else
                    {
                        args.Add(Expression());
                    }
                }

                break;

            case "XMLFOREST":
                do
                {
                    var value = Expression();
                    ExpectWord("AS");
                    args.Add(new Literal(Identifier()));
                    args.Add(value);
                }
                while (AcceptSymbol(","));
                break;

            default:
                // XMLEXISTS and XMLQUERY: path PASSING [BY VALUE | BY REF] document [RETURNING CONTENT].
                args.Add(Expression());
                ExpectWord("PASSING");
                if (AcceptWord("BY"))
                {
                    if (!AcceptWord("VALUE"))
                    {
                        ExpectWord("REF");
                    }
                }

                args.Add(Expression());
                if (name == "XMLQUERY" && AcceptWord("RETURNING"))
                {
                    if (!AcceptWord("CONTENT"))
                    {
                        ExpectWord("SEQUENCE");
                    }
                }

                break;
        }

        ExpectSymbol(")");
        return new Call(name, args, false, false);
    }

    /// <summary>
    /// The clauses that may follow a function call: FILTER (WHERE ...) and WITHIN GROUP (ORDER BY ...) on aggregates, then
    /// OVER (...) for a window function.
    /// </summary>
    private Expr FinishCall(Call call)
    {
        if (IsWord("FILTER") && IsSymbol("(", 1))
        {
            if (!Evaluator.IsAggregateName(call.Name))
            {
                throw Error("FILTER applies only to aggregate functions");
            }

            _index += 2;
            ExpectWord("WHERE");
            var condition = Expression();
            ExpectSymbol(")");
            call = call with { Filter = condition };
        }

        if (IsWord("WITHIN") && IsWord("GROUP", 1))
        {
            if (!Evaluator.IsAggregateName(call.Name))
            {
                throw Error("WITHIN GROUP applies only to aggregate functions");
            }

            _index += 2;
            ExpectSymbol("(");
            ExpectWord("ORDER");
            ExpectWord("BY");
            call = call with { WithinGroup = OrderItems() };
            ExpectSymbol(")");
        }

        if (!AcceptWord("OVER"))
        {
            return call;
        }

        return WindowOver(call);
    }

    private Expr Case()
    {
        Expr? operand = IsWord("WHEN") ? null : Expression();
        var whens = new List<(Expr When, Expr Then)>();
        while (AcceptWord("WHEN"))
        {
            var when = Expression();
            ExpectWord("THEN");
            whens.Add((when, Expression()));
        }

        Expr? elseExpr = AcceptWord("ELSE") ? Expression() : null;
        ExpectWord("END");
        if (whens.Count == 0)
        {
            throw Error("CASE needs at least one WHEN");
        }

        return new CaseExpr(operand, whens, elseExpr);
    }
}
