using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// Scalar functions of the emulated dialects that are not core operators: math, string, date and time, regular
/// expressions and the SQL/JSON functions. Each name is read the way every dialect that has it reads it. A name the
/// dialects share (such as <c>CEILING</c>) takes its common meaning; where two dialects differ, the dialect
/// decides (for example, <c>GREATEST</c> ignores NULL in PostgreSQL and returns NULL in the others).
/// </summary>
internal static partial class ScalarFunctions
{
    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss.fffffff";
    private const string DateFormat = "yyyy-MM-dd";
    private const string TimeFormat = "HH:mm:ss.fffffff";

    /// <summary>Compiled patterns. Patterns come from SQL text, so the cache is bounded: it is emptied when it grows past the limit.</summary>
    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> RegexCache = new();
    private const int MaxCachedRegexes = 256;

    /// <summary>
    /// Evaluates a scalar function. Returns false when the name is not one of them, so the caller can report it as
    /// unknown. The arguments are already evaluated; the date-part keyword of DATEADD and similar is passed as text.
    /// </summary>
    /// <summary>
    /// Functions that exist only in some of the emulated databases. In any other dialect the name is unknown, as it is in
    /// the real database (LEN is SQL Server's LENGTH, and PostgreSQL has no CHARINDEX or INSTR, for example).
    /// </summary>
    private static readonly Dictionary<string, Func<RelationalInMemoryCompatibility, bool>> DialectOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LEN"] = c => Dialect.IsSqlServerFamily(c) || c is RelationalInMemoryCompatibility.Sybase or RelationalInMemoryCompatibility.Snowflake,
        ["LENGTH"] = c => !Dialect.IsSqlServerFamily(c),
        ["CHARINDEX"] = c => Dialect.IsSqlServerFamily(c) || c is RelationalInMemoryCompatibility.Sybase or RelationalInMemoryCompatibility.Snowflake,
        ["ISNULL"] = c => Dialect.IsSqlServerFamily(c) || c is RelationalInMemoryCompatibility.Sybase,
        ["IIF"] = c => Dialect.IsSqlServerFamily(c) || c is RelationalInMemoryCompatibility.Sqlite,
        ["STRPOS"] = c => c is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb
            or RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.DuckDb,
        ["SPLIT_PART"] = c => c is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb
            or RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.DuckDb or RelationalInMemoryCompatibility.Snowflake
            or RelationalInMemoryCompatibility.Databricks,
        ["INSTR"] = c => Dialect.IsMySqlFamily(c) || c is RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.Sqlite
            or RelationalInMemoryCompatibility.Db2 or RelationalInMemoryCompatibility.H2,
        ["LOCATE"] = c => Dialect.IsMySqlFamily(c) || c is RelationalInMemoryCompatibility.H2 or RelationalInMemoryCompatibility.Db2,
        ["NVL"] = c => c is RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.Db2 or RelationalInMemoryCompatibility.H2
            or RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.Snowflake or RelationalInMemoryCompatibility.Databricks,
        ["CHR"] = c => c is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.Db2
            or RelationalInMemoryCompatibility.H2 or RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.CockroachDb,
    };

    /// <summary>False for a function that the given dialect does not have under that name.</summary>
    public static bool IsAvailable(string name, RelationalInMemoryCompatibility dialect) =>
        !DialectOnly.TryGetValue(name, out var available) || available(dialect);

    public static bool TryInvoke(string name, object?[] args, RelationalInMemoryCompatibility dialect, out object? result)
    {
        result = null;
        if (!IsAvailable(name, dialect))
        {
            return false;
        }

        switch (name.ToUpperInvariant())
        {
            // ---- math ----
            case "CEIL":
            case "CEILING":
                Arity(name, args, 1, 1);
                result = Rounded(args[0], Math.Ceiling);
                return true;

            case "FLOOR":
                Arity(name, args, 1, 1);
                result = Rounded(args[0], Math.Floor);
                return true;

            case "POWER":
            case "POW":
                Arity(name, args, 2, 2);
                result = args[0] is null || args[1] is null ? null : Math.Pow(D(args[0]!), D(args[1]!));
                return true;

            case "SQRT":
                Arity(name, args, 1, 1);
                if (args[0] is null)
                {
                    return true;
                }

                if (D(args[0]!) < 0)
                {
                    if (Dialect.DomainErrorIsNull(dialect))
                    {
                        return true;
                    }

                    throw Invalid("cannot take square root of a negative number");
                }

                result = Math.Sqrt(D(args[0]!));
                return true;

            case "EXP":
                Arity(name, args, 1, 1);
                result = args[0] is null ? null : Math.Exp(D(args[0]!));
                return true;

            case "LN":
                Arity(name, args, 1, 1);
                if (args[0] is null)
                {
                    return true;
                }

                if (D(args[0]!) <= 0)
                {
                    if (Dialect.DomainErrorIsNull(dialect))
                    {
                        return true;
                    }

                    throw Invalid("cannot take logarithm of a non-positive number");
                }

                result = Math.Log(D(args[0]!));
                return true;

            case "PI":
                Arity(name, args, 0, 0);
                result = Math.PI;
                return true;

            case "SIGN":
                Arity(name, args, 1, 1);
                result = args[0] switch
                {
                    null => null,
                    _ when Evaluator.ToNumber(args[0]!) is long l => (object)(long)Math.Sign(l),
                    _ => (object)(double)Math.Sign(D(args[0]!)),
                };
                return true;

            case "MOD":
                Arity(name, args, 2, 2);
                result = Modulo(args[0], args[1], dialect);
                return true;

            case "GREATEST":
            case "LEAST":
                // SQLite has no GREATEST or LEAST (its MAX and MIN take several arguments): the name is unknown there.
                if (dialect == RelationalInMemoryCompatibility.Sqlite)
                {
                    return false;
                }

                Arity(name, args, 1, int.MaxValue);
                result = Extreme(name.ToUpperInvariant() == "GREATEST", args, dialect);
                return true;

            // ---- string ----
            case "CONCAT":
                // MySQL and Db2 return NULL when any argument is NULL; the other dialects skip NULL arguments.
                if (Dialect.ConcatReturnsNullOnNull(dialect) && args.Any(a => a is null))
                {
                    return true;
                }

                result = string.Concat(args.Where(a => a is not null).Select(S));
                return true;

            case "DECODE":
                // Oracle's DECODE(expr, search, result, ..., [default]): the first search that equals expr gives its result. NULL matches NULL.
                Arity(name, args, 3, int.MaxValue);
                for (var i = 1; i + 1 < args.Length; i += 2)
                {
                    var (search, value) = (args[0], args[i]);
                    if (search is null ? value is null : value is not null && SqlValue.Compare(search, value) == 0)
                    {
                        result = args[i + 1];
                        return true;
                    }
                }

                // With an odd number of arguments after expr, the last one is the default.
                result = args.Length % 2 == 0 ? args[^1] : null;
                return true;

            case "CONCAT_WS":
                Arity(name, args, 1, int.MaxValue);
                result = args[0] is null ? null : string.Join(S(args[0]!), args.Skip(1).Where(a => a is not null).Select(S));
                return true;

            case "LPAD":
            case "RPAD":
                Arity(name, args, 2, 3);
                result = args.Any(a => a is null) ? null : Pad(S(args[0]!), L(args[1]!), args.Length > 2 ? S(args[2]!) : " ", name.ToUpperInvariant() == "LPAD");
                return true;

            case "LEFT":
            case "RIGHT":
                Arity(name, args, 2, 2);
                if (args.Any(a => a is null))
                {
                    return true;
                }

                // A negative length: the MySQL family returns an empty string, SQL Server raises an error, and
                // PostgreSQL returns all but the last (or first) |n| characters.
                if (L(args[1]!) < 0 && Dialect.IsSqlServerFamily(dialect))
                {
                    throw Invalid($"Invalid length parameter passed to the {name.ToUpperInvariant()} function.");
                }

                if (L(args[1]!) < 0 && Dialect.IsMySqlFamily(dialect))
                {
                    result = string.Empty;
                    return true;
                }

                result = name.ToUpperInvariant() == "LEFT" ? Left(S(args[0]!), L(args[1]!)) : Right(S(args[0]!), L(args[1]!));
                return true;

            case "REVERSE":
                Arity(name, args, 1, 1);
                if (args[0] is not null)
                {
                    var chars = S(args[0]!).ToCharArray();
                    Array.Reverse(chars);
                    result = new string(chars);
                }

                return true;

            case "REPEAT":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : string.Concat(Enumerable.Repeat(S(args[0]!), (int)Math.Max(0, L(args[1]!))));
                return true;

            case "SPACE":
                Arity(name, args, 1, 1);
                result = args[0] is null ? null : new string(' ', (int)Math.Max(0, L(args[0]!)));
                return true;

            // CHARINDEX(substring, string [, start]) and LOCATE(substring, string [, start]) take the same arguments.
            case "CHARINDEX":
            case "LOCATE":
                Arity(name, args, 2, 3);
                result = args.Any(a => a is null) ? null : IndexOf(S(args[1]!), S(args[0]!), args.Length > 2 ? L(args[2]!) : 1);
                return true;

            case "STRPOS":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : IndexOf(S(args[0]!), S(args[1]!), 1);
                return true;

            case "SPLIT_PART":
                Arity(name, args, 3, 3);
                result = args.Any(a => a is null) ? null : SplitPart(S(args[0]!), S(args[1]!), L(args[2]!));
                return true;

            case "CHAR_LENGTH":
            case "CHARACTER_LENGTH":
                Arity(name, args, 1, 1);
                result = args[0] is null ? null : CharacterCount(S(args[0]!));
                return true;

            // SQL Server's LEN ignores trailing spaces.
            case "LEN":
                Arity(name, args, 1, 1);
                result = args[0] is null ? null : (long)S(args[0]!).TrimEnd(' ').Length;
                return true;

            case "ISNULL" when args.Length == 2:
            case "NVL":
                Arity(name, args, 2, 2);
                result = args[0] ?? args[1];
                return true;

            case "NVL2":
                Arity(name, args, 3, 3);
                result = args[0] is not null ? args[1] : args[2];
                return true;

            // ---- date and time ----
            case "CURRENT_TIMESTAMP":
            case "NOW":
            case "GETDATE":
            case "GETUTCDATE":
            case "SYSDATETIME":
            case "SYSUTCDATETIME":
            case "LOCALTIMESTAMP":
            case "UTC_TIMESTAMP":
                Arity(name, args, 0, 1);
                result = DialectScope.Clock.GetUtcNow().UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);
                return true;

            case "CURRENT_DATE":
            case "CURDATE":
                Arity(name, args, 0, 0);
                result = DialectScope.Clock.GetUtcNow().UtcDateTime.ToString(DateFormat, CultureInfo.InvariantCulture);
                return true;

            case "CURRENT_TIME":
            case "CURTIME":
            case "LOCALTIME":
                Arity(name, args, 0, 1);
                result = DialectScope.Clock.GetUtcNow().UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
                return true;

            case "DATEFROMPARTS":
                Arity(name, args, 3, 3);
                result = args.Any(a => a is null)
                    ? null
                    : new DateTime((int)L(args[0]!), (int)L(args[1]!), (int)L(args[2]!)).ToString(DateFormat, CultureInfo.InvariantCulture);
                return true;

            case "EOMONTH":
                Arity(name, args, 1, 2);
                if (args[0] is not null)
                {
                    var month = ParseTimestamp(args[0]!, out _).AddMonths(args.Length > 1 && args[1] is not null ? (int)L(args[1]!) : 0);
                    result = new DateTime(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month))
                        .ToString(DateFormat, CultureInfo.InvariantCulture);
                }

                return true;

            case "DATEADD":
                Arity(name, args, 3, 3);
                result = DateAdd(args);
                return true;

            case "DATEDIFF" when args.Length == 2 && HasMySqlDateFunctions(dialect):
                result = DaysBetween(args[1], args[0]);
                return true;

            case "TIMESTAMPDIFF" when HasMySqlDateFunctions(dialect) || dialect == RelationalInMemoryCompatibility.Snowflake:
                Arity(name, args, 3, 3);
                result = TimestampDiff(args);
                return true;

            case "TIMESTAMPADD" when HasMySqlDateFunctions(dialect) || dialect == RelationalInMemoryCompatibility.Snowflake:
                Arity(name, args, 3, 3);
                result = DateAdd(args);
                return true;

            case "DATEDIFF":
            case "DATEDIFF_BIG":
                Arity(name, args, 3, 3);
                result = DateDiff(args);
                return true;

            case "DATEPART":
            case "DATE_PART":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : DatePartOf(DatePart(args[0]!), ParseTimestamp(args[1]!, out _));
                return true;

            case "EXTRACT":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : DatePartOf(DatePart(args[0]!), ParseTimestamp(args[1]!, out _));
                return true;

            case "DATE_TRUNC":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : Truncate(DatePart(args[0]!), ParseTimestamp(args[1]!, out _));
                return true;

            // ---- regular expressions ----
            case "REGEXP_LIKE":
                Arity(name, args, 2, 3);
                result = args[0] is null || args[1] is null
                    ? null
                    : Bool(Regexp(S(args[1]!), args.Length > 2 ? S(args[2]!) : null, dialect).IsMatch(S(args[0]!)));
                return true;

            case "REGEXP_REPLACE":
                Arity(name, args, 3, 6);
                result = args[0] is null || args[1] is null || args[2] is null ? null : RegexpReplace(args, dialect);
                return true;

            case "REGEXP_SUBSTR":
                Arity(name, args, 2, 6);
                result = args[0] is null || args[1] is null ? null : RegexpSubstring(args, dialect);
                return true;

            case "REGEXP_INSTR":
                Arity(name, args, 2, 7);
                result = args[0] is null || args[1] is null ? null : RegexpInstr(args, dialect);
                return true;

            case "REGEXP_COUNT":
                Arity(name, args, 2, 4);
                result = args[0] is null || args[1] is null ? null : RegexpCount(args, dialect);
                return true;

            // ---- SQL/JSON ----
            case "JSON_VALUE":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : JsonScalar(JsonRoot(args[0]!), JsonPath(S(args[1]!)));
                return true;

            case "JSON_QUERY":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : JsonDocument(JsonRoot(args[0]!), JsonPath(S(args[1]!)));
                return true;

            case "JSON_EXISTS":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : Bool(JsonNavigate(JsonRoot(args[0]!), JsonPath(S(args[1]!))) is not null);
                return true;

            case "JSON_OBJECT":
            case "JSON_BUILD_OBJECT":
            case "JSONB_BUILD_OBJECT":
                if (args.Length % 2 != 0)
                {
                    throw Invalid("JSON_OBJECT needs key and value pairs");
                }

                var obj = new JsonObject();
                for (var i = 0; i < args.Length; i += 2)
                {
                    if (args[i] is null)
                    {
                        throw Invalid("JSON object key cannot be null");
                    }

                    obj[S(args[i]!)] = ToJsonNode(args[i + 1]);
                }

                result = obj.ToJsonString();
                return true;

            case "JSON_ARRAY":
            case "JSON_BUILD_ARRAY":
            case "JSONB_BUILD_ARRAY":
                var array = new JsonArray();
                foreach (var arg in args)
                {
                    array.Add(ToJsonNode(arg));
                }

                result = array.ToJsonString();
                return true;

            // ---- fuzzy string matching (SQL Server): ordinal, case-sensitive comparison ----
            case "EDIT_DISTANCE":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : (long)Levenshtein(S(args[0]), S(args[1]));
                return true;

            case "EDIT_DISTANCE_SIMILARITY":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : EditSimilarity(S(args[0]), S(args[1]));
                return true;

            case "JARO_WINKLER_DISTANCE":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null) ? null : JaroWinkler(S(args[0]), S(args[1]));
                return true;

            // ---- identifiers ----
            case "NEWID":
            case "GEN_RANDOM_UUID":
            case "UUID":
                Arity(name, args, 0, 0);
                result = Guid.NewGuid().ToString();
                return true;

            case "UUIDV7":
                Arity(name, args, 0, 0);
                result = UuidV7();
                return true;

            // ---- vectors: a vector is stored as its text, such as [1,2,3] ----
            case "VECTOR_DISTANCE":
                Arity(name, args, 3, 3);
                result = args.Any(a => a is null) ? null : VectorDistance(S(args[0]), ParseVector(args[1]), ParseVector(args[2]));
                return true;

            case "VEC_DISTANCE_COSINE":
            case "VEC_DISTANCE_EUCLIDEAN":
            case "VEC_DISTANCE_DOT":
                Arity(name, args, 2, 2);
                result = args.Any(a => a is null)
                    ? null
                    : VectorDistance(name["VEC_DISTANCE_".Length..], ParseVector(args[0]), ParseVector(args[1]));
                return true;

            case "VECTOR_NORM":
                Arity(name, args, 1, 1);
                result = args[0] is null ? null : Math.Sqrt(ParseVector(args[0]).Sum(x => x * x));
                return true;

            default:
                return FormatFunctions.TryInvoke(name, args, dialect, out result) || JsonFunctions.TryInvoke(name, args, out result) || XmlFunctions.TryInvoke(name, args, out result);
        }
    }

    // ---- fuzzy matching ----

    /// <summary>The number of single-character insertions, deletions and substitutions that turn one string into the other.</summary>
    /// <summary>
    /// The number of characters in a text: Unicode code points, so a supplementary character such as an emoji counts once.
    /// Counting UTF-16 code units would count it twice.
    /// </summary>
    internal static long CharacterCount(string text) => text.EnumerateRunes().LongCount();

    private static int Levenshtein(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var current = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    /// <summary>100 * (1 - distance / longer length), truncated to a whole number. Two empty strings are identical.</summary>
    private static long EditSimilarity(string a, string b)
    {
        var longer = Math.Max(a.Length, b.Length);
        return longer == 0 ? 100 : (long)Math.Floor(100.0 * (1.0 - Levenshtein(a, b) / (double)longer));
    }

    /// <summary>
    /// The Jaro-Winkler similarity from 0 (no agreement) to 1 (identical), with the standard prefix scale of 0.1 over
    /// at most four leading characters.
    /// </summary>
    private static double JaroWinkler(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0)
        {
            return 1;
        }

        if (a.Length == 0 || b.Length == 0)
        {
            return 0;
        }

        var window = Math.Max(0, Math.Max(a.Length, b.Length) / 2 - 1);
        var matchedA = new bool[a.Length];
        var matchedB = new bool[b.Length];
        var matches = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var from = Math.Max(0, i - window);
            var to = Math.Min(i + window + 1, b.Length);
            for (var j = from; j < to; j++)
            {
                if (!matchedB[j] && a[i] == b[j])
                {
                    matchedA[i] = true;
                    matchedB[j] = true;
                    matches++;
                    break;
                }
            }
        }

        if (matches == 0)
        {
            return 0;
        }

        var outOfOrder = 0;
        var k = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if (!matchedA[i])
            {
                continue;
            }

            while (!matchedB[k])
            {
                k++;
            }

            if (a[i] != b[k])
            {
                outOfOrder++;
            }

            k++;
        }

        var transpositions = outOfOrder / 2.0;
        var jaro = (matches / (double)a.Length + matches / (double)b.Length + (matches - transpositions) / matches) / 3.0;
        var prefix = 0;
        while (prefix < 4 && prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
        {
            prefix++;
        }

        return jaro + prefix * 0.1 * (1 - jaro);
    }

    // ---- vectors and identifiers ----

    /// <summary>The distance between two vectors of the same dimension. The metric is cosine, euclidean or dot (case ignored).</summary>
    private static double VectorDistance(string metric, double[] a, double[] b)
    {
        if (a.Length != b.Length)
        {
            throw Invalid($"Vectors of {a.Length} and {b.Length} dimensions cannot be compared.");
        }

        switch (metric.ToUpperInvariant())
        {
            case "EUCLIDEAN":
                return Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());

            case "DOT":
                return -a.Zip(b, (x, y) => x * y).Sum();

            case "COSINE":
            {
                var dot = a.Zip(b, (x, y) => x * y).Sum();
                var norms = Math.Sqrt(a.Sum(x => x * x)) * Math.Sqrt(b.Sum(y => y * y));
                return norms == 0 ? 1 : 1 - dot / norms;
            }

            default:
                throw Invalid($"Unknown vector distance metric '{metric}'. Use cosine, euclidean or dot.");
        }
    }

    /// <summary>Reads a vector from its text form, [1,2,3] or 1,2,3.</summary>
    internal static double[] ParseVectorText(string text) => ParseVector(text);

    private static double[] ParseVector(object? value)
    {
        var text = S(value).Trim();
        if (text.StartsWith('[') && text.EndsWith(']'))
        {
            text = text[1..^1];
        }

        if (text.Trim().Length == 0)
        {
            return [];
        }

        return text.Split(',').Select(part =>
            double.TryParse(part.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                ? number
                : throw Invalid($"'{S(value)}' is not a vector.")).ToArray();
    }

    /// <summary>The canonical text of a vector, which is what a vector column stores.</summary>
    internal static string FormatVector(double[] values) =>
        "[" + string.Join(",", values.Select(v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture))) + "]";

    /// <summary>A time-ordered UUID (version 7, RFC 9562): 48 bits of Unix milliseconds, then random bits.</summary>
    private static string UuidV7()
    {
        var bytes = new byte[16];
        var millis = DialectScope.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++)
        {
            bytes[i] = (byte)(millis >> (40 - 8 * i));
        }

        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes.AsSpan(6));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    // ---- helpers ----

    internal static void Arity(string name, object?[] args, int min, int max)
    {
        if (args.Length < min || args.Length > max)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.SyntaxError,
                $"Function {name} takes {(min == max ? min.ToString(CultureInfo.InvariantCulture) : $"{min} to {(max == int.MaxValue ? "any number of" : max.ToString(CultureInfo.InvariantCulture))}")} arguments, but {args.Length} were given.");
        }
    }

    internal static RelationalInMemoryException Invalid(string message) =>
        new(RelationalInMemoryErrorCode.InvalidValue, message);

    private static double D(object value) => SqlValue.ToDouble(Evaluator.ToNumber(value));

    private static long L(object value) => Evaluator.ToNumber(value) is long l ? l : (long)D(value);

    /// <summary>The text of a stored value. Doubles use the shortest round-trip form, as the rest of the engine does.</summary>
    internal static string S(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    internal static long Bool(bool value) => value ? 1L : 0L;

    private static object? Rounded(object? value, Func<double, double> round)
    {
        if (value is null)
        {
            return null;
        }

        // An integer stays an integer; a fraction is rounded as a double.
        return Evaluator.ToNumber(value) is long l ? (object)l : round(D(value));
    }

    private static object? Modulo(object? a, object? b, RelationalInMemoryCompatibility dialect)
    {
        if (a is null || b is null)
        {
            return null;
        }

        var x = Evaluator.ToNumber(a);
        var y = Evaluator.ToNumber(b);
        if (D(y) == 0)
        {
            // Oracle's MOD(n, 0) is n. The other dialects return NULL (the MySQL family, SQLite) or raise an error.
            if (dialect == RelationalInMemoryCompatibility.Oracle)
            {
                return x;
            }

            if (Dialect.DivideByZeroIsNull(dialect))
            {
                return null;
            }

            var error = Invalid("division by zero");
            error.Condition = "division_by_zero";
            throw error;
        }

        return x is long lx && y is long ly ? (object)(lx % ly) : D(x) % D(y);
    }

    private static object? Extreme(bool greatest, object?[] args, RelationalInMemoryCompatibility dialect)
    {
        // PostgreSQL skips NULL arguments; the other dialects return NULL when any argument is NULL.
        var skipNulls = dialect is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.Databricks;
        if (!skipNulls && args.Any(a => a is null))
        {
            return null;
        }

        var present = args.Where(a => a is not null).Select(a => a!).ToList();
        if (present.Count == 0)
        {
            return null;
        }

        return present.Aggregate((best, next) =>
        {
            var order = SqlValue.Compare(next, best);
            return greatest ? (order > 0 ? next : best) : (order < 0 ? next : best);
        });
    }

    private static string Pad(string text, long length, string fill, bool left)
    {
        if (length <= 0)
        {
            return string.Empty;
        }

        if (text.Length >= length)
        {
            return text[..(int)length];
        }

        if (fill.Length == 0)
        {
            return text;
        }

        var missing = (int)length - text.Length;
        var padding = new StringBuilder();
        while (padding.Length < missing)
        {
            padding.Append(fill);
        }

        var pad = padding.ToString(0, missing);
        return left ? pad + text : text + pad;
    }

    private static string Left(string text, long count) =>
        count >= 0 ? text[..(int)Math.Min(count, text.Length)] : text[..(int)Math.Max(0, text.Length + count)];

    private static string Right(string text, long count) =>
        count >= 0 ? text[(int)(text.Length - Math.Min(count, text.Length))..] : text[(int)Math.Min(-count, text.Length)..];

    /// <summary>One-based position of <paramref name="needle"/> in <paramref name="haystack"/>, searching from <paramref name="start"/>; 0 when absent.</summary>
    private static long IndexOf(string haystack, string needle, long start)
    {
        var from = (int)Math.Max(0, start - 1);
        if (from > haystack.Length)
        {
            return 0;
        }

        var index = haystack.IndexOf(needle, from, StringComparison.Ordinal);
        return index < 0 ? 0 : index + 1;
    }

    private static string SplitPart(string text, string delimiter, long field)
    {
        if (field == 0)
        {
            throw Invalid("field position must not be zero");
        }

        if (delimiter.Length == 0)
        {
            return field == 1 || field == -1 ? text : string.Empty;
        }

        var parts = text.Split(delimiter);
        var index = field > 0 ? field - 1 : parts.Length + field;
        return index >= 0 && index < parts.Length ? parts[index] : string.Empty;
    }

    // ---- dates ----

    /// <summary>Parses a stored timestamp, date or ISO 8601 value. Values with an offset are converted to UTC.</summary>
    internal static DateTime ParseTimestamp(object value, out bool dateOnly)
    {
        var text = S(value).Trim();
        dateOnly = text.Length == 10;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var result))
        {
            return result;
        }

        throw Invalid($"Invalid input syntax for type timestamp: {text}");
    }

    /// <summary>The canonical name of a date part. SQL Server, PostgreSQL and MySQL abbreviations are all accepted.</summary>
    internal static string DatePart(object value)
    {
        var name = S(value).Trim().ToLowerInvariant();
        return name switch
        {
            "year" or "yy" or "yyyy" or "years" => "year",
            "quarter" or "qq" or "q" or "quarters" => "quarter",
            "month" or "mm" or "m" or "months" => "month",
            "dayofyear" or "dy" or "y" or "doy" => "dayofyear",
            "day" or "dd" or "d" or "days" => "day",
            "week" or "wk" or "ww" or "weeks" => "week",
            "weekday" or "dw" => "weekday",
            "dow" => "dow",
            "isodow" => "isodow",
            "hour" or "hh" or "hours" => "hour",
            "minute" or "mi" or "n" or "minutes" => "minute",
            "second" or "ss" or "s" or "seconds" => "second",
            "millisecond" or "ms" or "milliseconds" => "millisecond",
            "microsecond" or "mcs" or "us" or "microseconds" => "microsecond",
            "epoch" => "epoch",
            _ => throw Invalid($"Unknown date part '{name}'."),
        };
    }

    private static bool IsDatePart(string part) => part is "year" or "quarter" or "month" or "dayofyear" or "day" or "week" or "weekday" or "dow" or "isodow";

    private static object FormatResult(DateTime value, bool dateOnly) =>
        value.ToString(dateOnly ? DateFormat : TimestampFormat, CultureInfo.InvariantCulture);

    private static object? DateAdd(object?[] args)
    {
        if (args.Any(a => a is null))
        {
            return null;
        }

        var part = DatePart(args[0]!);
        var amount = L(args[1]!);
        var date = ParseTimestamp(args[2]!, out var dateOnly);
        var result = part switch
        {
            "year" => date.AddYears((int)amount),
            "quarter" => date.AddMonths((int)(3 * amount)),
            "month" => date.AddMonths((int)amount),
            "dayofyear" or "day" or "weekday" or "dow" or "isodow" => date.AddDays(amount),
            "week" => date.AddDays(7 * amount),
            "hour" => date.AddHours(amount),
            "minute" => date.AddMinutes(amount),
            "second" => date.AddSeconds(amount),
            "millisecond" => date.AddMilliseconds(amount),
            "microsecond" => date.AddTicks(10 * amount),
            _ => throw Invalid($"Date part '{part}' cannot be added."),
        };
        return FormatResult(result, dateOnly && IsDatePart(part));
    }

    /// <summary>
    /// DATEDIFF counts the boundaries of the part that lie between the two dates, as SQL Server does (with Sunday as the first
    /// day of the week). It is not the elapsed time: DATEDIFF(year, '2020-12-31', '2021-01-01') is 1.
    /// </summary>
    private static object? DateDiff(object?[] args)
    {
        if (args.Any(a => a is null))
        {
            return null;
        }

        var part = DatePart(args[0]!);
        var start = ParseTimestamp(args[1]!, out _);
        var end = ParseTimestamp(args[2]!, out _);
        long difference = part switch
        {
            "year" => end.Year - start.Year,
            "quarter" => (end.Year * 4 + (end.Month - 1) / 3) - (start.Year * 4 + (start.Month - 1) / 3),
            "month" => (end.Year * 12 + end.Month) - (start.Year * 12 + start.Month),
            "dayofyear" or "day" or "weekday" or "dow" or "isodow" => (end.Date - start.Date).Days,
            "week" => (SundayOf(end) - SundayOf(start)).Days / 7,
            "hour" => end.Ticks / TimeSpan.TicksPerHour - start.Ticks / TimeSpan.TicksPerHour,
            "minute" => end.Ticks / TimeSpan.TicksPerMinute - start.Ticks / TimeSpan.TicksPerMinute,
            "second" => end.Ticks / TimeSpan.TicksPerSecond - start.Ticks / TimeSpan.TicksPerSecond,
            "millisecond" => end.Ticks / TimeSpan.TicksPerMillisecond - start.Ticks / TimeSpan.TicksPerMillisecond,
            "microsecond" => end.Ticks / 10 - start.Ticks / 10,
            _ => throw Invalid($"Date part '{part}' cannot be counted."),
        };
        return difference;
    }

    private static DateTime SundayOf(DateTime value) => value.Date.AddDays(-(int)value.DayOfWeek);

    internal static object DatePartOf(string part, DateTime value) => part switch
    {
        "year" => (long)value.Year,
        "quarter" => (long)((value.Month - 1) / 3 + 1),
        "month" => (long)value.Month,
        "day" => (long)value.Day,
        "dayofyear" => (long)value.DayOfYear,
        "week" => (long)ISOWeek.GetWeekOfYear(value),
        // SQL Server's weekday is 1 for Sunday under the default DATEFIRST; PostgreSQL's dow is 0 for Sunday.
        "weekday" => (long)value.DayOfWeek + 1,
        "dow" => (long)value.DayOfWeek,
        "isodow" => value.DayOfWeek == DayOfWeek.Sunday ? 7L : (long)value.DayOfWeek,
        "hour" => (long)value.Hour,
        "minute" => (long)value.Minute,
        "second" => (long)value.Second,
        "millisecond" => (long)value.Millisecond,
        "microsecond" => (value.Ticks % TimeSpan.TicksPerSecond) / 10,
        "epoch" => (object)(value - DateTime.UnixEpoch).TotalSeconds,
        _ => throw Invalid($"Date part '{part}' cannot be read."),
    };

    private static string Truncate(string part, DateTime value)
    {
        var result = part switch
        {
            "microsecond" => new DateTime(value.Ticks - value.Ticks % 10),
            "millisecond" => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond),
            "second" => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond),
            "minute" => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMinute),
            "hour" => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerHour),
            "day" => value.Date,
            // PostgreSQL weeks start on Monday.
            "week" => value.Date.AddDays(-(((int)value.DayOfWeek + 6) % 7)),
            "month" => new DateTime(value.Year, value.Month, 1),
            "quarter" => new DateTime(value.Year, (value.Month - 1) / 3 * 3 + 1, 1),
            "year" => new DateTime(value.Year, 1, 1),
            _ => throw Invalid($"Date part '{part}' cannot be truncated."),
        };
        // A truncated value is a timestamp (PostgreSQL's date_trunc returns one), so it keeps the time.
        return result.ToString(TimestampFormat, CultureInfo.InvariantCulture);
    }

    // ---- regular expressions ----

    /// <summary>
    /// Compiles a pattern with the flags. The engine uses .NET's regular expression syntax, with POSIX bracket classes
    /// translated. Flags: i (ignore case), c (match case), m (multi-line), s or n (dot matches newline), x (ignore white space).
    /// Without a case flag, the dialect's text comparison decides.
    /// </summary>
    private static Regex Regexp(string pattern, string? flags, RelationalInMemoryCompatibility dialect)
    {
        var options = RegexOptions.CultureInvariant;
        var ignoreCase = Dialect.CaseInsensitiveText(dialect);
        foreach (var flag in flags ?? string.Empty)
        {
            switch (flag)
            {
                case 'i': ignoreCase = true; break;
                case 'c': ignoreCase = false; break;
                case 'm': options |= RegexOptions.Multiline; break;
                case 's':
                case 'n': options |= RegexOptions.Singleline; break;
                case 'x': options |= RegexOptions.IgnorePatternWhitespace; break;
                case 'g': break;
                default: throw Invalid($"Invalid regular expression option: {flag}");
            }
        }

        if (ignoreCase)
        {
            options |= RegexOptions.IgnoreCase;
        }

        var translated = pattern
            .Replace("[:alpha:]", "a-zA-Z", StringComparison.Ordinal)
            .Replace("[:digit:]", "0-9", StringComparison.Ordinal)
            .Replace("[:alnum:]", "a-zA-Z0-9", StringComparison.Ordinal)
            .Replace("[:upper:]", "A-Z", StringComparison.Ordinal)
            .Replace("[:lower:]", "a-z", StringComparison.Ordinal)
            .Replace("[:space:]", "\\s", StringComparison.Ordinal);

        if (RegexCache.Count >= MaxCachedRegexes && !RegexCache.ContainsKey((translated, options)))
        {
            RegexCache.Clear();
        }

        return RegexCache.GetOrAdd((translated, options), key =>
        {
            try
            {
                return new Regex(key.Pattern, key.Options);
            }
            catch (ArgumentException ex)
            {
                throw Invalid($"Invalid regular expression: {ex.Message}");
            }
        });
    }

    /// <summary>Converts a replacement written with \1 (PostgreSQL) or $1 (Oracle) into .NET's form.</summary>
    private static string ReplacementText(string replacement)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < replacement.Length; i++)
        {
            var c = replacement[i];
            if ((c == '\\' || c == '$') && i + 1 < replacement.Length && char.IsAsciiDigit(replacement[i + 1]))
            {
                sb.Append("${").Append(replacement[i + 1]).Append('}');
                i++;
            }
            else if (c == '$')
            {
                sb.Append("$$");
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string RegexpReplace(object?[] args, RelationalInMemoryCompatibility dialect)
    {
        var text = S(args[0]!);
        var pattern = S(args[1]!);
        var replacement = ReplacementText(S(args[2]!));

        // PostgreSQL's fourth argument is the flags, as text. Oracle's is the start position, as a number.
        string? flags = null;
        long start = 1;
        long occurrence = 0;
        if (args.Length > 3 && args[3] is string flagText)
        {
            flags = flagText;
        }
        else
        {
            if (args.Length > 3 && args[3] is not null)
            {
                start = L(args[3]!);
            }

            if (args.Length > 4 && args[4] is not null)
            {
                occurrence = L(args[4]!);
            }

            if (args.Length > 5)
            {
                flags = args[5] is null ? null : S(args[5]!);
            }
        }

        var regex = Regexp(pattern, flags, dialect);
        var from = (int)Math.Clamp(start - 1, 0, text.Length);
        if (dialect == RelationalInMemoryCompatibility.PostgreSql && occurrence == 0)
        {
            // PostgreSQL replaces the first match only, unless the flags contain g.
            var global = flags?.Contains('g') ?? false;
            return global ? regex.Replace(text, replacement, -1, from) : regex.Replace(text, replacement, 1, from);
        }

        if (occurrence == 0)
        {
            return regex.Replace(text, replacement, -1, from);
        }

        var match = Nth(regex, text, from, occurrence);
        if (match is null)
        {
            return text;
        }

        return text[..match.Index] + match.Result(replacement) + text[(match.Index + match.Length)..];
    }

    private static Match? Nth(Regex regex, string text, int from, long occurrence)
    {
        if (from > text.Length)
        {
            return null;
        }

        var match = regex.Match(text, from);
        for (var n = 1; match.Success; n++, match = match.NextMatch())
        {
            if (n == occurrence)
            {
                return match;
            }
        }

        return null;
    }

    private static object? RegexpSubstring(object?[] args, RelationalInMemoryCompatibility dialect)
    {
        var text = S(args[0]!);
        var regex = Regexp(S(args[1]!), args.Length > 4 && args[4] is not null ? S(args[4]!) : null, dialect);
        var start = args.Length > 2 && args[2] is not null ? L(args[2]!) : 1;
        var occurrence = args.Length > 3 && args[3] is not null ? L(args[3]!) : 1;
        var match = Nth(regex, text, (int)Math.Clamp(start - 1, 0, text.Length), occurrence);
        return match?.Value;
    }

    private static long RegexpInstr(object?[] args, RelationalInMemoryCompatibility dialect)
    {
        var text = S(args[0]!);
        var regex = Regexp(S(args[1]!), args.Length > 5 && args[5] is not null ? S(args[5]!) : null, dialect);
        var start = args.Length > 2 && args[2] is not null ? L(args[2]!) : 1;
        var occurrence = args.Length > 3 && args[3] is not null ? L(args[3]!) : 1;
        var returnEnd = args.Length > 4 && args[4] is not null && L(args[4]!) != 0;
        var match = Nth(regex, text, (int)Math.Clamp(start - 1, 0, text.Length), occurrence);
        if (match is null)
        {
            return 0;
        }

        return returnEnd ? match.Index + match.Length + 1 : match.Index + 1;
    }

    private static long RegexpCount(object?[] args, RelationalInMemoryCompatibility dialect)
    {
        var text = S(args[0]!);
        var regex = Regexp(S(args[1]!), args.Length > 3 && args[3] is not null ? S(args[3]!) : null, dialect);
        var start = args.Length > 2 && args[2] is not null ? L(args[2]!) : 1;
        var from = (int)Math.Clamp(start - 1, 0, text.Length);
        return regex.Matches(text, from).Count;
    }

    // ---- SQL/JSON ----

    /// <summary>
    /// A SQL/JSON path in lax mode: $ is the document, .name and ."quoted name" select a member, [n] selects an element, and a
    /// negative index counts from the end. Wildcards and filters are not supported.
    /// </summary>
    internal static List<object> JsonPath(string path)
    {
        var text = path.Trim();
        if (!text.StartsWith('$'))
        {
            throw Invalid($"Invalid JSON path: {path}");
        }

        var segments = new List<object>();
        var i = 1;
        while (i < text.Length)
        {
            if (text[i] == '.')
            {
                i++;
                if (i < text.Length && text[i] == '"')
                {
                    var close = text.IndexOf('"', i + 1);
                    if (close < 0)
                    {
                        throw Invalid($"Invalid JSON path: {path}");
                    }

                    segments.Add(text[(i + 1)..close]);
                    i = close + 1;
                }
                else
                {
                    var start = i;
                    while (i < text.Length && text[i] is not ('.' or '['))
                    {
                        i++;
                    }

                    if (i == start)
                    {
                        throw Invalid($"Invalid JSON path: {path}");
                    }

                    segments.Add(text[start..i]);
                }
            }
            else if (text[i] == '[')
            {
                var close = text.IndexOf(']', i);
                if (close < 0 || !long.TryParse(text[(i + 1)..close].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
                {
                    throw Invalid($"Invalid JSON path: {path}");
                }

                segments.Add(index);
                i = close + 1;
            }
            else
            {
                throw Invalid($"Invalid JSON path: {path}");
            }
        }

        return segments;
    }

    internal static JsonNode? JsonRoot(object document) => JsonValues.Parse(document);

    internal static JsonNode? JsonNavigate(JsonNode? root, List<object> path)
    {
        var node = root;
        foreach (var segment in path)
        {
            node = JsonValues.Child(node, segment);
        }

        return node;
    }

    /// <summary>JSON_VALUE: a scalar as text (a string unquoted, a number or boolean as its JSON text); NULL for an object, an array or a missing value.</summary>
    private static object? JsonScalar(JsonNode? root, List<object> path)
    {
        var node = JsonNavigate(root, path);
        return node switch
        {
            null or JsonObject or JsonArray => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            JsonValue value => value.ToJsonString(),
            _ => null,
        };
    }

    /// <summary>JSON_QUERY: an object or array as JSON text; NULL for a scalar or a missing value.</summary>
    private static object? JsonDocument(JsonNode? root, List<object> path)
    {
        var node = JsonNavigate(root, path);
        return node is JsonObject or JsonArray ? node.ToJsonString() : null;
    }

    /// <summary>A stored value as a JSON node: numbers and text keep their type, NULL becomes JSON null.</summary>
    internal static JsonNode? ToJsonNode(object? value) => value switch
    {
        null => null,
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        byte[] bytes => JsonValue.Create(Convert.ToHexString(bytes)),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };
}
