using System.Collections.Immutable;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>A cursor: its declaration, and while it is open its rows and position.</summary>
internal sealed class CursorState(DeclareCursorStmt declaration)
{
    public DeclareCursorStmt Declaration { get; } = declaration;

    /// <summary>The rows read when the cursor opened; null while it is closed.</summary>
    public QueryResult? Rows { get; set; }

    /// <summary>The current row: -1 before the first, the row count after the last.</summary>
    public int Position { get; set; } = -1;

    public long Fetched { get; set; }

    /// <summary>Whether the last FETCH returned a row; null before the first.</summary>
    public bool? Found { get; set; }

    /// <summary>Closes with the transaction: PostgreSQL's cursor without HOLD.</summary>
    public bool EndsWithTransaction { get; set; }

    /// <summary>Declared by the open transaction, so its rollback removes it.</summary>
    public bool Uncommitted { get; set; }
}

/// <summary>LISTEN, UNLISTEN or NOTIFY, which takes effect when its transaction commits.</summary>
internal readonly record struct Signal(string Kind, string? Channel, string Payload = "");

/// <summary>A table opened with MySQL's HANDLER, and the next row it reads.</summary>
internal sealed class OpenHandler(string table)
{
    public string Table { get; } = table;

    public int Next { get; set; }
}

internal sealed partial class SqliteConnectionState
{
    /// <summary>The cursors declared outside any procedure.</summary>
    public Dictionary<string, CursorState> Cursors { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, CursorState> PackageCursors { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, (Statement Statement, int Parameters)> Prepared { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, OpenHandler> Handlers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the running statement listened to and notified.</summary>
    public List<Signal> Signals { get; } = [];

    /// <summary>The PRINT output of the running statement.</summary>
    public List<string> Messages { get; } = [];

    /// <summary>The channels this connection listens to. Replaced, never changed, so notifiers on other threads may read it.</summary>
    public ImmutableHashSet<string> Channels { get; set; } = ImmutableHashSet<string>.Empty;

    /// <summary>SQL Server's @@FETCH_STATUS.</summary>
    public long FetchStatus { get; set; } = -1;

    /// <summary>The timeout of the running command in seconds, which WAITFOR honours; zero is none.</summary>
    public int CommandTimeout { get; set; }

    public bool HasOpenTransaction { get; set; }

    public System.Data.IsolationLevel Isolation { get; set; }
}
