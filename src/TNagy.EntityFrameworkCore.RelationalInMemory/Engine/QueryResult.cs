namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>The result of one statement: the column names and rows of a query, and the rows changed by a write.</summary>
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

    public static QueryResult Empty(long rowsAffected = 0) => new(NoColumns, [], rowsAffected);
}
