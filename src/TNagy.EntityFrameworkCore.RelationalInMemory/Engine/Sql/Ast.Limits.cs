namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>What kind of object a GRANT, DENY or OWNER TO names.</summary>
internal enum PermissionKind
{
    Object,
    Schema,
    Sequence,
    Routine,
}

/// <summary>ALTER VIEW | SEQUENCE | FUNCTION | PROCEDURE | SCHEMA name OWNER TO role, and ALTER AUTHORIZATION.</summary>
internal sealed record ChangeOwnerStmt(string Object, PermissionKind Kind, string Owner) : Statement;

/// <summary>ALTER TABLE ... [NO] FORCE ROW LEVEL SECURITY.</summary>
internal sealed record ForceRowSecurityStmt(string Table, bool Force) : Statement;

/// <summary>MySQL's SET foreign_key_checks.</summary>
internal sealed record SetForeignKeyChecksStmt(bool Enabled) : Statement;

/// <summary>ALTER TABLE ... OWNER TO role.</summary>
internal sealed record OwnerAction(string Owner) : AlterAction;

/// <summary>
/// Disables, enables or validates a foreign key or check constraint; a null name stands for all of them. Validate checks the
/// existing rows.
/// </summary>
internal sealed record ConstraintStateAction(string? Name, bool Enabled, bool Validate) : AlterAction;

/// <summary>DISABLE or ENABLE TRIGGER. A null name stands for all; Internal includes the foreign keys (PostgreSQL's ALL).</summary>
internal sealed record TriggerStateAction(string? Name, bool Enabled, bool Internal) : AlterAction;
