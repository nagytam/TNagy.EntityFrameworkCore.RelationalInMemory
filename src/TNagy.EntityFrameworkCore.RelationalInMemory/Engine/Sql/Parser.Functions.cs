namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>The built-in functions with their own syntax: PARSE, geometry::, and the functions that make intervals.</summary>
internal sealed partial class Parser
{
    private bool IsSqlServerOrSynapse => _compatibility is RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse;

    private Expr? BuiltinKeywordCall()
    {
        // geometry::STGeomFromText(text, srid) is the same as the OGC ST_GeomFromText.
        if (IsSqlServerOrSynapse && (IsWord("GEOMETRY") || IsWord("GEOGRAPHY")) && IsSymbol("::", 1) && IsSymbol("(", 3))
        {
            _index += 2;
            var method = Advance().Text.ToUpperInvariant();
            var function = method switch
            {
                "STGEOMFROMTEXT" or "STPOINTFROMTEXT" or "STLINEFROMTEXT" or "STPOLYFROMTEXT" or "PARSE" => "ST_GEOMFROMTEXT",
                "POINT" => "ST_POINT",
                _ => throw NotSupported($"The spatial method {method} is not supported."),
            };
            ExpectSymbol("(");
            var args = ExpressionList();
            ExpectSymbol(")");
            return new Call(function, args, false, false);
        }

        if (_compatibility == RelationalInMemoryCompatibility.Oracle && IsWord("USER") && !IsSymbol("(", 1) && !IsSymbol(".", 1))
        {
            _index++;
            return new Call("CURRENT_USER", [], false, false);
        }

        if (!IsSymbol("(", 1))
        {
            return null;
        }

        if (IsSqlServerOrSynapse && (IsWord("PARSE") || IsWord("TRY_PARSE")))
        {
            var name = Advance().Text.ToUpperInvariant();
            _index++;
            var text = Expression();
            ExpectWord("AS");
            var args = new List<Expr> { text, new Literal(TypeName()) };
            if (AcceptWord("USING"))
            {
                args.Add(Expression());
            }

            ExpectSymbol(")");
            return new Call(name, args, false, false);
        }

        if (_compatibility is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb && IsWord("MAKE_INTERVAL"))
        {
            return MakeInterval();
        }

        if (_compatibility == RelationalInMemoryCompatibility.Oracle && (IsWord("NUMTODSINTERVAL") || IsWord("NUMTOYMINTERVAL")))
        {
            return NumberToInterval();
        }

        return null;
    }

    /// <summary>MAKE_INTERVAL(years, months, weeks, days, hours, mins, secs), by position or name. It only shifts a date, as INTERVAL does.</summary>
    private IntervalExpr MakeInterval()
    {
        string[] names = ["years", "months", "weeks", "days", "hours", "mins", "secs"];
        string[] units = ["year", "month", "week", "day", "hour", "minute", "microsecond"];
        _index += 2;
        var parts = new List<(Expr Count, string Unit)>();
        for (var position = 0; !IsSymbol(")"); position++)
        {
            var at = position;
            if (IsSymbol("=", 1) && IsSymbol(">", 2))
            {
                var name = Identifier();
                _index += 2;
                at = Array.FindIndex(names, n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            }

            if (at < 0 || at >= names.Length)
            {
                throw Error("MAKE_INTERVAL has no such argument");
            }

            var count = Expression();
            parts.Add((at == 6 ? new BinaryOp("*", count, new Literal(1000000L)) : count, units[at]));
            if (!AcceptSymbol(","))
            {
                break;
            }
        }

        ExpectSymbol(")");
        if (parts.Count == 0)
        {
            parts.Add((new Literal(0L), "day"));
        }

        return new IntervalExpr(parts);
    }

    private IntervalExpr NumberToInterval()
    {
        var yearMonth = IsWord("NUMTOYMINTERVAL");
        _index += 2;
        var count = Expression();
        ExpectSymbol(",");
        var unit = Expression() is Literal { Value: string text } ? text.Trim().ToUpperInvariant() : throw NotSupported("The interval unit must be a string literal.");
        ExpectSymbol(")");
        var (factor, part) = (yearMonth, unit) switch
        {
            (true, "YEAR") => (12L, "month"),
            (true, "MONTH") => (1L, "month"),
            (false, "DAY") => (86_400_000_000L, "microsecond"),
            (false, "HOUR") => (3_600_000_000L, "microsecond"),
            (false, "MINUTE") => (60_000_000L, "microsecond"),
            (false, "SECOND") => (1_000_000L, "microsecond"),
            _ => throw Error($"Invalid interval unit '{unit}'"),
        };
        return new IntervalExpr([(new BinaryOp("*", count, new Literal(factor)), part)]);
    }

    /// <summary>DATE_BIN's stride may be written as INTERVAL '15 minutes'; the function reads it as text.</summary>
    private static void StrideAsText(string name, List<Expr> args)
    {
        if (name.Equals("DATE_BIN", StringComparison.OrdinalIgnoreCase) && args.Count > 0 && args[0] is IntervalExpr interval)
        {
            args[0] = new Literal(string.Join(" ", interval.Parts.Select(p => $"{((Literal)p.Count).Value} {p.Unit}")));
        }
    }
}
