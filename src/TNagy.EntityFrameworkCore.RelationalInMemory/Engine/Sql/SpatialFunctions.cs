using System.Globalization;
using System.Text.RegularExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// Planar geometry over WKT text: POINT, LINESTRING and POLYGON (outer ring and holes). Coordinates are plain numbers, so
/// distances are not metres on a sphere, and spatial reference systems are ignored.
/// </summary>
internal static partial class SpatialFunctions
{
    private sealed record Shape(string Kind, List<List<(double X, double Y)>> Rings);

    [GeneratedRegex(@"^\s*(POINT|LINESTRING|POLYGON)\s*\((.*)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Wkt();

    private static RelationalInMemoryException Invalid(string message) => new(RelationalInMemoryErrorCode.InvalidValue, message);

    private static double Number(object value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private static Shape Parse(object value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)!;
        var match = Wkt().Match(text);
        if (!match.Success)
        {
            throw Invalid($"Not a POINT, LINESTRING or POLYGON: {text}");
        }

        var kind = match.Groups[1].Value.ToUpperInvariant();
        var body = match.Groups[2].Value;
        var groups = kind == "POLYGON"
            ? Regex.Matches(body, @"\(([^()]*)\)").Select(m => m.Groups[1].Value).ToList()
            : [body];
        var rings = groups.Select(g => g.Split(',').Select(pair =>
        {
            var parts = pair.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2
                ? (double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture))
                : throw Invalid($"A coordinate needs two numbers: {text}");
        }).ToList()).ToList();
        return new Shape(kind, rings);
    }

    private static string Point(double x, double y) => string.Create(CultureInfo.InvariantCulture, $"POINT({x} {y})");

    private static double Length((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double ToSegment((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        var squared = dx * dx + dy * dy;
        var t = squared == 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / squared, 0, 1);
        return Length(p, (a.X + t * dx, a.Y + t * dy));
    }

    private static bool Inside((double X, double Y) p, Shape polygon)
    {
        // Ray casting over every ring, so a point in a hole counts as outside.
        var inside = false;
        foreach (var ring in polygon.Rings)
        {
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
            {
                if ((ring[i].Y > p.Y) != (ring[j].Y > p.Y)
                    && p.X < (ring[j].X - ring[i].X) * (p.Y - ring[i].Y) / (ring[j].Y - ring[i].Y) + ring[i].X)
                {
                    inside = !inside;
                }
            }
        }

        return inside;
    }

    /// <summary>The distance from a point to a shape: zero inside a polygon.</summary>
    private static double Distance((double X, double Y) p, Shape shape)
    {
        if (shape.Kind == "POINT")
        {
            return Length(p, shape.Rings[0][0]);
        }

        return shape.Kind == "POLYGON" && Inside(p, shape)
            ? 0
            : shape.Rings.SelectMany(r => r.Zip(r.Skip(1), (a, b) => ToSegment(p, a, b))).Min();
    }

    private static double RingArea(List<(double X, double Y)> ring) =>
        Math.Abs(ring.Zip(ring.Skip(1), (a, b) => a.X * b.Y - b.X * a.Y).Sum()) / 2;

    public static bool TryInvoke(string name, object?[] args, out object? result)
    {
        result = null;
        name = name.ToUpperInvariant();
        if (!name.StartsWith("ST_", StringComparison.Ordinal))
        {
            return false;
        }

        if (args.Length == 0 || args.Any(a => a is null))
        {
            return true;
        }

        switch (name)
        {
            case "ST_GEOMFROMTEXT" or "ST_GEOGFROMTEXT" or "ST_GEOGRAPHYFROMTEXT" or "ST_WKTTOSQL":
                Parse(args[0]!);
                result = args[0];
                return true;
            case "ST_ASTEXT" or "ST_SETSRID":
                result = args[0];
                return true;
            case "ST_POINT" or "ST_MAKEPOINT" when args.Length >= 2:
                result = Point(Number(args[0]!), Number(args[1]!));
                return true;
            case "ST_X":
                result = Parse(args[0]!).Rings[0][0].X;
                return true;
            case "ST_Y":
                result = Parse(args[0]!).Rings[0][0].Y;
                return true;
            case "ST_AREA":
            {
                var shape = Parse(args[0]!);
                result = shape.Kind == "POLYGON" ? RingArea(shape.Rings[0]) - shape.Rings.Skip(1).Sum(RingArea) : 0d;
                return true;
            }

            case "ST_LENGTH":
            {
                var shape = Parse(args[0]!);
                result = shape.Kind == "LINESTRING" ? shape.Rings[0].Zip(shape.Rings[0].Skip(1), Length).Sum() : 0d;
                return true;
            }
        }

        if (args.Length < 2 || name is not ("ST_DISTANCE" or "ST_DWITHIN" or "ST_CONTAINS" or "ST_WITHIN" or "ST_INTERSECTS"))
        {
            return false;
        }

        var (left, right) = (Parse(args[0]!), Parse(args[1]!));
        if (name is "ST_WITHIN")
        {
            (left, right) = (right, left);
        }

        // These relations are computed when one side is a point, which covers lookups by location.
        var (other, point) = right.Kind == "POINT" ? (left, right) : (right, left);
        if (point.Kind != "POINT" || (name is "ST_CONTAINS" or "ST_WITHIN" && right.Kind != "POINT"))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"{name} needs a point as one of its shapes.");
        }

        var distance = Distance(point.Rings[0][0], other);
        result = name switch
        {
            "ST_DISTANCE" => distance,
            "ST_DWITHIN" => args.Length > 2 && distance <= Number(args[2]!) ? 1L : 0L,
            "ST_INTERSECTS" => distance == 0 ? 1L : 0L,
            _ => other.Kind == "POLYGON" ? (Inside(point.Rings[0][0], other) ? 1L : 0L) : distance == 0 ? 1L : 0L,
        };
        return true;
    }
}
