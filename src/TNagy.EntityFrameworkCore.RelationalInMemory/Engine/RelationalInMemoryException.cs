using System.Data.Common;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>The kind of failure reported by the in-memory engine.</summary>
public enum RelationalInMemoryErrorCode
{
    /// <summary>A foreign key has no matching principal, or a referenced principal would be left dangling.</summary>
    ForeignKeyViolation = 1,

    /// <summary>A unique index or alternate key already holds the value.</summary>
    UniqueViolation = 2,

    /// <summary>A primary key already holds the value.</summary>
    PrimaryKeyViolation = 3,

    /// <summary>A NOT NULL column received NULL.</summary>
    NotNullViolation = 4,

    /// <summary>A check constraint evaluated to false.</summary>
    CheckViolation = 5,

    /// <summary>The SQL text could not be parsed.</summary>
    SyntaxError = 6,

    /// <summary>A statement referred to a table, column, index, parameter or savepoint that does not exist.</summary>
    NotFound = 7,

    /// <summary>Another writer held the database for longer than the lock timeout.</summary>
    LockTimeout = 8,

    /// <summary>A snapshot transaction tried to commit changes to a table that another transaction changed.</summary>
    WriteConflict = 9,

    /// <summary>The statement or value is not supported by this engine.</summary>
    NotSupported = 10,

    /// <summary>A value does not match the column type, or an operation has an invalid argument.</summary>
    InvalidValue = 11,

    /// <summary>The disk is full, so the database cannot store the write or the commit. Raised by <see cref="DiskFullSimulation"/>.</summary>
    DiskFull = 12,

    /// <summary>A transaction was chosen as the victim of a deadlock and must be retried. Raised by <see cref="FaultInjector"/>.</summary>
    Deadlock = 13,

    /// <summary>The connection to the database was lost. The connection is closed. Raised by <see cref="FaultInjector"/>.</summary>
    ConnectionLost = 14,

    /// <summary>A statement did not finish within <see cref="System.Data.Common.DbCommand.CommandTimeout"/>.</summary>
    CommandTimeout = 15,

    /// <summary>The database is read-only, so the write cannot run. Raised by <see cref="ReadOnlySimulation"/>.</summary>
    ReadOnly = 16,

    /// <summary>The server has no free connection for this client. Raised by <see cref="ConnectionLimit"/> when a connection opens.</summary>
    TooManyConnections = 17,

    /// <summary>The current role lacks a privilege, or a row level security policy refused a row.</summary>
    PermissionDenied = 18,
}

/// <summary>An error raised by the in-memory engine. Derives from <see cref="DbException"/> so EF Core wraps it in <c>DbUpdateException</c>.</summary>
public class RelationalInMemoryException : DbException
{
    private RelationalInMemoryCompatibility _compatibility = RelationalInMemoryCompatibility.PostgreSql;

    /// <summary>Creates the exception.</summary>
    /// <param name="code">What kind of failure this is.</param>
    /// <param name="message">A description of the failure.</param>
    public RelationalInMemoryException(RelationalInMemoryErrorCode code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>The procedural exception condition, such as division_by_zero, where the code alone does not tell it.</summary>
    internal string? Condition { get; set; }

    /// <summary>The engine's error category.</summary>
    public RelationalInMemoryErrorCode Code { get; }

    /// <summary>
    /// Whether the failure is transient: a retry of the whole transaction can succeed. Deadlocks, lost connections and
    /// write conflicts are transient; a lock timeout or a full disk is not.
    /// </summary>
    public override bool IsTransient => Code is RelationalInMemoryErrorCode.Deadlock
        or RelationalInMemoryErrorCode.ConnectionLost
        or RelationalInMemoryErrorCode.WriteConflict;

    /// <summary>
    /// The native error number of the emulated database, such as 2627 for a duplicate key in SQL Server or 1062 in MySQL.
    /// The number depends on the <see cref="RelationalInMemoryCompatibility"/> of the connection that raised the error.
    /// </summary>
    public override int ErrorCode => Dialect.ErrorOf(_compatibility, Code).NativeNumber;

    /// <summary>The standard SQLSTATE of the error, such as 23505 for a unique violation.</summary>
    public override string SqlState => Dialect.ErrorOf(_compatibility, Code).SqlState;

    /// <summary>Records the dialect of the connection that raised the error, and returns this exception.</summary>
    internal RelationalInMemoryException InDialect(RelationalInMemoryCompatibility compatibility)
    {
        _compatibility = compatibility;
        return this;
    }
}
