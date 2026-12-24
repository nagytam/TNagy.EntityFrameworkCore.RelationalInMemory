namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>ALTER of something other than a table: <paramref name="Action"/> says what changes.</summary>
internal sealed record AlterObjectStmt(string Kind, string Name, string Action) : Statement
{
    public string? Value { get; init; }

    public string? Other { get; init; }

    public Expr? Expression { get; init; }

    public bool IfExists { get; init; }
}

/// <summary>SQL Server's ALTER PROCEDURE, FUNCTION or TRIGGER ... AS, which replaces an existing module.</summary>
internal sealed record RedefineStmt(string Kind, string Name, Statement Create) : Statement;

/// <summary>The options of ALTER SEQUENCE beyond RESTART WITH and INCREMENT BY.</summary>
internal sealed record SequenceOptions
{
    public bool RestartAtStart { get; init; }

    public long? Start { get; init; }

    public long? Minimum { get; init; }

    public long? Maximum { get; init; }

    public bool NoMinimum { get; init; }

    public bool NoMaximum { get; init; }

    public bool? Cycle { get; init; }

    public bool IfExists { get; init; }
}

/// <summary>DROP UNIQUE (columns).</summary>
internal sealed record DropUniqueAction(string[] Columns) : AlterAction;

/// <summary>ADD [CONSTRAINT name] PRIMARY KEY | UNIQUE USING INDEX index.</summary>
internal sealed record UsingIndexAction(string Index, string? Name, bool Primary) : AlterAction;

/// <summary>SET EXPRESSION AS (...) of a generated column, or DROP EXPRESSION, which makes it an ordinary column.</summary>
internal sealed record SetExpressionAction(string Column, Expr? Expression, string? Sql, bool IfExists) : AlterAction;

/// <summary>INHERIT parent, or NO INHERIT parent.</summary>
internal sealed record InheritAction(string Parent, bool Inherit) : AlterAction;

/// <summary>Oracle's READ ONLY and READ WRITE.</summary>
internal sealed record ReadOnlyAction(bool ReadOnly) : AlterAction;

/// <summary>Snowflake's SWAP WITH, which exchanges two tables.</summary>
internal sealed record SwapAction(string Other) : AlterAction;

/// <summary>SQL Server's SWITCH TO, which moves every row into an empty table of the same columns.</summary>
internal sealed record SwitchAction(string Target) : AlterAction;
