namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Further forms of CREATE TABLE and ALTER TABLE, ALTER SCHEMA, ALTER POLICY and SQL Server's security policies.</summary>
internal sealed partial class Parser
{
    private bool IsMySqlFamily =>
        _compatibility is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb;

    /// <summary>Reads to the end of the statement, or to the next comma outside parentheses when a list continues there.</summary>
    private void SkipClause()
    {
        var depth = 0;
        while (Peek().Kind != TokenKind.End && !IsSymbol(";") && !(depth == 0 && IsSymbol(",")))
        {
            depth += IsSymbol("(") ? 1 : IsSymbol(")") ? -1 : 0;
            _index++;
        }
    }

    // ---- CREATE TABLE ----

    /// <summary>The source of LIKE, with PostgreSQL's INCLUDING and EXCLUDING options.</summary>
    private LikeClause Like(int position)
    {
        var source = ObjectName();
        // MySQL copies everything but foreign keys. PostgreSQL copies columns and NOT NULL unless told otherwise.
        var options = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (IsMySqlFamily)
        {
            options.Add("ALL");
        }

        while (IsWord("INCLUDING") || IsWord("EXCLUDING"))
        {
            var include = Advance().Text.Equals("INCLUDING", StringComparison.OrdinalIgnoreCase);
            var option = Advance().Text.ToUpperInvariant();
            string[] all = ["DEFAULTS", "IDENTITY", "GENERATED", "CONSTRAINTS", "INDEXES"];
            foreach (var one in option == "ALL" ? all : [option])
            {
                if (include)
                {
                    options.Add(one);
                }
                else
                {
                    options.Remove(one);
                }
            }
        }

        bool Has(string option) => options.Contains("ALL") || options.Contains(option);
        return new LikeClause(source, position, Has("DEFAULTS"), Has("IDENTITY"), Has("GENERATED"), Has("CONSTRAINTS"), Has("INDEXES"));
    }

    /// <summary>What may follow a primary or unique key and changes only when it is checked, which here is at once.</summary>
    private void SkipConstraintTiming()
    {
        while (true)
        {
            if (IsWord("NOT") && (IsWord("DEFERRABLE", 1) || IsWord("VALID", 1)))
            {
                _notValid |= IsWord("VALID", 1);
                _index += 2;
            }
            else if (IsWord("INITIALLY"))
            {
                _initiallyDeferred = IsWord("DEFERRED", 1);
                _deferrable |= _initiallyDeferred;
                _index += 2;
            }
            else if (AcceptWord("DEFERRABLE"))
            {
                _deferrable = true;
            }
            else if (AcceptWord("DISABLE"))
            {
                _disabled = true;
            }
            else if (IsWord("ENABLE") && IsWord("NOVALIDATE", 1))
            {
                _notValid = true;
                _index += 2;
            }
            else
            {
                return;
            }
        }
    }

    /// <summary>Storage options after a table's parentheses, which change no result.</summary>
    private void SkipStorageOptions()
    {
        while (true)
        {
            if (IsWord("WITH") && IsSymbol("(", 1) && !IsWord("SYSTEM_VERSIONING", 2) && !IsWord("LEDGER", 2))
            {
                _index++;
                SkipParentheses();
            }
            else if (IsWord("TABLESPACE") || IsWord("TEXTIMAGE_ON") || (IsWord("ON") && !IsWord("COMMIT", 1) && Peek(1).Kind != TokenKind.End))
            {
                _index += 2;
                if (SqlServerSyntax && IsSymbol("("))
                {
                    SkipParentheses();
                }
            }
            else if (IsWord("PARTITION") && IsWord("BY", 1) && !PostgresSyntax)
            {
                // The inline partitions of other databases only say where rows are stored.
                while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
                {
                    _index++;
                }
            }
            else
            {
                return;
            }
        }
    }

    // ---- ALTER TABLE ----

    private static readonly HashSet<string> AlterVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADD", "DROP", "RENAME", "ALTER", "MODIFY", "CHANGE", "SET", "RESET", "OWNER", "WITH", "CHECK", "NOCHECK", "VALIDATE", "REBUILD",
        "ENGINE", "DEFAULT", "CHARSET", "CHARACTER", "COLLATE", "COMMENT", "ROW_FORMAT", "CONVERT", "ALGORITHM", "LOCK", "AUTO_INCREMENT",
        "CLUSTER", "REPLICA", "ENABLE", "DISABLE",
    };

    /// <summary>True, and past the comma, when a list goes on with another item rather than another action.</summary>
    private bool AcceptListItem()
    {
        if (!IsSymbol(",") || (Peek(1).Kind == TokenKind.Word && AlterVerbs.Contains(Peek(1).Text))
            || IsWord("INHERIT", 1) || (IsWord("NO", 1) && IsWord("INHERIT", 2)))
        {
            return false;
        }

        _index++;
        return true;
    }

    /// <summary>The ALTER TABLE actions beyond the standard ADD, DROP, RENAME and ALTER. False when none starts here.</summary>
    private bool FurtherAlterAction(string table, List<AlterAction> actions)
    {
        if (ConstraintStateActions(actions))
        {
            return true;
        }

        // SQL Server: WITH CHECK | NOCHECK ADD. NOCHECK leaves the existing rows unchecked.
        if (IsWord("WITH") && (IsWord("CHECK", 1) || IsWord("NOCHECK", 1)))
        {
            _noCheck = IsWord("NOCHECK", 1);
            _index += 2;
            return IsWord("ADD") ? false : throw Error("Expected ADD or CHECK CONSTRAINT");
        }

        if (IsWord("OWNER") && IsWord("TO", 1))
        {
            _index += 2;
            actions.Add(new OwnerAction(RoleName()));
            return true;
        }

        if (IsWord("SET") && IsWord("SCHEMA", 1))
        {
            _index += 2;
            actions.Add(new RenameTableAction(InSchema(Identifier(), table)));
            return true;
        }

        if (AcceptWord("AUTO_INCREMENT"))
        {
            _ = AcceptSymbol("=");
            actions.Add(new RestartIdentityAction(SignedInteger()));
            return true;
        }

        if (IsWord("MODIFY") || IsWord("CHANGE"))
        {
            var change = Advance().Text.Equals("CHANGE", StringComparison.OrdinalIgnoreCase);
            _ = AcceptWord("COLUMN");
            if (AcceptSymbol("("))
            {
                do
                {
                    ModifyColumn(table, actions, rename: false);
                }
                while (AcceptSymbol(","));
                ExpectSymbol(")");
            }
            else
            {
                ModifyColumn(table, actions, change);
            }

            return true;
        }

        // Options about storage, ownership and locking change no result here.
        if (IsWord("OWNER") || IsWord("SET") || IsWord("RESET") || IsWord("REBUILD") || IsWord("ENGINE") || IsWord("DEFAULT") || IsWord("CHARSET")
            || IsWord("CHARACTER") || IsWord("COLLATE") || IsWord("COMMENT") || IsWord("ROW_FORMAT") || IsWord("CONVERT") || IsWord("ALGORITHM")
            || IsWord("LOCK") || IsWord("CLUSTER") || IsWord("REPLICA"))
        {
            SkipClause();
            return true;
        }

        return false;
    }

    /// <summary>A table's name in another schema; the default schemas have no prefix.</summary>
    private static string InSchema(string schema, string table)
    {
        var name = table[(table.LastIndexOf('.') + 1)..];
        return IsDefaultSchema(schema) ? name : schema + "." + name;
    }

    private static bool IsDefaultSchema(string schema) =>
        schema.Equals("dbo", StringComparison.OrdinalIgnoreCase) || schema.Equals("public", StringComparison.OrdinalIgnoreCase)
        || schema.Equals("main", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// MySQL's MODIFY and CHANGE restate the whole column. Oracle's MODIFY changes only what it names.
    /// </summary>
    private void ModifyColumn(string table, List<AlterAction> actions, bool rename)
    {
        var column = Identifier();
        var name = column;
        if (rename)
        {
            name = Peek().Text;
            if (!name.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                actions.Add(new RenameColumnAction(column, name));
            }
        }

        if (IsMySqlFamily)
        {
            if (!rename)
            {
                _index--;
            }

            var parts = new TableParts(table);
            ColumnDefinition(parts);
            var definition = parts.Columns[0];
            actions.Add(new SetTypeAction(name, definition.StoreType, NotNull: null));
            actions.Add(new SetNotNullAction(name, definition.NotNull) { KeepPrimaryKey = true });
            actions.Add(new SetDefaultAction(name, definition.Default, definition.DefaultSql));
            actions.Add(new ColumnIdentityAction(name, definition.Autoincrement));
            actions.AddRange(parts.Indexes.Select(index => (AlterAction)new AddUniqueAction(index)));
            actions.AddRange(parts.Checks.Select(check => (AlterAction)new AddCheckAction(check)));
            _ = AcceptWord("FIRST");
            if (AcceptWord("AFTER"))
            {
                Identifier();
            }

            return;
        }

        if (Peek().Kind == TokenKind.Word && !IsWord("NOT") && !IsWord("NULL") && !IsWord("DEFAULT"))
        {
            actions.Add(TypeChange(name));
        }

        while (true)
        {
            if (AcceptWord("DEFAULT"))
            {
                var start = Peek().Start;
                var value = Expression();
                actions.Add(new SetDefaultAction(name, value, _sql[start.._tokens[_index - 1].End]));
            }
            else if (IsWord("NOT") && IsWord("NULL", 1))
            {
                _index += 2;
                actions.Add(new SetNotNullAction(name, true));
            }
            else if (AcceptWord("NULL"))
            {
                actions.Add(new SetNotNullAction(name, false));
            }
            else
            {
                return;
            }
        }
    }

    /// <summary>The column changes of ALTER COLUMN that concern identity and statistics.</summary>
    private AlterAction? IdentityOrStorageChange(string column)
    {
        if (IsWord("ADD") && IsWord("GENERATED", 1))
        {
            _index += 2;
            if (!AcceptWord("ALWAYS"))
            {
                ExpectWord("BY");
                ExpectWord("DEFAULT");
            }

            ExpectWord("AS");
            ExpectWord("IDENTITY");
            SkipParenthesized();
            return new ColumnIdentityAction(column, true);
        }

        if (IsWord("DROP") && IsWord("IDENTITY", 1))
        {
            _index += 2;
            _ = AcceptIfExists();
            return new ColumnIdentityAction(column, false);
        }

        if (AcceptWord("RESTART"))
        {
            _ = AcceptWord("WITH");
            return new RestartIdentityAction(Peek().Kind == TokenKind.Number ? SignedInteger() : 1);
        }

        if (IsWord("SET") && (IsWord("STATISTICS", 1) || IsWord("STORAGE", 1) || IsWord("COMPRESSION", 1) || IsSymbol("(", 1)))
        {
            SkipClause();
            return new NoChangeAction();
        }

        return null;
    }

    // ---- ALTER SCHEMA and policies ----

    private Statement? SchemaAndPolicyStatement()
    {
        if (IsWord("ALTER") && IsWord("SCHEMA", 1))
        {
            _index += 2;
            var schema = Identifier();
            if (AcceptWord("RENAME"))
            {
                ExpectWord("TO");
                return new AlterSchemaStmt(schema, Identifier(), null);
            }

            if (AcceptWord("TRANSFER"))
            {
                _ = AcceptWord("OBJECT");
                _ = AcceptSymbol("::");
                return new AlterSchemaStmt(schema, null, ObjectName());
            }

            if (!(IsWord("OWNER") || IsWord("DEFAULT") || IsWord("CHARACTER") || IsWord("COLLATE") || IsWord("CHARSET") || IsWord("ENCRYPTION")))
            {
                throw Error("Expected RENAME TO, OWNER TO or TRANSFER after ALTER SCHEMA");
            }

            SkipClause();
            return new NoOpStmt("ALTER SCHEMA");
        }

        if (IsWord("ALTER") && IsWord("POLICY", 1))
        {
            return AlterPolicy();
        }

        if (IsWord("SECURITY", 1) && IsWord("POLICY", 2) && (IsWord("CREATE") || IsWord("ALTER") || IsWord("DROP")))
        {
            var verb = Advance().Text.ToUpperInvariant();
            _index += 2;
            if (verb == "DROP")
            {
                var ifExists = AcceptIfExists();
                return new DropSecurityPolicyStmt(ObjectName(), ifExists);
            }

            return SecurityPolicy(verb == "CREATE");
        }

        if ((IsWord("EXEC") || IsWord("EXECUTE")) && (IsWord("sp_set_session_context", 1) || IsWord("sys.sp_set_session_context", 1)))
        {
            _index += 2;
            var args = new List<Expr>();
            do
            {
                if (Peek().Kind == TokenKind.Parameter && IsSymbol("=", 1))
                {
                    _index += 2;
                }

                args.Add(Expression());
            }
            while (AcceptSymbol(","));
            return args.Count is 2 or 3
                ? new SessionContextStmt(args[0], args[1], args.Count == 3 ? args[2] : null)
                : throw Error("sp_set_session_context takes a key, a value and an optional read_only flag");
        }

        return null;
    }

    private Statement AlterPolicy()
    {
        _index += 2;
        var name = Identifier();
        ExpectWord("ON");
        var table = ObjectName();
        if (AcceptWord("RENAME"))
        {
            ExpectWord("TO");
            return new AlterPolicyStmt(name, table) { NewName = Identifier() };
        }

        var roles = AcceptWord("TO") ? NameList() : null;
        var (visible, visibleSql) = AcceptWord("USING") ? ParenthesisedCondition() : (null, null);
        Expr? check = null;
        string? checkSql = null;
        if (AcceptWord("WITH"))
        {
            ExpectWord("CHECK");
            (check, checkSql) = ParenthesisedCondition();
        }

        return new AlterPolicyStmt(name, table) { Roles = roles, Using = visible, UsingSql = visibleSql, Check = check, CheckSql = checkSql };
    }

    private (Expr, string) ParenthesisedCondition()
    {
        ExpectSymbol("(");
        var from = Peek().Start;
        var expression = Expression();
        var text = TextFrom(from);
        ExpectSymbol(")");
        return (expression, text);
    }

    private Statement SecurityPolicy(bool create)
    {
        var name = ObjectName();
        var changes = new List<PredicateChange>();
        bool? state = null;
        while (IsWord("ADD") || IsWord("ALTER") || IsWord("DROP"))
        {
            var verb = Advance().Text.ToUpperInvariant();
            var filter = AcceptWord("FILTER");
            if (!filter)
            {
                ExpectWord("BLOCK");
            }

            ExpectWord("PREDICATE");
            string? function = null;
            var args = new List<Expr>();
            var texts = new List<string>();
            if (verb != "DROP")
            {
                function = ObjectName();
                ExpectSymbol("(");
                while (!AcceptSymbol(")"))
                {
                    var from = Peek().Start;
                    args.Add(Expression());
                    texts.Add(TextFrom(from));
                    _ = AcceptSymbol(",");
                }
            }

            ExpectWord("ON");
            var table = ObjectName();
            string? operation = null;
            if (!filter && (IsWord("AFTER") || IsWord("BEFORE")))
            {
                operation = Advance().Text.ToUpperInvariant() + " " + Advance().Text.ToUpperInvariant();
                if (operation is not ("AFTER INSERT" or "AFTER UPDATE" or "BEFORE UPDATE" or "BEFORE DELETE"))
                {
                    throw Error("A block predicate is AFTER INSERT, AFTER UPDATE, BEFORE UPDATE or BEFORE DELETE");
                }
            }

            changes.Add(new PredicateChange(verb, new SecurityPredicate(filter, function ?? "", args, texts, table, operation)));
            if (!AcceptSymbol(","))
            {
                break;
            }
        }

        if (AcceptWord("WITH"))
        {
            ExpectSymbol("(");
            while (!AcceptSymbol(")"))
            {
                var option = Advance().Text.ToUpperInvariant();
                ExpectSymbol("=");
                var on = Advance().Text.Equals("ON", StringComparison.OrdinalIgnoreCase);
                if (option == "STATE")
                {
                    state = on;
                }

                _ = AcceptSymbol(",");
            }
        }

        if (IsWord("NOT") && IsWord("FOR", 1))
        {
            _index += 3;
        }

        return new SecurityPolicyStmt(name, create, changes, state);
    }

    /// <summary>SQL Server's inline table-valued function: RETURNS TABLE [WITH SCHEMABINDING] AS RETURN (query).</summary>
    private CreateFunctionStmt InlineTableFunction(int startToken, string name, List<string> parameters, bool orReplace)
    {
        while (Peek().Kind != TokenKind.End && !IsWord("RETURN"))
        {
            _index++;
        }

        ExpectWord("RETURN");
        var parenthesised = AcceptSymbol("(");
        var from = Peek().Start;
        var query = Query();
        var body = TextFrom(from);
        if (parenthesised)
        {
            ExpectSymbol(")");
        }

        var columns = query is SelectStmt select
            ? select.Items.Select((item, i) => item.Alias ?? (item.Expr as ColumnRef)?.Column ?? $"column{i + 1}").ToList()
            : throw NotSupported("An inline table function must return one SELECT.");
        return new CreateFunctionStmt(name, parameters, body, TextFrom(startToken), orReplace) { Columns = columns };
    }
}
