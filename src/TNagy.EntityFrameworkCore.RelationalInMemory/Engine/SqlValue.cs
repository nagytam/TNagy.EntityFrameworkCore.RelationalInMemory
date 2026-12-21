using System.Globalization;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Value rules shared by the expression evaluator, the constraints and the indexes.</summary>
/// <remarks>
/// Stored values are <c>null</c>, <see cref="long"/>, <see cref="double"/>, <see cref="string"/> or <see cref="byte"/>[].
/// NULL compares as unknown, so a comparison that involves NULL yields <c>null</c> rather than a boolean.
/// </remarks>
internal static class SqlValue
{
    /// <summary>Converts a value to the CLR type stored for <paramref name="affinity"/>.</summary>
    public static object? Coerce(object? value, ColumnAffinity affinity, string column, int? maxLength = null)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        var dialect = DialectScope.Current;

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
                        byte[] bytes => bytes,
                        _ => throw new InvalidCastException(),
                    };
            }
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"The value '{value}' cannot be stored in column '{column}' of type {affinity}.");
        }

        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Unknown affinity {affinity}.");
    }

    /// <summary>Orders two non-null values. Numbers compare by value, text ordinally, blobs bytewise. Different kinds order by kind.</summary>
    public static int Compare(object a, object b, bool? ignoreCase = null)
    {
        if (IsNumber(a) && IsNumber(b))
        {
            if (a is long la && b is long lb)
            {
                return la.CompareTo(lb);
            }

            return ToDouble(a).CompareTo(ToDouble(b));
        }

        if (a is string sa && b is string sb)
        {
            return (ignoreCase ?? Dialect.CaseInsensitiveText(DialectScope.Current))
                ? string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase)
                : string.CompareOrdinal(sa, sb);
        }

        if (a is byte[] ba && b is byte[] bb)
        {
            return ba.AsSpan().SequenceCompareTo(bb);
        }

        return Rank(a).CompareTo(Rank(b));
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
