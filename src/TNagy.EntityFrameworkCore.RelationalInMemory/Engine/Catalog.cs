namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The tables of a database at one point in time.
/// </summary>
/// <remarks>
/// A published catalog is never changed. A statement or transaction works on a <see cref="Clone"/>: the
/// first write to a table replaces its <see cref="TableData"/> with a copy inside the clone, so the
/// published catalog and any savepoint keep the earlier rows.
/// </remarks>
internal sealed class Catalog
{
    private readonly Dictionary<string, TableData> _tables;
    private readonly HashSet<string> _writable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Views, procedures and triggers, by key: "view:name", "procedure:name" or "trigger:name".</summary>
    private readonly Dictionary<string, object> _objects;

    /// <summary>The number of objects ever created in this database, used to keep creation order.</summary>
    private long _created;

    public Catalog()
    {
        _tables = new Dictionary<string, TableData>(StringComparer.OrdinalIgnoreCase);
        _objects = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        Sequences = new SequenceStore();
    }

    private Catalog(Dictionary<string, TableData> tables, Dictionary<string, object> objects, SequenceStore sequences, long created)
    {
        _tables = tables;
        _objects = objects;
        Sequences = sequences;
        _created = created;
    }

    /// <summary>The next creation ordinal, for a view, procedure or trigger created in this catalog.</summary>
    public long NextOrdinal() => ++_created;

    public long CreatedCount => _created;

    /// <summary>The view, procedure or trigger stored under the key, or null.</summary>
    public object? FindObject(string key)
    {
        if (_objects.TryGetValue(key, out var value))
        {
            return value;
        }

        // A synonym stands for a view, procedure or function as well as for a table.
        var colon = key.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && key[..colon] is "view" or "procedure" or "function" && SynonymTarget(key[(colon + 1)..]) is { } target
            ? _objects.GetValueOrDefault(key[..(colon + 1)] + target)
            : null;
    }

    private string? SynonymTarget(string name) => (_objects.GetValueOrDefault("synonym:" + name) as SynonymDef)?.Target;

    /// <summary>Stores or removes a view, procedure or trigger.</summary>
    public void SetObject(string key, object? value)
    {
        if (value is null)
        {
            _objects.Remove(key);
        }
        else
        {
            _objects[key] = value;
        }
    }

    /// <summary>The keys of the views, procedures and triggers.</summary>
    public IEnumerable<string> ObjectKeys => _objects.Keys;

    /// <summary>Every view, procedure and trigger, in creation order.</summary>
    public IEnumerable<object> Objects => _objects.Values.OrderBy(o => o switch
    {
        ViewDef v => v.Ordinal,
        ProcedureDef p => p.Ordinal,
        TriggerDef t => t.Ordinal,
        ExclusionDef x => x.Ordinal,
        TempDef t => t.Ordinal,
        FunctionDef f => f.Ordinal,
        UserTypeDef u => u.Ordinal,
        MaterializedViewDef m => m.Ordinal,
        RoleDef r => r.Ordinal,
        PermissionDef g => g.Ordinal,
        PolicyDef p => p.Ordinal,
        RowSecurityDef s => s.Ordinal,
        OwnerDef w => w.Ordinal,
        // Last, because the functions its predicates name may have been replaced after it was created.
        SecurityPolicyDef => long.MaxValue,
        ScriptedDef s => s.Ordinal,
        _ => 0,
    });

    /// <summary>The database's named sequences. Shared by every clone, and not reverted by a rollback.</summary>
    public SequenceStore Sequences { get; }

    /// <summary>SQLite's PRAGMA user_version: a number the application stores in the database. Rolled back with the transaction.</summary>
    public long UserVersion { get; set; }

    /// <summary>SQLite's database encoding: UTF-8, UTF-16le or UTF-16be. It changes only while the database has no tables.</summary>
    public string Encoding { get; set; } = "UTF-8";

    public IEnumerable<TableData> Tables => _tables.Values;

    public Catalog Clone() => new(new Dictionary<string, TableData>(_tables, StringComparer.OrdinalIgnoreCase), new Dictionary<string, object>(_objects, StringComparer.OrdinalIgnoreCase), Sequences, _created)
    {
        _undo = _undo,
        UserVersion = UserVersion,
        Encoding = Encoding,
    };

    /// <summary>What a rollback must take back by hand: changes to the sequences, which the copies of a catalog share.</summary>
    private System.Collections.Immutable.ImmutableList<Action> _undo = System.Collections.Immutable.ImmutableList<Action>.Empty;

    public int UndoCount => _undo.Count;

    public void OnRollback(Action undo) => _undo = _undo.Add(undo);

    /// <summary>Takes back, newest first, the changes made after the first <paramref name="keep"/>.</summary>
    public void Undo(int keep)
    {
        for (var i = _undo.Count - 1; i >= keep; i--)
        {
            _undo[i]();
        }

        _undo = _undo.RemoveRange(keep, Math.Max(0, _undo.Count - keep));
    }

    public TableData? Find(string name) =>
        _tables.TryGetValue(name, out var table) ? table : SynonymTarget(name) is { } target ? _tables.GetValueOrDefault(target) : null;

    public TableData Get(string name) =>
        Find(name) ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such table: {name}.");

    /// <summary>The table, copied on the first write in this catalog so the published version is untouched.</summary>
    public TableData GetForWrite(string name)
    {
        var table = Get(name);
        name = table.Def.Name;
        if (_writable.Add(name))
        {
            table = table.Clone();
            _tables[name] = table;
        }

        return table;
    }

    public void Add(TableData table)
    {
        if (_tables.ContainsKey(table.Def.Name))
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                $"Table {table.Def.Name} already exists.");
        }

        _tables[table.Def.Name] = table;
        _writable.Add(table.Def.Name);
    }

    /// <summary>Replaces a table with a new copy, such as after an index is added.</summary>
    public void Replace(TableData table)
    {
        _tables[table.Def.Name] = table;
        _writable.Add(table.Def.Name);
    }

    /// <summary>Adds a table that a later write must copy first, so the given one is never changed.</summary>
    public void Share(TableData table)
    {
        _tables[table.Def.Name] = table;
        _writable.Remove(table.Def.Name);
    }

    public void Remove(string name)
    {
        _tables.Remove(name);
        _writable.Remove(name);
    }

    public bool Contains(string name) => _tables.ContainsKey(name);

    /// <summary>A copy to return to with <see cref="Restore"/>. Later writes copy each table again, so the copy stays as it is.</summary>
    public Catalog Snapshot()
    {
        _writable.Clear();
        return Clone();
    }

    public void Restore(Catalog snapshot)
    {
        _writable.Clear();
        _tables.Clear();
        foreach (var (name, table) in snapshot._tables)
        {
            _tables[name] = table;
        }

        _objects.Clear();
        foreach (var (key, value) in snapshot._objects)
        {
            _objects[key] = value;
        }
    }
}
