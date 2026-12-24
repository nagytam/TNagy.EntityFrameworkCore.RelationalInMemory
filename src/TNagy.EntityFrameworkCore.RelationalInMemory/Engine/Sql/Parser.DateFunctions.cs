namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>MySQL's date arithmetic functions, which are read as DATEADD.</summary>
internal sealed partial class Parser
{
    /// <summary>
    /// DATE_ADD(d, INTERVAL n unit), DATE_SUB, ADDDATE and SUBDATE, in the MySQL family and Databricks. ADDDATE and SUBDATE
    /// also take a number of days, as DATE_ADD and DATE_SUB do in Databricks. Null for any other call.
    /// </summary>
    private Expr? DateArithmetic(string name, IReadOnlyList<Expr> args)
    {
        if (args.Count != 2 || !ScalarFunctions.HasMySqlDateFunctions(_compatibility))
        {
            return null;
        }

        var function = name.ToUpperInvariant();
        if (function is not ("DATE_ADD" or "DATE_SUB" or "ADDDATE" or "SUBDATE"))
        {
            return null;
        }

        var interval = args[1] as IntervalExpr;
        if (interval is null)
        {
            if (function is "DATE_ADD" or "DATE_SUB" && _compatibility != RelationalInMemoryCompatibility.Databricks)
            {
                throw NotSupported($"{function} takes INTERVAL n unit as its second argument.");
            }

            interval = new IntervalExpr([(args[1], "day")]);
        }

        return Shift(args[0], interval, function is "DATE_SUB" or "SUBDATE" ? -1 : 1);
    }
}
