namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>The result of one command: the column names and rows of a query, and the rows changed by a write.</summary>
internal sealed class QueryResult
{
    public static readonly string[] NoColumns = [];

    public QueryResult(string[] columns, List<object?[]> rows, long rowsAffected)
    {
        Columns = columns;
        Rows = rows;
        RowsAffected = rowsAffected;
    }

    public string[] Columns { get; }

    public List<object?[]> Rows { get; }

    /// <summary>The number of rows an INSERT, UPDATE or DELETE changed.</summary>
    public long RowsAffected { get; }

    /// <summary>For each column, whether it holds exact decimals, which are stored as text but compare as numbers. Null when none do.</summary>
    public bool[]? Decimals { get; init; }

    /// <summary>The values a procedure left in its OUTPUT arguments, by parameter name.</summary>
    public IReadOnlyDictionary<string, object?>? Outputs { get; init; }

    /// <summary>The further result sets of a command with several statements. Null when there are none.</summary>
    public IReadOnlyList<QueryResult>? Following { get; init; }

    /// <summary>The rows of every result set together.</summary>
    public long TotalRows => Rows.Count + (Following?.Sum(r => (long)r.Rows.Count) ?? 0);

    public static QueryResult Empty(long rowsAffected = 0) => new(NoColumns, [], rowsAffected);
}
