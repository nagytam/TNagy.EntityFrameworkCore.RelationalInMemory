using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>The storage class of a column. Values are stored as the matching CLR type.</summary>
internal enum ColumnAffinity
{
    /// <summary>64-bit integer, stored as <see cref="long"/>.</summary>
    Integer,

    /// <summary>Double precision, stored as <see cref="double"/>.</summary>
    Real,

    /// <summary>Text, stored as <see cref="string"/>.</summary>
    Text,

    /// <summary>Binary data, stored as <see cref="byte"/> arrays.</summary>
    Blob,

    /// <summary>
    /// SQLite's NUMERIC affinity: text that reads as a number is stored as a number, and a whole REAL as an INTEGER. Used
    /// by the SQLite dialect only.
    /// </summary>
    Numeric,

    /// <summary>SQLite's no affinity (a BLOB or untyped column): every value is stored as it is. Used by the SQLite dialect only.</summary>
    None,
}

/// <summary>What a foreign key does to dependent rows when its principal is deleted or its key changes.</summary>
internal enum ReferentialAction
{
    /// <summary>Reject the change while dependents exist.</summary>
    NoAction,

    /// <summary>Same as <see cref="NoAction"/>; kept for schemas that name it explicitly.</summary>
    Restrict,

    /// <summary>Delete the dependents.</summary>
    Cascade,

    /// <summary>Set the dependents' foreign key columns to NULL.</summary>
    SetNull,
}

/// <summary>
/// A column of a table. <see cref="StoreType"/> is the type as the dialect writes it (for example nvarchar(50));
/// <see cref="MaxLength"/> is the length limit of a sized text type, or null when it is unbounded.
/// </summary>
internal sealed record ColumnDef(
    string Name,
    ColumnAffinity Affinity,
    bool NotNull,
    bool Autoincrement,
    string StoreType = "",
    int? MaxLength = null)
{
    /// <summary>
    /// The value an INSERT gives the column when it does not list it: a database default, applied when the statement
    /// omits the column (for example when the value is the CLR default and EF leaves it out). Null when there is none.
    /// </summary>
    internal Expr? Default { get; init; }

    /// <summary>The collation the column gives its text, from a COLLATE clause, or null for the dialect's default.</summary>
    internal string? Collation { get; init; }

    /// <summary>
    /// The default as SQL text, written back by the DDL of a backup. Null when the default is a constant that the DDL
    /// writes from <see cref="Default"/>.
    /// </summary>
    internal string? DefaultSql { get; init; }

    /// <summary>
    /// The expression of a generated column (GENERATED ALWAYS AS (...)), computed from the row on every write. Null for an
    /// ordinary column. A generated column cannot be written by a statement.
    /// </summary>
    internal Expr? Generated { get; init; }

    /// <summary>The generated expression as SQL text, written back by the DDL of a backup.</summary>
    internal string? GeneratedSql { get; init; }

    /// <summary>
    /// The period role of a system-versioned table's column: "START" for GENERATED ALWAYS AS ROW START, "END" for
    /// ROW END. Null for every other column. The engine sets these values on each write.
    /// </summary>
    internal string? RowPeriod { get; init; }
}

/// <summary>A view: a named query. <see cref="Sql"/> is the CREATE statement as written, kept for the DDL of a backup.</summary>
internal sealed record ViewDef(string Name, string[]? Columns, QueryStmt Query, string Sql, long Ordinal);

/// <summary>A stored procedure parameter. <see cref="Default"/> is used when a call leaves the parameter out.</summary>
internal sealed record ProcedureParam(string Name, string Type, Expr? Default);

/// <summary>A stored procedure: its parameters, and its body as parsed statements.</summary>
internal sealed record ProcedureDef(string Name, IReadOnlyList<ProcedureParam> Params, IReadOnlyList<Statement> Body, string Sql, long Ordinal);

/// <summary>
/// A row-level trigger on a table. The body statements are kept as text: at each firing, NEW.column and OLD.column are
/// replaced by the row's values, and the text is parsed and run. <see cref="Condition"/> is the WHEN expression text.
/// </summary>
internal sealed record TriggerDef(
    string Name,
    string Table,
    bool Before,
    IReadOnlyList<string> Events,
    string? Condition,
    IReadOnlyList<string> Body,
    RelationalInMemoryCompatibility Compatibility,
    string Sql,
    long Ordinal);

/// <summary>
/// System versioning (SQL Server's temporal tables): the row's period is kept in two columns, and every version that
/// is replaced or deleted moves to <see cref="HistoryTable"/>.
/// </summary>
internal sealed record SystemVersioning(string HistoryTable, string StartColumn, string EndColumn);

/// <summary>A foreign key from this table's columns to the principal's columns.</summary>
internal sealed record ForeignKeyDef(
    string[] Columns,
    string PrincipalTable,
    string[] PrincipalColumns,
    ReferentialAction OnDelete)
{
    /// <summary>The constraint name, when one was written (CONSTRAINT name FOREIGN KEY ...). Needed to drop the key.</summary>
    internal string? Name { get; init; }
}

/// <summary>A check constraint. <see cref="Sql"/> is the boolean expression text, parsed when the table is used.</summary>
internal sealed record CheckDef(string Name, string Sql)
{
    /// <summary>The parsed expression. Set by the parser.</summary>
    internal Expr? Expression { get; init; }
}

/// <summary>
/// An index. A unique index enforces its columns; <see cref="FilterSql"/> limits the rows it covers.
/// <see cref="Descending"/> marks the key columns that sort in descending order, one flag per column; null means all ascending.
/// </summary>
internal sealed record IndexDef(string Name, string[] Columns, bool Unique, string? FilterSql, bool[]? Descending = null)
{
    /// <summary>The parsed filter. Set by the parser when <see cref="FilterSql"/> is not null.</summary>
    internal Expr? Filter { get; init; }

    /// <summary>Non-key columns from an INCLUDE clause. They are stored and checked for existence, but do not order or constrain the index.</summary>
    internal string[]? IncludeColumns { get; init; }

    /// <summary>True when the column at this position sorts in descending order.</summary>
    public bool IsDescendingColumn(int position) => Descending is { } flags && position < flags.Length && flags[position];

    /// <summary>Every column the index refers to: its key columns, then its INCLUDE columns.</summary>
    internal IEnumerable<string> ReferencedColumns => IncludeColumns is null ? Columns : Columns.Concat(IncludeColumns);
}

/// <summary>The definition of a table.</summary>
internal sealed class TableDef
{
    public TableDef(
        string name,
        IReadOnlyList<ColumnDef> columns,
        string[]? primaryKey,
        IReadOnlyList<ForeignKeyDef> foreignKeys,
        IReadOnlyList<CheckDef> checks,
        IReadOnlyList<IndexDef> indexes)
    {
        Name = name;
        Columns = columns;
        PrimaryKey = primaryKey;
        ForeignKeys = foreignKeys;
        Checks = checks;
        Indexes = indexes;
    }

    public string Name { get; }

    public IReadOnlyList<ColumnDef> Columns { get; }

    /// <summary>The primary key columns, or null when the table has none.</summary>
    public string[]? PrimaryKey { get; }

    public IReadOnlyList<ForeignKeyDef> ForeignKeys { get; }

    public IReadOnlyList<CheckDef> Checks { get; }

    /// <summary>Indexes declared on the table, excluding the primary key, which is enforced as a unique index.</summary>
    public IReadOnlyList<IndexDef> Indexes { get; }

    /// <summary>The system-versioning settings, or null for an ordinary table.</summary>
    public SystemVersioning? Versioning { get; init; }

    public int ColumnIndex(string name)
    {
        for (var i = 0; i < Columns.Count; i++)
        {
            if (string.Equals(Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}
