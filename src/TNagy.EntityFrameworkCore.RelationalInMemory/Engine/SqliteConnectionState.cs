namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// What SQLite keeps per connection for its change functions: the rows the last write changed, the rows changed since the
/// connection opened, and the rowid of the last insert.
/// </summary>
internal sealed class SqliteConnectionState
{
    public long Changes { get; set; }

    public long TotalChanges { get; set; }

    public long LastInsertRowId { get; set; }

    /// <summary>Package variables, by name and the ordinal of the package body, so that replacing the body resets them.</summary>
    public Dictionary<string, object?> PackageValues { get; } = new(StringComparer.OrdinalIgnoreCase);
}
