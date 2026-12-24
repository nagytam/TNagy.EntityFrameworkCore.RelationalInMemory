using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// A named catalog object of the schema objects area. <see cref="Sql"/> recreates it from a backup; it is empty when the
/// object cannot be backed up. <see cref="Table"/> names the table the object goes away with.
/// </summary>
internal record ScriptedDef(string Key, string Sql, long Ordinal = 0)
{
    public string? Table { get; init; }
}

internal sealed record SynonymDef(string Name, string Target, string Sql) : ScriptedDef("synonym:" + Name, Sql);

/// <summary>A partitioned table: its rows are held by its partitions.</summary>
internal sealed record PartitionedDef(string Name, string Strategy, IReadOnlyList<Expr> Keys)
    : ScriptedDef("partitioned:" + Name, string.Empty);

/// <summary>The rows a partition holds. A list is null when the bound does not use it.</summary>
internal sealed record PartitionBound(bool Default, IReadOnlyList<Expr>? From, IReadOnlyList<Expr>? To, IReadOnlyList<Expr>? In);

/// <summary>A partition (with a bound) or an inheritance child (without one).</summary>
internal sealed record ChildDef(string Child, IReadOnlyList<string> Parents, PartitionBound? Bound) : ScriptedDef("child:" + Child, string.Empty);

/// <summary>A SQL Server graph node or edge table.</summary>
internal sealed record GraphTableDef(string Name, bool Edge) : ScriptedDef("graphtable:" + Name, string.Empty);

/// <summary>A table ALTER TABLE ... READ ONLY made read only.</summary>
internal sealed record ReadOnlyTableDef(string Name, string Sql) : ScriptedDef("readonly:" + Name, Sql);

/// <summary>An index that ALTER INDEX ... DISABLE took off its table.</summary>
internal sealed record DisabledIndexDef(IndexDef Index, string Owner) : ScriptedDef("disabled:" + Index.Name, string.Empty);

internal sealed record TableTypeDef(string Name, CreateTableStmt Create, string Sql) : ScriptedDef("tabletype:" + Name, Sql);

internal sealed record AggregateDef(string Name, string Transition, string StateType, string? Final, string? Initial, string Sql)
    : ScriptedDef("aggregate:" + Name, Sql);

internal sealed record RtreeDef(string Name, bool Integer, string Sql) : ScriptedDef("rtree:" + Name, Sql);

/// <summary>The SQL Server kind of an index, which only the catalog views show. Lost by a backup, which keeps the index.</summary>
internal sealed record IndexKindDef(string Name, string Owner, string Kind) : ScriptedDef("indexkind:" + Name, string.Empty);
