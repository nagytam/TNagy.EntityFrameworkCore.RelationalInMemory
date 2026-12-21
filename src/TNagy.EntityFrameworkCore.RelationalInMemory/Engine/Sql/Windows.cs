using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// The window functions of one SELECT. The SELECT's units (its rows, or its groups in an aggregate query) are set once
/// every unit exists; each window call is computed for all units the first time one of them asks for it.
/// </summary>
internal sealed class WindowSet
{
    private static readonly HashSet<string> RankingNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ROW_NUMBER", "RANK", "DENSE_RANK", "PERCENT_RANK", "CUME_DIST", "NTILE",
    };

    private static readonly HashSet<string> ValueNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE", "NTH_VALUE",
    };

    private readonly Dictionary<WindowCall, object?[]> _values = new(ReferenceEqualityComparer.Instance);

    /// <summary>The units in output order.</summary>
    public IReadOnlyList<EvalContext> Units { get; set; } = [];

    public object? ValueOf(WindowCall call, int unit)
    {
        if (unit < 0 || unit >= Units.Count)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                "Window functions are not allowed here; use them in the select list or ORDER BY.");
        }

        if (!_values.TryGetValue(call, out var values))
        {
            values = Compute(call);
            _values[call] = values;
        }

        return values[unit];
    }

    private object?[] Compute(WindowCall call)
    {
        var result = new object?[Units.Count];
        // Partitions keep the order in which their first unit appears.
        var partitions = new Dictionary<object?[], List<int>>(KeyComparer.Instance);
        var order = new List<List<int>>();
        for (var i = 0; i < Units.Count; i++)
        {
            var key = call.PartitionBy.Select(e => Evaluator.Eval(e, Units[i])).ToArray();
            if (!partitions.TryGetValue(key, out var members))
            {
                members = [];
                partitions[key] = members;
                order.Add(members);
            }

            members.Add(i);
        }

        foreach (var members in order)
        {
            ComputePartition(call, members, result);
        }

        return result;
    }

    private void ComputePartition(WindowCall call, List<int> members, object?[] result)
    {
        var entries = members
            .Select(i => (Index: i, Keys: call.OrderBy.Select(o => Evaluator.Eval(o.Expr, Units[i])).ToArray()))
            .ToList();
        var sorted = SqlOrdering.SortRows(entries, e => e.Keys, call.OrderBy, new bool?[call.OrderBy.Count]);
        var m = sorted.Count;

        // Peers are rows with equal ORDER BY keys. Each row records the first and last peer, and its rank among distinct keys.
        var peerStart = new int[m];
        var peerEnd = new int[m];
        var dense = new int[m];
        for (var p = 0; p < m; p++)
        {
            var peersWithPrevious = p > 0 && KeyComparer.Instance.Equals(sorted[p - 1].Keys, sorted[p].Keys);
            peerStart[p] = peersWithPrevious ? peerStart[p - 1] : p;
            dense[p] = p == 0 ? 1 : peersWithPrevious ? dense[p - 1] : dense[p - 1] + 1;
        }

        for (var p = m - 1; p >= 0; p--)
        {
            var peersWithNext = p < m - 1 && KeyComparer.Instance.Equals(sorted[p + 1].Keys, sorted[p].Keys);
            peerEnd[p] = peersWithNext ? peerEnd[p + 1] : p;
        }

        var frame = new Partition(sorted.Select(e => e.Index).ToList(), peerStart, peerEnd, dense);
        for (var p = 0; p < m; p++)
        {
            result[sorted[p].Index] = ValueAt(call, frame, p);
        }
    }

    /// <summary>The members of one partition in window order, with their peer boundaries.</summary>
    private sealed record Partition(List<int> Units, int[] PeerStart, int[] PeerEnd, int[] Dense)
    {
        public int Count => Units.Count;
    }

    private object? ValueAt(WindowCall call, Partition part, int p)
    {
        var name = call.Function.Name.ToUpperInvariant();
        var current = Units[part.Units[p]];
        var m = part.Count;

        if (name == "ROW_NUMBER")
        {
            return (long)(p + 1);
        }

        if (name == "RANK")
        {
            return (long)(part.PeerStart[p] + 1);
        }

        if (name == "DENSE_RANK")
        {
            return (long)part.Dense[p];
        }

        if (name == "PERCENT_RANK")
        {
            return m <= 1 ? 0.0 : (double)part.PeerStart[p] / (m - 1);
        }

        if (name == "CUME_DIST")
        {
            return (double)(part.PeerEnd[p] + 1) / m;
        }

        if (name == "NTILE")
        {
            var buckets = ArgumentLong(call, 0, current, "NTILE");
            if (buckets <= 0)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "NTILE needs a positive number of buckets.");
            }

            // The first m % buckets buckets hold one extra row each.
            var size = m / buckets;
            var extra = m % buckets;
            var split = extra * (size + 1);
            return p < split ? p / (size + 1) + 1 : extra + (p - split) / Math.Max(size, 1) + 1;
        }

        if (name is "LAG" or "LEAD")
        {
            var offset = call.Function.Args.Count > 1 ? ArgumentLong(call, 1, current, name) : 1;
            var target = name == "LAG" ? p - offset : p + offset;
            if (target >= 0 && target < m)
            {
                return Evaluator.Eval(call.Function.Args[0], Units[part.Units[(int)target]]);
            }

            return call.Function.Args.Count > 2 ? Evaluator.Eval(call.Function.Args[2], current) : null;
        }

        var (start, end) = FrameOf(call, part, p, current);
        if (name == "FIRST_VALUE" || name == "LAST_VALUE" || name == "NTH_VALUE")
        {
            var index = name switch
            {
                "FIRST_VALUE" => start,
                "LAST_VALUE" => end,
                _ => start + ArgumentLong(call, 1, current, name) - 1,
            };
            return start <= end && index >= start && index <= end
                ? Evaluator.Eval(call.Function.Args[0], Units[part.Units[(int)index]])
                : null;
        }

        if (Evaluator.IsAggregateName(name))
        {
            return AggregateOver(call, part, start, end, current, name);
        }

        if (RankingNames.Contains(name) || ValueNames.Contains(name))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"{name} is not supported as a window function.");
        }

        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"{call.Function.Name} is not a window function.");
    }

    /// <summary>An aggregate over the frame: COUNT(*) counts rows, the other aggregates fold the frame's values.</summary>
    private object? AggregateOver(WindowCall call, Partition part, long start, long end, EvalContext current, string name)
    {
        if (name == "COUNT" && call.Function.Star)
        {
            return start <= end ? end - start + 1 : 0L;
        }

        var values = new List<object>();
        for (var j = start; j <= end; j++)
        {
            var value = Evaluator.Eval(call.Function.Args[0], Units[part.Units[(int)j]]);
            if (value is not null)
            {
                values.Add(value);
            }
        }

        string? separator = name is "GROUP_CONCAT" or "STRING_AGG"
            ? call.Function.Args.Count > 1 ? Text(Evaluator.Eval(call.Function.Args[1], current)) : ","
            : null;
        return Evaluator.Fold(name, values, call.Function.Distinct, separator);
    }

    private static string? Text(object? value) => value is null ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The first and last position of the frame of row p, clipped to the partition. An empty frame has start &gt; end.</summary>
    private (long Start, long End) FrameOf(WindowCall call, Partition part, int p, EvalContext current)
    {
        var m = part.Count;
        if (call.Frame is null)
        {
            // The default frame runs from the start to the current row's last peer, or the whole partition without ORDER BY.
            return call.OrderBy.Count > 0 ? (0, part.PeerEnd[p]) : (0, m - 1);
        }

        var frame = call.Frame;
        var rows = frame.Rows;
        long Offset(WindowFrameBound bound) => ArgumentLong(bound.Offset!, current, "window frame");
        long Start(WindowFrameBound bound) => bound.Kind switch
        {
            "UNBOUNDED_PRECEDING" => 0,
            "PRECEDING" => rows ? p - Offset(bound) : throw RangeOffset(),
            "CURRENT" => rows ? p : part.PeerStart[p],
            "FOLLOWING" => rows ? p + Offset(bound) : throw RangeOffset(),
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.SyntaxError, "A frame cannot start at UNBOUNDED FOLLOWING."),
        };
        long End(WindowFrameBound bound) => bound.Kind switch
        {
            "UNBOUNDED_FOLLOWING" => m - 1,
            "FOLLOWING" => rows ? p + Offset(bound) : throw RangeOffset(),
            "CURRENT" => rows ? p : part.PeerEnd[p],
            "PRECEDING" => rows ? p - Offset(bound) : throw RangeOffset(),
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.SyntaxError, "A frame cannot end at UNBOUNDED PRECEDING."),
        };

        return (Math.Max(0, Start(frame.Start)), Math.Min(m - 1, End(frame.End)));
    }

    private static RelationalInMemoryException RangeOffset() =>
        new(RelationalInMemoryErrorCode.NotSupported, "A RANGE frame with an offset is not supported; use ROWS.");

    private long ArgumentLong(WindowCall call, int index, EvalContext context, string name) =>
        ArgumentLong(call.Function.Args[index], context, name);

    private static long ArgumentLong(Expr expr, EvalContext context, string name)
    {
        var value = Evaluator.Eval(expr, context);
        if (value is null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{name} needs a number, not NULL.");
        }

        return (long)SqlValue.ToDouble(Evaluator.ToNumber(value));
    }
}
