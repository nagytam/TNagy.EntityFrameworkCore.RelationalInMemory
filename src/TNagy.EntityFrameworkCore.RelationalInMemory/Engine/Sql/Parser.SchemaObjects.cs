namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// Schema objects: partitioning and inheritance, graph, composite and table types, ALTER TYPE and ALTER VIEW, synonyms,
/// extensions, rules, aggregates, server-level objects, SQL Server index maintenance and SQLite's rtree.
/// </summary>
internal sealed partial class Parser
{
    /// <summary>The variables of the batch that are tables, with their @.</summary>
    private readonly HashSet<string> _tableVariables = new(StringComparer.OrdinalIgnoreCase);

    private bool SqlServerSyntax => Dialect.IsSqlServerFamily(_compatibility);

    private bool PostgresSyntax => _compatibility == RelationalInMemoryCompatibility.PostgreSql;

    private Statement? SchemaObjectStatement()
    {
        if (IsWord("CREATE"))
        {
            var start = _index;
            var from = Advance().Start;
            if (SqlServerSyntax && IsWord("OR") && IsWord("ALTER", 1))
            {
                // CREATE OR ALTER replaces the module if it exists, which OR REPLACE does elsewhere.
                _tokens[_index + 1] = _tokens[_index + 1] with { Text = "REPLACE" };
            }
            var orReplace = false;
            if (IsWord("OR") && IsWord("REPLACE", 1))
            {
                _index += 2;
                orReplace = true;
            }

            var created = CreateObject(from, orReplace);
            if (created is null)
            {
                _index = start;
            }

            return created;
        }

        if (IsWord("DROP"))
        {
            return DropSchemaObject();
        }

        if (IsWord("ALTER"))
        {
            return FurtherAlterStatement() ?? AlterObject();
        }

        if (SqlServerSyntax && IsWord("UPDATE") && IsWord("STATISTICS", 1) && !IsWord("SET", 2))
        {
            SkipRest();
            return new NoOpStmt("UPDATE STATISTICS");
        }

        if (PostgresSyntax)
        {
            var at = IsWord("UPDATE") ? 1 : IsWord("DELETE") && IsWord("FROM", 1) ? 2 : IsWord("TRUNCATE") ? IsWord("TABLE", 1) ? 2 : 1 : 0;
            if (at > 0 && IsWord("ONLY", at) && Peek(at + 1).Kind is TokenKind.Word or TokenKind.QuotedIdentifier && !IsWord("SET", at + 1))
            {
                _tokens.RemoveAt(_index + at);
                return new OnlyStmt(Statement());
            }
        }

        if (SqlServerSyntax && IsWord("DECLARE") && Peek(1).Kind == TokenKind.Parameter)
        {
            return DeclareTableVariable();
        }

        return null;
    }

    private Statement? CreateObject(int from, bool orReplace)
    {
        if (IsWord("TYPE"))
        {
            return CompositeOrTableType(from);
        }

        if (IsWord("TABLE"))
        {
            return PartitionOf();
        }

        if (IsWord("VIRTUAL") && IsWord("TABLE", 1) && IsSqliteSyntax)
        {
            return Rtree(from);
        }

        var publicSynonym = IsWord("PUBLIC") && IsWord("SYNONYM", 1);
        if (IsWord("SYNONYM") || publicSynonym)
        {
            if (!(SqlServerSyntax || _compatibility is RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.Db2))
            {
                throw NotSupported("Synonyms belong to SQL Server, Oracle and Db2.");
            }

            _index += publicSynonym ? 2 : 1;
            var name = QualifiedName();
            ExpectWord("FOR");
            var target = QualifiedName();
            return new DefineStmt(new SynonymDef(name, target, TextFrom(from)), false, orReplace, []);
        }

        if (PostgresSyntax && AcceptWord("EXTENSION"))
        {
            var ifNotExists = AcceptIfNotExists();
            var name = Identifier().ToLowerInvariant();
            if (name is not ("plpgsql" or "uuid-ossp" or "pgcrypto" or "vector" or "pg_trgm" or "btree_gin" or "btree_gist" or "citext" or "hstore"))
            {
                throw NotSupported($"Extension {name} is not emulated.");
            }

            SkipRest();
            return new DefineStmt(new ScriptedDef("extension:" + name, $"CREATE EXTENSION IF NOT EXISTS \"{name}\""), ifNotExists, false, []);
        }

        if (PostgresSyntax && AcceptWord("RULE"))
        {
            var name = Identifier();
            ExpectWord("AS");
            ExpectWord("ON");
            var action = Advance().Text.ToUpperInvariant();
            ExpectWord("TO");
            var table = QualifiedName();
            if (!(action is "INSERT" or "UPDATE" or "DELETE" && AcceptWord("DO") && AcceptWord("INSTEAD") && AcceptWord("NOTHING")))
            {
                throw NotSupported("Only unconditional ON INSERT, UPDATE or DELETE DO INSTEAD NOTHING rules are supported.");
            }

            return new DefineStmt(new ScriptedDef($"rule:{table}:{action}:{name}", TextFrom(from)) { Table = table }, false, orReplace, [table]);
        }

        if (PostgresSyntax && AcceptWord("AGGREGATE"))
        {
            return Aggregate(from, orReplace);
        }

        if (PostgresSyntax && AcceptWord("PUBLICATION"))
        {
            var name = Identifier();
            var tables = new List<string>();
            if (AcceptWord("FOR"))
            {
                if (AcceptWord("ALL"))
                {
                    ExpectWord("TABLES");
                }
                else
                {
                    ExpectWord("TABLE");
                    do
                    {
                        _ = AcceptWord("ONLY");
                        tables.Add(QualifiedName());
                    }
                    while (AcceptSymbol(","));
                }
            }

            SkipRest();
            return new DefineStmt(new ScriptedDef("publication:" + name, TextFrom(from)), false, false, tables);
        }

        if (IsWord("DATABASE") && Peek(1).Kind != TokenKind.End)
        {
            throw NotSupported("CREATE DATABASE is not supported: a database is made by opening a connection with its name.");
        }

        if (IsWord("TABLESPACE") || ((IsWord("TEMPORARY") || IsWord("UNDO") || IsWord("BIGFILE")) && IsWord("TABLESPACE", 1)))
        {
            // Tablespaces only say where data is stored.
            SkipRest();
            return new NoOpStmt("CREATE TABLESPACE");
        }

        if (IsWord("SERVER") || IsWord("SUBSCRIPTION") || (IsWord("FOREIGN") && (IsWord("TABLE", 1) || IsWord("DATA", 1))) || (IsWord("USER") && IsWord("MAPPING", 1)))
        {
            throw NotSupported("Foreign data wrappers, servers, user mappings, foreign tables and subscriptions are not supported: there is no remote database.");
        }

        if (IsWord("ASSEMBLY"))
        {
            throw NotSupported("Assemblies are not supported: the engine cannot run CLR code.");
        }

        if (IsWord("EVENT") || (IsWord("DEFINER") && _tokens.Skip(_index).TakeWhile(t => t.Text.ToUpperInvariant() is not ("TRIGGER" or "VIEW" or "PROCEDURE" or "FUNCTION"))
            .Any(t => t.Text.Equals("EVENT", StringComparison.OrdinalIgnoreCase))))
        {
            throw NotSupported("Scheduled events are not supported: the engine runs statements only when a client sends them.");
        }

        return SqlServerSyntax ? SqlServerObject(from) : PostgresStatistics(from);
    }

    private DefineStmt? PostgresStatistics(int from)
    {
        if (!(PostgresSyntax && AcceptWord("STATISTICS")))
        {
            return null;
        }

        var ifNotExists = AcceptIfNotExists();
        var name = Identifier();
        while (!AcceptWord("FROM"))
        {
            if (Peek().Kind == TokenKind.End)
            {
                throw Error("Expected FROM");
            }

            _index++;
        }

        var table = QualifiedName();
        return new DefineStmt(new ScriptedDef("statistics:" + name, TextFrom(from)) { Table = table }, ifNotExists, false, [table]);
    }

    private Statement? SqlServerObject(int from)
    {
        if (AcceptWord("LOGIN"))
        {
            var name = Identifier();
            SkipRest();
            // The password is not kept: the engine does not authenticate.
            return new DefineStmt(new ScriptedDef("login:" + name, $"CREATE LOGIN [{name}]"), false, false, []);
        }

        if (AcceptWord("STATISTICS"))
        {
            var name = Identifier();
            ExpectWord("ON");
            var table = QualifiedName();
            SkipRest();
            return new DefineStmt(new ScriptedDef($"statistics:{table}.{name}", TextFrom(from)) { Table = table }, false, false, [table]);
        }

        if (IsWord("FULLTEXT") && IsWord("CATALOG", 1))
        {
            _index += 2;
            var name = Identifier();
            SkipRest();
            return new DefineStmt(new ScriptedDef("fulltextcatalog:" + name, TextFrom(from)), false, false, []);
        }

        if (IsWord("FULLTEXT") && IsWord("INDEX", 1) && IsWord("ON", 2))
        {
            _index += 3;
            var table = QualifiedName();
            SkipRest();
            return new DefineStmt(new ScriptedDef("fulltextindex:" + table, TextFrom(from)) { Table = table }, false, false, [table]);
        }

        if (IsWord("PARTITION") && IsWord("FUNCTION", 1))
        {
            _index += 2;
            var name = Identifier();
            SkipRest();
            return new DefineStmt(new ScriptedDef("partitionfunction:" + name, TextFrom(from)), false, false, []);
        }

        if (IsWord("PARTITION") && IsWord("SCHEME", 1))
        {
            _index += 2;
            var name = Identifier();
            ExpectWord("AS");
            ExpectWord("PARTITION");
            var function = Identifier();
            SkipRest();
            if (_find is not null && _find("partitionfunction:" + function) is null)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No partition function named {function}.");
            }

            return new DefineStmt(new ScriptedDef("partitionscheme:" + name, TextFrom(from)), false, false, []);
        }

        return SqlServerIndex();
    }

    private SqlServerIndexStmt? SqlServerIndex()
    {
        var unique = AcceptWord("UNIQUE");
        var clustered = AcceptWord("CLUSTERED");
        var nonClustered = !clustered && AcceptWord("NONCLUSTERED");
        var columnStore = AcceptWord("COLUMNSTORE");
        // A plain CREATE [UNIQUE] INDEX without options is read as in every dialect.
        var plain = !(clustered || nonClustered || columnStore) && !_tokens.Skip(_index).Any(t => t.Text.Equals("WITH", StringComparison.OrdinalIgnoreCase));
        if (plain || !IsWord("INDEX"))
        {
            _index -= (unique ? 1 : 0) + (clustered || nonClustered ? 1 : 0) + (columnStore ? 1 : 0);
            return null;
        }

        _index++;
        var kind = (clustered ? "CLUSTERED" : "NONCLUSTERED") + (columnStore ? " COLUMNSTORE" : string.Empty);
        string name;
        string table;
        CreateIndexStmt? create = null;
        if (columnStore && clustered)
        {
            if (unique)
            {
                throw Error("A columnstore index cannot be unique");
            }

            name = Identifier();
            ExpectWord("ON");
            table = QualifiedName();
        }
        else
        {
            var statement = CreateIndex(unique);
            create = statement as CreateIndexStmt ?? throw NotSupported("Expression indexes are not SQL Server syntax.");
            (name, table) = (create.Definition.Name, create.Table);
        }

        var dropExisting = false;
        if (AcceptWord("WITH"))
        {
            ExpectSymbol("(");
            do
            {
                var option = Advance().Text.ToUpperInvariant();
                ExpectSymbol("=");
                var value = Advance().Text.ToUpperInvariant();
                if (option == "IGNORE_DUP_KEY" && value == "ON")
                {
                    throw NotSupported("IGNORE_DUP_KEY = ON is not supported.");
                }

                dropExisting |= option == "DROP_EXISTING" && value == "ON";
                _ = AcceptWord("MINUTES");
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
        }

        if (AcceptWord("ON"))
        {
            // The filegroup or partition scheme.
            _index++;
            if (IsSymbol("("))
            {
                SkipParentheses();
            }
        }

        return new SqlServerIndexStmt(create, name, table, kind, dropExisting);
    }

    private Statement? DropSchemaObject()
    {
        var start = _index;
        _index++;
        (string Prefix, string Kind)? simple = null;
        if (AcceptWord("SYNONYM") || (IsWord("PUBLIC") && IsWord("SYNONYM", 1) && Skip(2)))
        {
            simple = ("synonym:", "synonym");
        }
        else if (AcceptWord("EXTENSION"))
        {
            simple = ("extension:", "extension");
        }
        else if (AcceptWord("PUBLICATION"))
        {
            simple = ("publication:", "publication");
        }
        else if (SqlServerSyntax && AcceptWord("LOGIN"))
        {
            simple = ("login:", "login");
        }
        else if (AcceptWord("STATISTICS"))
        {
            simple = ("statistics:", "statistics");
        }
        else if (IsWord("FULLTEXT") && IsWord("CATALOG", 1) && Skip(2))
        {
            simple = ("fulltextcatalog:", "full-text catalog");
        }
        else if (IsWord("FULLTEXT") && IsWord("INDEX", 1) && IsWord("ON", 2) && Skip(3))
        {
            simple = ("fulltextindex:", "full-text index");
        }
        else if (IsWord("PARTITION") && IsWord("FUNCTION", 1) && Skip(2))
        {
            simple = ("partitionfunction:", "partition function");
        }
        else if (IsWord("PARTITION") && IsWord("SCHEME", 1) && Skip(2))
        {
            simple = ("partitionscheme:", "partition scheme");
        }
        else if (PostgresSyntax && AcceptWord("AGGREGATE"))
        {
            var ifAggregate = AcceptIfExists();
            var aggregate = QualifiedName();
            SkipRest();
            return new UndefineStmt("aggregate:" + aggregate, ifAggregate, "aggregate");
        }
        else if (PostgresSyntax && AcceptWord("RULE"))
        {
            var ifRule = AcceptIfExists();
            var rule = Identifier();
            ExpectWord("ON");
            var table = QualifiedName();
            SkipRest();
            return new UndefineStmt($"rule:{table}::{rule}", ifRule, "rule");
        }
        else if (IsWord("TABLESPACE"))
        {
            SkipRest();
            return new NoOpStmt("DROP TABLESPACE");
        }
        else if (IsMySqlFamily && AcceptWord("EVENT"))
        {
            var ifEvent = AcceptIfExists();
            var name = Identifier();
            return new UndefineStmt("event:" + name, ifEvent, "event");
        }
        else if (IsWord("DATABASE") && Peek(1).Kind != TokenKind.End)
        {
            throw NotSupported("DROP DATABASE is not supported; use RelationalInMemoryDatabase.Drop.");
        }

        if (simple is not { } found)
        {
            _index = start;
            return null;
        }

        var ifExists = AcceptIfExists();
        var dropped = QualifiedName();
        SkipRest();
        return new UndefineStmt(found.Prefix + dropped, ifExists, found.Kind);
    }

    private bool Skip(int count)
    {
        _index += count;
        return true;
    }

    private Statement? AlterObject()
    {
        var start = _index;
        _index++;
        if (AcceptWord("VIEW"))
        {
            var name = QualifiedName();
            if (AcceptWord("RENAME"))
            {
                ExpectWord("TO");
                return new AlterViewStmt(name, Identifier(), null);
            }

            if (!(SqlServerSyntax || IsMySqlFamily) || !IsWord("AS") && !IsSymbol("("))
            {
                throw NotSupported("This ALTER VIEW form is not supported.");
            }

            var from = _tokens[start + 1].Start;
            var columns = IsSymbol("(") ? IdentifierList() : null;
            ExpectWord("AS");
            var query = Query();
            return new AlterViewStmt(name, null, new CreateViewStmt(name, columns, query, "CREATE " + TextFrom(from), true));
        }

        if (PostgresSyntax && AcceptWord("TYPE"))
        {
            return AlterType();
        }

        if (PostgresSyntax && AcceptWord("PUBLICATION"))
        {
            var name = Identifier();
            SkipRest();
            return _find is null || _find("publication:" + name) is not null
                ? new NoOpStmt("ALTER PUBLICATION")
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No publication named {name}.");
        }

        if (IsWord("TABLESPACE"))
        {
            SkipRest();
            return new NoOpStmt("ALTER TABLESPACE");
        }

        if (IsWord("INDEX") && IsWord("ON", 2))
        {
            _index++;
            var name = AcceptWord("ALL") ? null : Identifier();
            ExpectWord("ON");
            var table = QualifiedName();
            var action = Advance().Text.ToUpperInvariant();
            if (action is not ("REBUILD" or "REORGANIZE" or "DISABLE" or "SET"))
            {
                throw NotSupported($"ALTER INDEX {action} is not supported.");
            }

            var rest = _tokens.Skip(_index).Any(t => t.Text.Equals("IGNORE_DUP_KEY", StringComparison.OrdinalIgnoreCase));
            SkipRest();
            return rest ? throw NotSupported("IGNORE_DUP_KEY is not supported.") : new AlterIndexStmt(name, table, action);
        }

        if (SqlServerSyntax && AcceptWord("LOGIN"))
        {
            var name = Identifier();
            SkipRest();
            return _find is null || _find("login:" + name) is not null
                ? new NoOpStmt("ALTER LOGIN")
                : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No login named {name}.");
        }

        if (SqlServerSyntax && AcceptWord("DATABASE"))
        {
            return AlterDatabase();
        }

        if (PostgresSyntax && AcceptWord("TABLE"))
        {
            _ = AcceptIfExists();
            _ = AcceptWord("ONLY");
            var table = QualifiedName();
            if (IsWord("ATTACH") && IsWord("PARTITION", 1))
            {
                _index += 2;
                var child = QualifiedName();
                return new AttachPartitionStmt(table, child, Bound());
            }

            if (IsWord("DETACH") && IsWord("PARTITION", 1))
            {
                _index += 2;
                var child = QualifiedName();
                _ = AcceptWord("CONCURRENTLY") || AcceptWord("FINALIZE");
                return new AttachPartitionStmt(table, child, null);
            }
        }

        _index = start;
        return null;
    }

    private NoOpStmt AlterDatabase()
    {
        _index++;
        ExpectWord("SET");
        do
        {
            var option = Advance().Text.ToUpperInvariant();
            _ = AcceptSymbol("=");
            var value = IsSymbol("(") || Peek().Kind == TokenKind.End ? string.Empty : Peek().Text.ToUpperInvariant();
            switch (option)
            {
                // Storage, maintenance and concurrency settings that change no result here.
                case "RECOVERY" or "AUTO_SHRINK" or "AUTO_CLOSE" or "AUTO_CREATE_STATISTICS" or "AUTO_UPDATE_STATISTICS" or "PAGE_VERIFY"
                    or "QUERY_STORE" or "COMPATIBILITY_LEVEL" or "ENCRYPTION" or "TRUSTWORTHY" or "DELAYED_DURABILITY" or "TARGET_RECOVERY_TIME"
                    or "ALLOW_SNAPSHOT_ISOLATION" or "READ_COMMITTED_SNAPSHOT" or "AUTO_UPDATE_STATISTICS_ASYNC":
                    break;
                case "MULTI_USER" or "READ_WRITE" or "ONLINE":
                    continue;
                case "ANSI_NULLS" or "ANSI_PADDING" or "ANSI_WARNINGS" or "ARITHABORT" or "QUOTED_IDENTIFIER" or "CONCAT_NULL_YIELDS_NULL" or "ANSI_NULL_DEFAULT" when value == "ON":
                    break;
                default:
                    throw NotSupported($"ALTER DATABASE SET {option} {value} is not supported.");
            }

            if (Peek().Kind != TokenKind.End && !IsSymbol("("))
            {
                _index++;
            }

            if (IsSymbol("="))
            {
                _index += 2;
            }

            if (IsSymbol("("))
            {
                SkipParentheses();
            }
        }
        while (AcceptSymbol(","));
        SkipRest();
        return new NoOpStmt("ALTER DATABASE");
    }

    private AlterTypeStmt AlterType()
    {
        var name = QualifiedName();
        if (AcceptWord("ADD"))
        {
            if (AcceptWord("VALUE"))
            {
                var ifNotExists = AcceptIfNotExists();
                var value = StringLiteral();
                var before = AcceptWord("BEFORE");
                var other = before || AcceptWord("AFTER") ? StringLiteral() : null;
                return new AlterTypeStmt(name, "ADD VALUE", value, other, before, ifNotExists);
            }

            ExpectWord("ATTRIBUTE");
            var attribute = Identifier();
            var type = TypeName();
            SkipRest();
            return new AlterTypeStmt(name, "ADD ATTRIBUTE", attribute, type);
        }

        if (AcceptWord("DROP"))
        {
            ExpectWord("ATTRIBUTE");
            var ifExists = AcceptIfExists();
            var attribute = Identifier();
            SkipRest();
            return new AlterTypeStmt(name, "DROP ATTRIBUTE", attribute, IfNotExists: ifExists);
        }

        if (AcceptWord("RENAME"))
        {
            if (AcceptWord("TO"))
            {
                return new AlterTypeStmt(name, "RENAME", Identifier());
            }

            if (AcceptWord("ATTRIBUTE"))
            {
                var attribute = Identifier();
                ExpectWord("TO");
                var renamed = Identifier();
                SkipRest();
                return new AlterTypeStmt(name, "RENAME ATTRIBUTE", attribute, renamed);
            }

            ExpectWord("VALUE");
            var from = StringLiteral();
            ExpectWord("TO");
            return new AlterTypeStmt(name, "RENAME VALUE", from, StringLiteral());
        }

        if (AcceptWord("OWNER"))
        {
            SkipRest();
            return new AlterTypeStmt(name, "OWNER");
        }

        throw NotSupported("This ALTER TYPE form is not supported.");
    }

    private string StringLiteral() => Peek().Kind == TokenKind.String ? (string)Advance().Value! : throw Error("Expected a string");

    private void SkipRest()
    {
        while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
        {
            _index++;
        }
    }

    /// <summary>A name with an optional schema, which is dropped when it is a default one.</summary>
    private string QualifiedName()
    {
        var name = Identifier();
        while (AcceptSymbol("."))
        {
            var member = Identifier();
            name = name.ToUpperInvariant() is "DBO" or "PUBLIC" or "MAIN" ? member : name + "." + member;
        }

        return name;
    }

    // ---- types ----

    private Statement? CompositeOrTableType(int from)
    {
        var start = _index;
        _index++;
        var name = QualifiedName();
        if (!AcceptWord("AS"))
        {
            _index = start;
            return null;
        }

        if (SqlServerSyntax && AcceptWord("TABLE"))
        {
            // The body is read as a table of the type's name; each variable takes a copy.
            _tokens.Insert(_index, new Token(TokenKind.QuotedIdentifier, name, null, Peek().Start, Peek().Start));
            var create = CreateTable(false);
            if (_exclusions.Count > 0 || create.Definition.ForeignKeys.Count > 0)
            {
                throw NotSupported("A table type cannot have foreign keys or exclusion constraints.");
            }

            _tokens.RemoveAt(_tokens.FindIndex(t => t.Start == t.End && t.Kind == TokenKind.QuotedIdentifier && t.Text == name));
            _index--;
            return new DefineStmt(new TableTypeDef(name, create, TextFrom(from)), false, false, []);
        }

        if (!(PostgresSyntax && IsSymbol("(")))
        {
            _index = start;
            return null;
        }

        _index++;
        var attributes = new List<(string Name, string Type)>();
        while (!AcceptSymbol(")"))
        {
            var attribute = Identifier();
            var type = TypeName();
            if (!StoreTypes.IsKnown(type))
            {
                throw NotSupported($"Attribute type '{type}' is not supported.");
            }

            attributes.Add((attribute, type));
            _ = AcceptSymbol(",");
        }

        return new CreateTypeStmt(CompositeType(name, attributes, TextFrom(from)));
    }

    internal static UserTypeDef CompositeType(string name, IReadOnlyList<(string Name, string Type)> attributes, string sql) =>
        new(name, "text", false, $"RECORD_VALID(VALUE, '{string.Join(";", attributes.Select(a => a.Type))}')", null, sql) { Attributes = attributes };

    private DeclareTableStmt? DeclareTableVariable()
    {
        var k = IsWord("AS", 2) ? 3 : 2;
        var isTable = IsWord("TABLE", k) && IsSymbol("(", k + 1);
        var typeName = IsWord("dbo", k) && IsSymbol(".", k + 1) ? k + 2 : k;
        if (!isTable && !(Peek(typeName).Kind is TokenKind.Word or TokenKind.QuotedIdentifier && _find?.Invoke("tabletype:" + Peek(typeName).Text) is not null))
        {
            return null;
        }

        var variable = "@" + Peek(1).Text;
        _index += isTable ? k + 1 : typeName;
        CreateTableStmt? create = null;
        string? type = null;
        if (isTable)
        {
            _tokens.Insert(_index, new Token(TokenKind.QuotedIdentifier, variable, null, Peek().Start, Peek().Start));
            create = CreateTable(false);
        }
        else
        {
            type = Identifier();
        }

        _tableVariables.Add(variable);
        return new DeclareTableStmt(variable, create, type);
    }

    /// <summary>A table-typed parameter of a procedure, which its body reads as a table.</summary>
    private void DeclareTableParameter(string name, string type)
    {
        if (_find?.Invoke("tabletype:" + type) is not null)
        {
            _tableVariables.Add("@" + name);
        }
    }

    // ---- partitioning, inheritance and graph tables ----

    private Statement TableSuffix(Statement created)
    {
        if (created is not CreateTableStmt create)
        {
            return created;
        }

        var inherits = new List<string>();
        if (PostgresSyntax && AcceptWord("INHERITS"))
        {
            ExpectSymbol("(");
            do
            {
                inherits.Add(QualifiedName());
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
        }

        var (strategy, keys) = PartitionBy();
        bool? edge = null;
        if (SqlServerSyntax && IsWord("AS") && (IsWord("NODE", 1) || IsWord("EDGE", 1)))
        {
            _index++;
            edge = Advance().Text.Equals("EDGE", StringComparison.OrdinalIgnoreCase);
        }

        return inherits.Count > 0 || strategy is not null || edge is not null ? new CreateHierarchyStmt(create, inherits, strategy, keys, edge) : create;
    }

    private (string? Strategy, List<Expr>? Keys) PartitionBy()
    {
        if (!(PostgresSyntax && IsWord("PARTITION") && IsWord("BY", 1)))
        {
            return (null, null);
        }

        _index += 2;
        var strategy = Advance().Text.ToUpperInvariant();
        if (strategy is not ("RANGE" or "LIST"))
        {
            throw NotSupported($"PARTITION BY {strategy} is not supported: only RANGE and LIST route rows as PostgreSQL does.");
        }

        ExpectSymbol("(");
        var keys = ExpressionList();
        ExpectSymbol(")");
        return strategy == "LIST" && keys.Count != 1 ? throw Error("LIST partitioning takes one key") : (strategy, keys.ToList());
    }

    private CreatePartitionStmt? PartitionOf()
    {
        var start = _index;
        _index++;
        var ifNotExists = AcceptIfNotExists();
        if (Peek().Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier) || !(IsWord("PARTITION", 1) && IsWord("OF", 2)
            || IsSymbol(".", 1) && IsWord("PARTITION", 3) && IsWord("OF", 4)))
        {
            _index = start;
            return null;
        }

        var name = QualifiedName();
        _index += 2;
        var parent = QualifiedName();
        if (IsSymbol("("))
        {
            throw NotSupported("Column and constraint overrides in PARTITION OF are not supported.");
        }

        var bound = Bound();
        var (strategy, keys) = PartitionBy();
        return new CreatePartitionStmt(name, parent, bound, ifNotExists, strategy, keys);
    }

    private PartitionBound Bound()
    {
        if (AcceptWord("DEFAULT"))
        {
            return new PartitionBound(true, null, null, null);
        }

        ExpectWord("FOR");
        ExpectWord("VALUES");
        if (AcceptWord("IN"))
        {
            return new PartitionBound(false, null, null, BoundList());
        }

        if (IsWord("WITH"))
        {
            throw NotSupported("Hash partitions are not supported.");
        }

        ExpectWord("FROM");
        var from = BoundList();
        ExpectWord("TO");
        return new PartitionBound(false, from, BoundList(), null);
    }

    private List<Expr> BoundList()
    {
        ExpectSymbol("(");
        var items = new List<Expr>();
        do
        {
            var max = IsWord("MAXVALUE");
            items.Add(max || IsWord("MINVALUE") ? Skip(1) ? new Literal(max ? Executor.MaxBound : Executor.MinBound) : null! : Expression());
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        return items;
    }

    // ---- graph MATCH ----

    /// <summary>MATCH(a-(e)-&gt;b&lt;-(f)-c [AND ...]): each arrow compares the edge's $from_id and $to_id with the nodes.</summary>
    private Expr GraphMatch()
    {
        _index += 2;
        Expr? condition = null;
        do
        {
            var node = Identifier();
            do
            {
                var before = Arrow();
                ExpectSymbol("(");
                var edge = Identifier();
                ExpectSymbol(")");
                var after = Arrow();
                var next = Identifier();
                var (source, target) = (before, after) switch
                {
                    ("-", "->") => (node, next),
                    ("<-", "-") => (next, node),
                    _ => throw Error("Expected -(edge)-> or <-(edge)- in MATCH"),
                };
                foreach (var (column, end) in new[] { ("$from_id", source), ("$to_id", target) })
                {
                    var equal = new BinaryOp("=", new ColumnRef(edge, column), new ColumnRef(end, "$node_id"));
                    condition = condition is null ? equal : new BinaryOp("AND", condition, equal);
                }

                node = next;
            }
            while (!IsSymbol(")") && !IsWord("AND"));
        }
        while (AcceptWord("AND"));
        ExpectSymbol(")");
        return condition!;
    }

    private string Arrow()
    {
        var text = string.Empty;
        while (Peek().Kind == TokenKind.Symbol && Peek().Text is not ("(" or ")"))
        {
            text += Advance().Text;
        }

        return text;
    }

    // ---- aggregates ----

    private DefineStmt Aggregate(int from, bool orReplace)
    {
        var name = QualifiedName();
        SkipParentheses();
        ExpectSymbol("(");
        string? transition = null, state = null, final = null, initial = null;
        do
        {
            var option = Advance().Text.ToUpperInvariant();
            ExpectSymbol("=");
            switch (option)
            {
                case "SFUNC":
                    transition = QualifiedName();
                    break;
                case "STYPE":
                    state = TypeName();
                    break;
                case "FINALFUNC":
                    final = QualifiedName();
                    break;
                case "INITCOND":
                    initial = StringLiteral();
                    break;
                default:
                    throw NotSupported($"Aggregate option {option} is not supported.");
            }
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        return transition is null || state is null
            ? throw Error("CREATE AGGREGATE needs SFUNC and STYPE")
            : new DefineStmt(new AggregateDef(name, transition, state, final, initial, TextFrom(from)), false, orReplace, []);
    }

    /// <summary>A call of a user aggregate collects its values, which the transition function then folds.</summary>
    private Expr UserAggregate(Expr expr)
    {
        if (expr is WindowCall window && _find?.Invoke("aggregate:" + window.Function.Name) is not null)
        {
            throw NotSupported("User aggregates cannot be used as window functions.");
        }

        return expr is Call call && _find?.Invoke("aggregate:" + call.Name) is not null
            ? call.Args.Count == 1
                ? new Call("#AGGREGATE", [new Literal(call.Name), call with { Name = "#COLLECT" }], false, false)
                : throw NotSupported("User aggregates take one argument.")
            : expr;
    }

    // ---- SQLite rtree ----

    private Statement? Rtree(int from)
    {
        var start = _index;
        _index += 2;
        var ifNotExists = AcceptIfNotExists();
        var name = QualifiedName();
        if (!(AcceptWord("USING") && (IsWord("rtree") || IsWord("rtree_i32"))))
        {
            _index = start;
            return null;
        }

        var integer = Advance().Text.Length > 5;
        ExpectSymbol("(");
        var columns = new List<string>();
        do
        {
            _ = AcceptSymbol("+") ? throw NotSupported("rtree auxiliary columns are not supported.") : false;
            columns.Add(Identifier());
            _ = TypeName();
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        if (columns.Count < 3 || columns.Count > 11 || columns.Count % 2 == 0)
        {
            throw Error("An rtree has an id and one to five pairs of coordinates");
        }

        var type = integer ? "INT" : "REAL";
        var definitions = columns.Skip(1).Select(c => new ColumnDef(c, integer ? ColumnAffinity.Integer : ColumnAffinity.Real, false, false, type));
        var checks = Enumerable.Range(0, columns.Count / 2)
            .Select(i => $"{columns[(2 * i) + 1]} <= {columns[(2 * i) + 2]}")
            .Select((sql, i) => new CheckDef($"{name}_rtree{i + 1}", sql) { Expression = ParseExpression(sql, _compatibility) })
            .ToList();
        var table = new TableDef(
            name, [new ColumnDef(columns[0], ColumnAffinity.Integer, true, true, "INTEGER"), .. definitions], [columns[0]], [], checks, []);
        var marker = new DefineStmt(
            new RtreeDef(name, integer, $"CREATE VIRTUAL TABLE IF NOT EXISTS {name} USING rtree{(integer ? "_i32" : "")}({string.Join(", ", columns)})") { Table = name },
            ifNotExists,
            false,
            [name]);
        return new BlockStmt([new CreateTableStmt(table, ifNotExists), marker]);
    }
}
