namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>An SQL expression.</summary>
internal abstract record Expr;

/// <summary>A constant. <see cref="Value"/> is null for NULL.</summary>
internal sealed record Literal(object? Value) : Expr;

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
internal sealed record WindowFrame(bool Rows, WindowFrameBound Start, WindowFrameBound End);

/// <summary>
/// A function call with an OVER clause. Compared by reference: each occurrence in the query is computed once per query.
/// A null <see cref="Frame"/> is the default frame.
/// </summary>
internal sealed record WindowCall(Call Function, IReadOnlyList<Expr> PartitionBy, IReadOnlyList<OrderItem> OrderBy, WindowFrame? Frame) : Expr;

/// <summary>CAST(x AS type).</summary>
internal sealed record CastExpr(Expr Operand, string TypeName) : Expr;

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

/// <summary>A parenthesised row, <c>(a, b)</c>. A row is only an operand of OVERLAPS.</summary>
internal sealed record RowExpr(IReadOnlyList<Expr> Items) : Expr;

internal abstract record Statement;

/// <summary>A query: a SELECT, a set operation, or a WITH clause around a query.</summary>
internal abstract record QueryStmt : Statement;

/// <summary>One item of a select list or RETURNING list. <see cref="Star"/> with a null table means *.</summary>
internal sealed record SelectItem(Expr? Expr, string? Alias, bool Star, string? StarTable, string? Source = null);

/// <summary>A table, a common table expression or a subquery in FROM or JOIN.</summary>
internal sealed record FromSource(
    string? Table,
    QueryStmt? Subquery,
    string Alias,
    bool Lateral = false,
    JsonTableSpec? JsonTable = null,
    TemporalSpec? SystemTime = null,
    VectorSearchSpec? VectorSearch = null);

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
internal sealed record JsonTableColumn(string Name, string Type, string? Path);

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
    string? Locking = null) : QueryStmt;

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
    Expr? Where);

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
    bool ReplaceConflicts = false) : Statement;

/// <summary>UPDATE table SET column = value, ... [WHERE ...] [RETURNING ...].</summary>
internal sealed record UpdateStmt(
    string Table,
    string? Alias,
    IReadOnlyList<(string Column, Expr Value)> Sets,
    Expr? Where,
    IReadOnlyList<SelectItem>? Returning,
    FromItems? From = null) : Statement;

/// <summary>DELETE FROM table [USING ...] [WHERE ...] [RETURNING ...].</summary>
internal sealed record DeleteStmt(string Table, string? Alias, Expr? Where, IReadOnlyList<SelectItem>? Returning, FromItems? Using = null) : Statement;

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
internal sealed record CreateTableStmt(TableDef Definition, bool IfNotExists) : Statement;

/// <summary>CREATE [UNIQUE] INDEX [IF NOT EXISTS] name ON table (columns) [WHERE filter].</summary>
internal sealed record CreateIndexStmt(IndexDef Definition, string Table, bool IfNotExists) : Statement;

/// <summary>DROP TABLE [IF EXISTS] name.</summary>
internal sealed record DropTableStmt(string Table, bool IfExists) : Statement;

/// <summary>DROP INDEX [IF EXISTS] name.</summary>
internal sealed record DropIndexStmt(string Name, bool IfExists) : Statement;

/// <summary>ALTER INDEX name RENAME TO new_name. The index keeps its table, columns and rules.</summary>
internal sealed record RenameIndexStmt(string Name, string NewName) : Statement;

/// <summary>ALTER TABLE name action [, action ...]. The actions run in order, and the statement fails as a whole if one fails.</summary>
internal sealed record AlterTableStmt(string Table, IReadOnlyList<AlterAction> Actions) : Statement;

/// <summary>One change of an ALTER TABLE statement.</summary>
internal abstract record AlterAction;

/// <summary>ADD [COLUMN] [IF NOT EXISTS] column. Existing rows take the column's default, or NULL.</summary>
internal sealed record AddColumnAction(ColumnDef Column, bool IfNotExists) : AlterAction;

/// <summary>DROP [COLUMN] [IF EXISTS] column.</summary>
internal sealed record DropColumnAction(string Column, bool IfExists) : AlterAction;

/// <summary>RENAME [COLUMN] from TO to.</summary>
internal sealed record RenameColumnAction(string From, string To) : AlterAction;

/// <summary>RENAME TO name.</summary>
internal sealed record RenameTableAction(string To) : AlterAction;

/// <summary>RENAME INDEX from TO to (MySQL and MariaDB form of an index rename inside ALTER TABLE).</summary>
internal sealed record RenameIndexAction(string From, string To) : AlterAction;

/// <summary>ALTER COLUMN column SET NOT NULL, or DROP NOT NULL when <see cref="NotNull"/> is false.</summary>
internal sealed record SetNotNullAction(string Column, bool NotNull) : AlterAction;

/// <summary>ALTER COLUMN column SET DEFAULT expr, or DROP DEFAULT when <see cref="Default"/> is null.</summary>
internal sealed record SetDefaultAction(string Column, Expr? Default, string? DefaultSql) : AlterAction;

/// <summary>
/// ALTER COLUMN column [SET DATA] TYPE type. Existing values are converted to the new type. The SQL Server form also sets
/// <see cref="NotNull"/>; it is null when the statement leaves nullability alone.
/// </summary>
internal sealed record SetTypeAction(string Column, string TypeText, bool? NotNull) : AlterAction;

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
internal sealed record AddPrimaryKeyAction(string[] Columns) : AlterAction;

/// <summary>DROP CONSTRAINT [IF EXISTS] name: a foreign key, unique constraint or check constraint.</summary>
internal sealed record DropConstraintAction(string Name, bool IfExists) : AlterAction;

/// <summary>CREATE SEQUENCE. The start and increment default to 1, as in the standard.</summary>
internal sealed record CreateSequenceStmt(string Name, long Start, long Increment, bool IfNotExists) : Statement;

internal sealed record DropSequenceStmt(string Name, bool IfExists) : Statement;

/// <summary>TRUNCATE TABLE. <see cref="RestartIdentity"/> resets the table's generated-key counter.</summary>
internal sealed record TruncateStmt(string Table, bool RestartIdentity) : Statement;

/// <summary>CREATE [OR REPLACE] VIEW name [(columns)] AS query.</summary>
internal sealed record CreateViewStmt(string Name, string[]? Columns, QueryStmt Query, string Sql, bool OrReplace) : Statement;

internal sealed record DropViewStmt(string Name, bool IfExists) : Statement;

/// <summary>CREATE [OR REPLACE] PROCEDURE name (parameters) AS body.</summary>
internal sealed record CreateProcedureStmt(string Name, IReadOnlyList<ProcedureParam> Params, IReadOnlyList<Statement> Body, string Sql, bool OrReplace) : Statement;

internal sealed record DropProcedureStmt(string Name, bool IfExists) : Statement;

/// <summary>EXEC or CALL. Each argument is positional (Name is null) or named (@name = value).</summary>
internal sealed record ExecStmt(string Name, IReadOnlyList<(string? Name, Expr Value)> Args) : Statement;

/// <summary>CREATE [OR REPLACE] TRIGGER, with the parsed definition.</summary>
internal sealed record CreateTriggerStmt(TriggerDef Definition, bool OrReplace) : Statement;

internal sealed record DropTriggerStmt(string Name, string? Table, bool IfExists) : Statement;

/// <summary>BEGIN, COMMIT, ROLLBACK, ROLLBACK TO, SAVEPOINT or RELEASE. <see cref="Kind"/> is the normalised keyword.</summary>
internal sealed record TransactionStmt(string Kind, string? Name, string? Isolation) : Statement;

/// <summary>PRAGMA name [= value]. A null <see cref="Value"/> reads the pragma.</summary>
internal sealed record PragmaStmt(string Name, object? Value) : Statement;
