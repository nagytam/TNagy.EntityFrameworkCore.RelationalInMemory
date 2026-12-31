using System.Text;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Converts a <c>string[]</c> to and from the PostgreSQL array literal that the engine stores for a <c>text[]</c>
/// column, such as <c>{"code1","a,b",NULL}</c>. Elements are quoted, so commas, quotes and backslashes survive, and
/// a null element is written as <c>NULL</c>.
/// </summary>
internal sealed class StringArrayConverter : ValueConverter<string[], string>
{
    public StringArrayConverter()
        : base(values => ToLiteral(values), literal => FromLiteral(literal))
    {
    }

    /// <summary>Writes the array as a PostgreSQL array literal.</summary>
    public static string ToLiteral(string[] values)
    {
        var builder = new StringBuilder("{");
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            var value = values[i];
            if (value is null)
            {
                builder.Append("NULL");
                continue;
            }

            builder.Append('"');
            foreach (var c in value)
            {
                if (c is '"' or '\\')
                {
                    builder.Append('\\');
                }

                builder.Append(c);
            }

            builder.Append('"');
        }

        return builder.Append('}').ToString();
    }

    /// <summary>Reads a PostgreSQL array literal of text elements.</summary>
    public static string[] FromLiteral(string literal)
    {
        var text = literal.Trim();
        if (text.Length < 2 || text[0] != '{' || text[^1] != '}')
        {
            throw new FormatException($"'{literal}' is not a text array literal.");
        }

        var values = new List<string>();
        var i = 1;
        var end = text.Length - 1;
        if (text.AsSpan(i, end - i).Trim().IsEmpty)
        {
            return [];
        }

        while (true)
        {
            while (i < end && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i < end && text[i] == '"')
            {
                i++;
                var element = new StringBuilder();
                while (true)
                {
                    if (i >= end)
                    {
                        throw new FormatException($"Unterminated quoted element in '{literal}'.");
                    }

                    var c = text[i++];
                    if (c == '\\')
                    {
                        if (i >= end)
                        {
                            throw new FormatException($"Dangling escape in '{literal}'.");
                        }

                        element.Append(text[i++]);
                    }
                    else if (c == '"')
                    {
                        break;
                    }
                    else
                    {
                        element.Append(c);
                    }
                }

                values.Add(element.ToString());
            }
            else
            {
                var start = i;
                while (i < end && text[i] != ',')
                {
                    i++;
                }

                var element = text.Substring(start, i - start).Trim();
                values.Add(element.Equals("NULL", StringComparison.OrdinalIgnoreCase) ? null! : element);
            }

            while (i < end && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= end)
            {
                break;
            }

            if (text[i] != ',')
            {
                throw new FormatException($"Expected ',' in '{literal}' at position {i}.");
            }

            i++;
        }

        return values.ToArray();
    }
}
