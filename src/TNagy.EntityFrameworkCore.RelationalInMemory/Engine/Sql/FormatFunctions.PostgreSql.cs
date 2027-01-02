using System.Text;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>PostgreSQL's format().</summary>
internal static partial class FormatFunctions
{
    // PostgreSQL's reserved key words, which %I must quote.
    private static readonly HashSet<string> ReservedIdentifiers = new(StringComparer.Ordinal)
    {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "asymmetric", "authorization", "between", "binary", "both",
        "case", "cast", "check", "collate", "collation", "column", "concurrently", "constraint", "create", "cross", "current_catalog",
        "current_date", "current_role", "current_schema", "current_time", "current_timestamp", "current_user", "default",
        "deferrable", "desc", "distinct", "do", "else", "end", "except", "false", "fetch", "for", "foreign", "freeze", "from",
        "full", "grant", "group", "having", "ilike", "in", "initially", "inner", "intersect", "into", "is", "isnull", "join",
        "lateral", "leading", "left", "like", "limit", "localtime", "localtimestamp", "natural", "not", "notnull", "null",
        "offset", "on", "only", "or", "order", "outer", "overlaps", "placing", "primary", "references", "returning", "right",
        "select", "session_user", "similar", "some", "symmetric", "table", "tablesample", "then", "to", "trailing", "true",
        "union", "unique", "user", "using", "variadic", "verbose", "when", "where", "window", "with",
    };

    /// <summary>
    /// format(text, value, ...): %s, %I (an identifier) and %L (a literal), each as %[position$][-][width]type, and %% for a
    /// percent sign. The first of <paramref name="args"/> is the format text itself.
    /// </summary>
    private static string PostgreSqlFormat(string format, object?[] args)
    {
        var text = new StringBuilder();
        var next = 1;
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%')
            {
                text.Append(format[i]);
                continue;
            }

            if (++i < format.Length && format[i] == '%')
            {
                text.Append('%');
                continue;
            }

            var number = Number(format, ref i);
            int? position = null;
            if (number is not null && i < format.Length && format[i] == '$')
            {
                position = number;
                number = null;
                i++;
            }

            var left = false;
            while (i < format.Length && format[i] == '-')
            {
                left = true;
                i++;
            }

            // A width of * takes the next argument, or *n$ the argument n; it is read before the value, and a negative width left-aligns.
            int width;
            if (number is null && i < format.Length && format[i] == '*')
            {
                i++;
                int widthArgument;
                if (Number(format, ref i) is { } widthPosition)
                {
                    if (i >= format.Length || format[i] != '$')
                    {
                        throw ScalarFunctions.Invalid("Expected $ after the format() width position.");
                    }

                    i++;
                    widthArgument = widthPosition;
                }
                else
                {
                    widthArgument = next++;
                }

                width = WidthOf(args, widthArgument);
                if (width < 0)
                {
                    left = true;
                    width = -width;
                }
            }
            else
            {
                width = number ?? Number(format, ref i) ?? 0;
            }

            if (i >= format.Length)
            {
                throw ScalarFunctions.Invalid("Unterminated format() type specifier.");
            }

            var type = format[i];
            if (type is not ('s' or 'I' or 'L'))
            {
                throw ScalarFunctions.Invalid($"Unrecognized format() type specifier '{type}'.");
            }

            var index = position ?? next;
            next = index + 1;
            if (index < 1 || index >= args.Length)
            {
                throw ScalarFunctions.Invalid("Too few arguments for format().");
            }

            var value = args[index] is { } given ? Evaluator.TextOf(given) : null;
            var written = type switch
            {
                's' => value ?? "",
                'L' => value is null ? "NULL" : QuoteLiteral(value),
                _ => value is null ? throw ScalarFunctions.Invalid("A null value cannot be formatted as an SQL identifier.") : QuoteIdentifier(value),
            };
            text.Append(left ? written.PadRight(width) : written.PadLeft(width));
        }

        return text.ToString();
    }

    /// <summary>The width an argument gives: a NULL gives no width, and an integer the width itself.</summary>
    private static int WidthOf(object?[] args, int index)
    {
        if (index < 1 || index >= args.Length)
        {
            throw ScalarFunctions.Invalid("Too few arguments for format().");
        }

        return args[index] switch
        {
            null => 0,
            long width when width is >= -1_000_000 and <= 1_000_000 => (int)width,
            long => throw ScalarFunctions.Invalid("A format() width is out of range."),
            _ => throw ScalarFunctions.Invalid("The format() width must be an integer."),
        };
    }

    private static int? Number(string format, ref int i)
    {
        var start = i;
        var number = 0;
        while (i < format.Length && char.IsAsciiDigit(format[i]))
        {
            number = number * 10 + (format[i++] - '0');
            if (number > 1_000_000)
            {
                throw ScalarFunctions.Invalid("A format() position or width is out of range.");
            }
        }

        return i == start ? null : number;
    }

    private static string QuoteLiteral(string value)
    {
        var quoted = "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        return value.Contains('\\') ? "E" + quoted.Replace("\\", "\\\\", StringComparison.Ordinal) : quoted;
    }

    private static string QuoteIdentifier(string value) =>
        value.Length > 0 && (char.IsAsciiLetterLower(value[0]) || value[0] == '_')
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_') && !ReservedIdentifiers.Contains(value)
            ? value
            : "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
