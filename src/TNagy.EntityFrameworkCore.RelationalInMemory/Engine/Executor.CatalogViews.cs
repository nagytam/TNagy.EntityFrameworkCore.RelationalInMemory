using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Further sys, pg_catalog and information_schema views.</summary>
internal sealed partial class Executor
{
    /// <summary>
    /// The objects that have an object_id, numbered from 1: the tables by name first, so that their ids are their places
    /// in sys.tables, then the other objects in creation order.
    /// </summary>
    private List<(string Name, string Type, string Description, string? Table)> ObjectList()
    {
        var objects = _catalog.Tables.OrderBy(t => t.Def.Name, StringComparer.OrdinalIgnoreCase)
            .Select(t => (t.Def.Name, "U", "USER_TABLE", (string?)null))
            .ToList();
        foreach (var item in _catalog.Objects)
        {
            switch (item)
            {
                case ViewDef v: objects.Add((v.Name, "V", "VIEW", null)); break;
                case ProcedureDef p: objects.Add((p.Name, "P", "SQL_STORED_PROCEDURE", null)); break;
                case FunctionDef f: objects.Add((f.Name, "FN", "SQL_SCALAR_FUNCTION", null)); break;
                case TriggerDef t: objects.Add((t.Name, "TR", "SQL_TRIGGER", t.Table)); break;
                case SynonymDef s: objects.Add((s.Name, "SN", "SYNONYM", null)); break;
            }
        }

        return objects;
    }

    private long? ObjectId(string name)
    {
        var at = ObjectList().FindIndex(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return at < 0 ? null : at + 1;
    }

    /// <summary>The indexes of a table as SQL Server numbers them: the primary key is 1, the others follow from 2.</summary>
    private IEnumerable<(IndexDef? Index, long Id, string Name, string Kind, bool Primary, bool Disabled)> IndexList(TableDef table)
    {
        var kinds = Defined<IndexKindDef>("indexkind:").Where(k => k.Owner.Equals(table.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var clustered = kinds.FirstOrDefault(k => k.Kind.StartsWith("CLUSTERED", StringComparison.Ordinal));
        if (table.PrimaryKey is { } key)
        {
            yield return (new IndexDef("PK_" + table.Name, key, true, null), 1, "PK_" + table.Name, "CLUSTERED", true, false);
        }
        else if (clustered is null)
        {
            yield return (null, 0, string.Empty, "HEAP", false, false);
        }

        var all = table.Indexes.Select(i => (Index: i, Disabled: false))
            .Concat(Defined<DisabledIndexDef>("disabled:").Where(d => d.Owner.Equals(table.Name, StringComparison.OrdinalIgnoreCase)).Select(d => (d.Index, Disabled: true)))
            .ToList();
        var next = 2L;
        foreach (var (index, disabled) in all)
        {
            var kind = kinds.FirstOrDefault(k => k.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase))?.Kind ?? "NONCLUSTERED";
            yield return (index, kind.StartsWith("CLUSTERED", StringComparison.Ordinal) && table.PrimaryKey is null ? 1 : next++, index.Name, kind, false, disabled);
        }

        foreach (var store in kinds.Where(k => k.Kind == "CLUSTERED COLUMNSTORE"))
        {
            yield return (null, table.PrimaryKey is null ? 1 : next++, store.Name, store.Kind, false, false);
        }
    }

    private (string[] Columns, IEnumerable<object?[]> Rows)? ObjectView(string name, List<TableDef> tables, List<ViewDef> views)
    {
        var ids = ObjectList().Select((o, i) => (Object: o, Id: (long)(i + 1))).ToList();
        long? Id(string? of) => of is null ? null : ids.FirstOrDefault(o => o.Object.Name.Equals(of, StringComparison.OrdinalIgnoreCase)) is { Id: > 0 } found ? found.Id : null;
        IEnumerable<object?[]> OfType(string type) => ids.Where(o => o.Object.Type == type).Select(o => new object?[] { o.Object.Name, o.Id });
        IEnumerable<(string Name, string Table, string Type, string[] Columns)> Constraints() => tables.SelectMany(t =>
            (t.PrimaryKey is { } key ? [("PK_" + t.Name, t.Name, "PRIMARY KEY", key)] : Array.Empty<(string, string, string, string[])>())
            .Concat(t.Indexes.Where(i => i.Unique && i.FilterSql is null).Select(i => (i.Name, t.Name, "UNIQUE", i.Columns)))
            .Concat(t.ForeignKeys.Select(f => (f.Name ?? $"FK_{t.Name}_{f.PrincipalTable}_{string.Join("_", f.Columns)}", t.Name, "FOREIGN KEY", f.Columns)))
            .Concat(t.Checks.Select(c => (c.Name, t.Name, "CHECK", Array.Empty<string>()))));

        return name switch
        {
            "sys.objects" => (["name", "object_id", "type", "type_desc", "parent_object_id"],
                ids.Select(o => new object?[] { o.Object.Name, o.Id, o.Object.Type, o.Object.Description, Id(o.Object.Table) ?? 0L })),
            "sys.views" => (["name", "object_id"], OfType("V")),
            "sys.procedures" => (["name", "object_id"], OfType("P")),
            "sys.triggers" => (["name", "object_id", "parent_id"],
                ids.Where(o => o.Object.Type == "TR").Select(o => new object?[] { o.Object.Name, o.Id, Id(o.Object.Table) })),
            "sys.synonyms" => (["name", "object_id", "base_object_name"],
                ids.Where(o => o.Object.Type == "SN").Select(o => new object?[] { o.Object.Name, o.Id, ((SynonymDef)_catalog.FindObject("synonym:" + o.Object.Name)!).Target })),
            "sys.schemas" => (["name", "schema_id"], [["dbo", 1L], ["sys", 4L]]),
            "sys.sequences" => (["name"], _catalog.Sequences.Names.Select(n => new object?[] { n })),
            "sys.types" => (["name", "is_user_defined", "is_table_type"],
                Defined<TableTypeDef>("tabletype:").Select(t => new object?[] { t.Name, 1L, 1L })
                    .Concat(_catalog.Objects.OfType<UserTypeDef>().Select(t => new object?[] { t.Name, 1L, 0L }))),
            "sys.indexes" => (["object_id", "name", "index_id", "type_desc", "is_unique", "is_primary_key", "is_disabled", "has_filter", "filter_definition"],
                tables.SelectMany((t, i) => IndexList(t).Select(x => new object?[]
                {
                    (long)(i + 1), x.Name.Length == 0 ? null : x.Name, x.Id, x.Kind, x.Index?.Unique == true ? 1L : 0L, x.Primary ? 1L : 0L,
                    x.Disabled ? 1L : 0L, x.Index?.FilterSql is null ? 0L : 1L, x.Index?.FilterSql,
                }))),
            "sys.index_columns" => (["object_id", "index_id", "index_column_id", "column_id", "key_ordinal", "is_descending_key", "is_included_column"],
                tables.SelectMany((t, i) => IndexList(t).Where(x => x.Index is not null).SelectMany(x => x.Index!.ReferencedColumns.Select((c, j) => new object?[]
                {
                    (long)(i + 1), x.Id, (long)(j + 1), (long)(t.ColumnIndex(c) + 1), j < x.Index.Columns.Length ? (long)(j + 1) : 0L,
                    x.Index.IsDescendingColumn(j) ? 1L : 0L, j < x.Index.Columns.Length ? 0L : 1L,
                })))),
            "sys.foreign_keys" => (["name", "parent_object_id", "referenced_object_id"],
                tables.SelectMany(t => t.ForeignKeys.Select(f => new object?[] { f.Name ?? $"FK_{t.Name}_{f.PrincipalTable}_{string.Join("_", f.Columns)}", Id(t.Name), Id(f.PrincipalTable) }))),
            "information_schema.table_constraints" => (["constraint_name", "table_name", "constraint_type"],
                Constraints().Select(c => new object?[] { c.Name, c.Table, c.Type })),
            "information_schema.key_column_usage" => (["constraint_name", "table_name", "column_name", "ordinal_position"],
                Constraints().SelectMany(c => c.Columns.Select((column, i) => new object?[] { c.Name, c.Table, column, (long)(i + 1) }))),
            "information_schema.routines" => (["routine_name", "routine_type"],
                ids.Where(o => o.Object.Type is "P" or "FN").Select(o => new object?[] { o.Object.Name, o.Object.Type == "P" ? "PROCEDURE" : "FUNCTION" })),
            "pg_catalog.pg_views" or "pg_views" => (["schemaname", "viewname", "definition"], views.Select(v => new object?[] { "public", v.Name, v.Sql })),
            "pg_catalog.pg_indexes" or "pg_indexes" => (["schemaname", "tablename", "indexname", "indexdef"],
                tables.SelectMany(t => t.Indexes.Select(i => new object?[] { "public", t.Name, i.Name, Ddl.CreateIndex(t.Name, i, DialectScope.Current) }))),
            "pg_catalog.pg_extension" or "pg_extension" => (["extname"],
                _catalog.ObjectKeys.Where(k => k.StartsWith("extension:", StringComparison.Ordinal)).Select(k => new object?[] { k["extension:".Length..] })),
            "pg_catalog.pg_publication" or "pg_publication" => (["pubname"],
                _catalog.ObjectKeys.Where(k => k.StartsWith("publication:", StringComparison.Ordinal)).Select(k => new object?[] { k["publication:".Length..] })),
            _ => null,
        };
    }
}
