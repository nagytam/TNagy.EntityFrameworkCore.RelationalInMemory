namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>An SQL expression.</summary>
internal abstract record Expr;

/// <summary>
/// A constant. <see cref="Value"/> is null for NULL. <see cref="Exact"/> is the value of a decimal literal such as 0.1, which
/// arithmetic keeps exact in the dialects where decimal literals are exact.
/// </summary>
internal sealed record Literal(object? Value, decimal? Exact = null) : Expr;

/// <summary>A bound parameter, named without its prefix.</summary>
internal sealed record Parameter(string Name) : Expr;

/// <summary>A column, optionally qualified by a table or alias.</summary>
internal sealed record ColumnRef(string? Table, string Column) : Expr;

/// <summary>A prefix operator: NOT, -, +.</summary>
internal sealed record UnaryOp(string Op, Expr Operand) : Expr;

/// <summary>An infix operator: comparisons, AND, OR, arithmetic and ||.</summary>
internal sealed record BinaryOp(string Op, Expr Left, Expr Right) : Expr;

/// <summary>IS NULL or IS NOT NULL.</summary>
internal sealed record IsNull(Expr Operand, bool Negated) : Expr;

/// <summary>x IN (list) or x IN (subquery).</summary>
internal sealed record InExpr(Expr Operand, IReadOnlyList<Expr>? Items, QueryStmt? Subquery, bool Negated) : Expr;

/// <summary>x BETWEEN low AND high.</summary>
internal sealed record Between(Expr Operand, Expr Low, Expr High, bool Negated) : Expr;

/// <summary>x LIKE pattern [ESCAPE escape].</summary>
/// <summary>A pattern match. Kind is LIKE, ILIKE, GLOB, SIMILAR, REGEXP (case-sensitive search) or REGEXP_CI (case-insensitive search).</summary>
internal sealed record Like(Expr Operand, Expr Pattern, Expr? Escape, bool Negated, string Kind = "LIKE") : Expr;

/// <summary>CASE [operand] WHEN ... THEN ... [ELSE ...] END.</summary>
internal sealed record CaseExpr(Expr? Operand, IReadOnlyList<(Expr When, Expr Then)> Whens, Expr? Else) : Expr;

/// <summary>A function call. <see cref="Star"/> is true for COUNT(*).</summary>
internal sealed record Call(
    string Name,
    IReadOnlyList<Expr> Args,
    bool Distinct,
    bool Star,
    Expr? Filter = null,
    IReadOnlyList<OrderItem>? WithinGroup = null) : Expr;

/// <summary>One bound of a window frame. Kind is UNBOUNDED_PRECEDING, PRECEDING, CURRENT, FOLLOWING or UNBOUNDED_FOLLOWING.</summary>
internal sealed record WindowFrameBound(string Kind, Expr? Offset);

/// <summary>A window frame: ROWS or RANGE between two bounds.</summary>
internal sealed record WindowFrame(bool Rows, WindowFrameBound Start, WindowFrameBound End)
{
    /// <summary>EXCLUDE CURRENT ROW, GROUP or TIES; null excludes nothing.</summary>
    public string? Exclude { get; init; }

    /// <summary>A GROUPS frame: offsets count groups of rows with equal ORDER BY keys.</summary>
    public bool Groups { get; init; }
}

/// <summary>
/// A function call with an OVER clause. Compared by reference: each occurrence in the query is computed once per query.
/// A null <see cref="Frame"/> is the default frame.
/// </summary>
internal sealed record WindowCall(Call Function, IReadOnlyList<Expr> PartitionBy, IReadOnlyList<OrderItem> OrderBy, WindowFrame? Frame) : Expr
{
    /// <summary>Settable so that a named window (OVER w) can be filled in once its WINDOW clause has been read.</summary>
    public WindowFrame? Frame { get; set; } = Frame;
}

/// <summary>CAST(x AS type).</summary>
internal sealed record CastExpr(Expr Operand, string TypeName, bool Try = false) : Expr;

/// <summary>EXISTS (subquery).</summary>
internal sealed record Exists(QueryStmt Select, bool Negated) : Expr;

/// <summary>A subquery used as a value.</summary>
internal sealed record ScalarSubquery(QueryStmt Select) : Expr;

/// <summary>A SQL statement.</summary>
/// <summary>IS [NOT] TRUE, FALSE or UNKNOWN. A null <see cref="Value"/> is UNKNOWN.</summary>
internal sealed record TruthTest(Expr Operand, bool? Value, bool Negated) : Expr;

/// <summary>A comparison with ANY, SOME or ALL of a subquery's first column: <c>left op ANY (SELECT ...)</c>.</summary>
internal sealed record Quantified(Expr Left, string Op, bool All, QueryStmt? Select, Expr? Array) : Expr;

/// <summary>An expression with a COLLATE clause, such as <c>name COLLATE NOCASE</c>.</summary>
internal sealed record CollateExpr(Expr Operand, string Collation) : Expr;

/// <summary>A PostgreSQL array subscript, <c>array[index]</c>, 1-based.</summary>
internal sealed record SubscriptExpr(Expr Operand, Expr Index) : Expr;

/// <summary>An array constructor, <c>ARRAY[1, 2]</c>.</summary>
internal sealed record ArrayExpr(IReadOnlyList<Expr> Items) : Expr;

/// <summary>A parenthesised row, <c>(a, b)</c>. A row is an operand of a comparison, IN or OVERLAPS.</summary>
// Explicit is true when the row is written ROW(..).
internal sealed record RowExpr(IReadOnlyList<Expr> Items, bool Explicit = false) : Expr;

internal abstract record Statement;

/// <summary>A query: a SELECT, a set operation, or a WITH clause around a query.</summary>
internal abstract record QueryStmt : Statement;

/// <summary>One item of a select list or RETURNING list. <see cref="Star"/> with a null table means *.</summary>
internal sealed record SelectItem(Expr? Expr, string? Alias, bool Star, string? StarTable, string? Source = null)
{
    /// <summary>The columns * leaves out, from * EXCLUDE (...).</summary>
    public IReadOnlyList<string>? Except { get; init; }
}

/// <summary>Oracle's START WITH and CONNECT BY. A PRIOR column is a reference named "#prior." followed by the column.</summary>
internal sealed record Hierarchy(Expr? StartWith, Expr ConnectBy, bool NoCycle, IReadOnlyList<OrderItem> Siblings);

/// <summary>A write used as a query: a writable common table expression, or Db2's FINAL TABLE.</summary>
internal sealed record WriteQuery(Statement Write) : QueryStmt;

internal sealed record TryStmt(IReadOnlyList<Statement> Try, IReadOnlyList<Statement> Catch) : Statement
{
    /// <summary>PL exception handlers by condition name. When there are any, an error no handler names is raised again.</summary>
    public IReadOnlyList<(IReadOnlyList<string> Conditions, IReadOnlyList<Statement> Body)>? Handlers { get; init; }
}

/// <summary>ORDER BY and LIMIT of an UPDATE or DELETE, which choose the rows it changes.</summary>
internal sealed record RowLimit(IReadOnlyList<OrderItem> OrderBy, Expr Count);

/// <summary>A table, a common table expression or a subquery in FROM or JOIN.</summary>
internal sealed record FromSource(
    string? Table,
    QueryStmt? Subquery,
    string Alias,
    bool Lateral = false,
    JsonTableSpec? JsonTable = null,
    TemporalSpec? SystemTime = null,
    VectorSearchSpec? VectorSearch = null,
    Call? Function = null,
    IReadOnlyList<string>? ColumnAliases = null,
    SampleSpec? Sample = null,
    PivotSpec? Pivot = null,
    UnpivotSpec? Unpivot = null)
{
    /// <summary>FROM ONLY table: the rows of child tables are left out.</summary>
    public bool Only { get; init; }

    /// <summary>A table function's WITH ORDINALITY column.</summary>
    public bool Ordinality { get; init; }

    /// <summary>The column definition list of json_to_record and json_to_recordset.</summary>
    public IReadOnlyList<(string Name, string Type)>? ColumnDefinitions { get; init; }

    /// <summary>True for Oracle's AS OF, so that a table without history is refused.</summary>
    public bool Flashback { get; init; }

    /// <summary>SQLite's INDEXED BY, which fails when the index does not exist.</summary>
    public string? IndexedBy { get; init; }

    public MatchRecognizeSpec? MatchRecognize { get; init; }

    public ModelSpec? Model { get; init; }
}

/// <summary>TABLESAMPLE or SAMPLE: the percentage of rows (or the number, when <see cref="Rows"/>) to keep, with an optional seed.</summary>
internal sealed record SampleSpec(Expr Amount, bool Rows, Expr? Seed);

/// <summary>source PIVOT (aggregate FOR column IN (values)): one column per value.</summary>
internal sealed record PivotSpec(FromSource Input, Call Aggregate, string ForColumn, IReadOnlyList<(Expr Value, string Name)> Values);

/// <summary>source UNPIVOT (value FOR name IN (columns)): one row per non-NULL column value.</summary>
internal sealed record UnpivotSpec(FromSource Input, string ValueColumn, string NameColumn, IReadOnlyList<string> Columns, bool IncludeNulls);

/// <summary>
/// VECTOR_SEARCH(TABLE = table AS alias, COLUMN = column, SIMILAR_TO = vector, METRIC = metric, TOP_N = n): the n rows
/// nearest to the vector, with a distance column.
/// </summary>
internal sealed record VectorSearchSpec(string Table, string Column, Expr SimilarTo, Expr Metric, Expr TopN);

/// <summary>
/// FOR SYSTEM_TIME: Kind is "ALL", "AS OF", "FROM", "BETWEEN" or "CONTAINED IN". From and To are the time arguments that
/// the kind uses (From alone for AS OF).
/// </summary>
internal sealed record TemporalSpec(string Kind, Expr? From, Expr? To);

/// <summary>JSON_TABLE(document, path COLUMNS (name type [PATH 'path'], ...)): one row per element of the array the path selects.</summary>
/// <summary>
/// JSON_TABLE, or OPENJSON with a WITH list (Columns). OPENJSON without a list (OpenJson) returns one row per member or
/// element, with the columns key, value and type.
/// </summary>
internal sealed record JsonTableSpec(Expr Document, Expr Path, IReadOnlyList<JsonTableColumn> Columns, bool OpenJson = false);

/// <summary>One column of JSON_TABLE. The path defaults to the column's name, read as a member of each element.</summary>
internal sealed record JsonTableColumn(string Name, string Type, string? Path)
{
    public bool Ordinality { get; init; }

    public bool Exists { get; init; }

    public JsonOnClause? OnEmpty { get; init; }

    public JsonOnClause? OnError { get; init; }

    /// <summary>The columns of NESTED PATH, whose path is <see cref="Path"/>.</summary>
    public IReadOnlyList<JsonTableColumn>? Nested { get; init; }
}

/// <summary>NULL, ERROR or DEFAULT value ON EMPTY or ON ERROR.</summary>
internal sealed record JsonOnClause(string Kind, Expr? Value);

/// <summary>
/// A join. <see cref="Kind"/> is INNER, LEFT, RIGHT, FULL or CROSS. <see cref="Using"/> holds the columns of a USING
/// clause; <see cref="Natural"/> joins on every column name the two sides share.
/// </summary>
internal sealed record JoinClause(string Kind, FromSource Source, Expr? On, IReadOnlyList<string>? Using = null, bool Natural = false);

/// <summary>One ORDER BY term. A null <see cref="NullsFirst"/> keeps the dialect's default placement of NULL.</summary>
internal sealed record OrderItem(Expr Expr, bool Descending, bool? NullsFirst = null);

/// <summary>A SELECT statement.</summary>
internal sealed record SelectStmt(
    bool Distinct,
    IReadOnlyList<SelectItem> Items,
    FromSource? From,
    IReadOnlyList<JoinClause> Joins,
    Expr? Where,
    IReadOnlyList<Expr> GroupBy,
    Expr? Having,
    IReadOnlyList<OrderItem> OrderBy,
    Expr? Limit,
    Expr? Offset,
    // DISTINCT ON (expressions): the first row of each set of equal values, in ORDER BY order (PostgreSQL).
    IReadOnlyList<Expr>? DistinctOn = null,
    // GROUP BY ROLLUP, CUBE or GROUPING SETS: each inner list is one grouping set. GroupBy then holds every expression.
    IReadOnlyList<IReadOnlyList<Expr>>? GroupingSets = null,
    // FETCH FIRST n ROWS WITH TIES: the rows that tie the last row of the limit are kept too.
    bool WithTies = false,
    // FOR UPDATE, FOR SHARE, with NOWAIT or SKIP LOCKED: "UPDATE", "SHARE", and the wait mode as a suffix ("" , " NOWAIT", " SKIP LOCKED").
    string? Locking = null,
    // TOP n PERCENT: the limit is a percentage of the rows.
    bool TopPercent = false) : QueryStmt
{
    public Hierarchy? Hierarchy { get; init; }

    /// <summary>MySQL's SQL_CALC_FOUND_ROWS: FOUND_ROWS() then counts the rows without the LIMIT.</summary>
    public bool CalcFoundRows { get; init; }

    /// <summary>MySQL's WITH ROLLUP lists each subtotal after its rows.</summary>
    public bool RollupOrder { get; init; }
}

/// <summary>SELECT ... FOR JSON PATH | AUTO [, ROOT(name)] [, INCLUDE_NULL_VALUES] [, WITHOUT_ARRAY_WRAPPER].</summary>
internal sealed record ForJsonStmt(QueryStmt Query, string? Root, bool IncludeNulls, bool WithoutArrayWrapper) : QueryStmt;

/// <summary>EXPLAIN [QUERY PLAN] statement: describes how the statement reads its tables, without running it.</summary>
internal sealed record ExplainStmt(Statement Target) : QueryStmt;

/// <summary>A statement that has no effect in the engine, such as GRANT, VACUUM, ANALYZE or SET.</summary>
internal sealed record NoOpStmt(string Kind) : Statement;

/// <summary>
/// A set operation: UNION, INTERSECT or EXCEPT, with ALL or distinct rows. ORDER BY and LIMIT apply to the whole result.
/// </summary>
internal sealed record SetOpStmt(
    QueryStmt Left,
    string Kind,
    bool All,
    QueryStmt Right,
    IReadOnlyList<OrderItem> OrderBy,
    Expr? Limit,
    Expr? Offset) : QueryStmt;

/// <summary>One common table expression: name, optional column names and its query.</summary>
internal sealed record CteDef(string Name, IReadOnlyList<string>? Columns, QueryStmt Query);

/// <summary>WITH [RECURSIVE] cte, ... followed by a query that may read the common table expressions.</summary>
internal sealed record WithStmt(IReadOnlyList<CteDef> Ctes, bool Recursive, QueryStmt Body) : QueryStmt;

/// <summary>ON CONFLICT [(target)] DO NOTHING, or DO UPDATE SET ... [WHERE ...]. A null target matches any unique key.</summary>
internal sealed record UpsertClause(
    IReadOnlyList<string>? Target,
    bool DoNothing,
    IReadOnlyList<(string Column, Expr Value)> Sets,
    Expr? Where)
{
    /// <summary>PostgreSQL's ON CONFLICT ON CONSTRAINT name, which names the target instead of its columns.</summary>
    public string? Constraint { get; init; }
}

/// <summary>
/// INSERT INTO table (columns) VALUES (...), (...) or a query, with ON CONFLICT or OR IGNORE, and RETURNING.
/// <see cref="IgnoreConflicts"/> is INSERT OR IGNORE.
/// </summary>
internal sealed record InsertStmt(
    string Table,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<Expr>> Rows,
    IReadOnlyList<SelectItem>? Returning,
    QueryStmt? Query = null,
    UpsertClause? Upsert = null,
    bool IgnoreConflicts = false,
    bool ReplaceConflicts = false) : Statement
{
    /// <summary>The WHERE clauses of the views written through WITH CHECK OPTION, over the columns of <see cref="Table"/>.</summary>
    public IReadOnlyList<Expr>? ViewChecks { get; init; }

    /// <summary>True when a view above has CASCADED CHECK OPTION, so every view below is checked too.</summary>
    public bool CascadeChecks { get; init; }

    /// <summary>SQLite's INSERT OR FAIL or INSERT OR ROLLBACK: "FAIL" or "ROLLBACK"; null for the other actions.</summary>
    public string? ConflictAction { get; init; }
}

/// <summary>UPDATE table SET column = value, ... [WHERE ...] [RETURNING ...].</summary>
internal sealed record UpdateStmt(
    string Table,
    string? Alias,
    IReadOnlyList<(string Column, Expr Value)> Sets,
    Expr? Where,
    IReadOnlyList<SelectItem>? Returning,
    FromItems? From = null) : Statement
{
    public RowLimit? RowLimit { get; init; }

    /// <summary>SQLite's conflict action: "IGNORE" (UPDATE OR IGNORE), "REPLACE", "ABORT", "FAIL" or "ROLLBACK"; null when the statement has none.</summary>
    public string? ConflictAction { get; init; }

    /// <summary>MySQL's UPDATE t1, t2 or UPDATE t1 JOIN t2: <see cref="From"/> holds every table, the written ones too.</summary>
    public bool Joined { get; init; }

    /// <summary>The table or alias written before each SET column, or null. One per item of <see cref="Sets"/> when set.</summary>
    public IReadOnlyList<string?>? SetQualifiers { get; init; }

    /// <inheritdoc cref="InsertStmt.ViewChecks"/>
    public IReadOnlyList<Expr>? ViewChecks { get; init; }

    /// <inheritdoc cref="InsertStmt.CascadeChecks"/>
    public bool CascadeChecks { get; init; }

    public string? IndexedBy { get; init; }
}

/// <summary>DELETE FROM table [USING ...] [WHERE ...] [RETURNING ...].</summary>
internal sealed record DeleteStmt(string Table, string? Alias, Expr? Where, IReadOnlyList<SelectItem>? Returning, FromItems? Using = null) : Statement
{
    public RowLimit? RowLimit { get; init; }

    /// <summary>
    /// The tables a multi-table DELETE removes rows from, named by table or alias, when <see cref="Using"/> holds every
    /// table. Null for an ordinary DELETE.
    /// </summary>
    public IReadOnlyList<string>? Targets { get; init; }

    public string? IndexedBy { get; init; }
}

/// <summary>The tables after FROM (UPDATE ... FROM, or DELETE ... USING): the first table and the joins that follow it.</summary>
internal sealed record FromItems(FromSource First, IReadOnlyList<JoinClause> Joins);

/// <summary>
/// One WHEN clause of a MERGE. <see cref="Action"/> is UPDATE, DELETE or INSERT. An UPDATE uses <see cref="Sets"/>; an
/// INSERT uses <see cref="Columns"/> (null when the clause lists none) and <see cref="Values"/>.
/// </summary>
internal sealed record MergeClause(
    bool Matched,
    Expr? Condition,
    string Action,
    IReadOnlyList<(string Column, Expr Value)> Sets,
    IReadOnlyList<string>? Columns,
    IReadOnlyList<Expr> Values,
    // WHEN NOT MATCHED BY SOURCE: a target row that no source row matches.
    bool BySource = false);

/// <summary>MERGE INTO target USING source ON condition WHEN ...</summary>
internal sealed record MergeStmt(FromSource Target, FromSource Source, Expr On, IReadOnlyList<MergeClause> Clauses, IReadOnlyList<SelectItem>? Returning = null) : Statement;

/// <summary>WITH [RECURSIVE] ... followed by a write statement, which may read the common table expressions.</summary>
internal sealed record WithWriteStmt(IReadOnlyList<CteDef> Ctes, bool Recursive, Statement Body) : Statement;

/// <summary>CREATE TABLE [IF NOT EXISTS]. The definition holds the compiled check expressions.</summary>
internal sealed record CreateTableStmt(TableDef Definition, bool IfNotExists) : Statement
{
    public IReadOnlyList<LikeClause> Like { get; init; } = [];
}

/// <summary>LIKE another table. Position is the number of columns written before it.</summary>
internal sealed record LikeClause(string Source, int Position, bool Defaults, bool Identity, bool Generated, bool Constraints, bool Indexes);

/// <summary>CREATE [UNIQUE] INDEX [IF NOT EXISTS] name ON table (columns) [WHERE filter].</summary>
internal sealed record CreateIndexStmt(IndexDef Definition, string Table, bool IfNotExists) : Statement;

/// <summary>DROP TABLE [IF EXISTS] name.</summary>
internal sealed record DropTableStmt(string Table, bool IfExists) : Statement
{
    /// <summary>Oracle's PURGE: the table does not go to the recycle bin.</summary>
    public bool Purge { get; init; }
}

/// <summary>DROP INDEX [IF EXISTS] name.</summary>
internal sealed record SummarizeStmt(string Table) : QueryStmt;

internal sealed record DropIndexStmt(string Name, bool IfExists) : Statement;

/// <summary>An expression index or an EXCLUDE constraint.</summary>
internal sealed record AddExclusionAction(CreateExclusionStmt Create) : AlterAction;

/// <summary>An expression index or an EXCLUDE constraint.</summary>
internal sealed record CreateExclusionStmt(ExclusionDef Definition, bool IfNotExists) : Statement;

/// <summary>A temporary table: <see cref="Create"/> makes it, and it belongs to the connection.</summary>
internal sealed record CreateTempStmt(Statement Create, string Name, string OnCommit, bool IfNotExists) : Statement;

/// <summary>ALTER INDEX name RENAME TO new_name. The index keeps its table, columns and rules.</summary>
internal sealed record RenameIndexStmt(string Name, string NewName) : Statement;

/// <summary>ALTER TABLE name action [, action ...]. The actions run in order, and the statement fails as a whole if one fails.</summary>
internal sealed record AlterTableStmt(string Table, IReadOnlyList<AlterAction> Actions) : Statement
{
    public bool IfExists { get; init; }
}

/// <summary>One change of an ALTER TABLE statement.</summary>
internal abstract record AlterAction;

/// <summary>ADD [COLUMN] [IF NOT EXISTS] column. Existing rows take the column's default, or NULL.</summary>
internal sealed record AddColumnAction(ColumnDef Column, bool IfNotExists) : AlterAction;

/// <summary>DROP [COLUMN] [IF EXISTS] column.</summary>
internal sealed record DropColumnAction(string Column, bool IfExists) : AlterAction
{
    public bool Cascade { get; init; }
}

/// <summary>RENAME [COLUMN] from TO to.</summary>
internal sealed record RenameColumnAction(string From, string To) : AlterAction;

/// <summary>RENAME TO name.</summary>
internal sealed record RenameTableAction(string To) : AlterAction;

/// <summary>RENAME INDEX from TO to (MySQL and MariaDB form of an index rename inside ALTER TABLE).</summary>
internal sealed record RenameIndexAction(string From, string To) : AlterAction;

/// <summary>ALTER COLUMN column SET NOT NULL, or DROP NOT NULL when <see cref="NotNull"/> is false.</summary>
internal sealed record SetNotNullAction(string Column, bool NotNull) : AlterAction
{
    /// <summary>MySQL's MODIFY leaves a primary key column NOT NULL whatever it says.</summary>
    public bool KeepPrimaryKey { get; init; }

    /// <summary>True when ALTER DOMAIN asks for the change.</summary>
    public bool FromDomain { get; init; }
}

internal sealed record ColumnIdentityAction(string Column, bool Identity) : AlterAction;

/// <summary>The next generated number of the table's identity column.</summary>
internal sealed record RestartIdentityAction(long Next) : AlterAction;

internal sealed record RenameConstraintAction(string From, string To) : AlterAction;

internal sealed record NoChangeAction : AlterAction;

internal sealed record AlterSchemaStmt(string Schema, string? RenameTo, string? Transfer) : Statement;

internal sealed record AlterPolicyStmt(string Name, string Table) : Statement
{
    public string? NewName { get; init; }

    public IReadOnlyList<string>? Roles { get; init; }

    public Expr? Using { get; init; }

    public string? UsingSql { get; init; }

    public Expr? Check { get; init; }

    public string? CheckSql { get; init; }
}

internal sealed record PredicateChange(string Verb, SecurityPredicate Predicate);

internal sealed record SecurityPolicyStmt(string Name, bool Create, IReadOnlyList<PredicateChange> Changes, bool? State) : Statement;

internal sealed record DropSecurityPolicyStmt(string Name, bool IfExists) : Statement;

internal sealed record SessionContextStmt(Expr Key, Expr Value, Expr? ReadOnly) : Statement;

/// <summary>ALTER COLUMN column SET DEFAULT expr, or DROP DEFAULT when <see cref="Default"/> is null.</summary>
internal sealed record SetDefaultAction(string Column, Expr? Default, string? DefaultSql) : AlterAction
{
    /// <summary>SQL Server's name for the default constraint.</summary>
    public string? ConstraintName { get; init; }
}

/// <summary>
/// ALTER COLUMN column [SET DATA] TYPE type. Existing values are converted to the new type. The SQL Server form also sets
/// <see cref="NotNull"/>; it is null when the statement leaves nullability alone.
/// </summary>
internal sealed record SetTypeAction(string Column, string TypeText, bool? NotNull) : AlterAction
{
    /// <summary>The USING expression that converts each row.</summary>
    public Expr? Using { get; init; }
}

/// <summary>ADD [CONSTRAINT name] FOREIGN KEY ... REFERENCES ...</summary>
internal sealed record AddForeignKeyAction(ForeignKeyDef Key) : AlterAction;

/// <summary>ADD [CONSTRAINT name] UNIQUE (columns). The unique index is named after the constraint.</summary>
internal sealed record AddUniqueAction(IndexDef Index) : AlterAction;

/// <summary>ADD INDEX | KEY name (columns) (MySQL and MariaDB). The index may be unique, as in ADD UNIQUE KEY.</summary>
internal sealed record AddIndexAction(IndexDef Index) : AlterAction;

/// <summary>DROP INDEX | KEY name (MySQL and MariaDB). Drops a plain index or a unique one, and fails if it is missing unless <see cref="IfExists"/>.</summary>
internal sealed record DropIndexAction(string Name, bool IfExists) : AlterAction;

/// <summary>ADD [CONSTRAINT name] CHECK (expr).</summary>
internal sealed record AddCheckAction(CheckDef Check) : AlterAction;

/// <summary>ADD PRIMARY KEY (columns). A table has at most one.</summary>
internal sealed record AddPrimaryKeyAction(string[] Columns) : AlterAction
{
    public KeyTiming Timing { get; init; }
}

/// <summary>DROP CONSTRAINT [IF EXISTS] name: a foreign key, unique constraint or check constraint.</summary>
internal sealed record DropConstraintAction(string Name, bool IfExists) : AlterAction;

/// <summary>DROP PRIMARY KEY.</summary>
internal sealed record DropPrimaryKeyAction : AlterAction;

/// <summary>CREATE SEQUENCE. The start and increment default to 1, as in the standard.</summary>
internal sealed record CreateSequenceStmt(string Name, long Start, long Increment, bool IfNotExists, long? Minimum = null, long? Maximum = null, bool Cycle = false) : Statement;

/// <summary>ALTER SEQUENCE name RESTART [WITH n] [INCREMENT BY n].</summary>
internal sealed record AlterSequenceStmt(string Name, long? Restart, long? Increment) : Statement
{
    public SequenceOptions Options { get; init; } = new();
}

internal sealed record DropSequenceStmt(string Name, bool IfExists) : Statement;

/// <summary>TRUNCATE TABLE. <see cref="RestartIdentity"/> resets the table's generated-key counter.</summary>
internal sealed record TruncateStmt(string Table, bool RestartIdentity, bool Cascade = false) : Statement;

/// <summary>CREATE [OR REPLACE] VIEW name [(columns)] AS query.</summary>
internal sealed record CreateViewStmt(string Name, string[]? Columns, QueryStmt Query, string Sql, bool OrReplace) : Statement
{
    /// <summary>"LOCAL" or "CASCADED" for WITH CHECK OPTION; null without it.</summary>
    public string? CheckOption { get; init; }
}

internal sealed record DropViewStmt(string Name, bool IfExists) : Statement;

/// <summary>CREATE MATERIALIZED VIEW name AS query: a table holding the query's rows until the next REFRESH.</summary>
internal sealed record CreateMaterializedViewStmt(string Name, QueryStmt Query, bool IfNotExists, string Sql) : Statement;

internal sealed record RefreshMaterializedViewStmt(string Name) : Statement;

/// <summary>CREATE TABLE name AS query, or SELECT ... INTO name.</summary>
internal sealed record CreateTableAsStmt(string Name, QueryStmt Query, bool IfNotExists) : Statement;

/// <summary>CREATE TYPE name AS ENUM (...) or CREATE DOMAIN name AS type [...].</summary>
internal sealed record CreateTypeStmt(UserTypeDef Definition) : Statement;

/// <summary>DROP TYPE, DOMAIN, FUNCTION or MATERIALIZED VIEW. <see cref="Kind"/> is the word after DROP.</summary>
internal sealed record DropObjectStmt(string Kind, string Name, bool IfExists) : Statement;

/// <summary>CREATE [OR REPLACE] FUNCTION name(parameters) RETURNS type, with a body that is one expression or query.</summary>
internal sealed record CreateFunctionStmt(string Name, IReadOnlyList<string> Parameters, string Body, string Sql, bool OrReplace) : Statement
{
    public IReadOnlyList<Expr?>? Defaults { get; init; }

    public IReadOnlyList<string>? Columns { get; init; }
}

/// <summary>CREATE [OR REPLACE] PROCEDURE name (parameters) AS body.</summary>
internal sealed record CreateProcedureStmt(string Name, IReadOnlyList<ProcedureParam> Params, IReadOnlyList<Statement> Body, string Sql, bool OrReplace) : Statement;

internal sealed record DropProcedureStmt(string Name, bool IfExists) : Statement;

/// <summary>EXEC or CALL. Each argument is positional (Name is null) or named (@name = value).</summary>
internal sealed record ExecStmt(string Name, IReadOnlyList<(string? Name, Expr Value)> Args, IReadOnlySet<int>? OutputArgs = null) : Statement
{
    /// <summary>The variable that EXEC @variable = procedure stores the procedure's RETURN value in, or null.</summary>
    public string? ReturnTarget { get; init; }
}

/// <summary>SQL Server's OUTPUT list, whose items read the rows of the inserted and deleted pseudo-tables.</summary>
internal sealed class OutputList : List<SelectItem>;

internal sealed record DeclareStmt(IReadOnlyList<(string Name, string Type, Expr? Value)> Variables) : Statement;

internal sealed record SetVariableStmt(string Name, Expr Value) : Statement;

/// <summary>SET NEW.column = expression, in a BEFORE trigger.</summary>
internal sealed record SetRowStmt(string Column, Expr Value) : Statement;

/// <summary>SELECT @a = expression, ... : assigns the values of the last row to variables.</summary>
internal sealed record AssignSelectStmt(IReadOnlyList<string> Names, QueryStmt Query) : Statement;

internal sealed record IfStmt(Expr Condition, Statement Then, Statement? Else) : Statement;

internal sealed record WhileStmt(Expr Condition, Statement Body) : Statement;

internal sealed record BlockStmt(IReadOnlyList<Statement> Statements) : Statement;

/// <summary>BREAK, CONTINUE or RETURN.</summary>
internal sealed record FlowStmt(string Kind) : Statement
{
    /// <summary>The loop to leave or continue; null for the innermost one.</summary>
    public string? Label { get; init; }

    public Expr? When { get; init; }
}

/// <summary>RETURN value, in a function written as a block.</summary>
internal sealed record ReturnStmt(Expr Value) : Statement;

/// <summary>FOR variable IN from..to LOOP.</summary>
internal sealed record ForRangeStmt(string Variable, Expr From, Expr To, bool Reverse, Statement Body) : Statement;

/// <summary>FOR record IN query LOOP: the body reads record.column.</summary>
internal sealed record ForQueryStmt(string Record, QueryStmt Query, Statement Body) : Statement;

/// <summary>LOOP, or REPEAT ... UNTIL condition.</summary>
internal sealed record LoopStmt(Statement Body, Expr? Until) : Statement;

/// <summary>Dynamic SQL: the text is computed and then run. Args are the named parameters of sp_executesql.</summary>
internal sealed record DynamicStmt(Expr Sql, IReadOnlyList<(string Name, Expr Value)> Args, IReadOnlyList<string>? Into) : Statement;

/// <summary>SQL Server's OUTPUT ... INTO table: the rows the write returns are inserted into another table.</summary>
internal sealed record OutputIntoStmt(Statement Write, string Table, IReadOnlyList<string>? Columns) : Statement;

internal sealed record CreateXmlSchemaStmt(string Name, Expr Schema, string Sql) : Statement;

/// <summary>COPY table or query TO a file, or COPY table FROM a file.</summary>
internal sealed record CopyStmt(string? Table, IReadOnlyList<string>? Columns, QueryStmt? Query, bool From, string Path, bool Csv, bool Header, char Delimiter) : Statement
{
    /// <summary>Lines at the start of the file that are not loaded.</summary>
    public int Skip { get; init; }

    /// <summary>IGNORE or REPLACE: what happens to a row whose key is taken.</summary>
    public string? Conflict { get; init; }

    /// <summary>Whether backslash escapes are read; null means only in the text format.</summary>
    public bool? Escapes { get; init; }

    /// <summary>Whether an empty unquoted field is NULL; null means only in the CSV format.</summary>
    public bool? EmptyIsNull { get; init; }
}

internal sealed record CreatePropertyGraphStmt(PropertyGraphDef Definition) : Statement;

/// <summary>PL/pgSQL's RETURN QUERY, and RETURN NEXT with an expression or with the output variables.</summary>
internal sealed record ReturnRowsStmt(QueryStmt? Query, Expr? Value) : Statement;

internal sealed record CreateFtsStmt(CreateTableStmt Table, FtsDef Definition) : Statement;

internal sealed record AppendOnlyStmt(string Table, string Sql) : Statement;

/// <summary>The variables of a package body, and an assignment to one of them.</summary>
internal sealed record PackageVariablesStmt(string Package, IReadOnlyList<(string Name, Expr? Default)> Variables) : Statement
{
    public PackageSymbols? Symbols { get; init; }

    public IReadOnlyList<string> Members { get; init; } = [];

    public IReadOnlyList<Statement> Init { get; init; } = [];

    public bool NeedsContext { get; init; }
}

internal sealed record PackageSetStmt(string Name, Expr Value) : Statement;

internal sealed record RoleStmt(string Name, bool Create) : Statement
{
    public bool IfNotExists { get; init; }

    public bool Login { get; init; }

    public bool? Superuser { get; init; }

    public bool? BypassRls { get; init; }

    public IReadOnlyList<string>? MemberOf { get; init; }
}

internal sealed record DropRoleStmt(IReadOnlyList<string> Names, bool IfExists) : Statement;

internal sealed record MembershipStmt(IReadOnlyList<string> Roles, IReadOnlyList<string> Members, bool Grant) : Statement;

internal sealed record PermissionStmt(IReadOnlyList<string> Privileges, IReadOnlyList<string> Objects, IReadOnlyList<string> Grantees, bool Grant) : Statement
{
    /// <summary>SQL Server's DENY.</summary>
    public bool Deny { get; init; }

    public PermissionKind Kind { get; init; }

    /// <summary>The column list of each privilege, null where it has none; null when no privilege has one.</summary>
    public IReadOnlyList<string[]?>? Columns { get; init; }
}

internal sealed record CreatePolicyStmt(PolicyDef Definition) : Statement;

internal sealed record DropPolicyStmt(string Name, string Table, bool IfExists) : Statement;

internal sealed record RowSecurityStmt(string Table, bool Enable) : Statement;

/// <summary>SET ROLE, or SET SESSION AUTHORIZATION when Authorization is true; a null role goes back.</summary>
internal sealed record SetRoleStmt(string? Role, bool Authorization) : Statement;

internal sealed record SetSettingStmt(string Name, Expr Value, bool Local) : Statement;

internal sealed record LabelStmt(string Label, Statement Loop) : Statement;

internal sealed record DeclareCursorStmt(string Name, QueryStmt? Query) : Statement
{
    public IReadOnlyList<string> Parameters { get; init; } = [];

    /// <summary>SCROLL or NO SCROLL; null is the dialect's default.</summary>
    public bool? Scroll { get; init; }

    /// <summary>WITH HOLD: the cursor outlives its transaction.</summary>
    public bool Hold { get; init; }

    /// <summary>PostgreSQL's top-level DECLARE, which also opens the cursor.</summary>
    public bool Open { get; init; }
}

/// <summary>OPEN, CLOSE or DEALLOCATE of a cursor.</summary>
internal sealed record CursorStmt(string Kind, string Name) : Statement
{
    public IReadOnlyList<Expr> Args { get; init; } = [];

    /// <summary>OPEN name FOR query.</summary>
    public QueryStmt? Query { get; init; }
}

internal sealed record FetchStmt(string Cursor, IReadOnlyList<string> Into) : Statement
{
    public bool Bulk { get; init; }

    public string Direction { get; init; } = "NEXT";

    /// <summary>The position of ABSOLUTE and RELATIVE, or the rows of FORWARD and BACKWARD; null is one.</summary>
    public Expr? Count { get; init; }

    public bool All { get; init; }

    /// <summary>MOVE: positions the cursor and returns nothing.</summary>
    public bool Move { get; init; }

    /// <summary>PL/SQL's BULK COLLECT ... LIMIT.</summary>
    public Expr? Limit { get; init; }
}

/// <summary>MySQL's DECLARE CONTINUE HANDLER FOR NOT FOUND statement.</summary>
internal sealed record HandlerStmt(Statement Handler) : Statement;

/// <summary>SELECT ... INTO variables.</summary>
internal sealed record SelectIntoStmt(IReadOnlyList<string> Names, QueryStmt Query) : Statement
{
    /// <summary>BULK COLLECT INTO: each variable receives a collection of all the values of its column.</summary>
    public bool Bulk { get; init; }

    /// <summary>PL/pgSQL's INTO STRICT: the query must return exactly one row.</summary>
    public bool Strict { get; init; }
}

/// <summary>THROW, RAISERROR or SIGNAL: the statement fails with the message.</summary>
internal sealed record RaiseStmt(Expr? Message) : Statement
{
    /// <summary>The exception condition raised, such as division_by_zero or a declared exception.</summary>
    public string? Condition { get; init; }
}

/// <summary>CREATE [OR REPLACE] TRIGGER, with the parsed definition.</summary>
internal sealed record CreateTriggerStmt(TriggerDef Definition, bool OrReplace) : Statement;

internal sealed record DropTriggerStmt(string Name, string? Table, bool IfExists) : Statement;

/// <summary>BEGIN, COMMIT, ROLLBACK, ROLLBACK TO, SAVEPOINT or RELEASE. <see cref="Kind"/> is the normalised keyword.</summary>
internal sealed record TransactionStmt(string Kind, string? Name, string? Isolation) : Statement;

/// <summary>PRAGMA name [= value]. A null <see cref="Value"/> reads the pragma.</summary>
internal sealed record PragmaStmt(string Name, object? Value) : Statement;
