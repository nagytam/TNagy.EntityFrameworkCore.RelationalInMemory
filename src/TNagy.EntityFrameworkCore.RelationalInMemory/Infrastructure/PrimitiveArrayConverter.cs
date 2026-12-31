using System.Globalization;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

/// <summary>
/// Converts a numeric array, such as <c>int[]</c>, to and from the PostgreSQL array literal the engine stores, such as
/// <c>{1,2,3}</c>. The engine reads bare numbers in a literal as numbers, so <c>@v = ANY("Ints")</c> compares by value.
/// </summary>
internal static class PrimitiveArrayConverter
{
    /// <summary>Converts <c>int[]</c>.</summary>
    public static ValueConverter<int[], string> Int32() =>
        new(values => ToLiteral(values), literal => FromLiteral(literal, int.Parse));

    /// <summary>Converts <c>long[]</c>.</summary>
    public static ValueConverter<long[], string> Int64() =>
        new(values => ToLiteral(values), literal => FromLiteral(literal, long.Parse));

    /// <summary>Converts <c>short[]</c>.</summary>
    public static ValueConverter<short[], string> Int16() =>
        new(values => ToLiteral(values), literal => FromLiteral(literal, short.Parse));

    /// <summary>Converts <c>double[]</c>. The round-trip "R" format keeps every bit of the value.</summary>
    public static ValueConverter<double[], string> Double() =>
        new(values => ToLiteral(values), literal => FromLiteral(literal, s => double.Parse(s, CultureInfo.InvariantCulture)));

    /// <summary>The array types stored as PostgreSQL array literals: text, int, long, short and double arrays.</summary>
    public static bool IsStoredArray(Type type) =>
        type == typeof(string[]) || type == typeof(int[]) || type == typeof(long[])
        || type == typeof(short[]) || type == typeof(double[]);

    /// <summary>Writes the values as an array literal, such as <c>{1,2,3}</c>.</summary>
    public static string ToLiteral<T>(T[] values) where T : IFormattable =>
        "{" + string.Join(',', values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "}";

    /// <summary>Reads an array literal of numbers. Whitespace around an element is ignored.</summary>
    public static T[] FromLiteral<T>(string literal, Func<string, T> parse)
    {
        var text = literal.Trim();
        if (text.Length < 2 || text[0] != '{' || text[^1] != '}')
        {
            throw new FormatException($"'{literal}' is not an array literal.");
        }

        var body = text[1..^1].Trim();
        if (body.Length == 0)
        {
            return [];
        }

        return body.Split(',').Select(element => parse(element.Trim())).ToArray();
    }
}
