namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>One field of a record or object type.</summary>
internal sealed record PlField(string Name, string Type, Expr? Default);

/// <summary>The types, cursors, exceptions and variables that the members of a package share.</summary>
internal sealed class PackageSymbols
{
    public Dictionary<string, IReadOnlyList<PlField>> Records { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Collections { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Maps { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, DeclareCursorStmt> Cursors { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Exceptions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Name, Expr? Default)> Variables { get; } = [];

    public bool IsEmpty => Records.Count + Collections.Count + Cursors.Count + Exceptions.Count + Variables.Count == 0;

    public void Add(PackageSymbols other)
    {
        foreach (var (name, fields) in other.Records)
        {
            Records[name] = fields;
        }

        Collections.UnionWith(other.Collections);
        Maps.UnionWith(other.Maps);
        foreach (var (name, cursor) in other.Cursors)
        {
            Cursors[name] = cursor;
        }

        Exceptions.UnionWith(other.Exceptions);
        Variables.AddRange(other.Variables);
    }
}

/// <summary>PL/SQL packages, and the record, object, collection and exception declarations of the procedural languages.</summary>
internal sealed partial class Parser
{
    private readonly Dictionary<string, IReadOnlyList<PlField>> _recordTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _mapTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _maps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Record variables declared in a block; their fields are variables of their own, record.field.</summary>
    private readonly HashSet<string> _declaredRecords = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, IReadOnlyList<PlField>> _recordFields = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _exceptions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The procedures and functions of the package being read, from their own name to package.name.</summary>
    private readonly Dictionary<string, string> _members = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _packageCursors = new(StringComparer.OrdinalIgnoreCase);
    private bool _usedMember;
    private bool _intoStrict;

    /// <summary>The name a call or cursor reference stands for inside a package.</summary>
    private string Member(string name)
    {
        if (!IsSymbol("(") || !_members.TryGetValue(name, out var qualified) || _variables.Contains(name))
        {
            return name;
        }

        _usedMember = true;
        return qualified;
    }

    private string CursorName()
    {
        var name = Advance().Text;
        if (AcceptSymbol("."))
        {
            return name + "." + Advance().Text;
        }

        return _packageCursors.GetValueOrDefault(name, name);
    }

    private void UsePackage(string package)
    {
        if (_find?.Invoke("package:" + package) is not PackageDef definition)
        {
            return;
        }

        foreach (var (variable, _) in definition.Variables)
        {
            _packageVariables[variable] = package + "." + variable;
        }

        foreach (var member in definition.Members)
        {
            _members[member] = package + "." + member;
        }

        if (definition.Symbols is { } symbols)
        {
            Use(package, symbols);
        }
    }

    private void Use(string package, PackageSymbols symbols)
    {
        foreach (var (name, fields) in symbols.Records)
        {
            _recordTypes[name] = fields;
        }

        _collectionTypes.UnionWith(symbols.Collections);
        _mapTypes.UnionWith(symbols.Maps);
        _exceptions.UnionWith(symbols.Exceptions);
        foreach (var name in symbols.Cursors.Keys)
        {
            _cursors.Add(name);
            _packageCursors[name] = package + "." + name;
        }
    }

    private void SkipStatement()
    {
        for (var depth = 0; Peek().Kind != TokenKind.End && !(depth == 0 && IsSymbol(";")); _index++)
        {
            depth += IsSymbol("(") ? 1 : IsSymbol(")") ? -1 : 0;
        }

        AcceptSymbol(";");
    }

    /// <summary>One declaration of a package specification or body, before its procedures and functions.</summary>
    private void PackageDeclaration(string package, PackageSymbols symbols, bool body)
    {
        if (IsWord("TYPE"))
        {
            var type = DeclareType();
            if (_recordTypes.TryGetValue(type, out var fields))
            {
                symbols.Records[type] = fields;
            }
            else if (_collectionTypes.Contains(type))
            {
                symbols.Collections.Add(type);
                if (_mapTypes.Contains(type))
                {
                    symbols.Maps.Add(type);
                }
            }

            ExpectSymbol(";");
            return;
        }

        if (AcceptWord("CURSOR"))
        {
            var cursor = Identifier();
            if (!body && !_tokens.Skip(_index).TakeWhile(t => t.Text != ";").Any(t => t.Text.Equals("IS", StringComparison.OrdinalIgnoreCase)))
            {
                SkipStatement();
                return;
            }

            var declaration = CursorBody(cursor, scroll: null);
            symbols.Cursors[cursor] = declaration;
            _packageCursors[cursor] = package + "." + cursor;
            ExpectSymbol(";");
            return;
        }

        if (IsWord("PRAGMA"))
        {
            if (body)
            {
                throw NotSupported("PRAGMA is not supported.");
            }

            SkipStatement();
            return;
        }

        var variable = Advance().Text;
        if (AcceptWord("EXCEPTION"))
        {
            _exceptions.Add(variable);
            symbols.Exceptions.Add(variable);
            ExpectSymbol(";");
            return;
        }

        _ = AcceptWord("CONSTANT");
        var typeName = Peek().Text;
        if (_recordTypes.ContainsKey(typeName) || _collectionTypes.Contains(typeName))
        {
            throw NotSupported("Package variables of record and collection types are not supported; declare them inside a procedure.");
        }

        while (Peek().Kind != TokenKind.End && !IsSymbol(";") && !IsSymbol(":") && !IsWord("DEFAULT"))
        {
            _index++;
        }

        var assigned = AcceptSymbol(":");
        var value = AcceptSymbol("=") || AcceptWord("DEFAULT") ? Expression() : assigned ? throw Error("Expected := value") : null;
        ExpectSymbol(";");
        symbols.Variables.Add((variable, value));
        _packageVariables[variable] = package + "." + variable;
    }

    /// <summary>
    /// CREATE PACKAGE [BODY]. The specification keeps the declarations that the body shares. Each procedure and function of
    /// the body is created as package.name, and the BEGIN part of the body runs when a connection first uses the package.
    /// </summary>
    private Statement Package(bool orReplace)
    {
        var body = AcceptWord("BODY");
        var name = Identifier();
        _ = AcceptWord("AS") || AcceptWord("IS");
        var symbols = new PackageSymbols();
        ResetPackageScope();
        if (body && _find?.Invoke("packagespec:" + name) is PackageSpecDef spec)
        {
            symbols.Add(spec.Symbols);
            Use(name, spec.Symbols);
            foreach (var (variable, _) in spec.Symbols.Variables)
            {
                _packageVariables[variable] = name + "." + variable;
            }
        }

        if (!body)
        {
            while (!IsWord("END"))
            {
                if (Peek().Kind == TokenKind.End)
                {
                    throw Error("Expected END to close the package");
                }

                if (IsWord("PROCEDURE") || IsWord("FUNCTION") || IsWord("SUBTYPE"))
                {
                    SkipStatement();
                }
                else
                {
                    PackageDeclaration(name, symbols, body: false);
                }
            }

            ExpectWord("END");
            _ = AcceptWord(name);
            ResetPackageScope();
            return new PackageSpecStmt(name, symbols);
        }

        var memberNames = new List<string>();
        for (var i = _index; i + 1 < _tokens.Count; i++)
        {
            if (_tokens[i].Kind == TokenKind.Word && _tokens[i + 1].Kind == TokenKind.Word
                && (_tokens[i].Text.Equals("PROCEDURE", StringComparison.OrdinalIgnoreCase) || _tokens[i].Text.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase)))
            {
                memberNames.Add(_tokens[i + 1].Text);
            }
        }

        foreach (var member in memberNames)
        {
            _members[member] = name + "." + member;
        }

        while (Peek().Kind == TokenKind.Word && !IsWord("PROCEDURE") && !IsWord("FUNCTION") && !IsWord("END") && !IsWord("BEGIN"))
        {
            PackageDeclaration(name, symbols, body: true);
        }

        var members = new List<Statement>();
        while (!IsWord("END") && !IsWord("BEGIN"))
        {
            var start = Peek().Start;
            if (Peek().Kind == TokenKind.End)
            {
                throw Error("Expected END to close the package");
            }

            _variables.Clear();
            _cursors.Clear();
            _records.Clear();
            _declaredRecords.Clear();
            _recordFields.Clear();
            _maps.Clear();
            Use(name, symbols);
            _package = name + ".";
            if (AcceptWord("PROCEDURE"))
            {
                var procedure = CreateProcedure(Peek().Start, orReplace: true);
                members.Add(procedure with { Sql = $"CREATE OR REPLACE PROCEDURE {name}.{_source(start + "PROCEDURE".Length, _tokens[_index - 1].End).TrimStart()}" });
            }
            else if (AcceptWord("FUNCTION"))
            {
                var function = CreateFunction(Peek().Start, orReplace: true);
                members.Add(function with { Sql = $"CREATE OR REPLACE FUNCTION {name}.{_source(start + "FUNCTION".Length, _tokens[_index - 1].End).TrimStart()}" });
            }
            else
            {
                throw NotSupported("Only procedures and functions are supported after a package body's declarations.");
            }

            _package = "";
            AcceptSymbol(";");
        }

        IReadOnlyList<Statement> init = [];
        if (AcceptWord("BEGIN"))
        {
            _variables.Clear();
            Use(name, symbols);
            init = StatementList(() => IsWord("END"));
            if (!init.All(OnlyAssigns))
            {
                throw NotSupported("A package initialisation block may only set variables, with :=, SELECT INTO, IF and loops.");
            }
        }

        ExpectWord("END");
        _ = AcceptWord(name);
        var define = new PackageVariablesStmt(name, symbols.Variables.ToList())
        {
            Symbols = symbols,
            Members = memberNames,
            Init = init,
            NeedsContext = _usedMember || !symbols.IsEmpty || init.Count > 0,
        };
        ResetPackageScope();
        return new BlockStmt([define, .. members]);
    }

    private void ResetPackageScope()
    {
        _packageVariables.Clear();
        _packageCursors.Clear();
        _members.Clear();
        _usedMember = false;
    }

    /// <summary>True for a statement that changes variables only, so a query may run it.</summary>
    private static bool OnlyAssigns(Statement statement) => statement switch
    {
        PackageSetStmt or SetVariableStmt or SelectIntoStmt or NoOpStmt or DeclareStmt => true,
        IfStmt branch => OnlyAssigns(branch.Then) && (branch.Else is null || OnlyAssigns(branch.Else)),
        BlockStmt block => block.Statements.All(OnlyAssigns),
        ForRangeStmt loop => OnlyAssigns(loop.Body),
        ForQueryStmt loop => OnlyAssigns(loop.Body),
        _ => false,
    };

    /// <summary>TYPE name IS TABLE OF, VARRAY, RECORD or REF CURSOR. Returns the name.</summary>
    private string DeclareType()
    {
        ExpectWord("TYPE");
        var name = Identifier();
        ExpectWord("IS");
        if (AcceptWord("RECORD"))
        {
            _recordTypes[name] = FieldList();
            return name;
        }

        if (AcceptWord("REF"))
        {
            ExpectWord("CURSOR");
            _cursorTypes.Add(name);
            while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
            {
                _index++;
            }

            return name;
        }

        if (!(IsWord("TABLE") || IsWord("VARRAY")))
        {
            throw NotSupported("Only TABLE OF, VARRAY, RECORD and REF CURSOR types can be declared.");
        }

        _collectionTypes.Add(name);
        while (Peek().Kind != TokenKind.End && !IsSymbol(";"))
        {
            if (IsWord("OF") && (_recordTypes.ContainsKey(Peek(1).Text) || _collectionTypes.Contains(Peek(1).Text)))
            {
                throw NotSupported("Collections of records or of collections are not supported.");
            }

            if (IsWord("INDEX") && IsWord("BY", 1)
                && (IsWord("VARCHAR2", 2) || IsWord("VARCHAR", 2) || IsWord("STRING", 2) || IsWord("CHAR", 2) || IsWord("NVARCHAR2", 2)))
            {
                _mapTypes.Add(name);
            }

            _index++;
        }

        return name;
    }

    /// <summary>(name type [:= default], ...) of a record or object type.</summary>
    private List<PlField> FieldList()
    {
        ExpectSymbol("(");
        var fields = new List<PlField>();
        do
        {
            var field = Identifier();
            var type = new System.Text.StringBuilder();
            var depth = 0;
            while (Peek().Kind != TokenKind.End && !(depth == 0 && (IsSymbol(",") || IsSymbol(")") || IsSymbol(":") || IsWord("DEFAULT"))))
            {
                if (IsWord("MEMBER") || IsWord("STATIC") || IsWord("CONSTRUCTOR"))
                {
                    throw NotSupported("Methods of object types are not supported.");
                }

                depth += IsSymbol("(") ? 1 : IsSymbol(")") ? -1 : 0;
                type.Append(Advance().Text).Append(' ');
            }

            if (_recordTypes.ContainsKey(type.ToString().Trim()) || ObjectType(type.ToString().Trim()) is not null)
            {
                throw NotSupported("Records and objects cannot hold other records or objects.");
            }

            var assigned = AcceptSymbol(":");
            var value = AcceptSymbol("=") || AcceptWord("DEFAULT") ? Expression() : assigned ? throw Error("Expected := value") : null;
            fields.Add(new PlField(field, type.ToString().Trim(), value));
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        return fields;
    }

    private ObjectTypeDef? ObjectType(string name) =>
        _compatibility == RelationalInMemoryCompatibility.Oracle ? _find?.Invoke("objecttype:" + name) as ObjectTypeDef : null;

    /// <summary>Oracle's CREATE [OR REPLACE] TYPE name AS OBJECT, and DROP TYPE of one.</summary>
    private Statement? ObjectTypeStatement()
    {
        if (_compatibility != RelationalInMemoryCompatibility.Oracle)
        {
            return null;
        }

        if (IsWord("DROP") && IsWord("TYPE", 1) && ObjectType(Peek(2).Text) is { } dropped)
        {
            _index += 3;
            _ = AcceptWord("FORCE");
            return new ObjectTypeStmt(dropped, Drop: true, OrReplace: false);
        }

        var replace = IsWord("OR", 1) && IsWord("REPLACE", 2);
        var at = replace ? 3 : 1;
        if (!IsWord("CREATE") || !IsWord("TYPE", at) || !(IsWord("AS", at + 2) || IsWord("IS", at + 2)) || !IsWord("OBJECT", at + 3))
        {
            return null;
        }

        var start = Peek().Start;
        _index += at + 1;
        var name = Identifier();
        _index += 2;
        var fields = FieldList();
        return new ObjectTypeStmt(new ObjectTypeDef(name, fields, TextFrom(start)), Drop: false, replace);
    }

    /// <summary>The declaration of a record variable: one variable for each field.</summary>
    private DeclareStmt DeclareRecord(IReadOnlyList<string> names, IReadOnlyList<PlField> fields, ObjectTypeDef? type)
    {
        var assigned = AcceptSymbol(":");
        IReadOnlyList<Expr>? values = null;
        if (AcceptSymbol("=") || AcceptWord("DEFAULT"))
        {
            values = Constructor(type ?? throw NotSupported("A record cannot be initialised in its declaration."));
        }
        else if (assigned)
        {
            throw Error("Expected := value");
        }

        DeclareVariables(names);
        var variables = new List<(string Name, string Type, Expr? Value)>();
        foreach (var name in names)
        {
            _records.Add(name);
            _declaredRecords.Add(name);
            _recordFields[name] = fields;
            variables.AddRange(fields.Select((f, i) => (name + "." + f.Name, f.Type, values is null ? f.Default : values[i])));
        }

        return new DeclareStmt(variables);
    }

    private IReadOnlyList<Expr> Constructor(ObjectTypeDef type)
    {
        if (!AcceptWord(type.Name))
        {
            throw NotSupported($"An object variable is assigned from its constructor {type.Name}(...).");
        }

        ExpectSymbol("(");
        var values = IsSymbol(")") ? [] : ExpressionList();
        ExpectSymbol(")");
        return values.Count == type.Fields.Count ? values : throw Error($"{type.Name} takes {type.Fields.Count} values");
    }

    /// <summary>record := other record, or := constructor(...).</summary>
    private Statement? RecordAssignment()
    {
        if (Peek().Kind != TokenKind.Word || !_declaredRecords.Contains(Peek().Text) || !IsSymbol(":", 1) || !IsSymbol("=", 2))
        {
            return null;
        }

        var target = Advance().Text;
        _index += 2;
        if (!_recordFields.TryGetValue(target, out var fields))
        {
            throw NotSupported("A whole record can be assigned only when its fields are declared by a TYPE.");
        }

        if (_recordFields.TryGetValue(Peek().Text, out var source) && !IsSymbol(".", 1))
        {
            var from = Advance().Text;
            return source.Count == fields.Count
                ? new BlockStmt(fields.Select((f, i) => (Statement)new SetVariableStmt(target + "." + f.Name, new Parameter(from + "." + source[i].Name))).ToList())
                : throw Error("The records have different fields");
        }

        var type = ObjectType(Peek().Text) ?? throw NotSupported("A record is assigned from another record or an object constructor.");
        // Every value is read before any field changes, so the constructor may read the record it assigns.
        var values = Constructor(type);
        return new BlockStmt(
        [
            .. fields.Select((f, i) => new SetVariableStmt(target + "#" + f.Name, values[i])),
            .. fields.Select(f => new SetVariableStmt(target + "." + f.Name, new Parameter(target + "#" + f.Name))),
        ]);
    }
}
