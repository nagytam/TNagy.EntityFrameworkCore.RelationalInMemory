using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>GROUPS frames, whose offsets count groups of peers.</summary>
internal sealed partial class WindowSet
{
    private static (long Start, long End) GroupsFrame(WindowCall call, WindowFrame frame, Partition part, int p, EvalContext current)
    {
        if (call.OrderBy.Count == 0 && DialectScope.Current != RelationalInMemoryCompatibility.Sqlite)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.SyntaxError, "A GROUPS frame needs an ORDER BY clause.");
        }

        long Group(WindowFrameBound bound)
        {
            var offset = bound.Offset is null ? 0 : ArgumentLong(bound.Offset, current, "window frame");
            if (offset < 0)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "A frame offset cannot be negative.");
            }

            offset = Math.Min(offset, part.Count);
            return part.Dense[p] + (bound.Kind == "PRECEDING" ? -offset : offset);
        }

        // The number of rows in the groups before the given one.
        int Before(long group)
        {
            int low = 0, high = part.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (part.Dense[middle] >= group) high = middle; else low = middle + 1;
            }

            return low;
        }

        long start = frame.Start.Kind == "UNBOUNDED_PRECEDING" ? 0 : Before(Group(frame.Start));
        long end = frame.End.Kind == "UNBOUNDED_FOLLOWING" ? part.Count - 1 : Before(Group(frame.End) + 1) - 1;
        return (start, end);
    }
}
