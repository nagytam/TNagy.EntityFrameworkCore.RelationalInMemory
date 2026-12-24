namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// COPY, and SQL/PGQ property graphs. GRAPH_TABLE matches one path of fixed length and becomes a join of the vertex and edge
/// tables. Quantified paths, shortest paths and several paths in one MATCH are not supported.
/// </summary>
internal sealed partial class Parser
{
    /// <summary>Looks up a catalog object by key, where the text alone does not say what a name is.</summary>
    private Func<string, object?>? _find;

    private CopyStmt Copy()
    {
        string? table = null;
        string[]? columns = null;
        QueryStmt? query = null;
        if (AcceptSymbol("("))
        {
            query = Query();
            ExpectSymbol(")");
        }
        else
        {
            table = Identifier();
            columns = IsSymbol("(") ? IdentifierList() : null;
        }

        var from = AcceptWord("FROM");
        if (!from)
        {
            ExpectWord("TO");
        }

        if (Peek().Kind != TokenKind.String || (from && table is null))
        {
            throw NotSupported("COPY reads and writes files by path only.");
        }

        var path = Advance().Text;
        var (csv, header, delimiter) = (false, false, (char?)null);
        _ = AcceptWord("WITH");
        var parenthesised = AcceptSymbol("(");
        while (Peek().Kind != TokenKind.End && !IsSymbol(";") && !AcceptSymbol(")"))
        {
            if (AcceptWord("FORMAT"))
            {
                csv = Advance().Text.ToUpperInvariant() switch
                {
                    "CSV" => true,
                    "TEXT" => false,
                    var other => throw NotSupported($"COPY format {other} is not supported."),
                };
            }
            else if (AcceptWord("CSV"))
            {
                csv = true;
            }
            else if (AcceptWord("HEADER"))
            {
                header = !(AcceptWord("FALSE") || AcceptWord("OFF"));
                _ = header && (AcceptWord("TRUE") || AcceptWord("ON"));
            }
            else if (AcceptWord("DELIMITER"))
            {
                _ = AcceptWord("AS");
                delimiter = Advance().Text.Single();
            }
            else if (!(parenthesised && AcceptSymbol(",")))
            {
                throw NotSupported($"COPY option {Peek().Text} is not supported.");
            }
        }

        return new CopyStmt(table, columns, query, from, path, csv, header, delimiter ?? (csv ? ',' : '\t'));
    }

    private CreatePropertyGraphStmt PropertyGraph(int startToken)
    {
        var name = Identifier();
        var vertices = new List<GraphVertex>();
        var edges = new List<GraphEdge>();
        ExpectWord("VERTEX");
        ExpectWord("TABLES");
        ExpectSymbol("(");
        do
        {
            var table = Identifier();
            ExpectWord("KEY");
            var key = IdentifierList();
            vertices.Add(new GraphVertex(table, AcceptWord("LABEL") ? Identifier() : table, key));
            SkipProperties();
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");

        if (AcceptWord("EDGE"))
        {
            ExpectWord("TABLES");
            ExpectSymbol("(");
            do
            {
                var table = Identifier();
                if (AcceptWord("KEY"))
                {
                    IdentifierList();
                }

                var source = EdgeEnd("SOURCE");
                var target = EdgeEnd("DESTINATION");
                var label = AcceptWord("LABEL") ? Identifier() : table;
                SkipProperties();
                edges.Add(new GraphEdge(table, label, source.Columns, source.Vertex, source.Key, target.Columns, target.Vertex, target.Key));
            }
            while (AcceptSymbol(","));
            ExpectSymbol(")");
        }

        return new CreatePropertyGraphStmt(new PropertyGraphDef(name, vertices, edges, TextFrom(startToken)));
    }

    private (string[] Columns, string Vertex, string[] Key) EdgeEnd(string word)
    {
        ExpectWord(word);
        ExpectWord("KEY");
        var columns = IdentifierList();
        ExpectWord("REFERENCES");
        var vertex = Identifier();
        return (columns, vertex, IdentifierList());
    }

    /// <summary>Every column is a property, so a PROPERTIES clause only needs reading.</summary>
    private void SkipProperties()
    {
        if (AcceptWord("NO"))
        {
            ExpectWord("PROPERTIES");
        }
        else if (AcceptWord("PROPERTIES"))
        {
            if (AcceptWord("ARE"))
            {
                _index += 2;
            }
            else
            {
                SkipParentheses();
            }
        }
    }

    private sealed record PathElement(string Variable, string? Label, string? Where, bool Reversed)
    {
        /// <summary>How many times an edge repeats: -[...]->{Min,Max}.</summary>
        public (int Min, int Max) Repeat { get; init; } = (1, 1);
    }

    private FromSource GraphTable()
    {
        _index += 2;
        var name = Identifier();
        var graph = _find?.Invoke("graph:" + name) as PropertyGraphDef
            ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No property graph named {name}.");
        ExpectWord("MATCH");
        var shortest = IsWord("ANY") && IsWord("SHORTEST", 1);
        if (shortest)
        {
            _index += 2;
        }

        var path = new List<PathElement> { Element("(", ")", reversed: false) };
        while (IsSymbol("-") || IsSymbol("<") || IsSymbol("<-") || IsSymbol("<->"))
        {
            var reversed = Peek().Text.StartsWith('<');
            while (!IsSymbol("["))
            {
                _index++;
            }

            path.Add(Element("[", "]", reversed));
            while (!IsSymbol("(") && !IsSymbol("{"))
            {
                _index++;
            }

            if (AcceptSymbol("{"))
            {
                var min = Bound();
                var max = AcceptSymbol(",") ? Bound() : min;
                ExpectSymbol("}");
                if (min < 1 || max < min || max > 10 || path[^1].Where is not null)
                {
                    throw NotSupported("A path quantifier needs bounds from 1 to 10, on an edge without WHERE.");
                }

                path[^1] = path[^1] with { Repeat = (min, max) };
            }

            path.Add(Element("(", ")", reversed: false));
        }

        var conditions = path.Where(e => e.Where is not null).Select(e => e.Where!).ToList();
        if (AcceptWord("WHERE"))
        {
            var from = Peek().Start;
            Expression();
            conditions.Add(SourceSince(from).TrimEnd());
        }

        ExpectWord("COLUMNS");
        ExpectSymbol("(");
        var start = Peek().Start;
        do
        {
            SelectItem();
        }
        while (AcceptSymbol(","));
        var columns = SourceSince(start).TrimEnd();
        ExpectSymbol(")");
        ExpectSymbol(")");

        // Each label picks one table; an element without a label must be the graph's only vertex or edge table.
        T Pick<T>(IReadOnlyList<T> all, Func<T, string> labelOf, string? label)
        {
            var found = all.Where(x => label is null || labelOf(x).Equals(label, StringComparison.OrdinalIgnoreCase)).ToList();
            return found.Count == 1 ? found[0] : throw NotSupported($"A MATCH element needs a label that names one table ({label ?? "none"}).");
        }

        // One join for every combination of repeat counts, joined by UNION ALL.
        var expansions = new List<(List<PathElement> Path, int Length)> { ([path[0]], 0) };
        for (var i = 1; i < path.Count; i += 2)
        {
            var (edge, next) = (path[i], path[i + 1]);
            var through = Pick(graph.Edges, e => e.Label, edge.Label);
            var between = Pick(graph.Vertices, v => v.Table, edge.Reversed ? through.SourceVertex : through.TargetVertex).Label;
            expansions = expansions.SelectMany(e => Enumerable.Range(edge.Repeat.Min, edge.Repeat.Max - edge.Repeat.Min + 1).Select(times =>
            {
                var longer = e.Path.ToList();
                for (var k = 1; k <= times; k++)
                {
                    longer.Add(times == 1 ? edge : edge with { Variable = $"{edge.Variable}_{k}" });
                    longer.Add(k == times ? next : new PathElement($"{next.Variable}_{i}_{k}", between, null, false));
                }

                return (longer, e.Length + times);
            })).ToList();
            if (expansions.Count > 100)
            {
                throw NotSupported("The path quantifiers allow too many path shapes.");
            }
        }

        string Join(List<PathElement> steps, string extra)
        {
            var tables = new List<string>();
            var joins = new List<string>();
            for (var i = 0; i < steps.Count; i += 2)
            {
                tables.Add($"{Pick(graph.Vertices, v => v.Label, steps[i].Label).Table} AS {steps[i].Variable}");
            }

            for (var i = 1; i < steps.Count; i += 2)
            {
                var edge = Pick(graph.Edges, e => e.Label, steps[i].Label);
                var (left, right) = (steps[i - 1], steps[i + 1]);
                var (source, target) = steps[i].Reversed ? (right, left) : (left, right);
                tables.Add($"{edge.Table} AS {steps[i].Variable}");
                joins.AddRange(edge.Source.Select((c, k) => $"{steps[i].Variable}.{c} = {source.Variable}.{edge.SourceKey[k]}"));
                joins.AddRange(edge.Target.Select((c, k) => $"{steps[i].Variable}.{c} = {target.Variable}.{edge.TargetKey[k]}"));
            }

            joins.AddRange(conditions.Select(c => "(" + c + ")"));
            return $"SELECT {columns}{extra} FROM {string.Join(", ", tables)}" + (joins.Count > 0 ? " WHERE " + string.Join(" AND ", joins) : "");
        }

        string sql;
        if (shortest)
        {
            // The shortest path between each pair of end vertices, one of them when several are as short.
            var ends = new[] { path[0], path[^1] }
                .SelectMany((e, n) => Pick(graph.Vertices, v => v.Label, e.Label).Key.Select((k, i) => (Column: $"{e.Variable}.{k}", Name: $"g_end{n}_{i}")))
                .ToList();
            var keys = string.Concat(ends.Select(e => $", {e.Column} AS {e.Name}"));
            var union = string.Join(" UNION ALL ", expansions.Select(e => Join(e.Path, $"{keys}, {e.Length} AS g_length")));
            var names = string.Join(", ", ends.Select(e => e.Name));
            sql = $"SELECT * EXCLUDE ({names}, g_length, g_rank) FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY {names} ORDER BY g_length) AS g_rank FROM ({union}) AS g_paths) AS g_ranked WHERE g_rank = 1";
        }
        else
        {
            sql = string.Join(" UNION ALL ", expansions.Select(e => Join(e.Path, "")));
        }

        var query = (QueryStmt)ParseStatement(sql, _compatibility);
        _ = AcceptWord("AS");
        var alias = Peek().Kind == TokenKind.Word && !ClauseWords.Contains(Peek().Text) ? Advance().Text : "graph_table";
        return new FromSource(null, query, alias);

        int Bound() => Peek().Kind == TokenKind.Number && int.TryParse(Advance().Text, out var number)
            ? number
            : throw NotSupported("A path quantifier needs both bounds.");

        PathElement Element(string open, string close, bool reversed)
        {
            ExpectSymbol(open);
            var variable = Peek().Kind == TokenKind.Word && !IsWord("IS") && !IsWord("WHERE") ? Advance().Text : "g" + _index;
            var label = Peek().Kind == TokenKind.Parameter ? Advance().Text
                : AcceptWord("IS") || AcceptSymbol(":") ? Identifier()
                : null;
            string? where = null;
            if (AcceptWord("WHERE"))
            {
                var from = Peek().Start;
                Expression();
                where = SourceSince(from).TrimEnd();
            }

            ExpectSymbol(close);
            return new PathElement(variable, label, where, reversed);
        }
    }
}
