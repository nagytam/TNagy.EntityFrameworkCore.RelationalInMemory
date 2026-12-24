using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>The exception conditions of PL/pgSQL and the predefined exceptions of PL/SQL.</summary>
internal sealed partial class Executor
{
    /// <summary>The error the running handler caught, which a bare RAISE raises again.</summary>
    private RelationalInMemoryException? _handling;

    private static bool Matches(string condition, RelationalInMemoryException exception)
    {
        if (condition.StartsWith("user:", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(condition, exception.Condition, StringComparison.OrdinalIgnoreCase);
        }

        var code = exception.Code;
        if (condition.StartsWith("SQLSTATE:", StringComparison.OrdinalIgnoreCase))
        {
            var state = condition["SQLSTATE:".Length..];
            var raised = exception.Condition switch
            {
                not null when exception.Condition.StartsWith("SQLSTATE:", StringComparison.OrdinalIgnoreCase) => exception.Condition["SQLSTATE:".Length..],
                "division_by_zero" => "22012",
                "too_many_rows" => "P0003",
                "no_data_found" => "P0002",
                "raise_exception" => "P0001",
                "unique_violation" => "23505",
                "foreign_key_violation" => "23503",
                "check_violation" => "23514",
                "not_null_violation" => "23502",
                _ => Dialect.ErrorOf(DialectScope.Current, code).SqlState,
            };
            return raised == state;
        }

        // RAISE of a condition by name, such as RAISE unique_violation.
        if (string.Equals(condition, exception.Condition, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        bool Is(string name) => string.Equals(exception.Condition, name, StringComparison.OrdinalIgnoreCase);

        return condition.ToUpperInvariant() switch
        {
            "OTHERS" or "SQLEXCEPTION" => true,
            "UNIQUE_VIOLATION" or "DUP_VAL_ON_INDEX" => code is RelationalInMemoryErrorCode.UniqueViolation or RelationalInMemoryErrorCode.PrimaryKeyViolation,
            "FOREIGN_KEY_VIOLATION" => code == RelationalInMemoryErrorCode.ForeignKeyViolation,
            "CHECK_VIOLATION" => code == RelationalInMemoryErrorCode.CheckViolation,
            "NOT_NULL_VIOLATION" => code == RelationalInMemoryErrorCode.NotNullViolation,
            "INTEGRITY_CONSTRAINT_VIOLATION" => code is RelationalInMemoryErrorCode.UniqueViolation or RelationalInMemoryErrorCode.PrimaryKeyViolation
                or RelationalInMemoryErrorCode.ForeignKeyViolation or RelationalInMemoryErrorCode.CheckViolation or RelationalInMemoryErrorCode.NotNullViolation,
            "NO_DATA_FOUND" => Is("no_data_found") || Is("subscript_beyond_count"),
            "TOO_MANY_ROWS" => Is("too_many_rows"),
            "ZERO_DIVIDE" or "DIVISION_BY_ZERO" => Is("division_by_zero"),
            "VALUE_ERROR" or "INVALID_NUMBER" or "INVALID_TEXT_REPRESENTATION" => Is("conversion"),
            "DATA_EXCEPTION" => Is("conversion") || Is("division_by_zero"),
            "INVALID_CURSOR" or "INVALID_CURSOR_STATE" => Is("invalid_cursor"),
            "CURSOR_ALREADY_OPEN" or "DUPLICATE_CURSOR" => Is("cursor_already_open") || Is("duplicate_cursor"),
            "SUBSCRIPT_BEYOND_COUNT" or "SUBSCRIPT_OUTSIDE_LIMIT" => Is("subscript_beyond_count"),
            "RAISE_EXCEPTION" => Is("raise_exception"),
            "DEADLOCK_DETECTED" => code == RelationalInMemoryErrorCode.Deadlock,
            "LOCK_NOT_AVAILABLE" or "TIMEOUT_ON_RESOURCE" => code == RelationalInMemoryErrorCode.LockTimeout,
            "SERIALIZATION_FAILURE" => code == RelationalInMemoryErrorCode.WriteConflict,
            "INSUFFICIENT_PRIVILEGE" => code == RelationalInMemoryErrorCode.PermissionDenied,
            "READ_ONLY_SQL_TRANSACTION" => code == RelationalInMemoryErrorCode.ReadOnly,
            "DISK_FULL" => code == RelationalInMemoryErrorCode.DiskFull,
            "FEATURE_NOT_SUPPORTED" => code == RelationalInMemoryErrorCode.NotSupported,
            "SYNTAX_ERROR" => code == RelationalInMemoryErrorCode.SyntaxError,
            // Predefined, but raised only by features the engine does not have.
            "ACCESS_INTO_NULL" or "CASE_NOT_FOUND" or "COLLECTION_IS_NULL" or "LOGIN_DENIED" or "NOT_LOGGED_ON" or "PROGRAM_ERROR"
                or "ROWTYPE_MISMATCH" or "SELF_IS_NULL" or "STORAGE_ERROR" or "SYS_INVALID_ROWID" or "NO_DATA_NEEDED" => false,
            _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Exception condition {condition} is not supported."),
        };
    }

    private QueryResult Raise(RaiseStmt s)
    {
        if (s.Message is null && s.Condition is null && _handling is { } caught)
        {
            throw caught;
        }

        var message = s.Message is null ? "The statement raised an error." : Convert.ToString(Value(s.Message), System.Globalization.CultureInfo.InvariantCulture)!;
        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, message) { Condition = s.Condition };
    }
}
