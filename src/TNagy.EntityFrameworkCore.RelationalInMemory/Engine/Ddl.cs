using System.Text;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// Writes the DDL that recreates a table or index in the emulated dialect. The engine's own parser reads it back,
/// so a backup restores by running it.
/// </summary>
internal static class Ddl
{
    public static string CreateTable(TableDef def, RelationalInMemoryCompatibility compatibility)
    {
        var parts = new List<string>();

        // SQLite allows AUTOINCREMENT only on an INTEGER PRIMARY KEY column, written inline on that column.
        var inlinePrimaryKey = compatibility == RelationalInMemoryCompatibility.Sqlite
            && def.PrimaryKey is [var only] && def.Columns.Any(c => c.Autoincrement && c.Name == only)
            ? only
            : null;

        foreach (var column in def.Columns)
        {
            var type = string.IsNullOrEmpty(column.StoreType)
                ? Dialect.TypeName(compatibility, StoreKindOf(column.Affinity))
                : column.StoreType;
            var part = new StringBuilder($"{Quote(compatibility, column.Name)} {type}");
            if (column.NotNull)
            {
                part.Append(" NOT NULL");
            }

            if (DefaultText(column) is { } defaultText)
            {
                if (column.DefaultName is { } defaultName)
                {
                    part.Append(" CONSTRAINT ").Append(Quote(compatibility, defaultName));
                }

                part.Append(" DEFAULT ").Append(defaultText);
            }

            if (column.GeneratedSql is { } generatedText)
            {
                part.Append(" GENERATED ALWAYS AS (").Append(generatedText).Append(')');
            }

            if (column.Collation is { } collation)
            {
                // A plain collation name is written bare; any other name is quoted so the parser reads it back whole.
                var bare = collation.All(ch => char.IsLetterOrDigit(ch) || ch == '_');
                part.Append(" COLLATE ").Append(bare ? collation : Quote(compatibility, collation));
            }

            if (column.Autoincrement && compatibility != RelationalInMemoryCompatibility.Sqlite)
            {
                part.Append(' ').Append(Dialect.IdentityClause(compatibility));
            }
            else if (column.Autoincrement && column.Name == inlinePrimaryKey)
            {
                part.Append(" PRIMARY KEY AUTOINCREMENT");
            }

            parts.Add(part.ToString());
        }

        if (def.PrimaryKey is { Length: > 0 } primaryKey && inlinePrimaryKey is null)
        {
            parts.Add($"PRIMARY KEY ({Columns(compatibility, primaryKey)}){TimingText(def.PrimaryKeyTiming)}");
        }

        foreach (var index in def.Indexes.Where(i => i.Unique && i.Timing != KeyTiming.Immediate))
        {
            parts.Add($"CONSTRAINT {Quote(compatibility, index.Name)} UNIQUE ({Columns(compatibility, index.Columns)}){TimingText(index.Timing)}");
        }

        foreach (var fk in def.ForeignKeys)
        {
            var action = ActionText(compatibility, fk.OnDelete) + UpdateText(compatibility, fk.OnUpdate) + (fk.Deferred ? " DEFERRABLE INITIALLY DEFERRED" : string.Empty);
            var constraint = fk.Name is null ? string.Empty : $"CONSTRAINT {Quote(compatibility, fk.Name)} ";
            parts.Add(
                $"{constraint}FOREIGN KEY ({Columns(compatibility, fk.Columns)}) REFERENCES {Quote(compatibility, fk.PrincipalTable)} ({Columns(compatibility, fk.PrincipalColumns)}){action}"
                + StateText(fk.Disabled, fk.NotValidated || fk.ChildUnchecked || fk.ParentUnchecked));
        }

        foreach (var check in def.Checks)
        {
            parts.Add($"CONSTRAINT {Quote(compatibility, check.Name)} CHECK ({check.Sql}){StateText(check.Disabled, check.NotValidated)}");
        }

        return $"CREATE TABLE {Quote(compatibility, def.Name)} ({string.Join(", ", parts)})";
    }

    private static string TimingText(KeyTiming timing) => timing switch
    {
        KeyTiming.DeferrableImmediate => " DEFERRABLE",
        KeyTiming.DeferrableDeferred => " DEFERRABLE INITIALLY DEFERRED",
        _ => string.Empty,
    };

    private static string StateText(bool disabled, bool notValidated) => disabled ? " DISABLE" : notValidated ? " NOT VALID" : string.Empty;

    public static string CreateIndex(string table, IndexDef index, RelationalInMemoryCompatibility compatibility)
    {
        var sql = new StringBuilder("CREATE ");
        if (index.Unique)
        {
            sql.Append("UNIQUE ");
        }

        sql.Append($"INDEX {Quote(compatibility, index.Name)} ON {Quote(compatibility, table)} ({IndexColumns(compatibility, index)})");
        if (index.IncludeColumns is { Length: > 0 } include)
        {
            sql.Append($" INCLUDE ({string.Join(", ", include.Select(c => Quote(compatibility, c)))})");
        }

        if (index.FilterSql is not null)
        {
            sql.Append($" WHERE {index.FilterSql}");
        }

        return sql.ToString();
    }

    /// <summary>The DEFAULT expression text of a column: the SQL as written, or the SQL literal of a constant default.</summary>
    private static string? DefaultText(ColumnDef column)
    {
        if (column.DefaultSql is not null)
        {
            return column.DefaultSql;
        }

        return column.Default is Literal literal ? LiteralText(literal.Value) : null;
    }

    private static string? LiteralText(object? value) => value switch
    {
        null => "NULL",
        bool b => b ? "1" : "0",
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        string s => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'",
        _ => null,
    };

    /// <summary>The storage kind of an affinity, used when a column was declared without a type.</summary>
    internal static StoreKind StoreKindOf(ColumnAffinity affinity) => affinity switch
    {
        ColumnAffinity.Integer => StoreKind.Int64,
        ColumnAffinity.Real => StoreKind.Double,
        ColumnAffinity.Blob => StoreKind.Binary,
        _ => StoreKind.Text,
    };

    /// <summary>The ON DELETE clause. Oracle has no NO ACTION or RESTRICT, so its default (no clause) is written.</summary>
    private static string ActionText(RelationalInMemoryCompatibility compatibility, ReferentialAction action)
    {
        // Redshift and Snowflake declare a foreign key without its ON DELETE action, and do not enforce it either.
        if (!Dialect.EnforcesForeignKeys(compatibility))
        {
            return string.Empty;
        }

        var text = action switch
        {
            ReferentialAction.Cascade => "CASCADE",
            ReferentialAction.SetNull => "SET NULL",
            ReferentialAction.SetDefault => "SET DEFAULT",
            ReferentialAction.Restrict => Dialect.IsSqlServerFamily(compatibility) || compatibility is RelationalInMemoryCompatibility.Firebird
                ? "NO ACTION"
                : "RESTRICT",
            _ => "NO ACTION",
        };

        if (compatibility == RelationalInMemoryCompatibility.Oracle && text == "NO ACTION")
        {
            return string.Empty;
        }

        return $" ON DELETE {text}";
    }

    private static string UpdateText(RelationalInMemoryCompatibility compatibility, ReferentialAction action) =>
        !Dialect.EnforcesForeignKeys(compatibility) || action == ReferentialAction.NoAction ? string.Empty : " ON UPDATE " + action switch
        {
            ReferentialAction.Cascade => "CASCADE",
            ReferentialAction.SetNull => "SET NULL",
            ReferentialAction.SetDefault => "SET DEFAULT",
            _ => "RESTRICT",
        };

    /// <summary>The key columns of an index, with DESC after each descending column.</summary>
    private static string IndexColumns(RelationalInMemoryCompatibility compatibility, IndexDef index) =>
        string.Join(", ", index.Columns.Select((c, i) => Quote(compatibility, c) + (index.IsDescendingColumn(i) ? " DESC" : string.Empty)));

    private static string Columns(RelationalInMemoryCompatibility compatibility, IEnumerable<string> names) =>
        string.Join(", ", names.Select(n => Quote(compatibility, n)));

    /// <summary>A sequence with its step and bounds. Where it stands is restored separately.</summary>
    public static string CreateSequence(string name, SequenceStore.Definition sequence, RelationalInMemoryCompatibility compatibility)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        // A start within the bounds, which ALTER SEQUENCE may have moved away from where the sequence stands.
        var start = sequence.Minimum ?? sequence.Maximum ?? sequence.Next;
        return string.Create(invariant, $"CREATE SEQUENCE {Quote(compatibility, name)} START WITH {start} INCREMENT BY {sequence.Increment}")
            + (sequence.Minimum is { } minimum ? " MINVALUE " + minimum.ToString(invariant) : string.Empty)
            + (sequence.Maximum is { } maximum ? " MAXVALUE " + maximum.ToString(invariant) : string.Empty)
            + (sequence.Cycle ? " CYCLE" : string.Empty);
    }

    private static string Quote(RelationalInMemoryCompatibility compatibility, string identifier) =>
        Dialect.Quote(compatibility, identifier);
}
