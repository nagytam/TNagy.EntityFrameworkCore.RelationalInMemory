using System.Globalization;
using System.Runtime.CompilerServices;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>MATCH_RECOGNIZE: a backtracking match of the row pattern over each ordered partition.</summary>
internal sealed partial class Executor
{
    /// <summary>The most matching steps one query may take, so that a pattern that backtracks without end fails.</summary>
    private const long MaxPatternSteps = 20_000_000;

    private sealed class Matching(Scope scope, List<object?[]> rows, MatchRecognizeSpec spec)
    {
        public Scope Scope { get; } = scope;

        public List<object?[]> Rows { get; } = rows;

        public MatchRecognizeSpec Spec { get; } = spec;

        /// <summary>The pattern variable of each row of the match so far, from <see cref="Start"/>.</summary>
        public List<string> Classes { get; } = [];

        public int Start { get; set; }

        public long Steps { get; set; }

        /// <summary>MATCH_NUMBER() of the match being sought or emitted.</summary>
        public long Number { get; set; } = 1;
    }

    private (Scope Scope, List<object?[]> Rows) MatchRecognizeRows(string alias, MatchRecognizeSpec spec)
    {
        var (input, inputRows) = Load(spec.Input);
        var baseContext = new EvalContext(input, EvalContext.NoRow, _parameters, this, _sourceOuter);
        var partition = spec.PartitionBy.Select(e => e is ColumnRef c && input.Resolve(c.Table, c.Column) is var i and >= 0
            ? i
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "MATCH_RECOGNIZE partitions by columns.")).ToArray();
        var order = spec.PartitionBy.Select(e => new OrderItem(e, false)).Concat(spec.OrderBy).ToList();
        var sorted = SqlOrdering.SortRows(
            inputRows,
            row => order.Select(o => Evaluator.Eval(o.Expr, baseContext.WithRow(row))).ToArray(),
            order,
            new bool?[order.Count],
            order.Select(o => Evaluator.IsExactDecimal(o.Expr, baseContext)).ToArray());

        var ordering = spec.OrderBy.Select(o => o.Expr is ColumnRef c ? input.Resolve(c.Table, c.Column) : -1).Where(i => i >= 0).ToArray();
        var visible = Enumerable.Range(0, input.Columns.Count).Where(i => !input.Columns[i].Hidden && !input.Columns[i].RowId).ToArray();
        var rest = visible.Where(i => !partition.Contains(i) && !ordering.Contains(i)).ToArray();
        var kept = spec.AllRows ? partition.Concat(ordering).ToArray() : partition;
        var columns = kept.Select(i => input.Columns[i] with { Table = alias })
            .Concat(spec.Measures.Select(m => new ScopeColumn(alias, m.Name)))
            .Concat(spec.AllRows ? rest.Select(i => input.Columns[i] with { Table = alias }) : [])
            .ToList();

        var output = new List<object?[]>();
        long steps = 0;
        foreach (var group in sorted.GroupBy(row => partition.Select(i => row[i]).ToArray(), KeyComparer.Instance))
        {
            var match = new Matching(input, group.ToList(), spec) { Steps = steps };
            var start = 0;
            while (start < match.Rows.Count)
            {
                match.Start = start;
                match.Classes.Clear();
                var length = -1;
                try
                {
                    Matches(match, spec.Pattern, () =>
                    {
                        length = match.Classes.Count;
                        return true;
                    });
                }
                catch (InsufficientExecutionStackException)
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "MATCH_RECOGNIZE: a match is too long for this engine.");
                }

                if (length < 0)
                {
                    start++;
                    continue;
                }

                // A successful match leaves its classes in place.
                if (!spec.AllRows || length == 0)
                {
                    var row = match.Rows[length == 0 ? start : start + length - 1];
                    var measures = spec.Measures.Select(m => Measure(match, m.Value, length - 1, row));
                    output.Add(spec.AllRows
                        ? [.. kept.Select(i => row[i]), .. measures, .. rest.Select(i => row[i])]
                        : [.. kept.Select(i => match.Rows[start][i]), .. measures]);
                }
                else
                {
                    for (var at = 0; at < length; at++)
                    {
                        var row = match.Rows[start + at];
                        output.Add([.. kept.Select(i => row[i]), .. spec.Measures.Select(m => Measure(match, m.Value, at, row)), .. rest.Select(i => row[i])]);
                    }
                }

                match.Number++;
                var next = spec.Skip switch
                {
                    "NEXT" => start + 1,
                    "PAST" => start + Math.Max(length, 1),
                    _ => SkipTarget(match, spec),
                };
                start = next;
            }

            steps = match.Steps;
        }

        return (new Scope(columns), output);
    }

    private static int SkipTarget(Matching match, MatchRecognizeSpec spec)
    {
        bool Is(string name) => name.Equals(spec.SkipVariable, StringComparison.OrdinalIgnoreCase);
        var at = spec.Skip == "FIRST" ? match.Classes.FindIndex(Is) : match.Classes.FindLastIndex(Is);
        return at > 0
            ? match.Start + at
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "AFTER MATCH SKIP TO must move past the first row of the match.");
    }

    private bool Matches(Matching match, RowPattern pattern, Func<bool> then)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (++match.Steps > MaxPatternSteps)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "MATCH_RECOGNIZE: the pattern backtracks too much.");
        }

        switch (pattern)
        {
            case PatternVariable variable:
            {
                var at = match.Start + match.Classes.Count;
                if (at >= match.Rows.Count)
                {
                    return false;
                }

                match.Classes.Add(variable.Name);
                var holds = !match.Spec.Define.TryGetValue(variable.Name, out var condition)
                    || Evaluator.Predicate(Navigate(match, condition, match.Classes.Count - 1), RowContext(match, match.Rows[at])) == true;
                if (holds && then())
                {
                    return true;
                }

                match.Classes.RemoveAt(match.Classes.Count - 1);
                return false;
            }

            case PatternSequence sequence:
            {
                bool From(int part) => part == sequence.Parts.Count ? then() : Matches(match, sequence.Parts[part], () => From(part + 1));
                return From(0);
            }

            case PatternChoice choice:
                return choice.Options.Any(option => Matches(match, option, then));

            case PatternRepeat repeat:
            {
                bool Again(int count)
                {
                    bool More()
                    {
                        if (count >= repeat.Max)
                        {
                            return false;
                        }

                        var before = match.Classes.Count;
                        // A repetition that consumes no row is taken only while the minimum needs it.
                        return Matches(match, repeat.Part, () => (match.Classes.Count > before || count < repeat.Min) && Again(count + 1));
                    }

                    if (count < repeat.Min)
                    {
                        return More();
                    }

                    return repeat.Greedy ? More() || then() : then() || More();
                }

                return Again(0);
            }

            default:
                return false;
        }
    }

    private EvalContext RowContext(Matching match, object?[] row) => new(match.Scope, row, _parameters, this, _sourceOuter);

    private object? Measure(Matching match, Expr measure, int at, object?[] row)
    {
        if (measure is Call { Name: "#FINAL" } final)
        {
            measure = final.Args[0];
            at = match.Classes.Count - 1;
        }

        return Evaluator.Eval(Navigate(match, measure, at), RowContext(match, row));
    }

    private static bool IsPatternVariable(MatchRecognizeSpec spec, string name) =>
        spec.Define.ContainsKey(name) || Names(spec.Pattern).Contains(name, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Names(RowPattern pattern) => pattern switch
    {
        PatternVariable v => [v.Name],
        PatternSequence s => s.Parts.SelectMany(Names),
        PatternChoice c => c.Options.SelectMany(Names),
        PatternRepeat r => Names(r.Part),
        _ => [],
    };

    /// <summary>The rows of the match, up to the current one, that the variable holds; all of them without a variable.</summary>
    private static List<int> RowsOf(Matching match, string? variable, int at) =>
        Enumerable.Range(0, at + 1).Where(i => variable is null || match.Classes[i].Equals(variable, StringComparison.OrdinalIgnoreCase)).ToList();

    private static string? VariableOf(Matching match, Expr expr)
    {
        string? found = null;
        Expressions.Rewrite(expr, c =>
        {
            if (c.Table is { } table && IsPatternVariable(match.Spec, table))
            {
                found ??= table;
            }

            return c;
        });
        return found;
    }

    /// <summary>The value of the expression on row <paramref name="position"/> of the match, which may lie outside the match.</summary>
    private Literal OnRow(Matching match, Expr expr, int position)
    {
        var at = match.Start + position;
        if (at < 0 || at >= match.Rows.Count)
        {
            return new Literal(null);
        }

        var plain = Expressions.Rewrite(expr, c => c.Table is { } table && IsPatternVariable(match.Spec, table) ? c with { Table = null } : c);
        return new Literal(Evaluator.Eval(plain, RowContext(match, match.Rows[at])));
    }

    /// <summary>
    /// Replaces the parts of an expression that read other rows of the match (PREV, NEXT, FIRST, LAST, aggregates and
    /// variable.column), and CLASSIFIER and MATCH_NUMBER, with their values at row <paramref name="at"/>.
    /// </summary>
    private Expr Navigate(Matching match, Expr expr, int at)
    {
        Expr Go(Expr e) => Navigate(match, e, at);
        long Offset(Call call, long missing) =>
            call.Args.Count < 2 ? missing : Convert.ToInt64(Evaluator.Eval(call.Args[1], RowContext(match, match.Rows[match.Start])), CultureInfo.InvariantCulture);

        switch (expr)
        {
            case ColumnRef { Table: { } table } column when IsPatternVariable(match.Spec, table):
            {
                var rows = RowsOf(match, table, at);
                return rows.Count == 0 ? new Literal(null) : OnRow(match, column, rows[^1]);
            }

            case Call call:
            {
                var name = call.Name.ToUpperInvariant();
                switch (name)
                {
                    case "CLASSIFIER":
                        return new Literal(at < 0 ? null : match.Classes[at].ToUpperInvariant());
                    case "MATCH_NUMBER":
                        return new Literal(match.Number);
                    case "PREV" or "NEXT":
                    {
                        var variable = VariableOf(match, call.Args[0]);
                        var rows = variable is null ? null : RowsOf(match, variable, at);
                        if (rows is { Count: 0 })
                        {
                            return new Literal(null);
                        }

                        var offset = Offset(call, 1);
                        return OnRow(match, call.Args[0], (int)((rows?[^1] ?? at) + (name == "PREV" ? -offset : offset)));
                    }

                    case "FIRST" or "LAST":
                    {
                        var rows = RowsOf(match, VariableOf(match, call.Args[0]), at);
                        var offset = Offset(call, 0);
                        var index = name == "FIRST" ? offset : rows.Count - 1 - offset;
                        return index < 0 || index >= rows.Count ? new Literal(null) : OnRow(match, call.Args[0], rows[(int)index]);
                    }
                }

                if (Evaluator.IsAggregate(call))
                {
                    var rows = RowsOf(match, call.Args.Count > 0 ? VariableOf(match, call.Args[0]) : null, at);
                    if (call.Star)
                    {
                        return new Literal((long)rows.Count);
                    }

                    var values = rows.Select(i => OnRow(match, call.Args[0], i).Value).Where(v => v is not null).Select(v => v!).ToList();
                    return new Literal(Evaluator.Fold(name, values, call.Distinct, ",", Evaluator.IsExactDecimal(call.Args[0], RowContext(match, match.Rows[match.Start]))));
                }

                return call with { Args = call.Args.Select(Go).ToList() };
            }

            case BinaryOp e:
                return e with { Left = Go(e.Left), Right = Go(e.Right) };
            case UnaryOp e:
                return e with { Operand = Go(e.Operand) };
            case IsNull e:
                return e with { Operand = Go(e.Operand) };
            case InExpr e:
                return e with { Operand = Go(e.Operand), Items = e.Items?.Select(Go).ToList() };
            case Between e:
                return e with { Operand = Go(e.Operand), Low = Go(e.Low), High = Go(e.High) };
            case Like e:
                return e with { Operand = Go(e.Operand), Pattern = Go(e.Pattern) };
            case CastExpr e:
                return e with { Operand = Go(e.Operand) };
            case CaseExpr e:
                return new CaseExpr(
                    e.Operand is null ? null : Go(e.Operand),
                    e.Whens.Select(w => (Go(w.When), Go(w.Then))).ToList(),
                    e.Else is null ? null : Go(e.Else));
            default:
                return expr;
        }
    }
}
