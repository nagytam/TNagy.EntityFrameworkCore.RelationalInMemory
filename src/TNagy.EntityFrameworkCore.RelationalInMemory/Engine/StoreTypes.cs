using System.Globalization;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// Reads the store type names of every emulated dialect: which storage class a name stores, and how long a text
/// column may be. Names are the ones the dialects in <see cref="RelationalInMemoryCompatibility"/> write.
/// </summary>
internal static class StoreTypes
{
    private static readonly HashSet<string> IntegerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "smallint", "int", "integer", "bigint", "tinyint", "mediumint", "int2", "int4", "int8",
        "bit", "boolean", "bool", "serial", "bigserial", "smallserial",
    };

    private static readonly HashSet<string> RealNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "real", "float", "float4", "float8", "double", "binary_float", "binary_double",
    };

    private static readonly HashSet<string> BlobNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "binary", "varbinary", "bytea", "blob", "longblob", "mediumblob", "tinyblob", "raw", "image",
    };

    private static readonly HashSet<string> SizedTextNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "char", "character", "varchar", "nchar", "nvarchar", "varchar2", "nvarchar2",
    };

    /// <summary>The base name of a type: the first word, with any size arguments removed.</summary>
    public static string BaseName(string typeText)
    {
        var end = typeText.IndexOf('(', StringComparison.Ordinal);
        var head = end < 0 ? typeText : typeText[..end];
        return head.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
    }

    /// <summary>The storage class of a type name. Exact decimals and NUMBER with a scale are text, so they keep every digit.</summary>
    public static ColumnAffinity AffinityOf(string typeText)
    {
        if (typeText.Length == 0)
        {
            return ColumnAffinity.Text;
        }

        var name = BaseName(typeText);
        var args = Arguments(typeText);
        if (string.Equals(name, "number", StringComparison.OrdinalIgnoreCase))
        {
            return args.Count > 1 && args[1] > 0 ? ColumnAffinity.Text : ColumnAffinity.Integer;
        }

        if (IntegerNames.Contains(name))
        {
            return ColumnAffinity.Integer;
        }

        if (RealNames.Contains(name))
        {
            return ColumnAffinity.Real;
        }

        if (BlobNames.Contains(name))
        {
            return ColumnAffinity.Blob;
        }

        return ColumnAffinity.Text;
    }

    /// <summary>The maximum length of a sized text type, such as nvarchar(50). Null when unbounded (max, text, clob).</summary>
    public static int? MaxLengthOf(string typeText)
    {
        if (!SizedTextNames.Contains(BaseName(typeText)))
        {
            return null;
        }

        var args = Arguments(typeText);
        return args.Count > 0 && args[0] > 0 ? args[0] : null;
    }

    /// <summary>The integer size arguments of a type, such as 18 and 2 for decimal(18, 2). Non-numeric arguments, such as max, are skipped.</summary>
    public static List<int> Arguments(string typeText)
    {
        var result = new List<int>();
        var open = typeText.IndexOf('(', StringComparison.Ordinal);
        var close = typeText.IndexOf(')', StringComparison.Ordinal);
        if (open < 0 || close < open)
        {
            return result;
        }

        foreach (var part in typeText[(open + 1)..close].Split(','))
        {
            if (int.TryParse(part.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                result.Add(value);
            }
        }

        return result;
    }
}
