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

    /// <summary>Set the dependents' foreign key columns to their column defaults.</summary>
    SetDefault,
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
    /// <summary>The domain the column was declared with, which ALTER DOMAIN changes it through.</summary>
    internal string? Domain { get; init; }

    /// <summary>True when the column belongs to a SQLite STRICT table, whose values must fit the declared type.</summary>
    internal bool Strict { get; init; }

    /// <summary>True when the column itself says NOT NULL, not only its domain.</summary>
    internal bool DeclaredNotNull { get; init; }

    /// <summary>
    /// The value an INSERT gives the column when it does not list it: a database default, applied when the statement
    /// omits the column (for example when the value is the CLR default and EF leaves it out). Null when there is none.
    /// </summary>
    internal Expr? Default { get; init; }

    /// <summary>MySQL's ON UPDATE CURRENT_TIMESTAMP: the value an UPDATE gives the column when it does not set it.</summary>
    internal Expr? OnUpdate { get; init; }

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

    /// <summary>The name of the default constraint (SQL Server's CONSTRAINT name DEFAULT), or null.</summary>
    internal string? DefaultName { get; init; }
}

/// <summary>
/// A user-defined type: an enum (its labels) or a domain (a base type with a default, NOT NULL and a check on VALUE). A
/// column of the type takes the base type and these rules when its table is created.
/// </summary>
internal sealed record UserTypeDef(string Name, string BaseType, bool NotNull, string? CheckSql, string? DefaultSql, string Sql, long Ordinal = 0)
{
    /// <summary>The attributes of a composite type; null for an enum or a domain.</summary>
    public IReadOnlyList<(string Name, string Type)>? Attributes { get; init; }

    /// <summary>True for a domain; false for an enum or a composite type.</summary>
    public bool IsDomain { get; init; }

    /// <summary>The named checks of a domain; <see cref="CheckSql"/> joins them.</summary>
    public IReadOnlyList<(string Name, string Sql)>? Constraints { get; init; }
}

/// <summary>A role or user; there is no difference between them.</summary>
internal sealed record RoleDef(string Name, bool Superuser, bool BypassRls, IReadOnlyList<string> MemberOf, long Ordinal = 0);

/// <summary>The privileges one grantee holds on one table or view.</summary>
internal sealed record PermissionDef(string Object, string Grantee, IReadOnlyList<string> Privileges, long Ordinal = 0)
{
    /// <summary>The object name of a grant on every table, including tables created later.</summary>
    public const string AllTables = "*";
}

/// <summary>A row level security policy.</summary>
internal sealed record PolicyDef(
    string Name, string Table, bool Permissive, string Command, IReadOnlyList<string> Roles, Sql.Expr? Using, Sql.Expr? Check,
    string? UsingSql, string? CheckSql, long Ordinal = 0)
{
    /// <summary>The CREATE POLICY statement that makes this policy, for a backup.</summary>
    public string Sql =>
        $"CREATE POLICY {Name} ON {Table} AS {(Permissive ? "PERMISSIVE" : "RESTRICTIVE")} FOR {Command}"
        + (Roles.Count > 0 ? " TO " + string.Join(", ", Roles) : "")
        + (UsingSql is null ? "" : $" USING ({UsingSql})")
        + (CheckSql is null ? "" : $" WITH CHECK ({CheckSql})");
}

/// <summary>One FILTER or BLOCK predicate of a SQL Server security policy.</summary>
internal sealed record SecurityPredicate(
    bool Filter, string Function, IReadOnlyList<Sql.Expr> Arguments, IReadOnlyList<string> ArgumentSql, string Table, string? Operation);

internal sealed record SecurityPolicyDef(string Name, IReadOnlyList<SecurityPredicate> Predicates, bool Enabled, long Ordinal = 0)
{
    public string Sql =>
        $"CREATE SECURITY POLICY {Name} "
        + string.Join(", ", Predicates.Select(p =>
            $"ADD {(p.Filter ? "FILTER" : "BLOCK")} PREDICATE {p.Function}({string.Join(", ", p.ArgumentSql)}) ON {p.Table} {p.Operation}"))
        + $" WITH (STATE = {(Enabled ? "ON" : "OFF")})";
}

/// <summary>Marks a table with row level security enabled.</summary>
internal sealed record RowSecurityDef(string Table, long Ordinal = 0)
{
    /// <summary>FORCE ROW LEVEL SECURITY: the policies apply to the table's owner too.</summary>
    public bool Force { get; init; }

    /// <summary>False when only FORCE was given: row level security itself is off.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>The role that owns a table, view, routine, sequence or schema. Without one the superuser owns it.</summary>
internal sealed record OwnerDef(string Object, string Owner, long Ordinal = 0);

/// <summary>A package's variables. Their values belong to a connection, as they belong to a session in Oracle.</summary>
internal sealed record PackageDef(string Name, IReadOnlyList<(string Name, Sql.Expr? Default)> Variables, long Ordinal = 0)
{
    public Sql.PackageSymbols? Symbols { get; init; }

    /// <summary>The names of its procedures and functions, which call each other without the package name.</summary>
    public IReadOnlyList<string> Members { get; init; } = [];

    /// <summary>The initialisation block, which runs when a connection first uses the package.</summary>
    public IReadOnlyList<Sql.Statement> Init { get; init; } = [];

    /// <summary>True when the members' SQL text means something only with the package, so a backup cannot keep it.</summary>
    public bool NeedsContext { get; init; }
}

/// <summary>What a package specification declares for its body.</summary>
internal sealed record PackageSpecDef(string Name, Sql.PackageSymbols Symbols);

/// <summary>An Oracle object type. It types PL/SQL variables; columns of it are not supported.</summary>
internal sealed record ObjectTypeDef(string Name, IReadOnlyList<Sql.PlField> Fields, string Sql);

/// <summary>The columns of an FTS5 virtual table, which is stored as an ordinary table.</summary>
internal sealed record FtsDef(string Table, IReadOnlyList<string> Columns, string Sql, long Ordinal = 0);

/// <summary>Marks a table whose rows can only be added: a ledger or immutable table.</summary>
internal sealed record AppendOnlyDef(string Table, string Sql, long Ordinal = 0);

/// <summary>An XML schema that XML columns of the collection are validated against.</summary>
internal sealed record XmlSchemaDef(string Name, string Schema, string Sql, long Ordinal = 0);

internal sealed record GraphVertex(string Table, string Label, string[] Key);

internal sealed record GraphEdge(
    string Table, string Label, string[] Source, string SourceVertex, string[] SourceKey, string[] Target, string TargetVertex, string[] TargetKey);

/// <summary>A property graph: names for tables as vertices and edges. It holds no data of its own.</summary>
internal sealed record PropertyGraphDef(
    string Name, IReadOnlyList<GraphVertex> Vertices, IReadOnlyList<GraphEdge> Edges, string Sql, long Ordinal = 0);

/// <summary>A scalar SQL function: its parameter names, and a body that is one expression or one query.</summary>
internal sealed record FunctionDef(string Name, IReadOnlyList<string> Parameters, string Body, RelationalInMemoryCompatibility Compatibility, string Sql, long Ordinal)
{
    /// <summary>The default of each parameter, null for a required one.</summary>
    public IReadOnlyList<Sql.Expr?>? Defaults { get; init; }

    /// <summary>The columns of a set-returning function (RETURNS TABLE or SETOF); null for a scalar one.</summary>
    public IReadOnlyList<string>? Columns { get; init; }
}

/// <summary>A materialized view: the table of the same name is filled from this query.</summary>
internal sealed record MaterializedViewDef(string Name, QueryStmt Query, string Sql, long Ordinal);

/// <summary>
/// An index over expressions, or an EXCLUDE constraint. Two rows conflict when every element with an operator compares true
/// between them; a unique index uses = for every element. An element without an operator does not constrain the rows.
/// </summary>
internal sealed record ExclusionDef(
    string Name, string Table, IReadOnlyList<(Expr Expression, string? Operator)> Elements, Expr? Filter, string Sql, long Ordinal = 0);

/// <summary>Marks a table as temporary. OnCommit is PRESERVE, DELETE or DROP.</summary>
internal sealed record TempDef(string Name, string OnCommit, long Ordinal = 0);

/// <summary>A view: a named query. <see cref="Sql"/> is the CREATE statement as written, kept for the DDL of a backup.</summary>
internal sealed record ViewDef(string Name, string[]? Columns, QueryStmt Query, string Sql, long Ordinal)
{
    /// <summary>"LOCAL" or "CASCADED" for WITH CHECK OPTION; null without it.</summary>
    public string? CheckOption { get; init; }
}

/// <summary>A stored procedure parameter. <see cref="Default"/> is used when a call leaves the parameter out.</summary>
internal sealed record ProcedureParam(string Name, string Type, Expr? Default, bool Output = false);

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
    long Ordinal)
{
    /// <summary>An INSTEAD OF trigger, which replaces the write.</summary>
    public bool Instead { get; init; }

    /// <summary>DISABLE TRIGGER: the trigger does not fire.</summary>
    public bool Disabled { get; init; }

    /// <summary>Fires once per statement, reading the changed rows from the inserted and deleted tables.</summary>
    public bool PerStatement { get; init; }
}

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

    /// <summary>What a change of the referenced key does to the dependent rows.</summary>
    internal ReferentialAction OnUpdate { get; init; }

    /// <summary>DEFERRABLE INITIALLY DEFERRED: inside a transaction, the key is checked at commit.</summary>
    internal bool Deferred { get; init; }

    /// <summary>NOCHECK CONSTRAINT or DISABLE CONSTRAINT: the key is neither checked nor acted on.</summary>
    internal bool Disabled { get; init; }

    /// <summary>NOT VALID or WITH NOCHECK: the existing rows were never checked. New writes are.</summary>
    internal bool NotValidated { get; init; }

    /// <summary>DISABLE TRIGGER ALL on the referencing table: its writes are not checked.</summary>
    internal bool ChildUnchecked { get; init; }

    /// <summary>DISABLE TRIGGER ALL on the referenced table: changes there are not checked or cascaded.</summary>
    internal bool ParentUnchecked { get; init; }

    /// <summary>The position in the table of the i-th referencing column.</summary>
    internal int ColumnPosition(TableDef table, int i) => table.ColumnIndex(Columns[i]);
}

/// <summary>A check constraint. <see cref="Sql"/> is the boolean expression text, parsed when the table is used.</summary>
internal sealed record CheckDef(string Name, string Sql)
{
    /// <summary>The parsed expression. Set by the parser.</summary>
    internal Expr? Expression { get; init; }

    internal bool Disabled { get; init; }

    internal bool NotValidated { get; init; }

    /// <summary>The column this check came to with its domain; null for any other check.</summary>
    internal string? DomainColumn { get; init; }
}

/// <summary>
/// An index. A unique index enforces its columns; <see cref="FilterSql"/> limits the rows it covers.
/// <see cref="Descending"/> marks the key columns that sort in descending order, one flag per column; null means all ascending.
/// </summary>
internal sealed record IndexDef(string Name, string[] Columns, bool Unique, string? FilterSql, bool[]? Descending = null)
{
    /// <summary>The parsed filter. Set by the parser when <see cref="FilterSql"/> is not null.</summary>
    internal Expr? Filter { get; init; }

    /// <summary>When a unique constraint is checked; see <see cref="KeyTiming"/>.</summary>
    internal KeyTiming Timing { get; init; }

    /// <summary>Non-key columns from an INCLUDE clause. They are stored and checked for existence, but do not order or constrain the index.</summary>
    internal string[]? IncludeColumns { get; init; }

    /// <summary>True when the column at this position sorts in descending order.</summary>
    public bool IsDescendingColumn(int position) => Descending is { } flags && position < flags.Length && flags[position];

    /// <summary>Every column the index refers to: its key columns, then its INCLUDE columns.</summary>
    internal IEnumerable<string> ReferencedColumns => IncludeColumns is null ? Columns : Columns.Concat(IncludeColumns);
}

/// <summary>When a primary or unique key is checked: per row, at the end of the statement, or at commit.</summary>
internal enum KeyTiming
{
    Immediate,
    DeferrableImmediate,
    DeferrableDeferred,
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

    /// <summary>True for a SQLite WITHOUT ROWID table, which has no rowid, _rowid_ or oid.</summary>
    public bool WithoutRowId { get; init; }

    /// <summary>When the primary key is checked; see <see cref="KeyTiming"/>.</summary>
    public KeyTiming PrimaryKeyTiming { get; init; }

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
