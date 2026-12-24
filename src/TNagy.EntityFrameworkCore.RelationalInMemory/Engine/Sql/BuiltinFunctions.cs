using System.Globalization;
using System.Text;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// Built-in functions that exist only in some dialects. A name is known only in the dialects it is registered for, so
/// it stays an unknown function elsewhere. One name may be registered more than once where dialects disagree (LOG,
/// SOUNDEX, TRANSLATE). Unless marked otherwise a function is strict: a NULL argument gives NULL.
/// </summary>
internal static partial class BuiltinFunctions
{
    [Flags]
    private enum In
    {
        None = 0,
        Pg = 1,
        Ms = 2,
        My = 4,
        Ora = 8,
        Lite = 16,
        All = Pg | Ms | My | Ora | Lite,
    }

    private sealed record Entry(In Dialects, int Min, int Max, bool Strict, Func<object?[], object?> Invoke);

    /// <summary>Returned by a function that leaves this call to the functions shared by all dialects.</summary>
    private static readonly object NotHandled = new();

    private static readonly Dictionary<string, List<Entry>> Functions = Build();

    private static In Family => DialectScope.Current switch
    {
        RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb => In.Pg,
        RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse => In.Ms,
        RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb
            or RelationalInMemoryCompatibility.Doris => In.My,
        RelationalInMemoryCompatibility.Oracle => In.Ora,
        RelationalInMemoryCompatibility.Sqlite => In.Lite,
        _ => In.None,
    };

    public static bool TryInvoke(string name, object?[] args, out object? result)
    {
        result = null;
        if (!Functions.TryGetValue(name, out var entries))
        {
            return false;
        }

        var family = Family;
        var entry = entries.FirstOrDefault(e => (e.Dialects & family) != 0);
        if (entry is null)
        {
            return false;
        }

        ScalarFunctions.Arity(name, args, entry.Min, entry.Max);
        if (entry.Strict && args.Any(a => a is null))
        {
            return true;
        }

        try
        {
            result = entry.Invoke(args);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException or InvalidDataException)
        {
            throw Invalid($"Invalid argument to {name}: {exception.Message}");
        }

        if (ReferenceEquals(result, NotHandled))
        {
            result = null;
            return false;
        }

        return true;
    }

    private static Dictionary<string, List<Entry>> Build()
    {
        var functions = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);
        RegisterMath(functions);
        RegisterPostgreSql(functions);
        RegisterSqlServer(functions);
        RegisterMySql(functions);
        RegisterOracle(functions);
        RegisterSqlite(functions);
        return functions;
    }

    private static void Add(Dictionary<string, List<Entry>> functions, string names, In dialects, int min, int max, Func<object?[], object?> invoke, bool strict = true)
    {
        foreach (var name in names.Split(' '))
        {
            if (!functions.TryGetValue(name, out var list))
            {
                functions[name] = list = [];
            }

            list.Add(new Entry(dialects, min, max, strict, invoke));
        }
    }

    // ---- argument helpers ----

    private static RelationalInMemoryException Invalid(string message) => ScalarFunctions.Invalid(message);

    private static string S(object? value) => value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : ScalarFunctions.S(value);

    private static double D(object? value) => SqlValue.ToDouble(Evaluator.ToNumber(value!));

    private static long L(object? value) => Evaluator.ToNumber(value!) is long l ? l : checked((long)D(value));

    private static int I(object? value) => checked((int)L(value));

    private static byte[] Bytes(object? value) => value as byte[] ?? Encoding.UTF8.GetBytes(S(value));

    private static long Bool(bool value) => value ? 1L : 0L;

    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss.fffffff";
    private const string DateFormat = "yyyy-MM-dd";

    private static DateTime Now => DialectScope.Clock.GetUtcNow().UtcDateTime;

    private static DateTime Time(object? value) => ScalarFunctions.ParseTimestamp(value!, out _);

    private static bool IsDateOnly(object? value) => S(value).Trim().Length == 10;

    private static string Stamp(DateTime value) => value.ToString(TimestampFormat, CultureInfo.InvariantCulture);

    private static string Date(DateTime value) => value.ToString(DateFormat, CultureInfo.InvariantCulture);

    /// <summary>A result of the same kind as the input: a date stays a date, a timestamp stays a timestamp.</summary>
    private static string Like(object? input, DateTime value) =>
        IsDateOnly(input) && value.TimeOfDay == TimeSpan.Zero ? Date(value) : Stamp(value);
}
