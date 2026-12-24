namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>MATCH_RECOGNIZE and Oracle's MODEL clause.</summary>
internal sealed partial class Parser
{
    /// <summary>The dimension names while MODEL rules are read; null elsewhere.</summary>
    private List<string>? _modelDimensions;

    // ---- MATCH_RECOGNIZE ----

    private FromSource MatchRecognizeClause(FromSource source)
    {
        if (!(IsWord("MATCH_RECOGNIZE") && IsSymbol("(", 1)))
        {
            return source;
        }

        if (_compatibility is not (RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.Snowflake))
        {
            throw NotSupported("MATCH_RECOGNIZE is available in the Oracle and Snowflake dialects.");
        }

        _index += 2;
        var partition = new List<Expr>();
        if (AcceptWord("PARTITION"))
        {
            ExpectWord("BY");
            partition = ExpressionList();
        }

        var order = new List<OrderItem>();
        if (AcceptWord("ORDER"))
        {
            ExpectWord("BY");
            order = OrderItems();
        }

        var measures = new List<(Expr, string)>();
        if (AcceptWord("MEASURES"))
        {
            do
            {
                var final = IsWord("FINAL") && Peek(1).Kind == TokenKind.Word;
                if (final || (IsWord("RUNNING") && Peek(1).Kind == TokenKind.Word))
                {
                    _index++;
                }

                var value = Expression();
                AcceptWord("AS");
                measures.Add((final ? new Call("#FINAL", [value], false, false) : value, Identifier()));
            }
            while (AcceptSymbol(","));
        }

        var allRows = false;
        if (AcceptWord("ONE"))
        {
            ExpectWord("ROW");
            ExpectWord("PER");
            ExpectWord("MATCH");
        }
        else if (AcceptWord("ALL"))
        {
            ExpectWord("ROWS");
            ExpectWord("PER");
            ExpectWord("MATCH");
            allRows = true;
        }

        var skip = "PAST";
        string? skipVariable = null;
        if (AcceptWord("AFTER"))
        {
            ExpectWord("MATCH");
            ExpectWord("SKIP");
            if (AcceptWord("PAST"))
            {
                ExpectWord("LAST");
                ExpectWord("ROW");
            }
            else
            {
                ExpectWord("TO");
                if (AcceptWord("NEXT"))
                {
                    ExpectWord("ROW");
                    skip = "NEXT";
                }
                else
                {
                    skip = AcceptWord("FIRST") ? "FIRST" : "LAST";
                    AcceptWord("LAST");
                    skipVariable = Identifier();
                }
            }
        }

        ExpectWord("PATTERN");
        ExpectSymbol("(");
        var pattern = Alternatives();
        ExpectSymbol(")");
        if (IsWord("SUBSET"))
        {
            throw NotSupported("MATCH_RECOGNIZE SUBSET is not supported.");
        }

        var define = new Dictionary<string, Expr>(StringComparer.OrdinalIgnoreCase);
        if (AcceptWord("DEFINE"))
        {
            do
            {
                var name = Identifier();
                ExpectWord("AS");
                define[name] = Expression();
            }
            while (AcceptSymbol(","));
        }

        ExpectSymbol(")");
        var alias = "match_recognize";
        if (AcceptWord("AS") || Peek().Kind == TokenKind.QuotedIdentifier || (Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text) && !IsDialectClause()))
        {
            alias = Identifier();
        }

        return new FromSource(null, null, alias)
        {
            MatchRecognize = new MatchRecognizeSpec(source, partition, order, measures, allRows, skip, skipVariable, pattern, define),
        };
    }

    private RowPattern Alternatives()
    {
        var options = new List<RowPattern> { Concatenation() };
        while (AcceptSymbol("|"))
        {
            options.Add(Concatenation());
        }

        return options.Count == 1 ? options[0] : new PatternChoice(options);
    }

    private RowPattern Concatenation()
    {
        var parts = new List<RowPattern>();
        while (IsSymbol("(") || Peek().Kind is TokenKind.Word or TokenKind.QuotedIdentifier)
        {
            if (IsWord("PERMUTE") && IsSymbol("(", 1))
            {
                throw NotSupported("PERMUTE is not supported.");
            }

            RowPattern part;
            if (AcceptSymbol("("))
            {
                part = Alternatives();
                ExpectSymbol(")");
            }
            else
            {
                part = new PatternVariable(Identifier());
            }

            parts.Add(Quantified(part));
        }

        return parts.Count == 1 ? parts[0] : new PatternSequence(parts);
    }

    private RowPattern Quantified(RowPattern part)
    {
        // The lexer reads "?|" as one operator; in a pattern it is a quantifier and then an alternation.
        if (IsSymbol("?|"))
        {
            var token = Peek();
            _tokens[_index] = token with { Text = "?" };
            _tokens.Insert(_index + 1, token with { Text = "|" });
        }

        int min, max;
        if (AcceptSymbol("*"))
        {
            (min, max) = (0, int.MaxValue);
        }
        else if (AcceptSymbol("+"))
        {
            (min, max) = (1, int.MaxValue);
        }
        else if (AcceptSymbol("?"))
        {
            (min, max) = (0, 1);
        }
        else if (AcceptSymbol("{"))
        {
            int Number() => Advance().Value is long n and >= 0 and <= int.MaxValue ? (int)n : throw Error("A quantifier needs a number");
            min = IsSymbol(",") ? 0 : Number();
            max = !AcceptSymbol(",") ? min : IsSymbol("}") ? int.MaxValue : Number();
            ExpectSymbol("}");
        }
        else
        {
            return part;
        }

        return new PatternRepeat(part, min, max, !AcceptSymbol("?"));
    }

    // ---- MODEL ----

    /// <summary>
    /// MODEL ... RULES (...) after HAVING. The query is split: its FROM, WHERE and GROUP BY give the model's rows, and its
    /// select list reads the rows after the rules.
    /// </summary>
    private SelectStmt ModelClause(SelectStmt stmt)
    {
        if (!(IsOracleDialect && IsWord("MODEL") && (IsWord("DIMENSION", 1) || IsWord("PARTITION", 1) || IsWord("RETURN", 1))))
        {
            return stmt;
        }

        _index++;
        var updatedOnly = false;
        if (AcceptWord("RETURN"))
        {
            updatedOnly = AcceptWord("UPDATED");
            if (!updatedOnly)
            {
                ExpectWord("ALL");
            }

            ExpectWord("ROWS");
        }

        var names = new List<string>();
        var columns = new List<SelectItem>();
        int Columns()
        {
            ExpectSymbol("(");
            var before = columns.Count;
            do
            {
                var value = Expression();
                var name = AcceptWord("AS") || (Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text))
                    ? Identifier()
                    : value is ColumnRef column ? column.Column : throw Error("A MODEL column expression needs an alias");
                names.Add(name);
                columns.Add(new SelectItem(value, name, false, null));
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
            return columns.Count - before;
        }

        var partitions = 0;
        if (AcceptWord("PARTITION"))
        {
            ExpectWord("BY");
            partitions = Columns();
        }

        ExpectWord("DIMENSION");
        ExpectWord("BY");
        var dimensions = Columns();
        ExpectWord("MEASURES");
        Columns();

        var ignoreNav = AcceptWord("IGNORE");
        if (ignoreNav || AcceptWord("KEEP"))
        {
            ExpectWord("NAV");
        }

        var upsert = true;
        if (AcceptWord("RULES"))
        {
            if (AcceptWord("UPDATE"))
            {
                upsert = false;
            }
            else if (AcceptWord("UPSERT") && IsWord("ALL"))
            {
                throw NotSupported("MODEL RULES UPSERT ALL is not supported.");
            }

            if (AcceptWord("SEQUENTIAL"))
            {
                ExpectWord("ORDER");
            }
        }

        if (IsWord("AUTOMATIC") || IsWord("ITERATE") || IsWord("REFERENCE"))
        {
            throw NotSupported($"MODEL {Peek().Text.ToUpperInvariant()} is not supported.");
        }

        var rules = new List<ModelRule>();
        var saved = _modelDimensions;
        _modelDimensions = names.GetRange(partitions, dimensions);
        ExpectSymbol("(");
        do
        {
            var ruleUpsert = upsert;
            if (AcceptWord("UPDATE"))
            {
                ruleUpsert = false;
            }
            else if (AcceptWord("UPSERT"))
            {
                ruleUpsert = true;
            }

            var measure = Identifier();
            ExpectSymbol("[");
            var cells = CellSpecs();
            if (IsWord("ORDER"))
            {
                throw NotSupported("ORDER BY on a MODEL rule is not supported.");
            }

            ExpectSymbol("=");
            rules.Add(new ModelRule(measure, cells, Expression(), ruleUpsert));
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");
        _modelDimensions = saved;

        var inner = stmt with { Items = columns, Distinct = false };
        var source = new FromSource(null, inner, "model")
        {
            Model = new ModelSpec(partitions, dimensions, names, rules, ignoreNav, updatedOnly),
        };
        return new SelectStmt(stmt.Distinct, stmt.Items, source, [], null, [], null, [], null, null);
    }

    /// <summary>The dimensions between [ and ]; the opening bracket is already read.</summary>
    private List<CellSpec> CellSpecs()
    {
        var specs = new List<CellSpec>();
        do
        {
            if (specs.Count >= _modelDimensions!.Count)
            {
                throw Error("A cell reference has more dimensions than the model");
            }

            var dimension = _modelDimensions[specs.Count];
            if (AcceptWord("ANY"))
            {
                specs.Add(new CellSpec(null, null));
            }
            else if (AcceptWord("FOR"))
            {
                Identifier();
                ExpectWord("IN");
                ExpectSymbol("(");
                specs.Add(new CellSpec(ExpressionList(), null));
                ExpectSymbol(")");
            }
            else
            {
                var value = Expression();
                // CV() with no name means the dimension of the position it is written in.
                value = WithCurrentDimension(value, dimension);
                specs.Add(value is BinaryOp { Op: "=" or "<>" or "<" or "<=" or ">" or ">=" or "AND" or "OR" } or Between or InExpr or Engine.Sql.Like or IsNull
                    ? new CellSpec(null, value)
                    : new CellSpec([value], null));
            }
        }
        while (AcceptSymbol(","));
        ExpectSymbol("]");
        if (specs.Count != _modelDimensions!.Count)
        {
            throw Error("A cell reference needs one entry for each dimension");
        }

        return specs;
    }

    private static Expr WithCurrentDimension(Expr expr, string dimension) => expr switch
    {
        Call { Name: var name, Args.Count: 0 } when name.Equals("CV", StringComparison.OrdinalIgnoreCase) =>
            new Call("CV", [new ColumnRef(null, dimension)], false, false),
        BinaryOp op => op with { Left = WithCurrentDimension(op.Left, dimension), Right = WithCurrentDimension(op.Right, dimension) },
        UnaryOp op => op with { Operand = WithCurrentDimension(op.Operand, dimension) },
        _ => expr,
    };

    /// <summary>
    /// A cell reference on a rule's right side: measure[...] is #CELL(measure, ...), and aggregate(x)[...] is
    /// #CELLS(aggregate, ...). Each dimension is #ONE(value), #ANY(), #WHEN(condition) or #FOR(values).
    /// </summary>
    private Expr CellReference(Expr operand)
    {
        var args = new List<Expr> { operand is ColumnRef column ? new Literal(column.Column) : operand };
        foreach (var spec in CellSpecs())
        {
            args.Add(spec switch
            {
                { Condition: { } condition } => new Call("#WHEN", [condition], false, false),
                { Values: [var one] } => new Call("#ONE", [one], false, false),
                { Values: { } many } => new Call("#FOR", many, false, false),
                _ => new Call("#ANY", [], false, false),
            });
        }

        return new Call(operand is ColumnRef ? "#CELL" : "#CELLS", args, false, false);
    }
}
