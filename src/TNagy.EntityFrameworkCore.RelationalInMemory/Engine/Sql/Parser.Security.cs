namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Roles and users, GRANT and REVOKE, row level security, the session's identity and settings, and bulk loading.</summary>
internal sealed partial class Parser
{
    private Statement? Security()
    {
        if (IsWord("CREATE") && (IsWord("ROLE", 1) || IsWord("USER", 1)))
        {
            _index++;
            var user = Advance().Text.Equals("USER", StringComparison.OrdinalIgnoreCase);
            var ifNotExists = AcceptIfNotExists();
            return RoleOptions(new RoleStmt(RoleName(), Create: true) { IfNotExists = ifNotExists, Login = user });
        }

        if (IsWord("ALTER") && (IsWord("ROLE", 1) || IsWord("USER", 1)))
        {
            _index += 2;
            var name = RoleName();
            // SQL Server: ALTER ROLE role ADD | DROP MEMBER name.
            if ((IsWord("ADD") || IsWord("DROP")) && IsWord("MEMBER", 1))
            {
                var grant = Advance().Text.Equals("ADD", StringComparison.OrdinalIgnoreCase);
                _index++;
                return new MembershipStmt([name], [RoleName()], grant);
            }

            return RoleOptions(new RoleStmt(name, Create: false));
        }

        if (IsWord("DROP") && (IsWord("ROLE", 1) || IsWord("USER", 1)))
        {
            _index += 2;
            var ifExists = AcceptIfExists();
            return new DropRoleStmt(NameList(), ifExists);
        }

        if (IsWord("GRANT") || IsWord("REVOKE"))
        {
            return Permission();
        }

        if (IsWord("CREATE") && IsWord("POLICY", 1))
        {
            return Policy();
        }

        if (IsWord("DROP") && IsWord("POLICY", 1))
        {
            _index += 2;
            var ifExists = AcceptIfExists();
            var name = Identifier();
            ExpectWord("ON");
            return new DropPolicyStmt(name, ObjectName(), ifExists);
        }

        if (SchemaAndPolicyStatement() is { } other)
        {
            return other;
        }

        if (RowSecurityAhead())
        {
            _index += 2;
            _ = AcceptIfExists();
            _ = AcceptWord("ONLY");
            var table = ObjectName();
            var enable = AcceptWord("ENABLE") ? true : AcceptWord("DISABLE") ? false : (bool?)null;
            var force = true;
            if (enable is null)
            {
                force = !AcceptWord("NO");
                ExpectWord("FORCE");
            }

            _index += 3;
            return enable is { } on ? new RowSecurityStmt(table, on) : new ForceRowSecurityStmt(table, force);
        }

        return SessionStatement();
    }

    private bool RowSecurityAhead()
    {
        if (!(IsWord("ALTER") && IsWord("TABLE", 1)))
        {
            return false;
        }

        for (var k = 2; k < 12 && Peek(k).Kind != TokenKind.End; k++)
        {
            if (IsWord("ROW", k) && IsWord("LEVEL", k + 1) && IsWord("SECURITY", k + 2))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A role or user name, which may be written as a string, and MySQL's 'name'@'host' (the host is ignored).</summary>
    private string RoleName()
    {
        var name = Peek().Kind == TokenKind.String ? Advance().Text : Identifier();
        if (Peek().Kind == TokenKind.Parameter)
        {
            // @host is read as a parameter by the lexer.
            _index++;
        }
        else if (AcceptSymbol("@"))
        {
            _index++;
        }

        return name;
    }

    private List<string> NameList()
    {
        var names = new List<string>();
        do
        {
            names.Add(RoleName());
        }
        while (AcceptSymbol(","));
        return names;
    }

    private RoleStmt RoleOptions(RoleStmt role)
    {
        _ = AcceptWord("WITH");
        while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
        {
            if (AcceptWord("SUPERUSER"))
            {
                role = role with { Superuser = true };
            }
            else if (AcceptWord("NOSUPERUSER"))
            {
                role = role with { Superuser = false };
            }
            else if (AcceptWord("BYPASSRLS"))
            {
                role = role with { BypassRls = true };
            }
            else if (AcceptWord("NOBYPASSRLS"))
            {
                role = role with { BypassRls = false };
            }
            else if (AcceptWord("IN"))
            {
                _ = AcceptWord("ROLE") || AcceptWord("GROUP");
                role = role with { MemberOf = NameList() };
            }
            else if (AcceptWord("PASSWORD"))
            {
                // Passwords are read and forgotten: nothing authenticates.
                _index++;
            }
            else if (AcceptWord("IDENTIFIED"))
            {
                ExpectWord("BY");
                _index++;
            }
            else if (AcceptWord("LOGIN") || AcceptWord("NOLOGIN") || AcceptWord("INHERIT") || AcceptWord("CREATEDB") || AcceptWord("NOCREATEDB")
                || AcceptWord("CREATEROLE") || AcceptWord("NOCREATEROLE"))
            {
            }
            else if (AcceptWord("WITHOUT") || AcceptWord("FOR"))
            {
                ExpectWord("LOGIN");
                _ = Peek().Kind != TokenKind.End && !IsSymbol(";") ? Advance() : default;
            }
            else
            {
                throw NotSupported($"The role option {Peek().Text} is not supported.");
            }
        }

        return role;
    }

    private Statement Permission()
    {
        var verb = Advance().Text.ToUpperInvariant();
        var deny = verb == "DENY";
        var grant = verb == "GRANT";
        if (verb == "REVOKE" && IsWord("GRANT") && IsWord("OPTION", 1))
        {
            _index += 3;
            while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
            {
                _index++;
            }

            return new NoOpStmt("REVOKE GRANT OPTION");
        }

        var privileges = new List<string>();
        var columns = new List<string[]?>();
        do
        {
            var word = Advance().Text.ToUpperInvariant();
            if (word == "ALL")
            {
                _ = AcceptWord("PRIVILEGES");
            }

            privileges.Add(word);
            columns.Add(IsSymbol("(") ? IdentifierList() : null);
        }
        while (AcceptSymbol(","));

        var to = verb == "REVOKE" ? "FROM" : "TO";
        if (!AcceptWord("ON"))
        {
            // GRANT role TO name.
            if (!AcceptWord(to))
            {
                throw Error("Expected ON, TO or FROM");
            }

            var members = NameList();
            SkipGrantTail();
            if (columns.Any(c => c is not null))
            {
                throw Error("Privileges on columns need ON");
            }

            // Without ON, a privilege covers the whole database, as in SQL Server.
            if (deny || privileges.All(p => p is "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "CONNECT" or "EXECUTE"))
            {
                return new PermissionStmt(privileges, [PermissionDef.AllTables], members, grant) { Deny = deny };
            }

            return new MembershipStmt(privileges, members, grant);
        }

        var objects = new List<string>();
        var kind = PermissionKind.Object;
        var ignored = false;
        if (IsWord("ALL") && IsWord("IN", 2))
        {
            _index++;
            var what = Advance().Text.ToUpperInvariant();
            _index++;
            ExpectWord("SCHEMA");
            Identifier();
            kind = what switch
            {
                "TABLES" => PermissionKind.Object,
                "SEQUENCES" => PermissionKind.Sequence,
                "FUNCTIONS" or "PROCEDURES" or "ROUTINES" => PermissionKind.Routine,
                _ => throw NotSupported($"ALL {what} IN SCHEMA is not supported."),
            };
            objects.Add(PermissionDef.AllTables);
        }
        else if (IsWord("DATABASE") || IsWord("TYPE") || (IsWord("ALL") && !IsSymbol(".", 1)))
        {
            // Databases and types carry no checks here, so their grants are accepted and not stored.
            ignored = true;
            while (Peek().Kind != TokenKind.End && !IsWord("TO") && !IsWord("FROM"))
            {
                _index++;
            }
        }
        else
        {
            kind = AcceptWord("SCHEMA") ? PermissionKind.Schema
                : AcceptWord("SEQUENCE") ? PermissionKind.Sequence
                : AcceptWord("FUNCTION") || AcceptWord("PROCEDURE") || AcceptWord("ROUTINE") ? PermissionKind.Routine
                : PermissionKind.Object;
            if (kind == PermissionKind.Object)
            {
                _ = AcceptWord("TABLE") || AcceptWord("OBJECT");
            }

            _ = AcceptSymbol("::");
            do
            {
                objects.Add(kind == PermissionKind.Schema ? Identifier() : ObjectName());
                if (IsSymbol("("))
                {
                    if (kind == PermissionKind.Routine)
                    {
                        // The signature: there is no overloading.
                        SkipParentheses();
                    }
                    else
                    {
                        // SQL Server: ON table (columns).
                        var listed = IdentifierList();
                        for (var i = 0; i < columns.Count; i++)
                        {
                            columns[i] ??= listed;
                        }
                    }
                }
            }
            while (AcceptSymbol(","));
        }

        if (!AcceptWord(to))
        {
            throw Error("Expected " + to);
        }

        var grantees = NameList();
        SkipGrantTail();
        return ignored
            ? new NoOpStmt("GRANT")
            : new PermissionStmt(privileges, objects, grantees, grant)
            {
                Deny = deny,
                Kind = kind,
                Columns = columns.Any(c => c is not null) ? columns : null,
            };
    }

    /// <summary>A table or view. A default schema is dropped, another one is part of the name; *.* and db.* name every table.</summary>
    private string ObjectName()
    {
        var name = AcceptSymbol("*") ? "*" : Identifier();
        while (AcceptSymbol("."))
        {
            name += "." + (AcceptSymbol("*") ? "*" : Identifier());
        }

        while (name.IndexOf('.') is var dot and > 0 && IsDefaultSchema(name[..dot]))
        {
            name = name[(dot + 1)..];
        }

        return name.EndsWith('*') ? PermissionDef.AllTables : name;
    }

    private void SkipGrantTail()
    {
        while (AcceptWord("WITH") || AcceptWord("CASCADE") || AcceptWord("RESTRICT") || AcceptWord("GRANT") || AcceptWord("ADMIN") || AcceptWord("OPTION"))
        {
        }
    }

    private Statement Policy()
    {
        _index += 2;
        var name = Identifier();
        ExpectWord("ON");
        var table = ObjectName();
        var permissive = true;
        if (AcceptWord("AS"))
        {
            permissive = !AcceptWord("RESTRICTIVE");
            _ = permissive && AcceptWord("PERMISSIVE");
        }

        var command = AcceptWord("FOR") ? Advance().Text.ToUpperInvariant() : "ALL";
        if (command is not ("ALL" or "SELECT" or "INSERT" or "UPDATE" or "DELETE"))
        {
            throw Error("A policy is FOR ALL, SELECT, INSERT, UPDATE or DELETE");
        }

        var roles = AcceptWord("TO") ? NameList() : [];
        var (visible, visibleSql) = AcceptWord("USING") ? ParenthesisedCondition() : (null, null);
        Expr? check = null;
        string? checkSql = null;
        if (AcceptWord("WITH"))
        {
            ExpectWord("CHECK");
            (check, checkSql) = ParenthesisedCondition();
        }

        return new CreatePolicyStmt(new PolicyDef(name, table, permissive, command, roles, visible, check, visibleSql, checkSql));
    }

    /// <summary>SET ROLE and its relatives, EXECUTE AS USER, REVERT, and SET name.setting = value.</summary>
    private Statement? SessionStatement()
    {
        if (IsWord("REVERT"))
        {
            _index++;
            return new SetRoleStmt(null, Authorization: false);
        }

        if (IsWord("EXECUTE") && IsWord("AS", 1))
        {
            _index += 2;
            _ = AcceptWord("USER") || AcceptWord("LOGIN");
            ExpectSymbol("=");
            return new SetRoleStmt(RoleName(), Authorization: false);
        }

        if (IsWord("RESET") && IsWord("ROLE", 1))
        {
            _index += 2;
            return new SetRoleStmt(null, Authorization: false);
        }

        if (IsWord("RESET") && IsWord("SESSION", 1) && IsWord("AUTHORIZATION", 2))
        {
            _index += 3;
            return new SetRoleStmt(null, Authorization: true);
        }

        if (!IsWord("SET"))
        {
            return null;
        }

        var start = _index;
        _index++;
        var local = AcceptWord("LOCAL");
        var session = !local && AcceptWord("SESSION");
        if (AcceptWord("AUTHORIZATION") || (session && IsWord("SESSION") && IsWord("AUTHORIZATION", 1) && (_index += 2) > 0))
        {
            return new SetRoleStmt(AcceptWord("DEFAULT") ? null : RoleName(), Authorization: true);
        }

        if (AcceptWord("ROLE"))
        {
            return new SetRoleStmt(AcceptWord("NONE") || AcceptWord("DEFAULT") ? null : RoleName(), Authorization: false);
        }

        // Only settings with a dot, such as app.tenant, are kept: policies read them with current_setting.
        var name = Peek().Kind == TokenKind.QuotedIdentifier || (Peek().Kind == TokenKind.Word && IsSymbol(".", 1)) || Peek().Text.Contains('.')
            ? Advance().Text
            : null;
        if (name is null)
        {
            _index = start;
            return null;
        }

        while (AcceptSymbol("."))
        {
            name += "." + Advance().Text;
        }

        if (!name.Contains('.') || !(AcceptSymbol("=") || AcceptWord("TO")))
        {
            _index = start;
            return null;
        }

        var value = AcceptWord("DEFAULT") ? new Literal(null)
            : Peek().Kind == TokenKind.Word && (IsSymbol(";", 1) || Peek(1).Kind == TokenKind.End) ? new Literal(Advance().Text)
            : Expression();
        return new SetSettingStmt(name, value, local);
    }

    // ---- bulk loading ----

    private Statement? BulkLoad()
    {
        if (IsWord("LOAD") && IsWord("DATA", 1))
        {
            return LoadData();
        }

        if (IsWord("BULK") && IsWord("INSERT", 1))
        {
            return BulkInsert();
        }

        return null;
    }

    private string FilePath() => Peek().Kind == TokenKind.String ? Advance().Text : throw Error("Expected a file path in quotes");

    private char OneCharacter()
    {
        var text = Peek().Kind == TokenKind.String ? Advance().Text : throw Error("Expected a character in quotes");
        return text switch
        {
            "\\t" or "\t" => '\t',
            "\\n" or "\n" or "\r\n" or "\\r\\n" or "0x0a" => '\n',
            { Length: 1 } => text[0],
            _ => throw NotSupported("Terminators of more than one character are not supported."),
        };
    }

    /// <summary>MySQL's LOAD DATA [LOCAL] INFILE.</summary>
    private CopyStmt LoadData()
    {
        _index += 2;
        _ = AcceptWord("LOW_PRIORITY") || AcceptWord("CONCURRENT");
        _ = AcceptWord("LOCAL");
        ExpectWord("INFILE");
        var path = FilePath();
        var conflict = AcceptWord("REPLACE") ? "REPLACE" : AcceptWord("IGNORE") ? "IGNORE" : null;
        ExpectWord("INTO");
        ExpectWord("TABLE");
        var table = ObjectName();
        if (AcceptWord("CHARACTER"))
        {
            ExpectWord("SET");
            _index++;
        }

        var delimiter = '\t';
        var quoted = false;
        var skip = 0;
        if (AcceptWord("FIELDS") || AcceptWord("COLUMNS"))
        {
            while (true)
            {
                _ = AcceptWord("OPTIONALLY");
                if (AcceptWord("TERMINATED"))
                {
                    ExpectWord("BY");
                    delimiter = OneCharacter();
                }
                else if (AcceptWord("ENCLOSED"))
                {
                    ExpectWord("BY");
                    quoted = OneCharacter() == '"' ? true : throw NotSupported("Only \" can enclose fields.");
                }
                else
                {
                    break;
                }
            }
        }

        if (AcceptWord("LINES"))
        {
            ExpectWord("TERMINATED");
            ExpectWord("BY");
            if (OneCharacter() != '\n')
            {
                throw NotSupported("Lines end with a newline.");
            }
        }

        if (AcceptWord("IGNORE"))
        {
            skip = int.Parse(Advance().Text, System.Globalization.CultureInfo.InvariantCulture);
            _ = AcceptWord("LINES") || AcceptWord("ROWS");
        }

        var columns = IsSymbol("(") ? IdentifierList() : null;
        return new CopyStmt(table, columns, null, true, path, quoted, false, delimiter)
        {
            Skip = skip, Conflict = conflict, Escapes = true, EmptyIsNull = false,
        };
    }

    /// <summary>SQL Server's BULK INSERT.</summary>
    private CopyStmt BulkInsert()
    {
        _index += 2;
        var table = ObjectName();
        ExpectWord("FROM");
        var path = FilePath();
        var (csv, delimiter, skip) = (false, (char?)null, 0);
        if (AcceptWord("WITH"))
        {
            ExpectSymbol("(");
            do
            {
                var option = Advance().Text.ToUpperInvariant();
                if (option is "TABLOCK" or "KEEPNULLS" or "CHECK_CONSTRAINTS" or "FIRE_TRIGGERS")
                {
                    continue;
                }

                ExpectSymbol("=");
                switch (option)
                {
                    case "FIELDTERMINATOR":
                        delimiter = OneCharacter();
                        break;
                    case "ROWTERMINATOR":
                        if (OneCharacter() != '\n')
                        {
                            throw NotSupported("Rows end with a newline.");
                        }

                        break;
                    case "FIRSTROW":
                        skip = Math.Max(0, int.Parse(Advance().Text, System.Globalization.CultureInfo.InvariantCulture) - 1);
                        break;
                    case "FORMAT":
                        csv = OneWord() == "CSV" ? true : throw NotSupported("Only FORMAT = 'CSV' is supported.");
                        break;
                    case "BATCHSIZE" or "CODEPAGE":
                        _index++;
                        break;
                    default:
                        throw NotSupported($"BULK INSERT option {option} is not supported.");
                }
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
        }

        return new CopyStmt(table, null, null, true, path, csv, false, delimiter ?? (csv ? ',' : '\t')) { Skip = skip, EmptyIsNull = true };

        string OneWord() => Advance().Text.ToUpperInvariant();
    }
}
