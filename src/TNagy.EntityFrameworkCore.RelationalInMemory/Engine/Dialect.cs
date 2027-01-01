namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>The storage kinds the provider maps CLR types to. Each dialect names them differently.</summary>
internal enum StoreKind
{
    Int16,
    Int32,
    Int64,
    Boolean,
    Single,
    Double,
    Decimal,
    Text,
    Binary,
    Guid,
    DateTime,
    Time,
    Date,
    DateTimeOffset,
    TimeOfDay,
    UnsignedInt64,
}

/// <summary>The SQL and value rules of each emulated database.</summary>
internal static class Dialect
{
    /// <summary>True for MySQL, MariaDB, TiDB and Doris, where || is logical OR and strings are joined with CONCAT.</summary>
    internal static bool IsMySqlFamily(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb
            or RelationalInMemoryCompatibility.Doris;

    /// <summary>True for SQL Server and Azure Synapse, which share the T-SQL rules.</summary>
    public static bool IsSqlServerFamily(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse;

    /// <summary>Writes an identifier the way the dialect quotes it.</summary>
    public static string Quote(RelationalInMemoryCompatibility c, string name) => c switch
    {
        _ when IsSqlServerFamily(c) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]",
        _ when IsMySqlFamily(c) || c == RelationalInMemoryCompatibility.Databricks => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`",
        _ => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
    };

    /// <summary>The prefix of a parameter marker in SQL text. Oracle uses a colon; the others use @.</summary>
    public static string ParameterPrefix(RelationalInMemoryCompatibility c) =>
        c == RelationalInMemoryCompatibility.Oracle ? ":" : "@";

    /// <summary>The store type name of a storage kind, with its length or precision.</summary>
    public static string TypeName(RelationalInMemoryCompatibility c, StoreKind kind) => c switch
    {
        RelationalInMemoryCompatibility.SqlServer => kind switch
        {
            StoreKind.Int16 => "smallint",
            StoreKind.Int32 => "int",
            StoreKind.Int64 => "bigint",
            StoreKind.Boolean => "bit",
            StoreKind.Single => "real",
            StoreKind.Double => "float",
            StoreKind.Decimal => "decimal(18, 2)",
            StoreKind.UnsignedInt64 => "numeric(20, 0)",
            StoreKind.Text => "nvarchar(max)",
            StoreKind.Binary => "varbinary(max)",
            StoreKind.Guid => "uniqueidentifier",
            StoreKind.DateTime => "datetime2",
            StoreKind.Date => "date",
            StoreKind.DateTimeOffset => "datetimeoffset",
            StoreKind.Time or StoreKind.TimeOfDay => "time",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.AzureSynapse => kind switch
        {
            StoreKind.Int16 => "smallint",
            StoreKind.Int32 => "int",
            StoreKind.Int64 => "bigint",
            StoreKind.Boolean => "bit",
            StoreKind.Single => "real",
            StoreKind.Double => "float",
            StoreKind.Decimal => "decimal(18, 2)",
            StoreKind.UnsignedInt64 => "numeric(20, 0)",
            StoreKind.Text => "nvarchar(4000)",
            StoreKind.Binary => "varbinary(8000)",
            StoreKind.Guid => "uniqueidentifier",
            StoreKind.DateTime => "datetime2",
            StoreKind.Date => "date",
            StoreKind.DateTimeOffset => "datetimeoffset",
            StoreKind.Time or StoreKind.TimeOfDay => "time",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.PostgreSql => kind switch
        {
            StoreKind.Int16 => "smallint",
            StoreKind.Int32 => "integer",
            StoreKind.Int64 => "bigint",
            StoreKind.Boolean => "boolean",
            StoreKind.Single => "real",
            StoreKind.Double => "double precision",
            StoreKind.Decimal => "numeric(18, 2)",
            StoreKind.UnsignedInt64 => "numeric(20, 0)",
            StoreKind.Text => "text",
            StoreKind.Binary => "bytea",
            StoreKind.Guid => "uuid",
            StoreKind.DateTime => "timestamp",
            StoreKind.Date => "date",
            StoreKind.DateTimeOffset => "timestamp with time zone",
            StoreKind.Time => "interval",
            StoreKind.TimeOfDay => "time",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Sybase => kind switch
        {
            StoreKind.Int16 => "smallint",
            StoreKind.Int32 => "int",
            StoreKind.Int64 => "bigint",
            StoreKind.Boolean => "bit",
            StoreKind.Single => "real",
            StoreKind.Double => "double precision",
            StoreKind.Decimal => "decimal(18, 2)",
            StoreKind.UnsignedInt64 => "numeric(20, 0)",
            StoreKind.Text => "varchar(16384)",
            StoreKind.Binary => "varbinary(16384)",
            StoreKind.Guid => "uniqueidentifier",
            StoreKind.DateTime => "datetime",
            StoreKind.Date => "date",
            StoreKind.DateTimeOffset => "varchar(64)",
            StoreKind.Time => "varchar(32)",
            StoreKind.TimeOfDay => "time",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Ingres => kind switch
        {
            StoreKind.Int16 => "INTEGER2",
            StoreKind.Int32 => "INTEGER4",
            StoreKind.Int64 => "INTEGER8",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "FLOAT4",
            StoreKind.Double => "FLOAT8",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR(32000)",
            StoreKind.Binary => "VARBYTE(32000)",
            StoreKind.Guid => "CHAR(36)",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "VARCHAR(64)",
            StoreKind.Time => "VARCHAR(32)",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris => MySqlTypeName(kind),
        RelationalInMemoryCompatibility.MariaDb => kind switch
        {
            StoreKind.Guid => "uuid",
            _ => MySqlTypeName(kind),
        },
        RelationalInMemoryCompatibility.Oracle => kind switch
        {
            StoreKind.Int16 => "NUMBER(5)",
            StoreKind.Int32 => "NUMBER(10)",
            StoreKind.Int64 => "NUMBER(19)",
            StoreKind.Boolean => "NUMBER(1)",
            StoreKind.Single => "BINARY_FLOAT",
            StoreKind.Double => "BINARY_DOUBLE",
            StoreKind.Decimal => "NUMBER(18, 2)",
            StoreKind.UnsignedInt64 => "VARCHAR2(20)",
            StoreKind.Text => "CLOB",
            StoreKind.Binary => "BLOB",
            StoreKind.Guid => "VARCHAR2(36)",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMP WITH TIME ZONE",
            StoreKind.Time => "INTERVAL DAY TO SECOND",
            StoreKind.TimeOfDay => "VARCHAR2(16)",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Sqlite => kind switch
        {
            StoreKind.Int16 or StoreKind.Int32 or StoreKind.Int64 or StoreKind.Boolean => "INTEGER",
            StoreKind.Single or StoreKind.Double => "REAL",
            // An unsigned 64-bit value can exceed SQLite's INTEGER range, which NUMERIC affinity would turn into a lossy REAL,
            // so it is kept as exact text.
            StoreKind.Decimal => "NUMERIC",
            StoreKind.Binary => "BLOB",
            _ => "TEXT",
        },
        RelationalInMemoryCompatibility.Firebird => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "FLOAT",
            StoreKind.Double => "DOUBLE PRECISION",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR(32765)",
            StoreKind.Binary => "BLOB",
            StoreKind.Guid => "CHAR(36)",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "VARCHAR(64)",
            StoreKind.Time or StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.DuckDb => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "FLOAT",
            StoreKind.Double => "DOUBLE",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR",
            StoreKind.Binary => "BLOB",
            StoreKind.Guid => "UUID",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMPTZ",
            StoreKind.Time => "INTERVAL",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.H2 => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "REAL",
            StoreKind.Double => "DOUBLE PRECISION",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR",
            StoreKind.Binary => "VARBINARY",
            StoreKind.Guid => "UUID",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMP WITH TIME ZONE",
            StoreKind.Time => "INTERVAL DAY TO SECOND",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.HsqlDb => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "REAL",
            StoreKind.Double => "DOUBLE",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR(16777216)",
            StoreKind.Binary => "VARBINARY(16777216)",
            StoreKind.Guid => "VARCHAR(36)",
            StoreKind.DateTime => "TIMESTAMP(6)",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMP WITH TIME ZONE",
            StoreKind.Time => "INTERVAL DAY TO SECOND",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Redshift => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "REAL",
            StoreKind.Double => "DOUBLE PRECISION",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR(65535)",
            StoreKind.Binary => "VARBYTE(65535)",
            StoreKind.Guid => "CHAR(36)",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMPTZ",
            StoreKind.Time => "VARCHAR(32)",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Snowflake => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "FLOAT",
            StoreKind.Double => "FLOAT",
            StoreKind.Decimal => "NUMBER(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR",
            StoreKind.Binary => "BINARY",
            StoreKind.Guid => "VARCHAR(36)",
            StoreKind.DateTime => "TIMESTAMP_NTZ",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMP_TZ",
            StoreKind.Time => "VARCHAR(32)",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Derby => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "REAL",
            StoreKind.Double => "DOUBLE",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR(32672)",
            StoreKind.Binary => "BLOB(2G)",
            StoreKind.Guid => "CHAR(36)",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "VARCHAR(64)",
            StoreKind.Time => "VARCHAR(32)",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.CockroachDb => kind switch
        {
            StoreKind.Int16 => "INT2",
            StoreKind.Int32 => "INT4",
            StoreKind.Int64 => "INT8",
            StoreKind.Boolean => "BOOL",
            StoreKind.Single => "FLOAT4",
            StoreKind.Double => "FLOAT8",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "STRING",
            StoreKind.Binary => "BYTES",
            StoreKind.Guid => "UUID",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMPTZ",
            StoreKind.Time => "INTERVAL",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.SapHana => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "REAL",
            StoreKind.Double => "DOUBLE",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "NVARCHAR(5000)",
            StoreKind.Binary => "VARBINARY(5000)",
            StoreKind.Guid => "VARCHAR(36)",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "VARCHAR(64)",
            StoreKind.Time => "VARCHAR(32)",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Teradata => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BYTEINT",
            StoreKind.Single => "FLOAT",
            StoreKind.Double => "FLOAT",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "VARCHAR(64000)",
            StoreKind.Binary => "VARBYTE(64000)",
            StoreKind.Guid => "CHAR(36)",
            StoreKind.DateTime => "TIMESTAMP(6)",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMP(6) WITH TIME ZONE",
            StoreKind.Time => "INTERVAL DAY TO SECOND",
            StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Informix => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "INT8",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "SMALLFLOAT",
            StoreKind.Double => "FLOAT",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "LVARCHAR",
            StoreKind.Binary => "BYTE",
            StoreKind.Guid => "CHAR(36)",
            StoreKind.DateTime => "DATETIME YEAR TO FRACTION(3)",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "VARCHAR(64)",
            StoreKind.Time => "INTERVAL HOUR TO SECOND",
            StoreKind.TimeOfDay => "DATETIME HOUR TO SECOND",
            _ => throw Unknown(c, kind),
        },
        RelationalInMemoryCompatibility.Databricks => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INT",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "BOOLEAN",
            StoreKind.Single => "FLOAT",
            StoreKind.Double => "DOUBLE",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "STRING",
            StoreKind.Binary => "BINARY",
            StoreKind.Guid => "STRING",
            StoreKind.DateTime => "TIMESTAMP_NTZ",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "TIMESTAMP",
            StoreKind.Time => "INTERVAL DAY TO SECOND",
            StoreKind.TimeOfDay => "STRING",
            _ => throw Unknown(c, kind),
        },
        _ => kind switch
        {
            StoreKind.Int16 => "SMALLINT",
            StoreKind.Int32 => "INTEGER",
            StoreKind.Int64 => "BIGINT",
            StoreKind.Boolean => "SMALLINT",
            StoreKind.Single => "REAL",
            StoreKind.Double => "DOUBLE",
            StoreKind.Decimal => "DECIMAL(18, 2)",
            StoreKind.UnsignedInt64 => "DECIMAL(20, 0)",
            StoreKind.Text => "CLOB(2G)",
            StoreKind.Binary => "BLOB(2G)",
            StoreKind.Guid => "CHAR(36)",
            StoreKind.DateTime => "TIMESTAMP",
            StoreKind.Date => "DATE",
            StoreKind.DateTimeOffset => "VARCHAR(64)",
            StoreKind.Time or StoreKind.TimeOfDay => "TIME",
            _ => throw Unknown(c, kind),
        },
    };

    /// <summary>
    /// The type name of a text column. Without a declared size it is the unbounded text type; with one (HasMaxLength)
    /// it is the dialect's sized type. SQLite keeps TEXT, because it ignores declared sizes.
    /// </summary>
    public static string TextTypeName(RelationalInMemoryCompatibility c, int? size)
    {
        if (size is null || c == RelationalInMemoryCompatibility.Sqlite)
        {
            return TypeName(c, StoreKind.Text);
        }

        var n = size.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return c switch
        {
            RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse => $"nvarchar({n})",
            RelationalInMemoryCompatibility.SapHana => $"NVARCHAR({n})",
            RelationalInMemoryCompatibility.Oracle => $"VARCHAR2({n})",
            RelationalInMemoryCompatibility.Db2 => $"VARCHAR({n})",
            _ => $"varchar({n})",
        };
    }

    /// <summary>
    /// The type name of a decimal column. Without a declared precision it is the default (18, 2) of the dialect. SQLite
    /// has no declared precision, so it keeps NUMERIC.
    /// </summary>
    public static string DecimalTypeName(RelationalInMemoryCompatibility c, int? precision, int? scale)
    {
        if (precision is null || c == RelationalInMemoryCompatibility.Sqlite)
        {
            return TypeName(c, StoreKind.Decimal);
        }

        var p = precision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var s = (scale ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return c switch
        {
            RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse => $"decimal({p}, {s})",
            RelationalInMemoryCompatibility.PostgreSql => $"numeric({p}, {s})",
            RelationalInMemoryCompatibility.Oracle => $"NUMBER({p}, {s})",
            RelationalInMemoryCompatibility.Db2 => $"DECIMAL({p}, {s})",
            RelationalInMemoryCompatibility.Snowflake => $"NUMBER({p}, {s})",
            _ => $"decimal({p}, {s})",
        };
    }

    private static string MySqlTypeName(StoreKind kind) => kind switch
    {
        StoreKind.Int16 => "smallint",
        StoreKind.Int32 => "int",
        StoreKind.Int64 => "bigint",
        StoreKind.Boolean => "tinyint(1)",
        StoreKind.Single => "float",
        StoreKind.Double => "double",
        StoreKind.Decimal => "decimal(18, 2)",
        StoreKind.UnsignedInt64 => "decimal(20, 0)",
        StoreKind.Text => "longtext",
        StoreKind.Binary => "longblob",
        StoreKind.Guid => "char(36)",
        StoreKind.DateTime => "datetime(6)",
        StoreKind.Date => "date",
        StoreKind.DateTimeOffset => "varchar(64)",
        StoreKind.Time or StoreKind.TimeOfDay => "time(6)",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static ArgumentOutOfRangeException Unknown(RelationalInMemoryCompatibility c, StoreKind kind) =>
        new(nameof(kind), kind, $"No {c} type for this storage kind.");

    /// <summary>The column clause that makes an integer primary key generate its values.</summary>
    public static string IdentityClause(RelationalInMemoryCompatibility c) => c switch
    {
        RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse => "IDENTITY(1,1)",
        RelationalInMemoryCompatibility.Redshift => "IDENTITY(1, 1)",
        RelationalInMemoryCompatibility.Snowflake => "AUTOINCREMENT",
        RelationalInMemoryCompatibility.Sqlite => "PRIMARY KEY AUTOINCREMENT",
        RelationalInMemoryCompatibility.Sybase => "IDENTITY",
        _ when IsMySqlFamily(c) => "AUTO_INCREMENT",
        _ => "GENERATED BY DEFAULT AS IDENTITY",
    };

    /// <summary>True when the dialect has the TRUE and FALSE literals. The others (SQL Server, the MySQL family, Oracle, SQLite) use 1 and 0.</summary>
    private static bool HasTrueAndFalse(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.Firebird
            or RelationalInMemoryCompatibility.DuckDb or RelationalInMemoryCompatibility.H2 or RelationalInMemoryCompatibility.HsqlDb
            or RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.Snowflake
            or RelationalInMemoryCompatibility.Derby or RelationalInMemoryCompatibility.CockroachDb or RelationalInMemoryCompatibility.SapHana
            or RelationalInMemoryCompatibility.Informix or RelationalInMemoryCompatibility.Databricks;

    /// <summary>Literal for a boolean value. PostgreSQL and the newer dialects have TRUE and FALSE; the others use 1 and 0.</summary>
    public static string BooleanLiteral(RelationalInMemoryCompatibility c, bool value) =>
        HasTrueAndFalse(c)
            ? (value ? "TRUE" : "FALSE")
            : (value ? "1" : "0");

    /// <summary>True when NULL sorts before every other value in ascending order.</summary>
    public static bool NullsSortFirst(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.Sqlite or RelationalInMemoryCompatibility.Firebird or RelationalInMemoryCompatibility.H2
            or RelationalInMemoryCompatibility.HsqlDb or RelationalInMemoryCompatibility.CockroachDb or RelationalInMemoryCompatibility.SapHana
            or RelationalInMemoryCompatibility.Teradata or RelationalInMemoryCompatibility.Databricks or RelationalInMemoryCompatibility.Sybase
        || IsSqlServerFamily(c) || IsMySqlFamily(c);

    /// <summary>True when NULL sorts last in both directions of ORDER BY (DuckDB). Elsewhere NULL's place follows the direction.</summary>
    public static bool NullsAlwaysLast(RelationalInMemoryCompatibility c) => c == RelationalInMemoryCompatibility.DuckDb;

    /// <summary>True when <c>/</c> by zero yields an infinity, signed by the numerator (DuckDB), instead of an error.</summary>
    public static bool DivideByZeroIsInfinity(RelationalInMemoryCompatibility c) => c == RelationalInMemoryCompatibility.DuckDb;

    /// <summary>True when a sized text column (varchar(n)) rejects longer values. SQLite stores them and ignores the size, and so does DuckDB.</summary>
    public static bool EnforcesTextLength(RelationalInMemoryCompatibility c) =>
        c is not (RelationalInMemoryCompatibility.Sqlite or RelationalInMemoryCompatibility.DuckDb);

    /// <summary>
    /// True when the dialect enforces primary, unique and foreign keys. Redshift and Snowflake declare them but do not enforce
    /// them, as their documentation says: a duplicate key or an orphan row is accepted. NOT NULL is always enforced.
    /// </summary>
    public static bool EnforcesKeys(RelationalInMemoryCompatibility c) =>
        c is not (RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.Snowflake
            or RelationalInMemoryCompatibility.Databricks or RelationalInMemoryCompatibility.AzureSynapse or RelationalInMemoryCompatibility.Doris);

    /// <summary>True when the dialect enforces foreign keys. See <see cref="EnforcesKeys"/>.</summary>
    public static bool EnforcesForeignKeys(RelationalInMemoryCompatibility c) => EnforcesKeys(c);

    /// <summary>True when the dialect enforces CHECK constraints. Redshift and Snowflake do not.</summary>
    public static bool EnforcesChecks(RelationalInMemoryCompatibility c) =>
        c is not (RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.Snowflake or RelationalInMemoryCompatibility.AzureSynapse
            or RelationalInMemoryCompatibility.Doris);

    /// <summary>True when text comparisons ignore ASCII letter case (the default collation of SQL Server and MySQL family).</summary>
    public static bool CaseInsensitiveText(RelationalInMemoryCompatibility c) =>
        IsSqlServerFamily(c) || (IsMySqlFamily(c) && c is not (RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris));

    /// <summary>True when an empty string is stored and read as NULL (Oracle).</summary>
    public static bool EmptyStringIsNull(RelationalInMemoryCompatibility c) =>
        c == RelationalInMemoryCompatibility.Oracle;

    /// <summary>
    /// True when text compares with blank padding: the shorter operand is padded with spaces, so 'abc' = 'abc ' (SQL Server, the
    /// MySQL family, Oracle and Db2). PostgreSQL and SQLite compare the text exactly.
    /// </summary>
    public static bool PadsTrailingSpaces(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.Db2
            or RelationalInMemoryCompatibility.Firebird or RelationalInMemoryCompatibility.HsqlDb or RelationalInMemoryCompatibility.Derby
            or RelationalInMemoryCompatibility.Sybase
        || IsSqlServerFamily(c) || IsMySqlFamily(c);

    /// <summary>True when a cast of a fraction to an integer rounds to the nearest integer. The others truncate.</summary>
    public static bool CastRoundsToInteger(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.Oracle
            or RelationalInMemoryCompatibility.Firebird or RelationalInMemoryCompatibility.DuckDb or RelationalInMemoryCompatibility.H2
            or RelationalInMemoryCompatibility.Redshift or RelationalInMemoryCompatibility.Snowflake
            or RelationalInMemoryCompatibility.CockroachDb
        || IsMySqlFamily(c);

    /// <summary>
    /// True when text that begins with a number is read as that number in arithmetic and in a cast (the MySQL family and SQLite).
    /// The other dialects reject text that is not a whole number.
    /// </summary>
    public static bool ReadsNumericPrefix(RelationalInMemoryCompatibility c) =>
        c == RelationalInMemoryCompatibility.Sqlite || IsMySqlFamily(c);

    /// <summary>True when <c>||</c> treats a NULL operand as an empty string (Oracle). Elsewhere a NULL operand makes the result NULL.</summary>
    public static bool ConcatenationTreatsNullAsEmpty(RelationalInMemoryCompatibility c) => c == RelationalInMemoryCompatibility.Oracle;

    /// <summary>True when CONCAT returns NULL if any argument is NULL (the MySQL family and Db2). The others skip NULL arguments.</summary>
    public static bool ConcatReturnsNullOnNull(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.Db2 or RelationalInMemoryCompatibility.HsqlDb or RelationalInMemoryCompatibility.Snowflake
            or RelationalInMemoryCompatibility.Databricks
        || IsMySqlFamily(c);

    /// <summary>True when AVG of integers returns an integer, truncated (SQL Server). The others return the exact average.</summary>
    public static bool AverageOfIntegersIsInteger(RelationalInMemoryCompatibility c) => IsSqlServerFamily(c);

    /// <summary>True when a SUBSTRING that starts at position 0 returns an empty string (the MySQL family).</summary>
    public static bool SubstringFromZeroIsEmpty(RelationalInMemoryCompatibility c) => IsMySqlFamily(c);

    /// <summary>True when SUBSTR treats a start position of 0 as 1 (Oracle).</summary>
    public static bool SubstringFromZeroIsFirst(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.H2;

    /// <summary>True when a math function such as SQRT or LN returns NULL outside its domain (the MySQL family and SQLite). The others raise an error.</summary>
    public static bool DomainErrorIsNull(RelationalInMemoryCompatibility c) => c == RelationalInMemoryCompatibility.Sqlite || IsMySqlFamily(c);

    /// <summary>True when dividing by zero yields NULL instead of an error (MySQL family, in non-strict expressions).</summary>
    public static bool DivideByZeroIsNull(RelationalInMemoryCompatibility c) => IsMySqlFamily(c) || c == RelationalInMemoryCompatibility.Sqlite;

    /// <summary>True when <c>&amp;&amp;</c> is logical AND (the MySQL family), not the PostgreSQL array overlap operator.</summary>
    public static bool DoubleAmpersandIsAnd(RelationalInMemoryCompatibility c) => IsMySqlFamily(c);

    /// <summary>True when <c>-&gt;</c> and <c>-&gt;&gt;</c> take a MySQL JSON path such as <c>'$.a[0]'</c>, not only a key.</summary>
    public static bool JsonPathOperators(RelationalInMemoryCompatibility c) => IsMySqlFamily(c);

    /// <summary>True when <c>||</c> is logical OR (the MySQL family by default), not string concatenation.</summary>
    public static bool PipesAreOr(RelationalInMemoryCompatibility c) => IsMySqlFamily(c);

    /// <summary>
    /// True when <c>+</c>, <c>-</c> and <c>*</c> on two 32-bit integers that overflow 32 bits is an error. The others
    /// widen the result (the MySQL family, Oracle and Snowflake) or, like SQLite, keep it as a REAL.
    /// </summary>
    public static bool IntegerOverflowIsError32(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.SqlServer
            or RelationalInMemoryCompatibility.AzureSynapse or RelationalInMemoryCompatibility.Redshift
            or RelationalInMemoryCompatibility.CockroachDb or RelationalInMemoryCompatibility.Db2 or RelationalInMemoryCompatibility.H2
            or RelationalInMemoryCompatibility.HsqlDb or RelationalInMemoryCompatibility.DuckDb or RelationalInMemoryCompatibility.Firebird
            or RelationalInMemoryCompatibility.Derby or RelationalInMemoryCompatibility.SapHana or RelationalInMemoryCompatibility.Teradata
            or RelationalInMemoryCompatibility.Informix;

    /// <summary>
    /// True when an integer result that overflows 64 bits becomes a fraction rather than an error: Oracle and Snowflake
    /// compute with arbitrary-precision numbers.
    /// </summary>
    public static bool IntegerOverflowIsNumeric(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.Snowflake;

    /// <summary>True when <c>/</c> on two integers yields a fraction (the MySQL family and Oracle), not a truncated integer.</summary>
    public static bool DivideReturnsFraction(RelationalInMemoryCompatibility c) =>
        IsMySqlFamily(c) || c is RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.DuckDb or RelationalInMemoryCompatibility.Snowflake
            or RelationalInMemoryCompatibility.Databricks or RelationalInMemoryCompatibility.CockroachDb;

    /// <summary>True when LIKE ignores ASCII letter case: SQL Server, the MySQL family and SQLite. PostgreSQL, Oracle and Db2 are case-sensitive.</summary>
    public static bool LikeIgnoresCase(RelationalInMemoryCompatibility c) =>
        CaseInsensitiveText(c) || c == RelationalInMemoryCompatibility.Sqlite;

    /// <summary>True when the dialect pages with OFFSET ... FETCH (SQL Server, Oracle, Db2), rather than LIMIT ... OFFSET.</summary>
    public static bool UsesFetchPaging(RelationalInMemoryCompatibility c) =>
        c is RelationalInMemoryCompatibility.Oracle or RelationalInMemoryCompatibility.Db2 or RelationalInMemoryCompatibility.Firebird
            or RelationalInMemoryCompatibility.Teradata or RelationalInMemoryCompatibility.Derby or RelationalInMemoryCompatibility.Sybase
            || IsSqlServerFamily(c);

    /// <summary>The standard SQLSTATE and the native error number the dialect reports for an engine error.</summary>
    public static (int NativeNumber, string SqlState) ErrorOf(RelationalInMemoryCompatibility c, RelationalInMemoryErrorCode code)
    {
        return c switch
        {
            RelationalInMemoryCompatibility.Sqlite => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation => (1555, "23000"),
                RelationalInMemoryErrorCode.UniqueViolation => (2067, "23000"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (787, "23000"),
                RelationalInMemoryErrorCode.NotNullViolation => (1299, "23000"),
                RelationalInMemoryErrorCode.CheckViolation => (275, "23000"),
                RelationalInMemoryErrorCode.LockTimeout => (5, "HY000"),
                RelationalInMemoryErrorCode.WriteConflict => (5, "HY000"),
                RelationalInMemoryErrorCode.InvalidValue => (19, "HY000"),
                RelationalInMemoryErrorCode.Deadlock => (5, "HY000"),
                RelationalInMemoryErrorCode.ConnectionLost => (10, "HY000"),
                RelationalInMemoryErrorCode.CommandTimeout => (9, "HY008"),
                RelationalInMemoryErrorCode.DiskFull => (13, "HY000"),
                RelationalInMemoryErrorCode.ReadOnly => (8, "HY000"),
                RelationalInMemoryErrorCode.TooManyConnections => (14, "HY000"),
                _ => (1, "HY000"),
            },
            RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse or RelationalInMemoryCompatibility.Sybase => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation => (2627, "23000"),
                RelationalInMemoryErrorCode.UniqueViolation => (2601, "23000"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (547, "23000"),
                RelationalInMemoryErrorCode.NotNullViolation => (515, "23000"),
                RelationalInMemoryErrorCode.CheckViolation => (547, "23000"),
                RelationalInMemoryErrorCode.SyntaxError => (102, "42000"),
                RelationalInMemoryErrorCode.NotFound => (208, "42S02"),
                RelationalInMemoryErrorCode.LockTimeout => (1222, "40001"),
                RelationalInMemoryErrorCode.WriteConflict => (3960, "40001"),
                RelationalInMemoryErrorCode.InvalidValue => (8152, "22001"),
                RelationalInMemoryErrorCode.Deadlock => (1205, "40001"),
                RelationalInMemoryErrorCode.ConnectionLost => (10054, "08S01"),
                RelationalInMemoryErrorCode.CommandTimeout => (-2, "HYT00"),
                RelationalInMemoryErrorCode.DiskFull => (1105, "HY000"),
                RelationalInMemoryErrorCode.ReadOnly => (3906, "25006"),
                RelationalInMemoryErrorCode.TooManyConnections => (10928, "08004"),
                _ => (50000, "0A000"),
            },
            RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.DuckDb or RelationalInMemoryCompatibility.Redshift
                or RelationalInMemoryCompatibility.CockroachDb => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (23505, "23505"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (23503, "23503"),
                RelationalInMemoryErrorCode.NotNullViolation => (23502, "23502"),
                RelationalInMemoryErrorCode.CheckViolation => (23514, "23514"),
                RelationalInMemoryErrorCode.SyntaxError => (42601, "42601"),
                RelationalInMemoryErrorCode.NotFound => (42704, "42P01"),
                RelationalInMemoryErrorCode.LockTimeout => (55, "55P03"),
                RelationalInMemoryErrorCode.WriteConflict => (40001, "40001"),
                RelationalInMemoryErrorCode.InvalidValue => (22001, "22001"),
                RelationalInMemoryErrorCode.Deadlock => (0, "40P01"),
                RelationalInMemoryErrorCode.ConnectionLost => (0, "08006"),
                RelationalInMemoryErrorCode.CommandTimeout => (57014, "57014"),
                RelationalInMemoryErrorCode.DiskFull => (53100, "53100"),
                RelationalInMemoryErrorCode.ReadOnly => (25006, "25006"),
                RelationalInMemoryErrorCode.TooManyConnections => (53300, "53300"),
                _ => (0, "0A000"),
            },
            RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb
                or RelationalInMemoryCompatibility.Doris => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (1062, "23000"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (1452, "23000"),
                RelationalInMemoryErrorCode.NotNullViolation => (1048, "23000"),
                RelationalInMemoryErrorCode.CheckViolation => (3819, "HY000"),
                RelationalInMemoryErrorCode.SyntaxError => (1064, "42000"),
                RelationalInMemoryErrorCode.NotFound => (1146, "42S02"),
                RelationalInMemoryErrorCode.LockTimeout => (1205, "HY000"),
                RelationalInMemoryErrorCode.WriteConflict => (1213, "40001"),
                RelationalInMemoryErrorCode.InvalidValue => (1406, "22001"),
                RelationalInMemoryErrorCode.Deadlock => (1213, "40001"),
                RelationalInMemoryErrorCode.ConnectionLost => (2013, "HY000"),
                RelationalInMemoryErrorCode.CommandTimeout => (3024, "HY000"),
                RelationalInMemoryErrorCode.DiskFull => (1021, "HY000"),
                RelationalInMemoryErrorCode.ReadOnly => (1290, "HY000"),
                RelationalInMemoryErrorCode.TooManyConnections => (1040, "08004"),
                _ => (1235, "42000"),
            },
            RelationalInMemoryCompatibility.Oracle => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (1, "23000"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (2291, "23000"),
                RelationalInMemoryErrorCode.NotNullViolation => (1400, "23000"),
                RelationalInMemoryErrorCode.CheckViolation => (2290, "23000"),
                RelationalInMemoryErrorCode.SyntaxError => (900, "42000"),
                RelationalInMemoryErrorCode.NotFound => (942, "42000"),
                RelationalInMemoryErrorCode.LockTimeout => (54, "61000"),
                RelationalInMemoryErrorCode.WriteConflict => (8177, "72000"),
                RelationalInMemoryErrorCode.InvalidValue => (12899, "72000"),
                RelationalInMemoryErrorCode.Deadlock => (60, "40001"),
                RelationalInMemoryErrorCode.ConnectionLost => (3113, "08003"),
                RelationalInMemoryErrorCode.CommandTimeout => (3156, "HYT00"),
                RelationalInMemoryErrorCode.DiskFull => (1653, "72000"),
                RelationalInMemoryErrorCode.ReadOnly => (16000, "42000"),
                RelationalInMemoryErrorCode.TooManyConnections => (18, "08004"),
                _ => (3001, "0A000"),
            },
            // H2 2.x: the error codes are the SQLSTATEs. Codes marked "not verified" were not checked against a server.
            RelationalInMemoryCompatibility.H2 => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (23505, "23505"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (23506, "23506"),
                RelationalInMemoryErrorCode.NotNullViolation => (23502, "23502"),
                RelationalInMemoryErrorCode.CheckViolation => (23513, "23513"),
                RelationalInMemoryErrorCode.SyntaxError => (42001, "42001"),
                RelationalInMemoryErrorCode.NotFound => (42102, "42S02"),
                RelationalInMemoryErrorCode.InvalidValue => (22001, "22001"),
                RelationalInMemoryErrorCode.CommandTimeout => (57014, "57014"),
                // Not verified: lock timeout, write conflict, deadlock, connection, disk, read-only and connection limit.
                RelationalInMemoryErrorCode.LockTimeout or RelationalInMemoryErrorCode.WriteConflict => (50200, "40001"),
                RelationalInMemoryErrorCode.Deadlock => (40001, "40001"),
                RelationalInMemoryErrorCode.ConnectionLost => (0, "08006"),
                RelationalInMemoryErrorCode.DiskFull => (0, "HY000"),
                RelationalInMemoryErrorCode.ReadOnly => (90097, "25006"),
                RelationalInMemoryErrorCode.TooManyConnections => (0, "08004"),
                _ => (50000, "HY000"),
            },
            // HSQLDB 2.x: the native codes are negative, as HSQLDB reports them. Codes marked "not verified" were not checked.
            RelationalInMemoryCompatibility.HsqlDb => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (-104, "23505"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (-177, "23503"),
                RelationalInMemoryErrorCode.NotNullViolation => (-10, "23502"),
                RelationalInMemoryErrorCode.CheckViolation => (-157, "23513"),
                RelationalInMemoryErrorCode.SyntaxError => (-5581, "42581"),
                RelationalInMemoryErrorCode.NotFound => (-5501, "42501"),
                RelationalInMemoryErrorCode.InvalidValue => (3401, "22001"),
                // Not verified: the native codes of the remaining errors.
                RelationalInMemoryErrorCode.LockTimeout or RelationalInMemoryErrorCode.WriteConflict or RelationalInMemoryErrorCode.Deadlock => (0, "40001"),
                RelationalInMemoryErrorCode.ConnectionLost => (0, "08006"),
                RelationalInMemoryErrorCode.CommandTimeout => (0, "57014"),
                RelationalInMemoryErrorCode.DiskFull => (0, "HY000"),
                RelationalInMemoryErrorCode.ReadOnly => (0, "25006"),
                RelationalInMemoryErrorCode.TooManyConnections => (0, "08004"),
                _ => (0, "HY000"),
            },
            // Firebird 3.x and later: the native numbers are the isc_ codes (gdscodes). Nothing here was verified against a server.
            RelationalInMemoryCompatibility.Firebird => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (335544665, "23000"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (335544466, "23000"),
                RelationalInMemoryErrorCode.NotNullViolation or RelationalInMemoryErrorCode.CheckViolation => (335544558, "23000"),
                RelationalInMemoryErrorCode.SyntaxError => (335544569, "42000"),
                RelationalInMemoryErrorCode.NotFound => (335544510, "42000"),
                RelationalInMemoryErrorCode.LockTimeout => (335544345, "40001"),
                RelationalInMemoryErrorCode.WriteConflict or RelationalInMemoryErrorCode.Deadlock => (335544336, "40001"),
                RelationalInMemoryErrorCode.InvalidValue => (335544321, "22001"),
                RelationalInMemoryErrorCode.ConnectionLost => (335544721, "08003"),
                RelationalInMemoryErrorCode.CommandTimeout => (0, "57014"),
                RelationalInMemoryErrorCode.DiskFull => (0, "HY000"),
                RelationalInMemoryErrorCode.ReadOnly => (0, "25006"),
                RelationalInMemoryErrorCode.TooManyConnections => (0, "08004"),
                _ => (0, "HY000"),
            },
            // Snowflake: the native numbers are Snowflake's error codes. Nothing here was verified against a server.
            RelationalInMemoryCompatibility.Snowflake => code switch
            {
                RelationalInMemoryErrorCode.NotNullViolation => (100072, "22000"),
                RelationalInMemoryErrorCode.SyntaxError => (1003, "42000"),
                RelationalInMemoryErrorCode.NotFound => (2003, "42S02"),
                RelationalInMemoryErrorCode.InvalidValue => (100078, "22000"),
                RelationalInMemoryErrorCode.ConnectionLost => (0, "08006"),
                RelationalInMemoryErrorCode.CommandTimeout => (0, "57014"),
                RelationalInMemoryErrorCode.DiskFull => (0, "HY000"),
                RelationalInMemoryErrorCode.ReadOnly => (0, "25006"),
                RelationalInMemoryErrorCode.TooManyConnections => (0, "08004"),
                _ => (0, "40001"),
            },
            // Derby reports the same native number, 30000, for every statement error. Its SQLSTATEs are its own.
            RelationalInMemoryCompatibility.Derby => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (30000, "23505"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (30000, "23503"),
                RelationalInMemoryErrorCode.NotNullViolation => (30000, "23502"),
                RelationalInMemoryErrorCode.CheckViolation => (30000, "23513"),
                RelationalInMemoryErrorCode.SyntaxError => (30000, "42X01"),
                RelationalInMemoryErrorCode.NotFound => (30000, "42X05"),
                RelationalInMemoryErrorCode.InvalidValue => (30000, "22001"),
                RelationalInMemoryErrorCode.LockTimeout => (30000, "40XL1"),
                RelationalInMemoryErrorCode.WriteConflict or RelationalInMemoryErrorCode.Deadlock => (30000, "40001"),
                _ => (30000, "HY000"),
            },
            // Not verified against a server: the native numbers are 0, and the SQLSTATEs are the standard codes.
            RelationalInMemoryCompatibility.CockroachDb or RelationalInMemoryCompatibility.SapHana or RelationalInMemoryCompatibility.Teradata
                or RelationalInMemoryCompatibility.Informix or RelationalInMemoryCompatibility.Databricks or RelationalInMemoryCompatibility.Ingres => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (0, "23505"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (0, "23503"),
                RelationalInMemoryErrorCode.NotNullViolation => (0, "23502"),
                RelationalInMemoryErrorCode.CheckViolation => (0, "23514"),
                RelationalInMemoryErrorCode.SyntaxError => (0, "42000"),
                RelationalInMemoryErrorCode.NotFound => (0, "42S02"),
                RelationalInMemoryErrorCode.InvalidValue => (0, "22001"),
                RelationalInMemoryErrorCode.LockTimeout or RelationalInMemoryErrorCode.WriteConflict or RelationalInMemoryErrorCode.Deadlock => (0, "40001"),
                _ => (0, "HY000"),
            },
            _ => code switch
            {
                RelationalInMemoryErrorCode.PrimaryKeyViolation or RelationalInMemoryErrorCode.UniqueViolation => (-803, "23505"),
                RelationalInMemoryErrorCode.ForeignKeyViolation => (-530, "23503"),
                RelationalInMemoryErrorCode.NotNullViolation => (-407, "23502"),
                RelationalInMemoryErrorCode.CheckViolation => (-545, "23512"),
                RelationalInMemoryErrorCode.SyntaxError => (-104, "42601"),
                RelationalInMemoryErrorCode.NotFound => (-204, "42704"),
                RelationalInMemoryErrorCode.LockTimeout => (-913, "40001"),
                RelationalInMemoryErrorCode.WriteConflict => (-911, "40001"),
                RelationalInMemoryErrorCode.InvalidValue => (-302, "22001"),
                RelationalInMemoryErrorCode.Deadlock => (-911, "40001"),
                RelationalInMemoryErrorCode.ConnectionLost => (-30081, "08001"),
                RelationalInMemoryErrorCode.CommandTimeout => (-952, "57014"),
                RelationalInMemoryErrorCode.DiskFull => (-289, "57011"),
                RelationalInMemoryErrorCode.ReadOnly => (-920, "25006"),
                RelationalInMemoryErrorCode.TooManyConnections => (-1040, "08004"),
                _ => (-4471, "0A000"),
            },
        };
    }
}
