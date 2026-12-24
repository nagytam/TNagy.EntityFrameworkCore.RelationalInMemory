using System.Globalization;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Numeric functions.</summary>
internal static partial class BuiltinFunctions
{
    private static void RegisterMath(Dictionary<string, List<Entry>> f)
    {
        const In trig = In.All;
        Add(f, "SIN", trig, 1, 1, a => Math.Sin(D(a[0])));
        Add(f, "COS", trig, 1, 1, a => Math.Cos(D(a[0])));
        Add(f, "TAN", trig, 1, 1, a => Math.Tan(D(a[0])));
        Add(f, "ASIN", trig, 1, 1, a => InDomain(Math.Asin(D(a[0])), "input is out of range"));
        Add(f, "ACOS", trig, 1, 1, a => InDomain(Math.Acos(D(a[0])), "input is out of range"));
        Add(f, "ATAN", In.All & ~In.My, 1, 1, a => Math.Atan(D(a[0])));
        Add(f, "ATAN", In.My, 1, 2, a => a.Length == 1 ? Math.Atan(D(a[0])) : Math.Atan2(D(a[0]), D(a[1])));
        Add(f, "ATAN2", In.All & ~In.Ms, 2, 2, a => Math.Atan2(D(a[0]), D(a[1])));
        Add(f, "ATN2", In.Ms, 2, 2, a => Math.Atan2(D(a[0]), D(a[1])));
        Add(f, "COT", In.Pg | In.Ms | In.My, 1, 1, a => 1 / Math.Tan(D(a[0])));
        Add(f, "SINH", In.Pg | In.Ora | In.Lite, 1, 1, a => Math.Sinh(D(a[0])));
        Add(f, "COSH", In.Pg | In.Ora | In.Lite, 1, 1, a => Math.Cosh(D(a[0])));
        Add(f, "TANH", In.Pg | In.Ora | In.Lite, 1, 1, a => Math.Tanh(D(a[0])));
        Add(f, "DEGREES", In.All & ~In.Ora, 1, 1, a => D(a[0]) * (180 / Math.PI));
        Add(f, "RADIANS", In.All & ~In.Ora, 1, 1, a => D(a[0]) * (Math.PI / 180));
        Add(f, "CBRT", In.Pg, 1, 1, a => CubeRoot(D(a[0])));
        Add(f, "SQUARE", In.Ms, 1, 1, a => D(a[0]) * D(a[0]));
        Add(f, "LOG10", In.Pg | In.Ms | In.My | In.Lite, 1, 1, a => Logarithm(a[0], 10));
        Add(f, "LOG2", In.My | In.Lite, 1, 1, a => Logarithm(a[0], 2));

        // LOG is base 10 in PostgreSQL and SQLite and natural in SQL Server and MySQL. With two arguments the base comes
        // first, except in SQL Server.
        Add(f, "LOG", In.Pg | In.Lite, 1, 2, a => a.Length == 1 ? Logarithm(a[0], 10) : Logarithm(a[1], D(a[0])));
        Add(f, "LOG", In.Ms, 1, 2, a => Logarithm(a[0], a.Length == 1 ? Math.E : D(a[1])));
        Add(f, "LOG", In.My, 1, 2, a => a.Length == 1 ? Logarithm(a[0], Math.E) : Logarithm(a[1], D(a[0])));
        Add(f, "LOG", In.Ora, 2, 2, a => Logarithm(a[1], D(a[0])));

        Add(f, "DIV", In.Pg, 2, 2, a => D(a[1]) == 0 ? throw Invalid("division by zero")
            : Evaluator.ToNumber(a[0]!) is long x && Evaluator.ToNumber(a[1]!) is long y ? x / y : (object)Math.Truncate(D(a[0]) / D(a[1])));
        Add(f, "GCD", In.Pg, 2, 2, a => Gcd(L(a[0]), L(a[1])));
        Add(f, "LCM", In.Pg, 2, 2, a =>
        {
            var (x, y) = (L(a[0]), L(a[1]));
            return x == 0 || y == 0 ? 0L : Math.Abs(checked(x / Gcd(x, y) * y));
        });
        Add(f, "FACTORIAL", In.Pg, 1, 1, a =>
        {
            var n = L(a[0]);
            if (n < 0)
            {
                throw Invalid("factorial of a negative number is undefined");
            }

            var product = 1L;
            for (var i = 2L; i <= n; i++)
            {
                product = checked(product * i);
            }

            return product;
        });
        Add(f, "WIDTH_BUCKET", In.Pg | In.Ora, 4, 4, a => WidthBucket(D(a[0]), D(a[1]), D(a[2]), L(a[3])));
        Add(f, "RANDOM", In.Pg, 0, 2, a => a.Length switch
        {
            0 => Random.Shared.NextDouble(),
            2 when Evaluator.ToNumber(a[0]!) is long x && Evaluator.ToNumber(a[1]!) is long y => Random.Shared.NextInt64(x, checked(y + 1)),
            2 => D(a[0]) + Random.Shared.NextDouble() * (D(a[1]) - D(a[0])),
            _ => throw Invalid("random takes no argument or a minimum and a maximum"),
        });

        // SQL Server and MySQL repeat the same value for the same seed; the values differ from theirs.
        Add(f, "RAND", In.Ms | In.My, 0, 1, a => a.Length == 0 ? Random.Shared.NextDouble() : new Random(unchecked((int)(a[0] is null ? 0 : L(a[0])))).NextDouble(), strict: false);

        Add(f, "TRUNC", In.Pg | In.Lite, 1, 2, a => Truncated(a[0]!, a.Length > 1 ? I(a[1]) : 0));
        Add(f, "TRUNCATE", In.My, 2, 2, a => Truncated(a[0]!, I(a[1])));
        Add(f, "TRUNC", In.Ora, 1, 2, a => a[0] is string text && !Evaluator.IsNumericText(text)
            ? TruncatedDate(text, a.Length > 1 ? S(a[1]) : "DD")
            : Truncated(a[0]!, a.Length > 1 ? I(a[1]) : 0));
    }

    private static double CubeRoot(double x)
    {
        var root = Math.Cbrt(x);
        var whole = Math.Round(root);
        return whole * whole * whole == x ? whole : root;
    }

    private static object? InDomain(double value, string message) =>
        double.IsNaN(value) ? Dialect.DomainErrorIsNull(DialectScope.Current) ? null : throw Invalid(message) : value;

    private static object? Logarithm(object? value, double @base)
    {
        var x = D(value);
        if (x <= 0 || @base <= 0 || @base == 1)
        {
            return Dialect.DomainErrorIsNull(DialectScope.Current) ? null : throw Invalid("cannot take logarithm of a non-positive number or base");
        }

        return @base == 10 ? Math.Log10(x) : @base == 2 ? Math.Log2(x) : @base == Math.E ? Math.Log(x) : Math.Log(x) / Math.Log(@base);
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return Math.Abs(a);
    }

    private static long WidthBucket(double value, double low, double high, long count)
    {
        if (count <= 0)
        {
            throw Invalid("count must be greater than zero");
        }

        if (low == high)
        {
            throw Invalid("lower bound cannot equal upper bound");
        }

        var position = (value - low) / (high - low);
        return position < 0 ? 0 : position >= 1 ? count + 1 : (long)Math.Floor(position * count) + 1;
    }

    /// <summary>Cuts a number toward zero after the given number of decimals; a negative number cuts before the point.</summary>
    private static object Truncated(object value, int digits)
    {
        var number = Evaluator.ToNumber(value);
        if (number is long whole)
        {
            if (digits >= 0)
            {
                return whole;
            }

            if (digits < -18)
            {
                return 0L;
            }

            var unit = (long)Math.Pow(10, -digits);
            return whole / unit * unit;
        }

        var x = SqlValue.ToDouble(number);
        if (Math.Abs(x) >= 1e15 || digits > 15)
        {
            return x;
        }

        // Decimal arithmetic keeps 8.2 from being cut to 8.19.
        var scale = (decimal)Math.Pow(10, Math.Clamp(digits, -15, 12));
        var written = decimal.Parse(x.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        return (double)(Math.Truncate(written * scale) / scale);
    }
}
