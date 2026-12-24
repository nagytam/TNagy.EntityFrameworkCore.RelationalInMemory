namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// A statement that changes no data: it reads, or changes only the state of its connection. Any role may run it, and at the
/// top level it takes no writer lock.
/// </summary>
internal interface ICommandStmt;

/// <summary>PREPARE name AS statement (PostgreSQL), or PREPARE name FROM text (MySQL), whose text is read when it runs.</summary>
internal sealed record PrepareStmt(string Name, Statement? Body, Expr? Text) : Statement, ICommandStmt
{
    /// <summary>The highest $n of PostgreSQL's statement: EXECUTE passes that many values.</summary>
    public int Parameters { get; init; }
}

/// <summary>EXECUTE name of a prepared statement. It needs the privileges of the statement it runs, not its own.</summary>
internal sealed record ExecutePreparedStmt(string Name, IReadOnlyList<Expr> Args) : Statement, ICommandStmt;

/// <summary>DEALLOCATE [PREPARE] name; a null name is ALL.</summary>
internal sealed record DeallocateStmt(string? Name) : Statement, ICommandStmt;

/// <summary>DISCARD ALL: prepared statements, cursors and subscriptions of the connection.</summary>
internal sealed record DiscardStmt : Statement, ICommandStmt;

/// <summary>LISTEN and UNLISTEN; a null channel is UNLISTEN *.</summary>
internal sealed record ListenStmt(string? Channel, bool Listen) : Statement, ICommandStmt;

internal sealed record NotifyStmt(string Channel, string Payload) : Statement, ICommandStmt;

/// <summary>BACKUP, RESTORE or RESTORE VERIFYONLY. The connection's session runs it, not the executor.</summary>
internal sealed record DatabaseFileStmt(string Action, Expr? Database, Expr Path) : Statement
{
    /// <summary>True when an existing file is not to be overwritten.</summary>
    public bool KeepExisting { get; init; }

    /// <summary>True when the path is a TiDB storage URL.</summary>
    public bool Url { get; init; }
}

internal sealed record PrintStmt(Expr Message) : Statement, ICommandStmt;

/// <summary>WAITFOR DELAY or, with <paramref name="Time"/>, WAITFOR TIME.</summary>
internal sealed record WaitForStmt(Expr Value, bool Time) : Statement, ICommandStmt;

/// <summary>PostgreSQL's SHOW name; a null name is SHOW ALL.</summary>
internal sealed record ShowSettingStmt(string? Name) : Statement, ICommandStmt;

/// <summary>MySQL's DESCRIBE table and SHOW COLUMNS.</summary>
internal sealed record DescribeStmt(string Table, Expr? Like) : Statement, ICommandStmt;

internal sealed record ShowCreateTableStmt(string Table) : Statement, ICommandStmt;

/// <summary>MySQL's HANDLER table OPEN, READ and CLOSE.</summary>
internal sealed record TableHandlerStmt(string Name, string Kind, string? Table, Expr? Where, Expr? Limit) : Statement, ICommandStmt;

internal sealed record RenameTablesStmt(IReadOnlyList<(string From, string To)> Renames) : Statement;

/// <summary>Oracle's FLASHBACK TABLE name TO BEFORE DROP [RENAME TO other].</summary>
internal sealed record FlashbackStmt(string Table, string? NewName) : Statement;

/// <summary>Oracle's PURGE TABLE name, and with a null name PURGE RECYCLEBIN.</summary>
internal sealed record PurgeStmt(string? Table) : Statement;

/// <summary>SQL Server's DBCC CHECKIDENT (table, RESEED, value).</summary>
internal sealed record ReseedStmt(string Table, Expr Value) : Statement;

/// <summary>DBCC CHECKTABLE and the other checks, which find nothing wrong in memory.</summary>
internal sealed record CheckTableStmt(string Table) : Statement;

/// <summary>PL/SQL and PL/pgSQL's FOR record IN cursor[(arguments)] LOOP.</summary>
internal sealed record ForCursorStmt(string Record, string Cursor, IReadOnlyList<Expr> Args, Statement Body) : Statement;

internal sealed record PackageSpecStmt(string Package, PackageSymbols Symbols) : Statement;

internal sealed record ObjectTypeStmt(ObjectTypeDef Type, bool Drop, bool OrReplace) : Statement;
