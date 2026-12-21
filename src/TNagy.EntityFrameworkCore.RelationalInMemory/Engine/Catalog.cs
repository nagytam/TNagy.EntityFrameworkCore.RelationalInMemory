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

    public Catalog()
    {
        _tables = new Dictionary<string, TableData>(StringComparer.OrdinalIgnoreCase);
        Sequences = new SequenceStore();
    }

    private Catalog(Dictionary<string, TableData> tables, SequenceStore sequences)
    {
        _tables = tables;
        Sequences = sequences;
    }

    /// <summary>The database's named sequences. Shared by every clone, and not reverted by a rollback.</summary>
    public SequenceStore Sequences { get; }

    public IEnumerable<TableData> Tables => _tables.Values;

    public Catalog Clone() => new(new Dictionary<string, TableData>(_tables, StringComparer.OrdinalIgnoreCase), Sequences);

    public TableData? Find(string name) => _tables.TryGetValue(name, out var table) ? table : null;

    public TableData Get(string name) =>
        Find(name) ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such table: {name}.");

    /// <summary>The table, copied on the first write in this catalog so the published version is untouched.</summary>
    public TableData GetForWrite(string name)
    {
        var table = Get(name);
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

    public void Remove(string name)
    {
        _tables.Remove(name);
        _writable.Remove(name);
    }

    public bool Contains(string name) => _tables.ContainsKey(name);
}
