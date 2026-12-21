namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Recursive-descent parser for the SQL dialect the engine executes.</summary>
internal sealed class Parser
{
    // Words that end an expression or a select item, so they are never taken as an implicit alias.
    private static readonly HashSet<string> ClauseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "OFFSET", "JOIN", "INNER", "LEFT", "RIGHT",
        "CROSS", "OUTER", "ON", "UNION", "RETURNING", "AND", "OR", "NOT", "THEN", "WHEN", "ELSE", "END",
        "SET", "VALUES", "AS", "ESCAPE", "IS", "IN", "LIKE", "BETWEEN", "ASC", "DESC", "COLLATE", "FETCH", "ROWS",
    };

    private readonly List<Token> _tokens;
    private readonly RelationalInMemoryCompatibility _compatibility;
    private int _index;

    private Parser(string sql, RelationalInMemoryCompatibility compatibility)
    {
        _compatibility = compatibility;
        _tokens = new Lexer(sql, compatibility).Tokenize();
    }

    /// <summary>Parses one statement written in the dialect. A trailing semicolon is allowed.</summary>
    public static Statement ParseStatement(string sql, RelationalInMemoryCompatibility compatibility)
    {
        var parser = new Parser(sql, compatibility);
        var statement = parser.Statement();
        parser.AcceptSymbol(";");
        parser.ExpectEnd();
        return statement;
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
        if (IsWord("SELECT"))
        {
            return Select();
        }

        if (IsWord("INSERT"))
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

        if (IsWord("CREATE"))
        {
            return Create();
        }

        if (IsWord("DROP"))
        {
            return Drop();
        }

        if (IsWord("ALTER"))
        {
            throw NotSupported("ALTER is not supported.");
        }

        if (IsWord("PRAGMA"))
        {
            return Pragma();
        }

        if (AcceptWord("BEGIN"))
        {
            AcceptWord("DEFERRED");
            AcceptWord("IMMEDIATE");
            AcceptWord("EXCLUSIVE");
            AcceptWord("TRANSACTION");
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
            AcceptWord("TRANSACTION");
            return new TransactionStmt("COMMIT", null, null);
        }

        if (AcceptWord("ROLLBACK"))
        {
            AcceptWord("TRANSACTION");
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

        throw Error($"Unsupported statement starting with '{Peek().Text}'");
    }

    private SelectStmt Select()
    {
        ExpectWord("SELECT");
        var distinct = AcceptWord("DISTINCT");
        if (!distinct)
        {
            AcceptWord("ALL");
        }

        var items = new List<SelectItem> { SelectItem() };
        while (AcceptSymbol(","))
        {
            items.Add(SelectItem());
        }

        FromSource? from = null;
        var joins = new List<JoinClause>();
        if (AcceptWord("FROM"))
        {
            from = Source();
            while (true)
            {
                var kind = JoinKind();
                if (kind is null)
                {
                    break;
                }

                var source = Source();
                Expr? on = null;
                if (kind != "CROSS")
                {
                    ExpectWord("ON");
                    on = Expression();
                }

                joins.Add(new JoinClause(kind, source, on));
            }
        }

        Expr? where = AcceptWord("WHERE") ? Expression() : null;

        var groupBy = new List<Expr>();
        if (AcceptWord("GROUP"))
        {
            ExpectWord("BY");
            groupBy.Add(Expression());
            while (AcceptSymbol(","))
            {
                groupBy.Add(Expression());
            }
        }

        Expr? having = AcceptWord("HAVING") ? Expression() : null;

        var orderBy = new List<OrderItem>();
        if (AcceptWord("ORDER"))
        {
            ExpectWord("BY");
            do
            {
                var expr = Expression();
                var desc = AcceptWord("DESC");
                AcceptWord("ASC");
                orderBy.Add(new OrderItem(expr, desc));
            }
            while (AcceptSymbol(","));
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

                ExpectWord("ONLY");
            }
        }

        return new SelectStmt(distinct, items, from, joins, where, groupBy, having, orderBy, limit, offset);
    }

    private string? JoinKind()
    {
        if (AcceptSymbol(","))
        {
            return "CROSS";
        }

        if (AcceptWord("JOIN"))
        {
            return "INNER";
        }

        if (AcceptWord("INNER"))
        {
            ExpectWord("JOIN");
            return "INNER";
        }

        if (AcceptWord("CROSS"))
        {
            ExpectWord("JOIN");
            return "CROSS";
        }

        if (AcceptWord("LEFT"))
        {
            AcceptWord("OUTER");
            ExpectWord("JOIN");
            return "LEFT";
        }

        return null;
    }

    private SelectItem SelectItem()
    {
        if (AcceptSymbol("*"))
        {
            return new SelectItem(null, null, Star: true, StarTable: null);
        }

        if ((Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier) && IsSymbol(".", 1) && IsSymbol("*", 2))
        {
            var table = Identifier();
            _index += 2;
            return new SelectItem(null, null, Star: true, StarTable: table);
        }

        var expr = Expression();
        string? alias = null;
        if (AcceptWord("AS"))
        {
            alias = Identifier();
        }
        else if (Peek().Kind == TokenKind.QuotedIdentifier || (Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text)))
        {
            alias = Identifier();
        }

        return new SelectItem(expr, alias, Star: false, StarTable: null);
    }

    private FromSource Source()
    {
        if (AcceptSymbol("("))
        {
            var subquery = Select();
            ExpectSymbol(")");
            AcceptWord("AS");
            return new FromSource(null, subquery, Identifier());
        }

        var table = Identifier();
        string alias = table;
        if (AcceptWord("AS"))
        {
            alias = Identifier();
        }
        else if (Peek().Kind == TokenKind.QuotedIdentifier || (Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text)))
        {
            alias = Identifier();
        }

        return new FromSource(table, null, alias);
    }

    private InsertStmt Insert()
    {
        ExpectWord("INSERT");
        ExpectWord("INTO");
        var table = Identifier();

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

        if (AcceptWord("DEFAULT"))
        {
            ExpectWord("VALUES");
            return new InsertStmt(table, columns, [[]], Returning());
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

        return new InsertStmt(table, columns, rows, Returning());
    }

    private UpdateStmt Update()
    {
        ExpectWord("UPDATE");
        var table = Identifier();
        var alias = AcceptWord("AS") ? Identifier() : null;
        ExpectWord("SET");
        var sets = new List<(string, Expr)>();
        do
        {
            var column = Identifier();
            ExpectSymbol("=");
            sets.Add((column, Expression()));
        }
        while (AcceptSymbol(","));

        var where = AcceptWord("WHERE") ? Expression() : null;
        return new UpdateStmt(table, alias, sets, where, Returning());
    }

    private DeleteStmt Delete()
    {
        ExpectWord("DELETE");
        ExpectWord("FROM");
        var table = Identifier();
        var alias = AcceptWord("AS") ? Identifier() : null;
        var where = AcceptWord("WHERE") ? Expression() : null;
        return new DeleteStmt(table, alias, where, Returning());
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
        ExpectWord("CREATE");
        var unique = AcceptWord("UNIQUE");
        if (AcceptWord("INDEX"))
        {
            return CreateIndex(unique);
        }

        if (unique)
        {
            throw Error("Expected INDEX after UNIQUE");
        }

        if (IsWord("VIEW") || IsWord("TRIGGER") || IsWord("VIRTUAL") || IsWord("TEMP") || IsWord("TEMPORARY"))
        {
            throw NotSupported($"CREATE {Peek().Text.ToUpperInvariant()} is not supported.");
        }

        ExpectWord("TABLE");
        return CreateTable(AcceptIfNotExists());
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

    private CreateIndexStmt CreateIndex(bool unique)
    {
        var ifNotExists = AcceptIfNotExists();
        var name = Identifier();
        ExpectWord("ON");
        var table = Identifier();
        var columns = IdentifierList();
        string? filterSql = null;
        Expr? filter = null;
        if (AcceptWord("WHERE"))
        {
            var start = Peek().Start;
            filter = Expression();
            filterSql = SourceSince(start);
        }

        return new CreateIndexStmt(new IndexDef(name, columns, unique, filterSql) { Filter = filter }, table, ifNotExists);
    }

    /// <summary>The clauses of a CREATE TABLE statement, collected while they are read.</summary>
    private sealed class TableParts(string name)
    {
        public string Name { get; } = name;

        public List<ColumnDef> Columns { get; } = [];

        public string[]? PrimaryKey { get; set; }

        public List<ForeignKeyDef> ForeignKeys { get; } = [];

        public List<CheckDef> Checks { get; } = [];

        public List<IndexDef> Indexes { get; } = [];
    }

    private CreateTableStmt CreateTable(bool ifNotExists)
    {
        var parts = new TableParts(Identifier());
        ExpectSymbol("(");

        do
        {
            string? constraintName = null;
            if (AcceptWord("CONSTRAINT"))
            {
                constraintName = Identifier();
            }

            if (AcceptWord("PRIMARY"))
            {
                ExpectWord("KEY");
                SetPrimaryKey(parts, IdentifierList());
            }
            else if (AcceptWord("FOREIGN"))
            {
                ExpectWord("KEY");
                var fkColumns = IdentifierList();
                ExpectWord("REFERENCES");
                parts.ForeignKeys.Add(References(fkColumns));
            }
            else if (AcceptWord("UNIQUE"))
            {
                parts.Indexes.Add(new IndexDef(constraintName ?? UniqueName(parts), IdentifierList(), true, null));
            }
            else if (AcceptWord("CHECK"))
            {
                AddCheck(parts, constraintName);
            }
            else if (constraintName is not null)
            {
                throw Error("Expected PRIMARY KEY, FOREIGN KEY, UNIQUE or CHECK after CONSTRAINT");
            }
            else
            {
                ColumnDefinition(parts);
            }
        }
        while (AcceptSymbol(","));

        ExpectSymbol(")");

        // SQLite emulation: a single primary key declared with exactly the type INTEGER is the rowid alias, so a missing value is generated.
        if (_compatibility == RelationalInMemoryCompatibility.Sqlite && parts.PrimaryKey is [var keyColumn])
        {
            var position = parts.Columns.FindIndex(c => string.Equals(c.Name, keyColumn, StringComparison.OrdinalIgnoreCase));
            if (position >= 0 && string.Equals(parts.Columns[position].StoreType, "INTEGER", StringComparison.OrdinalIgnoreCase))
            {
                parts.Columns[position] = parts.Columns[position] with { Autoincrement = true };
            }
        }

        var definition = new TableDef(parts.Name, parts.Columns, parts.PrimaryKey, parts.ForeignKeys, parts.Checks, parts.Indexes);
        return new CreateTableStmt(definition, ifNotExists);
    }

    private void ColumnDefinition(TableParts parts)
    {
        var name = Identifier();
        var typeText = TypeName();

        var notNull = false;
        var autoincrement = false;
        var isPrimaryKey = false;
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
                // Oracle, Db2 and PostgreSQL: GENERATED {ALWAYS | BY DEFAULT} AS IDENTITY [(options)].
                if (!AcceptWord("ALWAYS"))
                {
                    ExpectWord("BY");
                    ExpectWord("DEFAULT");
                }

                ExpectWord("AS");
                ExpectWord("IDENTITY");
                SkipParenthesized();
                autoincrement = true;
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
                parts.ForeignKeys.Add(References([name]));
            }
            else if (AcceptWord("DEFAULT"))
            {
                throw NotSupported("DEFAULT values are not supported.");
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

        parts.Columns.Add(new ColumnDef(name, affinity, notNull, autoincrement, typeText, StoreTypes.MaxLengthOf(typeText)));
    }

    /// <summary>
    /// Reads the type of a column: one or more words (INTEGER, DOUBLE PRECISION, TIMESTAMP WITH TIME ZONE) and an
    /// optional argument list. The result is the type as written, with the arguments in one form: nvarchar(max).
    /// An empty string means the column has no type.
    /// </summary>
    private string TypeName()
    {
        var words = new List<string>();
        while (Peek().Kind == TokenKind.Word && !IsColumnConstraintWord())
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

        return text;
    }

    /// <summary>True when the word starts a column constraint rather than a type name.</summary>
    private bool IsColumnConstraintWord() =>
        IsWord("NOT") || IsWord("NULL") || IsWord("PRIMARY") || IsWord("CHECK") || IsWord("CONSTRAINT")
        || IsWord("UNIQUE") || IsWord("REFERENCES") || IsWord("DEFAULT") || IsWord("IDENTITY")
        || IsWord("AUTO_INCREMENT") || IsWord("AUTOINCREMENT") || IsWord("GENERATED");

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
    private ForeignKeyDef References(string[] columns)
    {
        var principal = Identifier();
        var principalColumns = IsSymbol("(") ? IdentifierList() : Array.Empty<string>();
        return new ForeignKeyDef(columns, principal, principalColumns, ForeignKeyAction());
    }

    private void AddCheck(TableParts parts, string? name)
    {
        ExpectSymbol("(");
        var start = Peek().Start;
        var expr = Expression();
        var sql = SourceSince(start).TrimEnd();
        ExpectSymbol(")");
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

    private ReferentialAction ForeignKeyAction()
    {
        var action = ReferentialAction.NoAction;
        while (AcceptWord("ON"))
        {
            var kind = Advance().Text.ToUpperInvariant();
            if (kind == "DELETE")
            {
                action = ReadAction();
            }
            else if (kind == "UPDATE")
            {
                ReadAction();
            }
            else
            {
                throw Error("Expected DELETE or UPDATE after ON");
            }
        }

        return action;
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

            throw Error("Only SET NULL is supported");
        }

        if (AcceptWord("NO"))
        {
            ExpectWord("ACTION");
            return ReferentialAction.NoAction;
        }

        throw Error("Unknown referential action");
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

    private Statement Drop()
    {
        ExpectWord("DROP");
        if (AcceptWord("INDEX"))
        {
            var ifIndexExists = AcceptIfExists();
            return new DropIndexStmt(Identifier(), ifIndexExists);
        }

        ExpectWord("TABLE");
        var ifExists = AcceptIfExists();
        return new DropTableStmt(Identifier(), ifExists);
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

    /// <summary>Parses an expression: OR is the loosest operator.</summary>
    internal Expr Expression() => Or();

    private Expr Or()
    {
        var left = And();
        while (AcceptWord("OR"))
        {
            left = new BinaryOp("OR", left, And());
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
        var left = Additive();
        while (true)
        {
            if (AcceptWord("IS"))
            {
                var negated = AcceptWord("NOT");
                ExpectWord("NULL");
                left = new IsNull(left, negated);
                continue;
            }

            var negatedForm = false;
            if (IsWord("NOT") && (IsWord("IN", 1) || IsWord("LIKE", 1) || IsWord("BETWEEN", 1)))
            {
                _index++;
                negatedForm = true;
            }

            if (AcceptWord("IN"))
            {
                left = InTail(left, negatedForm);
                continue;
            }

            if (AcceptWord("LIKE"))
            {
                var pattern = Additive();
                Expr? escape = AcceptWord("ESCAPE") ? Additive() : null;
                left = new Like(left, pattern, escape, negatedForm);
                continue;
            }

            if (AcceptWord("BETWEEN"))
            {
                var low = Additive();
                ExpectWord("AND");
                var high = Additive();
                left = new Between(left, low, high, negatedForm);
                continue;
            }

            if (negatedForm)
            {
                throw Error("Expected IN, LIKE or BETWEEN after NOT");
            }

            var op = Peek().Kind == TokenKind.Symbol ? Peek().Text : null;
            if (op is "=" or "==" or "<>" or "!=" or "<" or "<=" or ">" or ">=")
            {
                _index++;
                left = new BinaryOp(op switch { "==" => "=", "!=" => "<>", _ => op }, left, Additive());
                continue;
            }

            return left;
        }
    }

    private Expr InTail(Expr operand, bool negated)
    {
        ExpectSymbol("(");
        if (IsWord("SELECT"))
        {
            var subquery = Select();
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
        return new InExpr(operand, items, null, negated);
    }

    private Expr Additive()
    {
        var left = Multiplicative();
        while (IsSymbol("+") || IsSymbol("-"))
        {
            var op = Advance().Text;
            left = new BinaryOp(op, left, Multiplicative());
        }

        return left;
    }

    private Expr Multiplicative()
    {
        var left = Concat();
        while (IsSymbol("*") || IsSymbol("/") || IsSymbol("%"))
        {
            var op = Advance().Text;
            left = new BinaryOp(op, left, Concat());
        }

        return left;
    }

    private Expr Concat()
    {
        var left = Unary();
        while (AcceptSymbol("||"))
        {
            left = new BinaryOp("||", left, Unary());
        }

        return left;
    }

    private Expr Unary()
    {
        if (AcceptSymbol("-"))
        {
            return new UnaryOp("-", Unary());
        }

        if (AcceptSymbol("+"))
        {
            return Unary();
        }

        return Primary();
    }

    private Expr Primary()
    {
        var token = Peek();
        switch (token.Kind)
        {
            case TokenKind.Number:
                _index++;
                return new Literal(token.Value);

            case TokenKind.String:
                _index++;
                return new Literal(token.Value);

            case TokenKind.Blob:
                _index++;
                return new Literal(token.Value);

            case TokenKind.Parameter:
                _index++;
                return new Parameter(token.Text);

            case TokenKind.Symbol when token.Text == "(":
                _index++;
                if (IsWord("SELECT"))
                {
                    var subquery = Select();
                    ExpectSymbol(")");
                    return new ScalarSubquery(subquery);
                }

                var inner = Expression();
                ExpectSymbol(")");
                return inner;

            case TokenKind.Word:
                return WordPrimary();

            case TokenKind.QuotedIdentifier:
                return ColumnOrCall();

            default:
                throw Error($"Unexpected '{token.Text}'");
        }
    }

    private Expr WordPrimary()
    {
        var word = Peek().Text.ToUpperInvariant();
        switch (word)
        {
            case "NULL":
                _index++;
                return new Literal(null);

            case "TRUE":
                _index++;
                return new Literal(1L);

            case "FALSE":
                _index++;
                return new Literal(0L);

            case "EXISTS":
                _index++;
                ExpectSymbol("(");
                var select = Select();
                ExpectSymbol(")");
                return new Exists(select, false);

            case "CASE":
                _index++;
                return Case();

            case "CAST":
                _index++;
                ExpectSymbol("(");
                var operand = Expression();
                ExpectWord("AS");
                var typeName = Advance().Text;
                ExpectSymbol(")");
                return new CastExpr(operand, typeName);
        }

        return ColumnOrCall();
    }

    private Expr ColumnOrCall()
    {
        var name = Identifier();
        if (AcceptSymbol("("))
        {
            var distinct = AcceptWord("DISTINCT");
            if (AcceptSymbol("*"))
            {
                ExpectSymbol(")");
                return new Call(name, [], distinct, Star: true);
            }

            var args = new List<Expr>();
            if (!IsSymbol(")"))
            {
                args.Add(Expression());
                while (AcceptSymbol(","))
                {
                    args.Add(Expression());
                }
            }

            ExpectSymbol(")");
            return new Call(name, args, distinct, Star: false);
        }

        if (AcceptSymbol("."))
        {
            return new ColumnRef(name, Identifier());
        }

        return new ColumnRef(null, name);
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
