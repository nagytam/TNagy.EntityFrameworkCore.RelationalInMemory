using System.Text;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Writes the DDL that recreates a table or index. The engine's own parser reads it back.</summary>
internal static class Ddl
{
    public static string CreateTable(TableDef def)
    {
        var parts = new List<string>();
        foreach (var column in def.Columns)
        {
            var part = new StringBuilder($"{Quote(column.Name)} {TypeName(column.Affinity)}");
            if (column.NotNull)
            {
                part.Append(" NOT NULL");
            }

            var inlinePrimaryKey = column.Autoincrement && def.PrimaryKey is [var only] && only == column.Name;
            if (inlinePrimaryKey)
            {
                part.Append(" PRIMARY KEY");
            }

            if (column.Autoincrement)
            {
                part.Append(" AUTOINCREMENT");
            }

            parts.Add(part.ToString());
        }

        var inlinePk = def.Columns.Any(c => c.Autoincrement) && def.PrimaryKey is [var pkColumn]
            && def.Columns.Any(c => c.Autoincrement && c.Name == pkColumn);
        if (def.PrimaryKey is { Length: > 0 } primaryKey && !inlinePk)
        {
            parts.Add($"PRIMARY KEY ({Columns(primaryKey)})");
        }

        foreach (var fk in def.ForeignKeys)
        {
            parts.Add(
                $"FOREIGN KEY ({Columns(fk.Columns)}) REFERENCES {Quote(fk.PrincipalTable)} ({Columns(fk.PrincipalColumns)}) ON DELETE {ActionText(fk.OnDelete)}");
        }

        foreach (var check in def.Checks)
        {
            parts.Add($"CONSTRAINT {Quote(check.Name)} CHECK ({check.Sql})");
        }

        return $"CREATE TABLE {Quote(def.Name)} ({string.Join(", ", parts)})";
    }

    public static string CreateIndex(string table, IndexDef index)
    {
        var sql = new StringBuilder("CREATE ");
        if (index.Unique)
        {
            sql.Append("UNIQUE ");
        }

        sql.Append($"INDEX {Quote(index.Name)} ON {Quote(table)} ({Columns(index.Columns)})");
        if (index.FilterSql is not null)
        {
            sql.Append($" WHERE {index.FilterSql}");
        }

        return sql.ToString();
    }

    private static string TypeName(ColumnAffinity affinity) => affinity switch
    {
        ColumnAffinity.Integer => "INTEGER",
        ColumnAffinity.Real => "REAL",
        ColumnAffinity.Blob => "BLOB",
        _ => "TEXT",
    };

    private static string ActionText(ReferentialAction action) => action switch
    {
        ReferentialAction.Cascade => "CASCADE",
        ReferentialAction.SetNull => "SET NULL",
        ReferentialAction.Restrict => "RESTRICT",
        _ => "NO ACTION",
    };

    private static string Columns(IEnumerable<string> names) => string.Join(", ", names.Select(Quote));

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
