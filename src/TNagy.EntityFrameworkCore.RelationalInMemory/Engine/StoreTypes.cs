using System.Globalization;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// Reads the store type names of every emulated dialect: which storage class a name stores, how long a text
/// column may be, and whether the engine knows the name at all. Names are the ones the dialects write, and the
/// names their documentation lists (SQL Server, PostgreSQL, MySQL, MariaDB, Oracle, Db2, SQLite, Firebird, DuckDB, H2,
/// HSQLDB, Redshift and Snowflake).
/// </summary>
internal static class StoreTypes
{
    private static readonly HashSet<string> IntegerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "smallint", "int", "integer", "bigint", "tinyint", "mediumint", "int1", "int2", "int3", "int4", "int8",
        "integer1", "integer2", "integer4", "integer8",
        "bit", "boolean", "bool", "serial", "bigserial", "smallserial", "year", "byteint",
    };

    private static readonly HashSet<string> RealNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "real", "float", "float4", "float8", "double", "binary_float", "binary_double", "decfloat", "smallfloat",
    };

    private static readonly HashSet<string> BlobNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "binary", "varbinary", "bytea", "blob", "longblob", "mediumblob", "tinyblob", "raw", "image", "rowversion", "varbyte",
        "bytes", "byte",
    };

    private static readonly HashSet<string> SizedTextNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "char", "character", "varchar", "nchar", "nvarchar", "varchar2", "nvarchar2",
    };

    /// <summary>Names stored as text: character, exact decimal, date and time, structured text, spatial and network types.</summary>
    private static readonly HashSet<string> TextNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Character and large text.
        "text", "ntext", "tinytext", "mediumtext", "longtext", "clob", "nclob", "long", "longvarchar", "lvarchar",
        "graphic", "vargraphic", "dbclob", "string", "name", "sysname",
        // Exact decimals and money: stored as exact text.
        "decimal", "dec", "numeric", "fixed", "number", "money", "smallmoney",
        // Date and time.
        "date", "time", "timetz", "timestamp", "timestamptz", "timestamp_ntz", "timestamp_tz", "datetime", "datetime2",
        "smalldatetime", "datetimeoffset", "interval", "secondDate",
        // Identifiers, structured and document types.
        "uuid", "uniqueidentifier", "xml", "xmltype", "json", "jsonb", "enum", "set", "sql_variant", "inet4", "inet6",
        "inet", "cidr", "macaddr", "macaddr8", "rowid", "urowid", "bfile",
        // Spatial and text-search types.
        "hierarchyid", "geography", "geometry", "tsvector", "tsquery", "point", "line", "lseg", "box", "path", "polygon",
        "circle", "int4range", "int8range", "numrange", "tsrange", "tstzrange", "daterange", "varbit",
        // Embedding vectors, such as VECTOR(1536). The dimension is checked when a row is written.
        "vector",
    };

    /// <summary>
    /// True for an exact decimal type (decimal, numeric, dec, and NUMBER with a scale). Such a column stores its value as
    /// text, but compares as a number, as the dialect's own type does. SQLite's NUMERIC affinity already does this.
    /// </summary>
    public static bool IsExactDecimal(string typeText)
    {
        if (typeText.Length == 0 || DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
        {
            return false;
        }

        var name = BaseName(typeText);
        if (name.Equals("decimal", StringComparison.OrdinalIgnoreCase)
            || name.Equals("numeric", StringComparison.OrdinalIgnoreCase)
            || name.Equals("dec", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var args = Arguments(typeText);
        return name.Equals("number", StringComparison.OrdinalIgnoreCase) && args.Count > 1 && args[1] > 0;
    }

    /// <summary>
    /// The smallest and largest value of a sized integer type, or null when the type has no limit here. SQLite integers are
    /// always 64-bit, and Oracle's INTEGER is a NUMBER.
    /// </summary>
    public static (long Low, long High)? IntegerRange(string typeText)
    {
        var dialect = DialectScope.Current;
        if (dialect is RelationalInMemoryCompatibility.Sqlite or RelationalInMemoryCompatibility.Oracle || typeText.Length == 0 || typeText.EndsWith(']'))
        {
            return null;
        }

        var unsigned = typeText.Contains("unsigned", StringComparison.OrdinalIgnoreCase);
        return BaseName(typeText).ToLowerInvariant() switch
        {
            "tinyint" when unsigned || Dialect.IsSqlServerFamily(dialect) => (0, 255),
            "tinyint" or "int1" => (sbyte.MinValue, sbyte.MaxValue),
            "smallint" or "int2" or "smallserial" when unsigned => (0, ushort.MaxValue),
            "smallint" or "int2" or "smallserial" => (short.MinValue, short.MaxValue),
            "mediumint" or "int3" => unsigned ? (0, 16777215) : (-8388608, 8388607),
            "int" or "integer" or "int4" or "serial" when unsigned => (0, uint.MaxValue),
            "int" or "integer" or "int4" or "serial" => (int.MinValue, int.MaxValue),
            _ => null,
        };
    }

    /// <summary>The length a CHAR(n) value is padded to with spaces, or null for a type that is not padded.</summary>
    public static int? PaddedLength(string typeText)
    {
        var dialect = DialectScope.Current;
        if (dialect is RelationalInMemoryCompatibility.Sqlite or RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb
            or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris || typeText.Length == 0
            || typeText.Contains("varying", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = BaseName(typeText);
        if (!name.Equals("char", StringComparison.OrdinalIgnoreCase) && !name.Equals("nchar", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("character", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var args = Arguments(typeText);
        return args.Count > 0 && args[0] > 0 ? args[0] : null;
    }

    /// <summary>The base name of a type: the first word, with any size arguments removed.</summary>
    public static string BaseName(string typeText)
    {
        var end = typeText.IndexOf('(', StringComparison.Ordinal);
        var head = end < 0 ? typeText : typeText[..end];
        var words = head.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length == 0 ? string.Empty : words[0];
    }

    /// <summary>
    /// The storage class of a type name. Exact decimals, money and NUMBER with a scale are text, so they keep every digit.
    /// Multi-word names are read by their full form first: <c>bit varying</c> is text, <c>long raw</c> is binary.
    /// </summary>
    public static ColumnAffinity AffinityOf(string typeText)
    {
        // SQLite decides the affinity from the words of the type name, and accepts any name.
        if (DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
        {
            return SqliteAffinityOf(typeText);
        }

        if (typeText.Length == 0)
        {
            return ColumnAffinity.Text;
        }

        // An array is stored as its text literal, such as {1,2}.
        if (typeText.EndsWith("[]", StringComparison.Ordinal))
        {
            return ColumnAffinity.Text;
        }

        var words = Words(typeText);
        if (words.StartsWith("bit varying") || words == "varbit")
        {
            return ColumnAffinity.Text;
        }

        if (words.StartsWith("long raw") || words.StartsWith("character for bit data"))
        {
            return ColumnAffinity.Blob;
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

    /// <summary>
    /// SQLite's rules for the affinity of a declared type, in their order: a name with INT is INTEGER; with CHAR, CLOB or
    /// TEXT it is TEXT; with BLOB, or no type, it has no affinity; with REAL, FLOA or DOUB it is REAL; any other name is NUMERIC.
    /// </summary>
    public static ColumnAffinity SqliteAffinityOf(string typeText)
    {
        var upper = typeText.ToUpperInvariant();
        if (upper.Length == 0 || upper.Contains("BLOB", StringComparison.Ordinal))
        {
            return ColumnAffinity.None;
        }

        if (upper.Contains("INT", StringComparison.Ordinal))
        {
            return ColumnAffinity.Integer;
        }

        if (upper.Contains("CHAR", StringComparison.Ordinal) || upper.Contains("CLOB", StringComparison.Ordinal) || upper.Contains("TEXT", StringComparison.Ordinal))
        {
            return ColumnAffinity.Text;
        }

        if (upper.Contains("REAL", StringComparison.Ordinal) || upper.Contains("FLOA", StringComparison.Ordinal) || upper.Contains("DOUB", StringComparison.Ordinal))
        {
            return ColumnAffinity.Real;
        }

        return ColumnAffinity.Numeric;
    }

    /// <summary>
    /// True when the engine knows the type name of a dialect. An unknown name is rejected when a table is created,
    /// rather than being stored as text without notice.
    /// </summary>
    public static bool IsKnown(string typeText)
    {
        // SQLite accepts any type name; the affinity is taken from its words.
        if (typeText.Length == 0 || DialectScope.Current == RelationalInMemoryCompatibility.Sqlite)
        {
            return true;
        }

        if (typeText.EndsWith("[]", StringComparison.Ordinal))
        {
            return IsKnown(typeText[..^2]);
        }

        var words = Words(typeText);
        if (words.StartsWith("bit varying") || words == "varbit" || words.StartsWith("long raw")
            || words.StartsWith("character for bit data") || words.StartsWith("timestamp with")
            || words.StartsWith("double precision") || words.StartsWith("interval"))
        {
            return true;
        }

        var name = BaseName(typeText);
        return IntegerNames.Contains(name) || RealNames.Contains(name) || BlobNames.Contains(name)
            || SizedTextNames.Contains(name) || TextNames.Contains(name);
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

    /// <summary>The bit width of a 32-bit integer type (int, integer, smallint, serial and their short names), or null for any other type.</summary>
    public static int? IntegerBitsOf(string typeText)
    {
        if (typeText.Length == 0)
        {
            return null;
        }

        return BaseName(typeText).ToUpperInvariant() switch
        {
            "INT" or "INTEGER" or "INT4" or "SMALLINT" or "INT2" or "SERIAL" or "SMALLSERIAL" or "MEDIUMINT" or "TINYINT" => 32,
            _ => null,
        };
    }

    /// <summary>
    /// The precision and scale of an exact decimal type that declares them: decimal(18, 2), numeric(10) (scale 0), or
    /// NUMBER(10, 2) in Oracle. Null for any other type, and for a decimal declared without arguments.
    /// </summary>
    public static (int Precision, int Scale)? DecimalOf(string typeText)
    {
        var name = BaseName(typeText);
        var args = Arguments(typeText);
        if (args.Count == 0 || args[0] <= 0)
        {
            return null;
        }

        if (name.Equals("decimal", StringComparison.OrdinalIgnoreCase) || name.Equals("numeric", StringComparison.OrdinalIgnoreCase)
            || name.Equals("dec", StringComparison.OrdinalIgnoreCase))
        {
            return (args[0], args.Count > 1 ? args[1] : 0);
        }

        return name.Equals("number", StringComparison.OrdinalIgnoreCase) && args.Count > 1 ? (args[0], args[1]) : null;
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

    /// <summary>The type text in lower case with the size arguments removed and single spaces between words.</summary>
    private static string Words(string typeText)
    {
        var withoutArguments = System.Text.RegularExpressions.Regex.Replace(typeText, @"\([^)]*\)", " ");
        return string.Join(' ', withoutArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToLowerInvariant();
    }
}
