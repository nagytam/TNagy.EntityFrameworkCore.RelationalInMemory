namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Materialized views, CREATE TABLE AS, user types, domains, functions and schemas.</summary>
internal sealed partial class Parser
{
    private Statement? SchemaCreate(int startToken, bool orReplace)
    {
        if (AcceptWord("FUNCTION"))
        {
            return CreateFunction(startToken, orReplace);
        }

        if (IsWord("MATERIALIZED"))
        {
            _index++;
            ExpectWord("VIEW");
            var ifNotExists = AcceptIfNotExists();
            var name = Identifier();
            var queryStart = Peek().Start;
            ExpectWord("AS");
            var query = Query();
            // The stored text says IF NOT EXISTS: a restore runs it after the view's table has been created.
            return new CreateMaterializedViewStmt(name, query, ifNotExists, $"CREATE MATERIALIZED VIEW IF NOT EXISTS {name} {TextFrom(queryStart)}");
        }

        if (AcceptWord("SCHEMA"))
        {
            AcceptIfNotExists();
            Identifier();
            if (AcceptWord("AUTHORIZATION"))
            {
                Identifier();
            }

            // Schema names are part of the table name, so there is nothing to record.
            return new NoOpStmt("CREATE SCHEMA");
        }

        if (AcceptWord("TYPE"))
        {
            var name = Identifier();
            ExpectWord("AS");
            ExpectWord("ENUM");
            ExpectSymbol("(");
            var labels = new List<string>();
            do
            {
                var token = Advance();
                labels.Add(token.Kind == TokenKind.String ? (string)token.Value! : throw Error("An enum label must be a string"));
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
            var list = string.Join(", ", labels.Select(l => "'" + l.Replace("'", "''", StringComparison.Ordinal) + "'"));
            return new CreateTypeStmt(new UserTypeDef(name, "varchar(255)", false, $"VALUE IN ({list})", null, TextFrom(startToken)));
        }

        if (AcceptWord("DOMAIN"))
        {
            var name = Identifier();
            AcceptWord("AS");
            var baseType = TypeName();
            var notNull = false;
            string? check = null;
            string? defaultSql = null;
            var constraints = new List<(string Name, string Sql)>();
            while (Peek().Kind == TokenKind.Word)
            {
                if (AcceptWord("NOT"))
                {
                    ExpectWord("NULL");
                    notNull = true;
                }
                else if (AcceptWord("NULL"))
                {
                }
                else if (AcceptWord("DEFAULT"))
                {
                    var from = Peek().Start;
                    Expression();
                    defaultSql = SourceSince(from).TrimEnd();
                }
                else
                {
                    var constraint = AcceptWord("CONSTRAINT") ? Identifier() : null;

                    ExpectWord("CHECK");
                    ExpectSymbol("(");
                    var from = Peek().Start;
                    Expression();
                    var condition = SourceSince(from).TrimEnd();
                    ExpectSymbol(")");
                    check = check is null ? condition : $"({check}) AND ({condition})";
                    constraints.Add((constraint ?? $"{name}_check{(constraints.Count == 0 ? string.Empty : constraints.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))}", condition));
                }
            }

            return new CreateTypeStmt(new UserTypeDef(name, baseType, notNull, check, defaultSql, TextFrom(startToken)) { IsDomain = true, Constraints = constraints });
        }

        return null;
    }

    private Statement? CreateTableAs(bool ifNotExists)
    {
        // CREATE TABLE name AS query, with optional parentheses around the query.
        if (!(Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier && IsWord("AS", 1) && (IsWord("SELECT", 2) || IsWord("WITH", 2) || IsSymbol("(", 2))))
        {
            return null;
        }

        var name = Identifier();
        ExpectWord("AS");
        return new CreateTableAsStmt(name, Query(), ifNotExists);
    }

    private Statement? SchemaDrop()
    {
        var kind = Peek(1).Kind == TokenKind.Word ? Peek(1).Text.ToUpperInvariant() : string.Empty;
        if (kind is not ("TYPE" or "DOMAIN" or "FUNCTION" or "MATERIALIZED" or "SCHEMA"))
        {
            return null;
        }

        _index += 2;
        if (kind == "MATERIALIZED")
        {
            ExpectWord("VIEW");
        }

        var ifExists = AcceptIfExists();
        var name = Identifier();
        if (IsSymbol("("))
        {
            SkipParentheses();
        }

        if (!AcceptWord("CASCADE"))
        {
            AcceptWord("RESTRICT");
        }

        return kind == "SCHEMA" ? new NoOpStmt("DROP SCHEMA") : new DropObjectStmt(kind, name, ifExists);
    }

    /// <summary>
    /// CREATE FUNCTION name(params) RETURNS type, with the body as AS 'text' (or $$text$$), RETURN expression, or SQL Server's
    /// AS BEGIN RETURN expression END.
    /// </summary>
    private CreateFunctionStmt CreateFunction(int startToken, bool orReplace)
    {
        var name = _package + Identifier();
        var parameters = new List<string>();
        var defaults = new List<Expr?>();
        // Oracle leaves the parentheses out when there are no parameters.
        var parenthesised = AcceptSymbol("(");
        while (parenthesised && !AcceptSymbol(")"))
        {
            _ = AcceptWord("IN");
            var token = Advance();
            parameters.Add(token.Text);
            _ = AcceptWord("IN");
            TypeName();
            var assigned = AcceptSymbol(":");
            defaults.Add(AcceptSymbol("=") || AcceptWord("DEFAULT") ? Expression() : assigned ? throw Error("Expected := value") : null);
            AcceptSymbol(",");
        }

        if (!AcceptWord("RETURN"))
        {
            ExpectWord("RETURNS");
        }

        if (IsWord("TABLE") && !IsSymbol("(", 1))
        {
            _index++;
            return InlineTableFunction(startToken, name, parameters, orReplace);
        }

        List<string>? columns = null;
        if (IsWord("TABLE") && IsSymbol("(", 1))
        {
            _index += 2;
            columns = [];
            do
            {
                columns.Add(Identifier());
                TypeName();
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
        }
        else if (AcceptWord("SETOF"))
        {
            columns = [name[(name.LastIndexOf('.') + 1)..]];
        }

        while (Peek().Kind == TokenKind.Word && !IsWord("AS") && !IsWord("LANGUAGE") && !IsWord("RETURN") && !IsWord("IMMUTABLE") && !IsWord("STABLE")
            && !IsWord("VOLATILE") && !IsWord("DETERMINISTIC") && !IsWord("BEGIN") && !IsWord("IS"))
        {
            _index++;
        }

        if (IsSymbol("("))
        {
            SkipParentheses();
        }

        string? body = null;
        while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
        {
            if (AcceptWord("LANGUAGE"))
            {
                var language = Advance().Text;
                if (!language.Equals("sql", StringComparison.OrdinalIgnoreCase) && !language.Equals("plpgsql", StringComparison.OrdinalIgnoreCase))
                {
                    throw NotSupported($"Functions in {language} are not supported.");
                }
            }
            else if (AcceptWord("IMMUTABLE") || AcceptWord("STABLE") || AcceptWord("VOLATILE") || AcceptWord("DETERMINISTIC") || AcceptWord("STRICT"))
            {
            }
            else if (IsWord("NOT") && IsWord("DETERMINISTIC", 1))
            {
                _index += 2;
            }
            else if (IsWord("AS") && Peek(1).Kind == TokenKind.String)
            {
                _index++;
                body = (string)Advance().Value!;
            }
            else if (AcceptWord("IS") || AcceptWord("AS"))
            {
                // PL/SQL: the declarations stand between IS and BEGIN, without the word DECLARE.
                var from = Peek().Start;
                DeclareVariables(parameters);
                var declared = !IsWord("BEGIN") && !IsWord("DECLARE") && !IsWord("RETURN");
                if (IsWord("RETURN"))
                {
                    continue;
                }

                while (declared && !IsWord("BEGIN"))
                {
                    Declaration();
                    ExpectSymbol(";");
                }

                Block();
                body = (declared ? "DECLARE " : "") + SourceSince(from).TrimEnd();
                break;
            }
            else if (IsWord("DECLARE") || (IsWord("BEGIN") && !IsWord("RETURN", 1)))
            {
                // A MySQL or Oracle block written in place. Its parameters are variables while it is read.
                var from = Peek().Start;
                DeclareVariables(parameters);
                Block();
                body = SourceSince(from).TrimEnd();
            }
            else if (IsWord("BEGIN") || IsWord("RETURN"))
            {
                var block = AcceptWord("BEGIN");
                ExpectWord("RETURN");
                var from = Peek().Start;
                Expression();
                body = "RETURN " + SourceSince(from).TrimEnd();
                if (block)
                {
                    AcceptSymbol(";");
                    ExpectWord("END");
                }
            }
            else
            {
                throw Error($"Unexpected '{Peek().Text}' in CREATE FUNCTION");
            }
        }

        return body is null
            ? throw Error("CREATE FUNCTION needs a body")
            : new CreateFunctionStmt(name, parameters, body, TextFrom(startToken), orReplace)
            {
                Defaults = defaults.Any(d => d is not null) ? defaults : null,
                Columns = columns,
            };
    }

    /// <summary>
    /// PRIMARY KEY or UNIQUE (columns, period WITHOUT OVERLAPS), written as an exclusion constraint over the columns and the
    /// period. False when the list is an ordinary one.
    /// </summary>
    private bool TemporalKey(TableParts parts, string? name)
    {
        var k = 0;
        while (Peek(k).Kind != TokenKind.End && !IsSymbol(")", k) && !IsWord("OVERLAPS", k))
        {
            k++;
        }

        if (!IsWord("OVERLAPS", k))
        {
            return false;
        }

        ExpectSymbol("(");
        var columns = new List<string>();
        string? period = null;
        do
        {
            var column = Identifier();
            if (AcceptWord("WITHOUT"))
            {
                ExpectWord("OVERLAPS");
                period = column;
            }
            else
            {
                columns.Add(column);
            }
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        if (period is null || !parts.Periods.TryGetValue(period, out var bounds))
        {
            throw NotSupported("WITHOUT OVERLAPS needs a PERIOD FOR declared earlier in the table.");
        }

        var elements = columns.Select(c => ((Expr)new ColumnRef(null, c), (string?)"=")).ToList();
        elements.Add((new ColumnRef(null, bounds[0]), "period from"));
        elements.Add((new ColumnRef(null, bounds[1]), "period to"));
        var constraint = name ?? $"{parts.Name}_period{_exclusions.Count + 1}";
        var clause = string.Join(", ", columns.Select(c => c + " WITH =").Append($"PERIOD ({bounds[0]}, {bounds[1]}) WITH &&"));
        _exclusions.Add(new CreateExclusionStmt(
            new ExclusionDef(constraint, parts.Name, elements, null, $"ALTER TABLE {parts.Name} ADD CONSTRAINT {constraint} EXCLUDE ({clause})"), false));
        return true;
    }

    // ---- temporary tables, expression indexes and exclusion constraints ----

    private readonly List<CreateExclusionStmt> _exclusions = [];

    /// <summary>CREATE [GLOBAL | LOCAL] TEMPORARY TABLE, after CREATE; null when the next words are something else.</summary>
    private Statement? TempTable()
    {
        var start = _index;
        _ = AcceptWord("GLOBAL") || AcceptWord("LOCAL");
        var temporary = AcceptWord("TEMP") || AcceptWord("TEMPORARY");
        // UNLOGGED tables differ only in durability, which an in-memory database does not have.
        var unlogged = !temporary && AcceptWord("UNLOGGED");
        if (!(temporary || unlogged) || !AcceptWord("TABLE"))
        {
            _index = start;
            return null;
        }

        var ifNotExists = AcceptIfNotExists();
        var name = Peek().Text;
        var onCommit = "PRESERVE";
        var create = CreateTableAs(ifNotExists);
        if (create is null)
        {
            create = CreateTable(ifNotExists);
            name = ((CreateTableStmt)create).Definition.Name;
        }

        if (IsWord("ON") && IsWord("COMMIT", 1))
        {
            _index += 2;
            onCommit = Advance().Text.ToUpperInvariant();
            _ = AcceptWord("ROWS");
        }

        return unlogged ? create : new CreateTempStmt(create, name, onCommit, ifNotExists);
    }

    /// <summary>True when the parenthesised list of CREATE INDEX holds something other than column names.</summary>
    private bool IsExpressionIndex()
    {
        if (!IsSymbol("("))
        {
            return false;
        }

        for (var k = 1; ;)
        {
            if (Peek(k).Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier))
            {
                return true;
            }

            k++;
            while (Peek(k).Kind == TokenKind.Word)
            {
                k++;
            }

            if (IsSymbol(")", k))
            {
                return false;
            }

            if (!IsSymbol(",", k))
            {
                return true;
            }

            k++;
        }
    }

    private CreateExclusionStmt ExpressionIndex(string name, string table, bool unique, bool ifNotExists)
    {
        ExpectSymbol("(");
        var elements = new List<(Expr Expression, string? Operator)>();
        do
        {
            elements.Add((Expression(), unique ? "=" : null));
            _ = AcceptWord("ASC") || AcceptWord("DESC");
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        AcceptIndexMethod();
        var filter = AcceptWord("WHERE") ? Expression() : null;
        return new CreateExclusionStmt(new ExclusionDef(name, table, elements, filter, _sql[_statementStart.._tokens[_index - 1].End].Trim()), ifNotExists);
    }

    /// <summary>EXCLUDE [USING method] (element WITH operator, ...) [WHERE (condition)].</summary>
    private CreateExclusionStmt Exclusion(string name, string table, int constraintStart)
    {
        ExpectWord("EXCLUDE");
        AcceptIndexMethod();
        ExpectSymbol("(");
        var elements = new List<(Expr Expression, string? Operator)>();
        do
        {
            if (IsWord("PERIOD") && IsSymbol("(", 1))
            {
                // PERIOD (from, to) WITH &&: two rows conflict when their half-open periods overlap.
                _index++;
                var bounds = IdentifierList();
                ExpectWord("WITH");
                _index++;
                elements.Add((new ColumnRef(null, bounds[0]), "period from"));
                elements.Add((new ColumnRef(null, bounds[1]), "period to"));
                continue;
            }

            var expression = Additive();
            ExpectWord("WITH");
            elements.Add((expression, Advance().Text));
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        var filter = AcceptWord("WHERE") ? Expression() : null;
        var clause = _sql[_tokens[constraintStart].Start.._tokens[_index - 1].End];
        return new CreateExclusionStmt(new ExclusionDef(name, table, elements, filter, $"ALTER TABLE {table} ADD CONSTRAINT {name} {clause}"), false);
    }
}
