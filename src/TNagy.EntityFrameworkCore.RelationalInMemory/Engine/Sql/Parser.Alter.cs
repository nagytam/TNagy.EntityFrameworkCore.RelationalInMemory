namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>The ALTER forms of the dialects beyond the common ones.</summary>
internal sealed partial class Parser
{
    /// <summary>Objects this database cannot create, so there is nothing to alter.</summary>
    private static readonly string[] NeverCreated =
    [
        "SERVER", "SUBSCRIPTION", "FOREIGN", "ASSEMBLY", "EVENT", "WAREHOUSE", "ENDPOINT", "CERTIFICATE", "SERVICE", "QUEUE", "MASTER",
        "RESOURCE", "INSTANCE", "LOGFILE", "PROFILE", "CONVERSION", "COLLATION", "LANGUAGE", "OPERATOR",
    ];

    // ---- ALTER of other objects ----

    /// <summary>Reads the ALTER statements this file adds. Null, without moving, for any other.</summary>
    private Statement? FurtherAlterStatement()
    {
        var start = _index;
        _index++;
        var statement = FurtherAlterObject();
        if (statement is null)
        {
            _index = start;
        }

        return statement;
    }

    private Statement? FurtherAlterObject()
    {
        if (AcceptWord("SEQUENCE"))
        {
            return AlterSequence();
        }

        if (IsWord("INDEX") && !IsWord("ON", 2))
        {
            _index++;
            return AlterNamedIndex();
        }

        if (AcceptWord("VIEW"))
        {
            return AlterViewForm("VIEW");
        }

        if (IsWord("MATERIALIZED") && IsWord("VIEW", 1))
        {
            _index += 2;
            return AlterViewForm("MATERIALIZED VIEW");
        }

        if (AcceptWord("DOMAIN"))
        {
            return AlterDomain();
        }

        if (IsWord("TYPE"))
        {
            _index++;
            return AlterTypeForm();
        }

        if (IsWord("FUNCTION") || IsWord("PROCEDURE") || IsWord("PROC") || IsWord("ROUTINE"))
        {
            var word = Advance().Text.ToUpperInvariant();
            return AlterModule(word == "PROC" ? "PROCEDURE" : word);
        }

        if (AcceptWord("TRIGGER"))
        {
            return AlterModule("TRIGGER");
        }

        if (AcceptWord("SYNONYM"))
        {
            return Compiled("SYNONYM");
        }

        if (AcceptWord("AGGREGATE"))
        {
            return AlterModule("AGGREGATE");
        }

        if (IsWord("XML") && IsWord("SCHEMA", 1))
        {
            throw NotSupported("ALTER XML SCHEMA COLLECTION is not supported: drop the collection and create it again.");
        }

        if (AcceptWord("PACKAGE"))
        {
            return Compiled("PACKAGE");
        }

        if (IsWord("ROLE") || IsWord("USER") || IsWord("GROUP") || (IsWord("SERVER") && IsWord("ROLE", 1)))
        {
            return AlterPrincipal();
        }

        if (AcceptWord("SESSION"))
        {
            if (_tokens.Skip(_index).Any(t => t.Text.Equals("CURRENT_SCHEMA", StringComparison.OrdinalIgnoreCase)
                || t.Text.Equals("ISOLATION_LEVEL", StringComparison.OrdinalIgnoreCase)))
            {
                throw NotSupported("ALTER SESSION cannot change the schema or the isolation level.");
            }

            return Ignored("ALTER SESSION");
        }

        if (IsWord("SYSTEM") || IsWord("EXTENSION") || IsWord("STATISTICS") || IsWord("FULLTEXT") || IsWord("PARTITION"))
        {
            return Ignored("ALTER " + Advance().Text.ToUpperInvariant());
        }

        if (IsWord("DATABASE") && !SqlServerSyntax && !IsWord("LINK", 1))
        {
            return Ignored("ALTER DATABASE");
        }

        if (IsWord("DEFAULT") && IsWord("PRIVILEGES", 1))
        {
            throw NotSupported("ALTER DEFAULT PRIVILEGES is not supported: grant on the object after creating it.");
        }

        var kind = Peek().Text.ToUpperInvariant();
        if (NeverCreated.Contains(kind) || kind is "TEXT" or "APPLICATION" || (kind == "DATABASE" && IsWord("LINK", 1)))
        {
            throw NotSupported($"ALTER {kind} is not supported: this database has no such objects.");
        }

        return null;
    }

    private NoOpStmt Ignored(string kind)
    {
        SkipRest();
        return new NoOpStmt(kind);
    }

    private bool AcceptOwner(out string owner)
    {
        owner = string.Empty;
        if (!(IsWord("OWNER") && IsWord("TO", 1)))
        {
            return false;
        }

        _index += 2;
        owner = RoleName();
        return true;
    }

    private AlterObjectStmt? AlterRenameOrSchema(string kind, string name, bool ifExists)
    {
        if (IsWord("RENAME") && IsWord("TO", 1))
        {
            _index += 2;
            return new AlterObjectStmt(kind, name, "RENAME") { Value = Identifier(), IfExists = ifExists };
        }

        if (IsWord("SET") && IsWord("SCHEMA", 1))
        {
            _index += 2;
            return new AlterObjectStmt(kind, name, "RENAME") { Value = InSchema(Identifier(), name), IfExists = ifExists };
        }

        return null;
    }

    /// <summary>An option that changes no result here; the object must still exist.</summary>
    private AlterObjectStmt Unchanged(string kind, string name, bool ifExists = false)
    {
        SkipRest();
        return new AlterObjectStmt(kind, name, "NOTHING") { IfExists = ifExists };
    }

    private Statement AlterSequence()
    {
        var ifExists = AcceptIfExists();
        var name = QualifiedName();
        if (AcceptOwner(out var owner))
        {
            return new ChangeOwnerStmt(name, PermissionKind.Sequence, owner);
        }

        if (AlterRenameOrSchema("SEQUENCE", name, ifExists) is { } renamed)
        {
            return renamed;
        }

        long? restart = null;
        long? increment = null;
        var options = new SequenceOptions { IfExists = ifExists };
        while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
        {
            if (AcceptWord("RESTART"))
            {
                _ = AcceptWord("WITH");
                if (Peek().Kind == TokenKind.Number || IsSymbol("-"))
                {
                    restart = SignedInteger();
                }
                else
                {
                    options = options with { RestartAtStart = true };
                }
            }
            else if (AcceptWord("INCREMENT"))
            {
                _ = AcceptWord("BY");
                increment = SignedInteger();
            }
            else if (AcceptWord("START"))
            {
                _ = AcceptWord("WITH");
                options = options with { Start = SignedInteger() };
            }
            else if (AcceptWord("MINVALUE"))
            {
                options = options with { Minimum = SignedInteger() };
            }
            else if (AcceptWord("MAXVALUE"))
            {
                options = options with { Maximum = SignedInteger() };
            }
            else if (AcceptWord("NOMINVALUE"))
            {
                options = options with { NoMinimum = true };
            }
            else if (AcceptWord("NOMAXVALUE"))
            {
                options = options with { NoMaximum = true };
            }
            else if (AcceptWord("CYCLE"))
            {
                options = options with { Cycle = true };
            }
            else if (AcceptWord("NOCYCLE"))
            {
                options = options with { Cycle = false };
            }
            else if (AcceptWord("NO"))
            {
                if (AcceptWord("MINVALUE"))
                {
                    options = options with { NoMinimum = true };
                }
                else if (AcceptWord("MAXVALUE"))
                {
                    options = options with { NoMaximum = true };
                }
                else if (AcceptWord("CYCLE"))
                {
                    options = options with { Cycle = false };
                }
                else
                {
                    ExpectWord("CACHE");
                }
            }
            else if (AcceptWord("CACHE"))
            {
                if (Peek().Kind == TokenKind.Number)
                {
                    _index++;
                }
            }
            else if (AcceptWord("NOCACHE") || AcceptWord("ORDER") || AcceptWord("NOORDER"))
            {
            }
            else if (AcceptWord("AS"))
            {
                TypeName();
            }
            else if (IsWord("OWNED") && IsWord("BY", 1))
            {
                _index += 2;
                QualifiedName();
            }
            else if (IsWord("SET") && (IsWord("LOGGED", 1) || IsWord("UNLOGGED", 1)))
            {
                _index += 2;
            }
            else
            {
                break;
            }
        }

        return new AlterSequenceStmt(name, restart, increment) { Options = options };
    }

    private Statement? AlterNamedIndex()
    {
        var ifExists = AcceptIfExists();
        var name = QualifiedName();
        if (IsWord("RENAME"))
        {
            _index++;
            ExpectWord("TO");
            var to = Identifier();
            return ifExists ? new AlterObjectStmt("INDEX", name, "RENAME") { Value = to, IfExists = true } : new RenameIndexStmt(name, to);
        }

        return Peek().Text.ToUpperInvariant() is "SET" or "RESET" or "REBUILD" or "UNUSABLE" or "VISIBLE" or "INVISIBLE" or "COALESCE"
            or "MONITORING" or "NOMONITORING" or "PARALLEL" or "NOPARALLEL" or "LOGGING" or "NOLOGGING" or "COMPILE" or "ALTER" or "ATTACH"
            ? Unchanged("INDEX", name, ifExists)
            : throw NotSupported("This ALTER INDEX form is not supported.");
    }

    private Statement? AlterViewForm(string kind)
    {
        var ifExists = AcceptIfExists();
        var name = QualifiedName();
        if (AcceptOwner(out var owner))
        {
            return new ChangeOwnerStmt(name, PermissionKind.Object, owner);
        }

        if (kind == "MATERIALIZED VIEW" || IsWord("SET") || ifExists)
        {
            if (AlterRenameOrSchema(kind, name, ifExists) is { } renamed)
            {
                return renamed;
            }
        }

        if (IsWord("RENAME") && !IsWord("TO", 1))
        {
            _index++;
            _ = AcceptWord("COLUMN");
            var column = Identifier();
            ExpectWord("TO");
            return new AlterObjectStmt(kind, name, "RENAME COLUMN") { Value = column, Other = Identifier(), IfExists = ifExists };
        }

        if (IsWord("ALTER") && kind == "VIEW")
        {
            throw NotSupported("Column defaults of a view are not supported.");
        }

        if (IsWord("SET") || IsWord("RESET"))
        {
            if (_tokens.Skip(_index).Any(t => t.Text.Equals("check_option", StringComparison.OrdinalIgnoreCase)))
            {
                throw NotSupported("Set the check option with CREATE OR REPLACE VIEW ... WITH CHECK OPTION.");
            }

            return Unchanged(kind, name, ifExists);
        }

        if (IsWord("COMPILE") || IsWord("REFRESH") || IsWord("CLUSTER") || IsWord("ENABLE") || IsWord("DISABLE"))
        {
            return Unchanged(kind, name, ifExists);
        }

        // RENAME TO and the SQL Server redefinition are read where views are.
        return null;
    }

    private Statement AlterDomain()
    {
        var name = QualifiedName();
        if (AcceptOwner(out _))
        {
            return Unchanged("DOMAIN", name);
        }

        if (AlterRenameOrSchema("DOMAIN", name, false) is { } renamed)
        {
            return renamed;
        }

        if (AcceptWord("SET"))
        {
            if (AcceptWord("DEFAULT"))
            {
                var from = Peek().Start;
                Expression();
                return new AlterObjectStmt("DOMAIN", name, "SET DEFAULT") { Value = _sql[from.._tokens[_index - 1].End] };
            }

            ExpectWord("NOT");
            ExpectWord("NULL");
            return new AlterObjectStmt("DOMAIN", name, "SET NOT NULL");
        }

        if (AcceptWord("DROP"))
        {
            if (AcceptWord("DEFAULT"))
            {
                return new AlterObjectStmt("DOMAIN", name, "DROP DEFAULT");
            }

            if (AcceptWord("NOT"))
            {
                ExpectWord("NULL");
                return new AlterObjectStmt("DOMAIN", name, "DROP NOT NULL");
            }

            ExpectWord("CONSTRAINT");
            var ifExists = AcceptIfExists();
            var constraint = Identifier();
            _ = AcceptWord("CASCADE") || AcceptWord("RESTRICT");
            return new AlterObjectStmt("DOMAIN", name, "DROP CONSTRAINT") { Value = constraint, IfExists = ifExists };
        }

        if (AcceptWord("ADD"))
        {
            var constraint = AcceptWord("CONSTRAINT") ? Identifier() : null;
            if (AcceptWord("NOT"))
            {
                ExpectWord("NULL");
                return new AlterObjectStmt("DOMAIN", name, "SET NOT NULL");
            }

            ExpectWord("CHECK");
            ExpectSymbol("(");
            var from = Peek().Start;
            Expression();
            var condition = _sql[from.._tokens[_index - 1].End];
            ExpectSymbol(")");
            var checkExisting = !(IsWord("NOT") && IsWord("VALID", 1));
            if (!checkExisting)
            {
                _index += 2;
            }

            return new AlterObjectStmt("DOMAIN", name, checkExisting ? "ADD CHECK" : "ADD CHECK NOT VALID") { Value = constraint, Other = condition };
        }

        if (AcceptWord("RENAME"))
        {
            ExpectWord("CONSTRAINT");
            var from = Identifier();
            ExpectWord("TO");
            return new AlterObjectStmt("DOMAIN", name, "RENAME CONSTRAINT") { Value = from, Other = Identifier() };
        }

        ExpectWord("VALIDATE");
        ExpectWord("CONSTRAINT");
        return new AlterObjectStmt("DOMAIN", name, "VALIDATE CONSTRAINT") { Value = Identifier() };
    }

    private Statement? AlterTypeForm()
    {
        var name = QualifiedName();
        if (IsWord("COMPILE"))
        {
            return Unchanged("TYPE", name);
        }

        if (IsWord("SET") && IsWord("SCHEMA", 1))
        {
            return AlterRenameOrSchema("TYPE", name, false);
        }

        if (IsWord("ALTER") && IsWord("ATTRIBUTE", 1))
        {
            _index += 2;
            var attribute = Identifier();
            if (IsWord("SET"))
            {
                _index += 2;
            }
            else
            {
                ExpectWord("TYPE");
            }

            var type = TypeName();
            SkipRest();
            return new AlterObjectStmt("TYPE", name, "ATTRIBUTE TYPE") { Value = attribute, Other = type };
        }

        // The rest is read with the other ALTER TYPE forms.
        return null;
    }

    private Statement? AlterModule(string kind)
    {
        var alter = _index - 2;
        var ifExists = AcceptIfExists();
        var name = QualifiedName();
        var afterName = _index;
        if (IsSymbol("("))
        {
            SkipParentheses();
        }

        if (AcceptOwner(out var owner))
        {
            return new ChangeOwnerStmt(name, PermissionKind.Routine, owner);
        }

        if (kind == "TRIGGER" && IsWord("ON"))
        {
            var mark = _index;
            _index++;
            QualifiedName();
            if (IsWord("RENAME"))
            {
                _index++;
                ExpectWord("TO");
                return new AlterObjectStmt(kind, name, "RENAME") { Value = Identifier() };
            }

            _index = mark;
        }

        if (AlterRenameOrSchema(kind, name, ifExists) is { } renamed)
        {
            return renamed;
        }

        // Oracle's DISABLE and ENABLE of a trigger are read with the constraint states.
        if (kind == "TRIGGER" && (IsWord("DISABLE") || IsWord("ENABLE")))
        {
            return null;
        }

        var redefines = SqlServerSyntax && _tokens.Skip(afterName).Any(t => t.Kind == TokenKind.Word && t.Text.Equals("AS", StringComparison.OrdinalIgnoreCase));
        if (redefines)
        {
            var create = ParseStatement("CREATE OR ALTER " + _sql[_tokens[alter + 1].Start..], _compatibility, _userTypes, find: _find);
            _index = _tokens.Count - 1;
            return new RedefineStmt(kind, name, create);
        }

        return IsWord("COMMENT") || IsWord("COMPILE") || IsWord("SET") || IsWord("RESET") || IsWord("IMMUTABLE") || IsWord("STABLE")
            || IsWord("VOLATILE") || IsWord("SECURITY") || IsWord("EXTERNAL") || IsWord("STRICT") || IsWord("CALLED") || IsWord("RETURNS")
            || IsWord("COST") || IsWord("ROWS") || IsWord("PARALLEL") || IsWord("LEAKPROOF") || IsWord("SQL") || IsWord("LANGUAGE")
            || IsWord("DETERMINISTIC") || IsWord("NOT") || IsWord("DEPENDS") || IsWord("NO")
            ? Unchanged(kind, name, ifExists)
            : throw NotSupported($"This ALTER {kind} form is not supported.");
    }

    private Statement Compiled(string kind)
    {
        var name = QualifiedName();
        return IsWord("COMPILE") ? Unchanged(kind, name) : throw NotSupported($"ALTER {kind} supports COMPILE only.");
    }

    private Statement? AlterPrincipal()
    {
        var start = _index - 1;
        var group = IsWord("GROUP");
        _ = AcceptWord("SERVER");
        _index++;
        var name = RoleName();
        if (IsWord("RENAME") && IsWord("TO", 1))
        {
            _index += 2;
            return new AlterObjectStmt("ROLE", name, "RENAME") { Value = RoleName() };
        }

        if (IsWord("SERVER", start - _index + 1) && (IsWord("ADD") || IsWord("DROP")) && IsWord("MEMBER", 1))
        {
            var change = Advance().Text.ToUpperInvariant() == "ADD" ? "ADD MEMBER" : "DROP MEMBER";
            _index++;
            return new AlterObjectStmt("ROLE", name, change) { Value = RoleName() };
        }

        if (group && (IsWord("ADD") || IsWord("DROP")) && IsWord("USER", 1))
        {
            var verb = Advance().Text.ToUpperInvariant() == "ADD" ? "ADD MEMBER" : "DROP MEMBER";
            _index++;
            return new AlterObjectStmt("ROLE", name, verb) { Value = RoleName() };
        }

        // Session defaults, default schemas and profiles change no result.
        if (IsWord("SET") || IsWord("RESET") || (IsWord("WITH") && (IsWord("DEFAULT_SCHEMA", 1) || IsWord("DEFAULT_DATABASE", 1) || IsWord("NAME", 1)))
            || IsWord("DEFAULT") || IsWord("PROFILE") || IsWord("ACCOUNT") || IsWord("QUOTA"))
        {
            if (IsWord("WITH") && IsWord("NAME", 1))
            {
                _index += 2;
                _ = AcceptSymbol("=");
                return new AlterObjectStmt("ROLE", name, "RENAME") { Value = RoleName() };
            }

            return Unchanged("ROLE", name);
        }

        // Members and attributes are read with the other ALTER ROLE forms.
        return null;
    }

    // ---- ALTER TABLE ----

    /// <summary>The ALTER TABLE actions this file adds. False, without moving, when none starts here.</summary>
    private bool MoreAlterActions(string table, List<AlterAction> actions)
    {
        if (IsWord("ALTER"))
        {
            return MoreColumnAlterations(actions);
        }

        if (IsWord("RENAME") && !IsWord("TO", 1) && !IsWord("COLUMN", 1) && !IsWord("INDEX", 1) && !IsWord("KEY", 1) && !IsWord("CONSTRAINT", 1)
            && (IsWord("AS", 1) || !IsWord("TO", 2)))
        {
            _index++;
            _ = AcceptWord("AS");
            actions.Add(new RenameTableAction(Identifier()));
            return true;
        }

        if (IsWord("ADD") && (IsWord("PERIOD", 1) || (Peek(2).Text == "datetime2" && IsWord("GENERATED", 3))) && _tokens.Skip(_index).Any(t => t.Text.Equals("SYSTEM_TIME", StringComparison.OrdinalIgnoreCase)))
        {
            throw NotSupported("An existing table cannot be made system-versioned: create it with PERIOD FOR SYSTEM_TIME.");
        }

        if (IsWord("ADD") && IsWord("AS", IsWord("COLUMN", 1) ? 3 : 2))
        {
            throw NotSupported("A computed column needs a type: ADD name type GENERATED ALWAYS AS (expression).");
        }

        if (IsWord("ADD") && IsWord("PARTITION", 1) && StartsPartitionClause())
        {
            return Accept(actions);
        }

        if (IsWord("ADD") && (IsWord("FULLTEXT", 1) || IsWord("SPATIAL", 1)) && (IsWord("INDEX", 2) || IsWord("KEY", 2) || IsSymbol("(", 2)))
        {
            _index += 2;
            _ = AcceptIndexKeyword();
            actions.Add(new AddIndexAction(KeyedIndex(table, unique: false)));
            return true;
        }

        if (IsWord("ADD") && IsWord("SUPPLEMENTAL", 1) && IsWord("LOG", 2))
        {
            return Accept(actions);
        }

        if (IsWord("DROP") && IsWord("UNIQUE", 1) && IsSymbol("(", 2))
        {
            _index += 2;
            actions.Add(new DropUniqueAction(IdentifierList()));
            return true;
        }

        if (IsWord("DROP") && IsWord("UNUSED", 1) && IsWord("COLUMNS", 2))
        {
            return Accept(actions);
        }

        // SQL Server: DROP name drops a constraint; a column needs the word COLUMN.
        if (SqlServerSyntax && IsWord("DROP") && Peek(1).Kind is TokenKind.Word or TokenKind.QuotedIdentifier
            && !IsWord("COLUMN", 1) && !IsWord("CONSTRAINT", 1) && !IsWord("PRIMARY", 1) && !IsWord("PERIOD", 1) && !IsWord("INDEX", 1)
            && !IsWord("IF", 1))
        {
            _index++;
            actions.Add(new DropConstraintAction(Identifier(), false));
            return true;
        }

        // DROP partition [CASCADE] drops a column of that name.
        if ((IsWord("DROP") || IsWord("TRUNCATE") || IsWord("EXCHANGE")) && IsWord("PARTITION", 1)
            && !(IsWord("DROP") && (Peek(2).Kind == TokenKind.End || IsSymbol(",", 2) || IsSymbol(";", 2) || IsWord("CASCADE", 2) || IsWord("RESTRICT", 2))))
        {
            throw NotSupported($"{Peek().Text.ToUpperInvariant()} PARTITION is not supported: the partitions of this dialect are not stored apart.");
        }

        if (IsWord("MODIFY") && (IsWord("CONSTRAINT", 1) || (IsWord("PRIMARY", 1) && IsWord("KEY", 2))))
        {
            _index++;
            if (!AcceptWord("CONSTRAINT"))
            {
                throw NotSupported("Primary keys cannot be disabled or changed with MODIFY.");
            }

            var constraint = Identifier();
            var enabled = !AcceptWord("DISABLE");
            if (enabled)
            {
                _ = AcceptWord("ENABLE");
            }

            var validate = enabled && !AcceptWord("NOVALIDATE");
            _ = AcceptWord("VALIDATE");
            SkipClause();
            actions.Add(new ConstraintStateAction(constraint, enabled, validate));
            return true;
        }

        if ((IsWord("DISABLE") || IsWord("ENABLE")) && (IsWord("UNIQUE", 1) || IsWord("PRIMARY", 1)))
        {
            throw NotSupported("Primary keys and unique constraints cannot be disabled.");
        }

        if ((IsWord("DISABLE") || IsWord("ENABLE")) && IsWord("RULE", 1))
        {
            throw NotSupported("Rules cannot be disabled or enabled: drop the rule, or create it again.");
        }

        if (IsWord("READ") && (IsWord("ONLY", 1) || IsWord("WRITE", 1)))
        {
            _index++;
            actions.Add(new ReadOnlyAction(Advance().Text.Equals("ONLY", StringComparison.OrdinalIgnoreCase)));
            return true;
        }

        if (IsWord("INHERIT") || (IsWord("NO") && IsWord("INHERIT", 1)))
        {
            var inherit = !AcceptWord("NO");
            _index++;
            actions.Add(new InheritAction(QualifiedName(), inherit));
            return true;
        }

        if (IsWord("SWAP") && IsWord("WITH", 1))
        {
            _index += 2;
            actions.Add(new SwapAction(QualifiedName()));
            return true;
        }

        if (IsWord("SWITCH"))
        {
            _index++;
            if (IsWord("PARTITION"))
            {
                throw NotSupported("SWITCH PARTITION is not supported.");
            }

            ExpectWord("TO");
            actions.Add(new SwitchAction(QualifiedName()));
            SkipClause();
            return true;
        }

        // Storage, caching, partition upkeep and change tracking change no result.
        var word = Peek().Text.ToUpperInvariant();
        if (word is "FORCE" or "ROW" or "SHRINK" or "MOVE" or "PARALLEL" or "NOPARALLEL" or "LOGGING" or "NOLOGGING" or "CACHE" or "NOCACHE"
                or "FLASHBACK" or "SUSPEND" or "RESUME" or "REMOVE" or "REORGANIZE" or "OPTIMIZE" or "REPAIR" or "COALESCE" or "DISCARD" or "IMPORT"
            || (word is "ANALYZE" or "CHECK" && IsWord("PARTITION", 1))
            || (word == "ORDER" && IsWord("BY", 1))
            || (word == "PARTITION" && IsWord("BY", 1))
            || (word == "NOT" && IsWord("OF", 1))
            || word == "OF"
            || (word is "ENABLE" or "DISABLE" && (IsWord("KEYS", 1) || IsWord("CHANGE_TRACKING", 1) || IsWord("ROW", 1))))
        {
            return Accept(actions);
        }

        return false;
    }

    /// <summary>Whether ADD PARTITION adds a partition, not a column named partition.</summary>
    private bool StartsPartitionClause() =>
        IsSymbol("(", 2) || IsWord("IF", 2) || IsWord("PARTITIONS", 2) || IsWord("VALUES", 3) || IsWord("TABLESPACE", 3)
        || ((Peek(3).Kind == TokenKind.End || IsSymbol(";", 3)) && !StoreTypes.IsKnown(Peek(2).Text));

    /// <summary>Skips an action that changes no result, with the lists it may hold.</summary>
    private bool Accept(List<AlterAction> actions)
    {
        var depth = 0;
        var partitionBy = IsWord("PARTITION") || IsWord("ORDER");
        while (Peek().Kind != TokenKind.End && !IsSymbol(";") && !(depth == 0 && IsSymbol(",") && !partitionBy))
        {
            depth += IsSymbol("(") ? 1 : IsSymbol(")") ? -1 : 0;
            _index++;
        }

        actions.Add(new NoChangeAction());
        return true;
    }

    private bool MoreColumnAlterations(List<AlterAction> actions)
    {
        var start = _index;
        _index++;
        if (AcceptWord("INDEX"))
        {
            Identifier();
            if (AcceptWord("VISIBLE") || AcceptWord("INVISIBLE"))
            {
                actions.Add(new NoChangeAction());
                return true;
            }

            _index = start;
            return false;
        }

        _ = AcceptWord("COLUMN");

        // Snowflake: ALTER [COLUMN] (column change, column change).
        if (AcceptSymbol("("))
        {
            do
            {
                _ = AcceptWord("COLUMN");
                var each = Identifier();
                if (AcceptWord("COMMENT"))
                {
                    StringLiteral();
                    actions.Add(new NoChangeAction());
                }
                else
                {
                    actions.Add(AlterColumnAction(each));
                }
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
            return true;
        }

        var column = Identifier();
        if (IsWord("SET") && IsWord("EXPRESSION", 1))
        {
            _index += 2;
            ExpectWord("AS");
            var expression = GeneratedExpression(out var sql);
            actions.Add(new SetExpressionAction(column, expression, sql, false));
            return true;
        }

        if (IsWord("DROP") && IsWord("EXPRESSION", 1))
        {
            _index += 2;
            actions.Add(new SetExpressionAction(column, null, null, AcceptIfExists()));
            return true;
        }

        if (IsWord("RESET") || IsWord("COMMENT") || (IsWord("SET") && (IsWord("VISIBLE", 1) || IsWord("INVISIBLE", 1) || IsWord("MASKING", 1)))
            || (IsWord("UNSET"))
            || ((IsWord("ADD") || IsWord("DROP")) && (IsWord("PERSISTED", 1) || IsWord("MASKED", 1) || IsWord("ROWGUIDCOL", 1)
                || IsWord("SPARSE", 1) || IsWord("HIDDEN", 1) || IsWord("NOT", 1))))
        {
            return Accept(actions);
        }

        _index = start;
        return false;
    }
}
