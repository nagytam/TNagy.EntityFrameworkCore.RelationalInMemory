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
internal sealed record InExpr(Expr Operand, IReadOnlyList<Expr>? Items, SelectStmt? Subquery, bool Negated) : Expr;

/// <summary>x BETWEEN low AND high.</summary>
internal sealed record Between(Expr Operand, Expr Low, Expr High, bool Negated) : Expr;

/// <summary>x LIKE pattern [ESCAPE escape].</summary>
/// <summary>A pattern match. Kind is LIKE, ILIKE, GLOB, SIMILAR, REGEXP (case-sensitive search) or REGEXP_CI (case-insensitive search).</summary>
internal sealed record Like(Expr Operand, Expr Pattern, Expr? Escape, bool Negated, string Kind = "LIKE") : Expr;

/// <summary>CASE [operand] WHEN ... THEN ... [ELSE ...] END.</summary>
internal sealed record CaseExpr(Expr? Operand, IReadOnlyList<(Expr When, Expr Then)> Whens, Expr? Else) : Expr;

/// <summary>A function call. <see cref="Star"/> is true for COUNT(*).</summary>
internal sealed record Call(string Name, IReadOnlyList<Expr> Args, bool Distinct, bool Star) : Expr;

/// <summary>CAST(x AS type).</summary>
internal sealed record CastExpr(Expr Operand, string TypeName) : Expr;

/// <summary>EXISTS (subquery).</summary>
internal sealed record Exists(SelectStmt Select, bool Negated) : Expr;

/// <summary>A subquery used as a value.</summary>
internal sealed record ScalarSubquery(SelectStmt Select) : Expr;

/// <summary>A SQL statement.</summary>
/// <summary>IS [NOT] TRUE, FALSE or UNKNOWN. A null <see cref="Value"/> is UNKNOWN.</summary>
internal sealed record TruthTest(Expr Operand, bool? Value, bool Negated) : Expr;

/// <summary>A comparison with ANY, SOME or ALL of a subquery's first column: <c>left op ANY (SELECT ...)</c>.</summary>
internal sealed record Quantified(Expr Left, string Op, bool All, SelectStmt? Select, Expr? Array) : Expr;

/// <summary>An expression with a COLLATE clause, such as <c>name COLLATE NOCASE</c>.</summary>
internal sealed record CollateExpr(Expr Operand, string Collation) : Expr;

/// <summary>A PostgreSQL array subscript, <c>array[index]</c>, 1-based.</summary>
internal sealed record SubscriptExpr(Expr Operand, Expr Index) : Expr;

/// <summary>An array constructor, <c>ARRAY[1, 2]</c>.</summary>
internal sealed record ArrayExpr(IReadOnlyList<Expr> Items) : Expr;

/// <summary>A parenthesised row, <c>(a, b)</c>. A row is only an operand of OVERLAPS.</summary>
internal sealed record RowExpr(IReadOnlyList<Expr> Items) : Expr;

internal abstract record Statement;

/// <summary>One item of a select list or RETURNING list. <see cref="Star"/> with a null table means *.</summary>
internal sealed record SelectItem(Expr? Expr, string? Alias, bool Star, string? StarTable);

/// <summary>A table or subquery in FROM or JOIN.</summary>
internal sealed record FromSource(string? Table, SelectStmt? Subquery, string Alias);

/// <summary>A join. <see cref="Kind"/> is INNER, LEFT or CROSS.</summary>
internal sealed record JoinClause(string Kind, FromSource Source, Expr? On);

/// <summary>One ORDER BY term.</summary>
internal sealed record OrderItem(Expr Expr, bool Descending);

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
    Expr? Offset) : Statement;

/// <summary>INSERT INTO table (columns) VALUES (...), (...) [RETURNING ...].</summary>
internal sealed record InsertStmt(
    string Table,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<Expr>> Rows,
    IReadOnlyList<SelectItem>? Returning) : Statement;

/// <summary>UPDATE table SET column = value, ... [WHERE ...] [RETURNING ...].</summary>
internal sealed record UpdateStmt(
    string Table,
    string? Alias,
    IReadOnlyList<(string Column, Expr Value)> Sets,
    Expr? Where,
    IReadOnlyList<SelectItem>? Returning) : Statement;

/// <summary>DELETE FROM table [WHERE ...] [RETURNING ...].</summary>
internal sealed record DeleteStmt(string Table, string? Alias, Expr? Where, IReadOnlyList<SelectItem>? Returning) : Statement;

/// <summary>CREATE TABLE [IF NOT EXISTS]. The definition holds the compiled check expressions.</summary>
internal sealed record CreateTableStmt(TableDef Definition, bool IfNotExists) : Statement;

/// <summary>CREATE [UNIQUE] INDEX [IF NOT EXISTS] name ON table (columns) [WHERE filter].</summary>
internal sealed record CreateIndexStmt(IndexDef Definition, string Table, bool IfNotExists) : Statement;

/// <summary>DROP TABLE [IF EXISTS] name.</summary>
internal sealed record DropTableStmt(string Table, bool IfExists) : Statement;

/// <summary>DROP INDEX [IF EXISTS] name.</summary>
internal sealed record DropIndexStmt(string Name, bool IfExists) : Statement;

/// <summary>BEGIN, COMMIT, ROLLBACK, ROLLBACK TO, SAVEPOINT or RELEASE. <see cref="Kind"/> is the normalised keyword.</summary>
internal sealed record TransactionStmt(string Kind, string? Name, string? Isolation) : Statement;

/// <summary>PRAGMA name [= value]. A null <see cref="Value"/> reads the pragma.</summary>
internal sealed record PragmaStmt(string Name, object? Value) : Statement;
