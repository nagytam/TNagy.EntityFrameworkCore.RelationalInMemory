namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Creates a named object. <see cref="Requires"/> lists tables that must exist.</summary>
internal sealed record DefineStmt(ScriptedDef Definition, bool IfNotExists, bool OrReplace, IReadOnlyList<string> Requires) : Statement;

internal sealed record UndefineStmt(string Key, bool IfExists, string Kind) : Statement;

/// <summary>CREATE TABLE ... PARTITION BY, INHERITS or AS NODE/EDGE.</summary>
internal sealed record CreateHierarchyStmt(
    CreateTableStmt Create, IReadOnlyList<string> Inherits, string? Strategy, IReadOnlyList<Expr>? Keys, bool? GraphEdge) : Statement;

/// <summary>CREATE TABLE child PARTITION OF parent.</summary>
internal sealed record CreatePartitionStmt(string Name, string Parent, PartitionBound Bound, bool IfNotExists, string? Strategy, IReadOnlyList<Expr>? Keys)
    : Statement;

internal sealed record AttachPartitionStmt(string Parent, string Child, PartitionBound? Bound) : Statement;

/// <summary>UPDATE, DELETE or TRUNCATE ... ONLY: the statement leaves child tables alone.</summary>
internal sealed record OnlyStmt(Statement Inner) : Statement;

internal sealed record DeclareTableStmt(string Name, CreateTableStmt? Create, string? Type) : Statement;

internal sealed record AlterViewStmt(string Name, string? RenameTo, CreateViewStmt? Redefine) : Statement;

/// <summary>ALTER TYPE: ADD VALUE, RENAME VALUE, RENAME TO, ADD/DROP ATTRIBUTE.</summary>
internal sealed record AlterTypeStmt(string Name, string Action, string? Value = null, string? Other = null, bool Before = false, bool IfNotExists = false)
    : Statement;

/// <summary>ALTER INDEX ... REBUILD, REORGANIZE or DISABLE. A null name is ALL.</summary>
internal sealed record AlterIndexStmt(string? Name, string Table, string Action) : Statement;

/// <summary>CREATE INDEX with SQL Server's kind and DROP_EXISTING.</summary>
internal sealed record SqlServerIndexStmt(CreateIndexStmt? Create, string Name, string Table, string Kind, bool DropExisting) : Statement;
