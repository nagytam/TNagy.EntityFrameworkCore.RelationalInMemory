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

    /// <summary>
    /// Firebird 3.0 or later: double-quoted identifiers, OFFSET/FETCH FIRST, GENERATED AS IDENTITY, case-sensitive text,
    /// NULLs sort first, and foreign keys with NO ACTION (no RESTRICT).
    /// </summary>
    Firebird,

    /// <summary>DuckDB: PostgreSQL-style SQL, VARCHAR without a length (the length is ignored), DOUBLE division, NULLs sort last.</summary>
    DuckDb,

    /// <summary>H2 2.x in its default mode: double-quoted identifiers, LIMIT/OFFSET, case-sensitive text, NULLs sort first.</summary>
    H2,

    /// <summary>HSQLDB 2.x: double-quoted identifiers, LIMIT/OFFSET, case-sensitive text, NULLs sort first.</summary>
    HsqlDb,

    /// <summary>
    /// Amazon Redshift: PostgreSQL-derived SQL with IDENTITY(1, 1). Primary, unique and foreign keys and check constraints
    /// are declared but not enforced, as the database documents; NOT NULL is enforced.
    /// </summary>
    Redshift,

    /// <summary>
    /// Snowflake: double-quoted identifiers, AUTOINCREMENT, NUMBER types and TIMESTAMP_NTZ/TIMESTAMP_TZ. Primary, unique and
    /// foreign keys and check constraints are declared but not enforced, as the database documents; NOT NULL is enforced.
    /// </summary>
    Snowflake,

    /// <summary>
    /// Apache Derby 10.17: double-quoted identifiers, OFFSET ... FETCH NEXT, GENERATED AS IDENTITY, BOOLEAN, VARCHAR
    /// with a length, case-sensitive text that is compared with trailing blanks ignored, NULLs sort last in ascending order.
    /// </summary>
    Derby,

    /// <summary>
    /// CockroachDB: PostgreSQL syntax with INT2/INT4/INT8, BOOL, STRING and BYTES types, LIMIT/OFFSET and enforced constraints.
    /// </summary>
    CockroachDb,

    /// <summary>
    /// TiDB: the MySQL syntax and rules, with case-sensitive text (its default binary collation).
    /// </summary>
    TiDb,

    /// <summary>
    /// SAP HANA: double-quoted identifiers, LIMIT/OFFSET, NVARCHAR and VARBINARY types, enforced constraints.
    /// </summary>
    SapHana,

    /// <summary>
    /// Teradata: double-quoted identifiers, FETCH FIRST paging, BYTEINT in place of BOOLEAN, enforced constraints.
    /// </summary>
    Teradata,

    /// <summary>
    /// IBM Informix: double-quoted identifiers, LIMIT/OFFSET, BOOLEAN, LVARCHAR and BYTE types, enforced constraints.
    /// </summary>
    Informix,

    /// <summary>
    /// Databricks SQL (Spark SQL with Delta tables): backtick identifiers, double-quoted and backslash-escaped strings,
    /// STRING and TIMESTAMP_NTZ types. Keys are declared but not enforced; NOT NULL and CHECK are enforced.
    /// </summary>
    Databricks,

    /// <summary>
    /// Azure Synapse dedicated SQL pool: the SQL Server syntax and rules, with NVARCHAR(4000) as the longest text type.
    /// Keys and check constraints are declared but not enforced; NOT NULL is enforced.
    /// </summary>
    AzureSynapse,

    /// <summary>
    /// SAP ASE (Sybase): T-SQL-like, with double-quoted identifiers, IDENTITY columns, BIT, and trailing blanks ignored in
    /// comparison. Text is case-sensitive by default. NULLs sort first in ascending order. Not verified against a server.
    /// </summary>
    Sybase,

    /// <summary>
    /// Ingres (Actian): double-quoted identifiers, INTEGER1/2/4/8 and VARBYTE types, and case-sensitive text.
    /// Not verified against a server; the paging, identity, boolean and NULL placement rules are from its documentation.
    /// </summary>
    Ingres,

    /// <summary>
    /// Apache Doris: MySQL protocol and syntax, with backtick identifiers and backslash-escaped strings. Doris does not
    /// enforce foreign keys or check constraints, and a duplicate key is not rejected by its default table model.
    /// Not verified against a server.
    /// </summary>
    Doris,
}
