namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>A node of a MATCH_RECOGNIZE pattern.</summary>
internal abstract record RowPattern;

internal sealed record PatternVariable(string Name) : RowPattern;

internal sealed record PatternSequence(IReadOnlyList<RowPattern> Parts) : RowPattern;

internal sealed record PatternChoice(IReadOnlyList<RowPattern> Options) : RowPattern;

internal sealed record PatternRepeat(RowPattern Part, int Min, int Max, bool Greedy) : RowPattern;

/// <summary>source MATCH_RECOGNIZE (...). Skip is "PAST", "NEXT", "FIRST" or "LAST", the last two with SkipVariable.</summary>
internal sealed record MatchRecognizeSpec(
    FromSource Input,
    IReadOnlyList<Expr> PartitionBy,
    IReadOnlyList<OrderItem> OrderBy,
    IReadOnlyList<(Expr Value, string Name)> Measures,
    bool AllRows,
    string Skip,
    string? SkipVariable,
    RowPattern Pattern,
    IReadOnlyDictionary<string, Expr> Define);

/// <summary>
/// The MODEL clause. Its source query returns the partition columns, then the dimensions, then the measures, and the rules
/// change the cells of those rows.
/// </summary>
internal sealed record ModelSpec(
    int Partitions,
    int Dimensions,
    IReadOnlyList<string> Names,
    IReadOnlyList<ModelRule> Rules,
    bool IgnoreNav,
    bool UpdatedOnly);

/// <summary>measure[cells] = value. Upsert adds a missing cell when every dimension names it.</summary>
internal sealed record ModelRule(string Measure, IReadOnlyList<CellSpec> Cells, Expr Value, bool Upsert);

/// <summary>One dimension of a rule's left side: a value, a list of values (FOR), ANY or a condition.</summary>
internal sealed record CellSpec(IReadOnlyList<Expr>? Values, Expr? Condition);
