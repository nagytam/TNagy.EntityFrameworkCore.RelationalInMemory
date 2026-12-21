namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// The relational database whose SQL dialect, data types and rules the provider emulates.
/// </summary>
/// <remarks>
/// The provider never uses a database library. Each value emulates one database's dialect: how identifiers and
/// parameters are written, how paging and identity columns are declared, which data types exist and how they
/// store values, how NULLs sort, which errors are raised, and so on. See the README for the full list.
/// </remarks>
public enum RelationalInMemoryCompatibility
{
    /// <summary>PostgreSQL: double-quoted identifiers, LIMIT/OFFSET, TRUE/FALSE, case-sensitive text, NULLs sort last.</summary>
    PostgreSql = 0,

    /// <summary>Microsoft SQL Server: [bracketed] identifiers, OFFSET/FETCH, bit, nvarchar, case-insensitive text, NULLs sort first.</summary>
    SqlServer,

    /// <summary>MySQL: `backtick` identifiers, LIMIT/OFFSET, AUTO_INCREMENT, case-insensitive text, NULLs sort first.</summary>
    MySql,

    /// <summary>MariaDB: MySQL-family syntax with MariaDB's type and error rules.</summary>
    MariaDb,

    /// <summary>Oracle Database: double-quoted identifiers, :name parameters, NUMBER, '' is NULL, NULLs sort last.</summary>
    Oracle,

    /// <summary>IBM Db2: double-quoted identifiers, OFFSET/FETCH FIRST, GENERATED AS IDENTITY, case-sensitive text, NULLs sort high.</summary>
    Db2,

    /// <summary>SQLite: double-quoted identifiers, LIMIT/OFFSET, INTEGER/TEXT/REAL/BLOB storage, AUTOINCREMENT, no length limits, NULLs sort first.</summary>
    Sqlite,
}
