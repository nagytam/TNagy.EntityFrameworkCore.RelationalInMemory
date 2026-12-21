using System.Data.Common;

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
}

/// <summary>An error raised by the in-memory engine. Derives from <see cref="DbException"/> so EF Core wraps it in <c>DbUpdateException</c>.</summary>
public class RelationalInMemoryException : DbException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">What kind of failure this is.</param>
    /// <param name="message">A description of the failure.</param>
    public RelationalInMemoryException(RelationalInMemoryErrorCode code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>The engine's error category.</summary>
    public RelationalInMemoryErrorCode Code { get; }

    /// <inheritdoc />
    public override int ErrorCode => (int)Code;
}
