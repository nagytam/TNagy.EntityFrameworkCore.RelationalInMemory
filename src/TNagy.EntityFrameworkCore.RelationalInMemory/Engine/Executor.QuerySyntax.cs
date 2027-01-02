using System.Globalization;
using System.Text.Json.Nodes;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// MySQL's user variables, FOUND_ROWS and WITH ROLLUP order, SQL Server's MAXRECURSION, array slices, flashback queries,
/// INDEXED BY, and correlated table functions.
/// </summary>
internal sealed partial class Executor
{
    /// <summary>The query around the source being loaded, so that a table function in a subquery can read its columns.</summary>
    private EvalContext? _sourceOuter;

    private SelectStmt? _foundRowsSelect;
    private bool _foundRowsRecorded;
    /// <summary>The MAXRECURSION of the running OPTION clause; -1 when the statement has none, so the dialect's default applies.</summary>
    private int _maxRecursion = -1;

    private (Scope Scope, List<object?[]> Rows) CorrelatedSource(SelectStmt s, EvalContext? outer)
    {
        var saved = _sourceOuter;
        _sourceOuter = outer;
        try
        {
            return Source(s.From, s.Joins, s.Where);
        }
        finally
        {
            _sourceOuter = saved;
        }
    }

    private (Scope Scope, List<object?[]> Rows)? QuerySyntaxSource(FromSource source)
    {
        if (source.MatchRecognize is { } match)
        {
            return MatchRecognizeRows(source.Alias, match);
        }

        if (source.Model is { } model)
        {
            return ModelRows(source.Alias, model, source.Subquery!);
        }

        if (source.Flashback && _catalog.Get(source.Table!).Def.Versioning is null)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                $"AS OF needs the history of {source.Table}, which is not kept. Only system-versioned tables have history.");
        }

        if (source.IndexedBy is { } index)
        {
            RequireIndex(source.Table!, index);
        }

        return null;
    }

    private void RequireNamedIndex(Statement statement)
    {
        switch (statement)
        {
            case UpdateStmt { IndexedBy: { } index } update:
                RequireIndex(update.Table, index);
                break;
            case DeleteStmt { IndexedBy: { } index } delete:
                RequireIndex(delete.Table, index);
                break;
        }
    }

    private void RequireIndex(string table, string index)
    {
        var def = _catalog.Get(table).Def;
        if (!def.Indexes.Any(i => i.Name.Equals(index, StringComparison.OrdinalIgnoreCase))
            && !(def.PrimaryKey is not null && index.StartsWith($"sqlite_autoindex_{def.Name}_", StringComparison.OrdinalIgnoreCase)))
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such index: {index}");
        }
    }

    // ---- recursion limit ----

    /// <summary>SQL Server and Oracle have no RECURSIVE keyword: a UNION whose second part reads the expression is recursive.</summary>
    private static bool IsImplicitlyRecursive(CteDef cte)
    {
        if (!(Dialect.IsSqlServerFamily(DialectScope.Current) || DialectScope.Current == RelationalInMemoryCompatibility.Oracle)
            || cte.Query is not SetOpStmt union)
        {
            return false;
        }

        bool Reads(QueryStmt? query) => query switch
        {
            SelectStmt s => (s.From is { } from && Is(from)) || s.Joins.Any(j => Is(j.Source)),
            SetOpStmt set => Reads(set.Left) || Reads(set.Right),
            _ => false,
        };
        bool Is(FromSource source) => cte.Name.Equals(source.Table, StringComparison.OrdinalIgnoreCase) || Reads(source.Subquery);
        return Reads(union.Right);
    }

    private QueryResult WithRecursionLimit(int limit, Func<QueryResult> run)
    {
        var saved = _maxRecursion;
        _maxRecursion = limit;
        try
        {
            return run();
        }
        finally
        {
            _maxRecursion = saved;
        }
    }

    /// <summary>SQL Server stops a recursion after 100 steps unless OPTION (MAXRECURSION n) sets another limit; 0 means none.</summary>
    private void CheckRecursion(int depth, int rows)
    {
        var limit = _maxRecursion >= 0 ? _maxRecursion : Dialect.IsSqlServerFamily(DialectScope.Current) ? 100 : 0;
        if (limit > 0 && depth > limit && rows > 0)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"The maximum recursion {limit} has been exhausted before statement completion.");
        }
    }

    // ---- FOUND_ROWS ----

    /// <summary>Runs the statement's own query, recording what FOUND_ROWS() then returns in the MySQL family.</summary>
    private QueryResult TopQuery(QueryStmt query)
    {
        if (ConnectionState is null || DialectScope.Current is not (RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb
            or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris))
        {
            return RunQuery(query, outer: null);
        }

        _foundRowsSelect = (query is WithStmt with ? with.Body : query) as SelectStmt;
        _foundRowsRecorded = false;
        var result = RunQuery(query, outer: null);
        if (!_foundRowsRecorded)
        {
            ConnectionState.FoundRows = result.Rows.Count;
        }

        return result;
    }

    private void RecordFoundRows(SelectStmt s, int total, EvalContext? outer)
    {
        long found = total;
        if (!s.CalcFoundRows)
        {
            // Without SQL_CALC_FOUND_ROWS the count stops where the LIMIT stops.
            var skip = s.Offset is null ? 0 : Math.Max(0, ToLimit(s.Offset, outer) ?? 0);
            if (s.Limit is not null && ToLimit(s.Limit, outer) is { } limit && limit >= 0)
            {
                found = Math.Min(found, skip + limit);
            }
        }

        ConnectionState!.FoundRows = found;
        _foundRowsRecorded = true;
    }

    // ---- WITH ROLLUP ----

    private static List<(List<object?[]>, IReadOnlySet<Expr>?)> SubtotalsAfterRows(
        SelectStmt s, List<(List<object?[]> Rows, IReadOnlySet<Expr>? Ungrouped)> groups, EvalContext baseContext)
    {
        var keyed = groups.Select(g => (Group: g, Keys: s.GroupBy
            .Where(e => g.Ungrouped?.Contains(e) != true)
            .Select(e => g.Rows.Count == 0 ? null : Evaluator.Eval(e, baseContext.WithRow(g.Rows[0])))
            .ToArray())).ToList();
        var order = Comparer<object?[]>.Create((a, b) =>
        {
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                var compared = (a[i], b[i]) switch
                {
                    (null, null) => 0,
                    (null, _) => -1,
                    (_, null) => 1,
                    var (x, y) => SqlValue.Compare(x!, y!),
                };
                if (compared != 0)
                {
                    return compared;
                }
            }

            return b.Length.CompareTo(a.Length);
        });
        return keyed.OrderBy(k => k.Keys, order).Select(k => (k.Group.Rows, k.Group.Ungrouped)).ToList();
    }

    // ---- functions the parser writes ----

    private QueryResult SetUserVariables(SetUserVariablesStmt statement)
    {
        foreach (var (name, value) in statement.Assignments)
        {
            SetUserVariable(name, Evaluator.Eval(value, ConstantContext(null)));
        }

        return QueryResult.Empty();
    }

    private void SetUserVariable(string name, object? value)
    {
        if (ConnectionState is { } state)
        {
            state.UserVariables[name] = value;
        }

        // A declared variable or a bound parameter of that name reads the new value too.
        if (_parameters.ContainsKey(name))
        {
            Assign(name, value);
        }
    }

    private bool TryQuerySyntaxFunction(string name, object?[] args, out object? result)
    {
        result = null;
        switch (name.ToUpperInvariant())
        {
            case "#ASSIGN":
                SetUserVariable((string)args[0]!, args[1]);
                result = args[1];
                return true;
            case "#USERVARIABLE":
                return ConnectionState?.UserVariables.TryGetValue((string)args[0]!, out result) == true;
            case "FOUND_ROWS" when args.Length == 0 && ConnectionState is { } state:
                result = state.FoundRows;
                return true;
            case "#SLICE":
                result = Slice(args);
                return true;
            default:
                return false;
        }
    }

    /// <summary>PostgreSQL's array slice. The arguments are the array, then for each bound whether it was written and its value.</summary>
    private static object? Slice(object?[] args)
    {
        var items = ArrayValues.ItemsOf(args[0]);
        var hasLow = Convert.ToInt64(args[1], CultureInfo.InvariantCulture) == 1;
        var hasHigh = Convert.ToInt64(args[3], CultureInfo.InvariantCulture) == 1;
        if (items is null || (hasLow && args[2] is null) || (hasHigh && args[4] is null))
        {
            return null;
        }

        var low = hasLow ? Math.Max(1, Convert.ToInt64(args[2], CultureInfo.InvariantCulture)) : 1;
        var high = hasHigh ? Math.Min(items.Count, Convert.ToInt64(args[4], CultureInfo.InvariantCulture)) : items.Count;
        return ArrayValues.Format(low > high ? [] : items.Skip((int)low - 1).Take((int)(high - low + 1)));
    }
}
