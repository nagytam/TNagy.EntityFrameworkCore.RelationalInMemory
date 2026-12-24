using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Oracle's MODEL clause: the rules change cells, addressed by dimension values, in the order they are written.</summary>
internal sealed partial class Executor
{
    private sealed class ModelPartition(Scope scope, ModelSpec spec)
    {
        public Scope Scope { get; } = scope;

        public ModelSpec Spec { get; } = spec;

        public List<object?[]> Rows { get; } = [];

        public Dictionary<object?[], object?[]> Cells { get; } = new(KeyComparer.Instance);

        public HashSet<object?[]> Updated { get; } = new(ReferenceEqualityComparer.Instance);

        public object?[] Key(object?[] row) => row[Spec.Partitions..(Spec.Partitions + Spec.Dimensions)];

        public void Add(object?[] row)
        {
            Rows.Add(row);
            if (!Cells.TryAdd(Key(row), row))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "MODEL: the dimensions do not address each row uniquely.");
            }
        }

        public int Measure(string name)
        {
            for (var i = Spec.Partitions + Spec.Dimensions; i < Spec.Names.Count; i++)
            {
                if (Spec.Names[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"MODEL: {name} is not a measure.");
        }
    }

    private (Scope Scope, List<object?[]> Rows) ModelRows(string alias, ModelSpec spec, QueryStmt query)
    {
        var input = RunQuery(query, _sourceOuter);
        var scope = new Scope(spec.Names.Select((c, i) => new ScopeColumn(alias, c, ExactDecimal: input.Decimals?[i] == true)).ToList());
        var output = new List<object?[]>();
        foreach (var group in input.Rows.GroupBy(row => row[..spec.Partitions], KeyComparer.Instance))
        {
            var partition = new ModelPartition(scope, spec);
            foreach (var row in group)
            {
                partition.Add((object?[])row.Clone());
            }

            foreach (var rule in spec.Rules)
            {
                ApplyRule(partition, rule, group.Key);
            }

            output.AddRange(spec.UpdatedOnly ? partition.Rows.Where(partition.Updated.Contains) : partition.Rows);
        }

        return (scope, output);
    }

    private void ApplyRule(ModelPartition partition, ModelRule rule, object?[] partitionKey)
    {
        var spec = partition.Spec;
        var measure = partition.Measure(rule.Measure);
        var constant = ConstantContext(_sourceOuter);
        if (rule.Cells.All(c => c.Values is not null))
        {
            // Every dimension names its values, so each cell is written in turn, and UPSERT adds the missing ones.
            IEnumerable<object?[]> keys = [[]];
            foreach (var cell in rule.Cells)
            {
                var values = cell.Values!.Select(v => Evaluator.Eval(v, constant)).ToList();
                keys = keys.SelectMany(key => values.Select(value => (object?[])[.. key, value])).ToList();
            }

            foreach (var key in keys)
            {
                if (!partition.Cells.TryGetValue(key, out var row))
                {
                    if (!rule.Upsert)
                    {
                        continue;
                    }

                    row = new object?[spec.Names.Count];
                    partitionKey.CopyTo(row, 0);
                    key.CopyTo(row, spec.Partitions);
                    row[measure] = CellValue(partition, rule.Value, row);
                    partition.Add(row);
                }
                else
                {
                    row[measure] = CellValue(partition, rule.Value, row);
                }

                partition.Updated.Add(row);
            }

            return;
        }

        // ANY and conditions update the cells that exist.
        if (ReadsOtherCells(rule.Value, rule))
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                "MODEL: a rule over many cells that reads other cells of its own measure needs ORDER BY, which is not supported.");
        }

        var targets = partition.Rows.Where(row => rule.Cells.Select((cell, d) => InCell(partition, cell, d, row, row, constant)).All(x => x)).ToList();
        var computed = targets.Select(row => (Row: row, Value: CellValue(partition, rule.Value, row))).ToList();
        foreach (var (row, value) in computed)
        {
            row[measure] = value;
            partition.Updated.Add(row);
        }
    }

    private static bool ReadsOtherCells(Expr expr, ModelRule rule) => expr switch
    {
        Call { Name: "#CELL" or "#CELLS" } call => call.Name == "#CELL"
            ? call.Args[0] is Literal { Value: string m } && m.Equals(rule.Measure, StringComparison.OrdinalIgnoreCase)
                && !call.Args.Skip(1).All(a => a is Call { Name: "#ONE", Args: [Call { Name: var cv }] } && cv.Equals("CV", StringComparison.OrdinalIgnoreCase))
            : call.Args[0] is Call aggregate && aggregate.Args.Any(a => a is ColumnRef c && c.Column.Equals(rule.Measure, StringComparison.OrdinalIgnoreCase)),
        Call call => call.Args.Any(a => ReadsOtherCells(a, rule)),
        BinaryOp op => ReadsOtherCells(op.Left, rule) || ReadsOtherCells(op.Right, rule),
        UnaryOp op => ReadsOtherCells(op.Operand, rule),
        CastExpr cast => ReadsOtherCells(cast.Operand, rule),
        CaseExpr c => c.Whens.Any(w => ReadsOtherCells(w.When, rule) || ReadsOtherCells(w.Then, rule)) || (c.Else is not null && ReadsOtherCells(c.Else, rule)),
        _ => false,
    };

    private object? CellValue(ModelPartition partition, Expr value, object?[] current) =>
        Evaluator.Eval(Cells(partition, value, current), new EvalContext(partition.Scope, current, _parameters, this, _sourceOuter));

    /// <summary>True when the row's dimension d is in the cell specification; CV() reads the current row.</summary>
    private bool InCell(ModelPartition partition, CellSpec cell, int d, object?[] row, object?[] current, EvalContext constant)
    {
        if (cell.Condition is { } condition)
        {
            return Evaluator.Predicate(Cells(partition, condition, current), new EvalContext(partition.Scope, row, _parameters, this, _sourceOuter)) == true;
        }

        var held = row[partition.Spec.Partitions + d];
        return cell.Values is null || cell.Values.Any(v =>
            Evaluator.Eval(Cells(partition, v, current), constant) is { } wanted && held is not null && SqlValue.Compare(held, wanted) == 0);
    }

    /// <summary>Replaces CV() and cell references in an expression with their values for the current cell.</summary>
    private Expr Cells(ModelPartition partition, Expr expr, object?[] current)
    {
        Expr Go(Expr e) => Cells(partition, e, current);
        var spec = partition.Spec;
        switch (expr)
        {
            case Call { Args: [ColumnRef dimension] } call when call.Name.Equals("CV", StringComparison.OrdinalIgnoreCase):
                return new Literal(current[partition.Scope.Resolve(null, dimension.Column)]);

            case Call { Name: "#CELL" } cell:
            {
                var key = cell.Args.Skip(1).Select(a => a is Call { Name: "#ONE" } one
                    ? Evaluator.Eval(Go(one.Args[0]), ConstantContext(_sourceOuter))
                    : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "MODEL: a single cell is addressed by values; use an aggregate for a range.")).ToArray();
                var value = partition.Cells.TryGetValue(key, out var row) ? row[partition.Measure((string)((Literal)cell.Args[0]).Value!)] : null;
                return new Literal(value is null && spec.IgnoreNav ? 0L : value);
            }

            case Call { Name: "#CELLS" } range:
            {
                var aggregate = (Call)range.Args[0];
                if (!Evaluator.IsAggregate(aggregate))
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"MODEL: {aggregate.Name} is not an aggregate.");
                }

                var constant = ConstantContext(_sourceOuter);
                var cells = range.Args.Skip(1).Select(a => (Call)a)
                    .Select(a => a.Name switch
                    {
                        "#ANY" => new CellSpec(null, null),
                        "#WHEN" => new CellSpec(null, a.Args[0]),
                        _ => new CellSpec(a.Args, null),
                    }).ToList();
                var rows = partition.Rows.Where(row => cells.Select((c, d) => InCell(partition, c, d, row, current, constant)).All(x => x)).ToList();
                if (aggregate.Star)
                {
                    return new Literal((long)rows.Count);
                }

                var contexts = rows.Select(row => new EvalContext(partition.Scope, row, _parameters, this, _sourceOuter)).ToList();
                var values = contexts.Select(c => Evaluator.Eval(aggregate.Args[0], c)).Where(v => v is not null).Select(v => v!).ToList();
                var exact = contexts.Count > 0 && Evaluator.IsExactDecimal(aggregate.Args[0], contexts[0]);
                return new Literal(Evaluator.Fold(aggregate.Name, values, aggregate.Distinct, ",", exact));
            }

            case Call call:
                return call with { Args = call.Args.Select(Go).ToList() };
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
