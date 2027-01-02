using System.Globalization;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Value rules shared by the expression evaluator, the constraints and the indexes.</summary>
/// <remarks>
/// Stored values are <c>null</c>, <see cref="long"/>, <see cref="double"/>, <see cref="string"/> or <see cref="byte"/>[].
/// NULL compares as unknown, so a comparison that involves NULL yields <c>null</c> rather than a boolean.
/// </remarks>
internal static class SqlValue
{
    /// <summary>
    /// Converts a value for storage in a column. On top of <see cref="Coerce(object?, ColumnAffinity, string, int?)"/>, an
    /// exact decimal column with a declared scale rounds the value to that scale (half away from zero), and a value that
    /// does not fit the declared precision is rejected. SQLite does not enforce either.
    /// </summary>
    public static object? Coerce(object? value, ColumnDef column)
    {
        if (column.Strict && value is not null)
        {
            value = StrictValue(value, column);
        }

        var stored = Coerce(value, column.Affinity, column.Name, column.MaxLength);
        if (stored is string text && column.Affinity == ColumnAffinity.Text && DialectScope.Current != RelationalInMemoryCompatibility.Sqlite
            && StoreTypes.DecimalOf(column.StoreType) is var (precision, scale))
        {
            return FitDecimal(text, precision, scale, $"column '{column.Name}'", column.StoreType);
        }

        return stored;
    }

    /// <summary>
    /// SQLite's STRICT rule: a value is converted to the declared type only when that loses nothing, and is otherwise
    /// rejected. ANY keeps the value as it is.
    /// </summary>
    private static object StrictValue(object value, ColumnDef column)
    {
        var declared = column.StoreType.ToUpperInvariant();
        object? converted = declared switch
        {
            "ANY" => value,
            "INT" or "INTEGER" => value switch
            {
                long => value,
                double d when d == Math.Floor(d) && Math.Abs(d) < 9.2e18 => (long)d,
                string s when SqliteNumber(s) is long l => l,
                string s when SqliteNumber(s) is double d2 && d2 == Math.Floor(d2) && Math.Abs(d2) < 9.2e18 => (long)d2,
                _ => null,
            },
            "REAL" => value switch
            {
                long l => (double)l,
                double => value,
                string s when SqliteNumber(s) is { } number => SqliteToReal(number),
                _ => null,
            },
            "TEXT" => value switch
            {
                string => value,
                long l => l.ToString(CultureInfo.InvariantCulture),
                double d => Evaluator.SqliteRealText(d),
                _ => null,
            },
            _ => value is byte[] ? value : null,
        };

        return converted ?? throw new RelationalInMemoryException(
            RelationalInMemoryErrorCode.InvalidValue,
            $"cannot store {StorageClassName(value)} value in {column.StoreType} column '{column.Name}' of a STRICT table.");
    }

    private static string StorageClassName(object value) => value switch
    {
        long => "INTEGER",
        double => "REAL",
        string => "TEXT",
        byte[] => "BLOB",
        _ => value.GetType().Name,
    };

    internal static string FitDecimal(string text, int precision, int scale, string target, string storeType)
    {
        // A text that is not a number is kept as it is, as before. Only a number is rounded and checked.
        if (scale > 28 || !decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return text;
        }

        var rounded = Math.Round(number, scale, MidpointRounding.AwayFromZero);
        if (precision - scale <= 28 && Math.Abs(rounded) >= Pow10(precision - scale))
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"The value {text} is out of range for {target} of type {storeType}: it has more than {precision - scale} digits before the decimal point.");
        }

        return rounded.ToString(CultureInfo.InvariantCulture);
    }

    private static decimal Pow10(int exponent)
    {
        var result = 1m;
        for (var i = 0; i < exponent; i++)
        {
            result *= 10m;
        }

        return result;
    }

    /// <summary>Converts a value to the CLR type stored for <paramref name="affinity"/>.</summary>
    public static object? Coerce(object? value, ColumnAffinity affinity, string column, int? maxLength = null)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        var dialect = DialectScope.Current;
        if (dialect == RelationalInMemoryCompatibility.Sqlite || affinity is ColumnAffinity.Numeric or ColumnAffinity.None)
        {
            return SqliteCoerce(value, affinity);
        }

        try
        {
            switch (affinity)
            {
                case ColumnAffinity.Integer:
                    return value switch
                    {
                        long l => l,
                        int i => (long)i,
                        short s => (long)s,
                        byte b => (long)b,
                        bool t => t ? 1L : 0L,
                        // Convert rounds to the nearest integer; a fraction must be rejected, not silently lost.
                        double d when d != Math.Floor(d) || !double.IsFinite(d) => throw new InvalidCastException(),
                        decimal m when m != Math.Floor(m) => throw new InvalidCastException(),
                        _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                    };

                case ColumnAffinity.Real:
                    return value switch
                    {
                        double d => d,
                        float f => (double)f,
                        decimal m => (double)m,
                        _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                    };

                case ColumnAffinity.Text:
                    var text = value switch
                    {
                        string s => s,
                        char c => c.ToString(),
                        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
                    };

                    // Oracle stores an empty string as NULL.
                    if (text is not null && text.Length == 0 && Dialect.EmptyStringIsNull(dialect))
                    {
                        return null;
                    }

                    if (text is not null && maxLength is int limit && Dialect.EnforcesTextLength(dialect) && text.Length > limit)
                    {
                        throw new RelationalInMemoryException(
                            RelationalInMemoryErrorCode.InvalidValue,
                            $"String or binary data would be truncated in column '{column}': the value has {text.Length} characters and the limit is {limit}.");
                    }

                    return text;

                case ColumnAffinity.Blob:
                    return value switch
                    {
                        // A copy: the caller keeps its array, and changing it later must not change the stored value.
                        byte[] bytes => (byte[])bytes.Clone(),
                        _ => throw new InvalidCastException(),
                    };
            }
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"The value '{value}' cannot be stored in column '{column}' of type {affinity}.") { Condition = "conversion" };
        }

        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Unknown affinity {affinity}.");
    }

    /// <summary>
    /// SQLite's conversion on storage. A value that the affinity cannot convert is stored as it is, and nothing is rejected.
    /// </summary>
    internal static object SqliteCoerce(object value, ColumnAffinity affinity)
    {
        value = SqliteStorageValue(value, affinity);

        switch (affinity)
        {
            case ColumnAffinity.Text:
                return value switch
                {
                    double d => Evaluator.SqliteRealText(d),
                    long l => l.ToString(CultureInfo.InvariantCulture),
                    _ => value,
                };

            case ColumnAffinity.Real:
                return value switch
                {
                    long l => (double)l,
                    string s when SqliteNumber(s) is { } number => SqliteToReal(number),
                    _ => value,
                };

            case ColumnAffinity.None:
                return value;

            default:
                // INTEGER and NUMERIC: a text that reads as a number becomes one, and a REAL that is a whole number becomes an INTEGER.
                var numeric = value is string s2 ? SqliteNumber(s2) ?? value : value;
                return numeric switch
                {
                    double d when d == Math.Floor(d) && Math.Abs(d) < 9.2e18 => (long)d,
                    _ => numeric,
                };
        }
    }

    /// <summary>
    /// Reduces a bound CLR value to the four storage classes SQLite keeps: INTEGER (long), REAL (double), TEXT (string) and BLOB.
    /// A decimal is stored as its text in a TEXT column, and as a number in every other column.
    /// </summary>
    private static object SqliteStorageValue(object value, ColumnAffinity affinity) => value switch
    {
        bool flag => flag ? 1L : 0L,
        decimal m when affinity == ColumnAffinity.Text => m.ToString(CultureInfo.InvariantCulture),
        decimal m when m == Math.Floor(m) && Math.Abs(m) < 9.2e18m => (long)m,
        decimal m => (double)m,
        float f => (double)f,
        int i => (long)i,
        short s => (long)s,
        byte b => (long)b,
        _ => value,
    };

    /// <summary>The number that a text reads as, if the whole text (ignoring spaces) is a number: an INTEGER when it has no point or exponent and fits, else a REAL.</summary>
    private static object? SqliteNumber(string text)
    {
        var trimmed = text.Trim(' ', '\t', '\n', '\r');
        if (!System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$"))
        {
            return null;
        }

        if (trimmed.IndexOfAny(['.', 'e', 'E']) < 0 && long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static object SqliteToReal(object number) => number is long l ? (double)l : number;

    /// <summary>Orders two non-null values. Numbers compare by value, text ordinally, blobs bytewise. Different kinds order by kind.</summary>
    public static int Compare(object a, object b, bool? ignoreCase = null)
    {
        if (IsNumber(a) && IsNumber(b))
        {
            if (a is long la && b is long lb)
            {
                return la.CompareTo(lb);
            }

            if (a is long xa && b is double xb)
            {
                return CompareLongToDouble(xa, xb);
            }

            if (a is double ya && b is long yb)
            {
                return -CompareLongToDouble(yb, ya);
            }

            return ToDouble(a).CompareTo(ToDouble(b));
        }

        if (a is string sa && b is string sb)
        {
            var ignore = ignoreCase ?? Dialect.CaseInsensitiveText(DialectScope.Current);
            if (Dialect.PadsTrailingSpaces(DialectScope.Current))
            {
                return ComparePadded(sa, sb, ignore);
            }

            return ignore
                ? string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase)
                : string.CompareOrdinal(sa, sb);
        }

        if (a is byte[] ba && b is byte[] bb)
        {
            return ba.AsSpan().SequenceCompareTo(bb);
        }

        return Rank(a).CompareTo(Rank(b));
    }

    /// <summary>
    /// Compares two strings with blank padding: the shorter one is extended with spaces first, so 'abc' and 'abc ' are equal.
    /// This is the comparison of SQL Server, the MySQL family, Oracle and Db2.
    /// </summary>
    private static int ComparePadded(string a, string b, bool ignoreCase)
    {
        var length = Math.Max(a.Length, b.Length);
        for (var i = 0; i < length; i++)
        {
            var x = i < a.Length ? a[i] : ' ';
            var y = i < b.Length ? b[i] : ' ';
            if (ignoreCase)
            {
                x = char.ToUpperInvariant(x);
                y = char.ToUpperInvariant(y);
            }

            if (x != y)
            {
                return x < y ? -1 : 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// Compares an integer with a real exactly, as SQLite does: the integer is not rounded to a double first, so 2^53+1 is
    /// greater than the REAL 2^53.
    /// </summary>
    private static int CompareLongToDouble(long l, double d)
    {
        if (double.IsNaN(d))
        {
            return 1;
        }

        if (d >= 9223372036854775808.0)
        {
            return -1;
        }

        if (d < -9223372036854775808.0)
        {
            return 1;
        }

        var floor = Math.Floor(d);
        var whole = (long)floor;
        if (l != whole)
        {
            return l.CompareTo(whole);
        }

        return d > floor ? -1 : 0;
    }

    /// <summary>Equality of two stored values, with NULL equal to NULL (used for index keys and grouping).</summary>
    public static bool KeyEquals(object? a, object? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        return Compare(a, b) == 0;
    }

    public static int KeyHash(object? value)
    {
        return value switch
        {
            null => 0,
            long l => l.GetHashCode(),
            double d => (d == Math.Floor(d) && Math.Abs(d) < long.MaxValue) ? ((long)d).GetHashCode() : d.GetHashCode(),
            string s => Dialect.CaseInsensitiveText(DialectScope.Current)
                ? StringComparer.OrdinalIgnoreCase.GetHashCode(s)
                : StringComparer.Ordinal.GetHashCode(s),
            byte[] b => BytesHash(b),
            _ => value.GetHashCode(),
        };
    }

    private static int BytesHash(byte[] bytes)
    {
        var hash = new HashCode();
        hash.AddBytes(bytes);
        return hash.ToHashCode();
    }

    public static bool IsNumber(object value) => value is long or double;

    public static double ToDouble(object value) => value is long l ? l : (double)value;

    /// <summary>Boolean meaning of a value, or null for NULL. Numbers are true when non-zero.</summary>
    public static bool? Truth(object? value)
    {
        return value switch
        {
            null => null,
            bool b => b,
            long l => l != 0,
            double d => d != 0,
            string s => ParseLeadingNumber(s) is double n ? n != 0 : false,
            _ => true,
        };
    }

    private static double? ParseLeadingNumber(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static int Rank(object value) => value switch
    {
        string => 2,
        byte[] => 3,
        _ => 1,
    };
}
