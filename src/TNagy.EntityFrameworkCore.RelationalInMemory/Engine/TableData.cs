using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The rows of one table, and the maps that enforce its unique indexes and primary key.
/// </summary>
/// <remarks>
/// A <see cref="TableData"/> is never changed once it has been published to a catalog. A write produces a
/// <see cref="Clone"/> and changes that copy, so earlier catalogs (savepoints, snapshots) keep their values.
/// Row arrays are replaced, never edited in place, for the same reason.
/// </remarks>
internal sealed class TableData
{
    /// <summary>Name of the internal key map that holds the primary key.</summary>
    public const string PrimaryKeyMap = "$primary-key";

    private TableData(
        TableDef def,
        Dictionary<long, object?[]> rows,
        long nextRowId,
        long sequence,
        Dictionary<string, Dictionary<object?[], long>> keys)
    {
        Def = def;
        Rows = rows;
        NextRowId = nextRowId;
        Sequence = sequence;
        Keys = keys;
    }

    public TableData(TableDef def)
    {
        Def = def;
        Rows = new Dictionary<long, object?[]>();
        NextRowId = 1;
        Sequence = 0;
        Keys = new Dictionary<string, Dictionary<object?[], long>>(StringComparer.OrdinalIgnoreCase);

        if (def.PrimaryKey is not null)
        {
            Keys[PrimaryKeyMap] = new Dictionary<object?[], long>(KeyComparer.Instance);
        }

        foreach (var index in def.Indexes)
        {
            if (index.Unique)
            {
                Keys[index.Name] = new Dictionary<object?[], long>(KeyComparer.Instance);
            }
        }
    }

    public TableDef Def { get; }

    /// <summary>Rows keyed by an internal row id. Row id order is insertion order.</summary>
    public Dictionary<long, object?[]> Rows { get; }

    public long NextRowId { get; private set; }

    /// <summary>The highest id ever issued to an AUTOINCREMENT column. Never decreases, so ids are not reused.</summary>
    public long Sequence { get; private set; }

    /// <summary>Unique maps by index name: key values to the row id that holds them.</summary>
    public Dictionary<string, Dictionary<object?[], long>> Keys { get; }

    public TableData Clone()
    {
        var keys = new Dictionary<string, Dictionary<object?[], long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, map) in Keys)
        {
            keys[name] = new Dictionary<object?[], long>(map, KeyComparer.Instance);
        }

        return new TableData(Def, new Dictionary<long, object?[]>(Rows), NextRowId, Sequence, keys);
    }

    /// <summary>Adds a row. The values must already be coerced to the column types.</summary>
    /// <returns>The row id.</returns>
    public long Insert(object?[] row)
    {
        AssignSequence(row);
        var rowId = NextRowId++;
        AddKeys(rowId, row);
        Rows[rowId] = row;
        return rowId;
    }

    /// <summary>Replaces a row's values, keeping its row id.</summary>
    public void Update(long rowId, object?[] row)
    {
        var old = Rows[rowId];
        RemoveKeys(rowId, old);
        AssignSequence(row);
        AddKeys(rowId, row);
        Rows[rowId] = row;
    }

    /// <summary>Removes every row and every unique entry. With <paramref name="restartIdentity"/> the AUTOINCREMENT counter starts again.</summary>
    public void Truncate(bool restartIdentity)
    {
        Rows.Clear();
        foreach (var map in Keys.Values)
        {
            map.Clear();
        }

        if (restartIdentity)
        {
            ReplaceSequence(0);
        }
    }

    public void Delete(long rowId)
    {
        RemoveKeys(rowId, Rows[rowId]);
        Rows.Remove(rowId);
    }

    /// <summary>Restores the AUTOINCREMENT counter, used by restore so the next id matches the backup.</summary>
    public void SetSequence(long sequence)
    {
        Sequence = Math.Max(Sequence, sequence);
    }

    /// <summary>Sets the AUTOINCREMENT counter exactly, even when that lowers it. Used by restore.</summary>
    public void ReplaceSequence(long sequence)
    {
        Sequence = sequence;
    }

    /// <summary>Copies the rows into a table with a different definition, rebuilding the unique maps. Fails if the rows break a new unique index.</summary>
    public TableData WithDefinition(TableDef definition)
    {
        var copy = new TableData(definition);
        foreach (var (rowId, row) in Rows.OrderBy(r => r.Key))
        {
            copy.AddKeys(rowId, row);
            copy.Rows[rowId] = row;
        }

        copy.NextRowId = NextRowId;
        copy.Sequence = Sequence;
        return copy;
    }

    /// <summary>Gives every NULL AUTOINCREMENT value the next id, and advances the counter past explicit ids.</summary>
    public void AssignSequence(object?[] row)
    {
        for (var i = 0; i < Def.Columns.Count; i++)
        {
            if (!Def.Columns[i].Autoincrement)
            {
                continue;
            }

            if (row[i] is null)
            {
                row[i] = ++Sequence;
            }
            else if (row[i] is long explicitId && explicitId > Sequence)
            {
                Sequence = explicitId;
            }
        }
    }

    internal void AddKeys(long rowId, object?[] row)
    {
        foreach (var (name, map, columns, filter) in KeyMaps(row))
        {
            var key = KeyOf(columns, row);
            if (key is null)
            {
                continue;
            }

            if (map.TryGetValue(key, out var existing) && existing != rowId)
            {
                throw Violation(name, key);
            }

            map[key] = rowId;
        }
    }

    private void RemoveKeys(long rowId, object?[] row)
    {
        foreach (var (name, map, columns, filter) in KeyMaps(row))
        {
            var key = KeyOf(columns, row);
            if (key is not null && map.TryGetValue(key, out var holder) && holder == rowId)
            {
                map.Remove(key);
            }
        }
    }

    /// <summary>The unique maps that apply to a row. A partial index only covers rows its filter accepts.</summary>
    private IEnumerable<(string Name, Dictionary<object?[], long> Map, string[] Columns, bool Filtered)> KeyMaps(object?[] row)
    {
        if (Def.PrimaryKey is not null)
        {
            yield return (PrimaryKeyMap, Keys[PrimaryKeyMap], Def.PrimaryKey, false);
        }

        foreach (var index in Def.Indexes)
        {
            if (!index.Unique)
            {
                continue;
            }

            if (index.Filter is not null && RowEvaluator.Predicate(index.Filter, Def, row) != true)
            {
                continue;
            }

            yield return (index.Name, Keys[index.Name], index.Columns, index.Filter is not null);
        }
    }

    /// <summary>
    /// The row id of the stored row that holds the same unique key as <paramref name="row"/>, or null. With a target, only
    /// the unique key over exactly those columns is checked; without one, every unique key is.
    /// </summary>
    internal long? FindConflict(object?[] row, IReadOnlyList<string>? target)
    {
        foreach (var (_, map, columns, _) in KeyMaps(row))
        {
            if (target is not null && !SameColumns(columns, target))
            {
                continue;
            }

            var key = KeyOf(columns, row);
            if (key is not null && map.TryGetValue(key, out var rowId))
            {
                return rowId;
            }
        }

        return null;
    }

    /// <summary>True when the primary key or a unique index covers exactly these columns.</summary>
    internal bool HasUniqueKeyOn(IReadOnlyList<string> target) =>
        (Def.PrimaryKey is not null && SameColumns(Def.PrimaryKey, target))
        || Def.Indexes.Any(index => index.Unique && SameColumns(index.Columns, target));

    private static bool SameColumns(IReadOnlyCollection<string> columns, IReadOnlyCollection<string> other) =>
        columns.Count == other.Count
        && columns.All(c => other.Any(o => string.Equals(c, o, StringComparison.OrdinalIgnoreCase)));

    private object?[]? KeyOf(string[] columns, object?[] row)
    {
        var key = new object?[columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            var value = row[Def.ColumnIndex(columns[i])];
            if (value is null)
            {
                // NULL is never equal to NULL, so a key with a NULL part is not checked for uniqueness.
                return null;
            }

            key[i] = value;
        }

        return key;
    }

    private RelationalInMemoryException Violation(string name, object?[] key)
    {
        var values = string.Join(", ", key);
        if (name == PrimaryKeyMap)
        {
            return new RelationalInMemoryException(
                RelationalInMemoryErrorCode.PrimaryKeyViolation,
                $"Primary key of table '{Def.Name}' already contains ({values}).");
        }

        return new RelationalInMemoryException(
            RelationalInMemoryErrorCode.UniqueViolation,
            $"UNIQUE constraint '{name}' on table '{Def.Name}' already contains ({values}).");
    }
}

/// <summary>Equality for index keys: element-wise, with NULL matching NULL only through the key rules above.</summary>
internal sealed class KeyComparer : IEqualityComparer<object?[]>
{
    public static readonly KeyComparer Instance = new();

    public bool Equals(object?[]? x, object?[]? y)
    {
        if (x is null || y is null)
        {
            return x is null && y is null;
        }

        if (x.Length != y.Length)
        {
            return false;
        }

        for (var i = 0; i < x.Length; i++)
        {
            if (!SqlValue.KeyEquals(x[i], y[i]))
            {
                return false;
            }
        }

        return true;
    }

    public int GetHashCode(object?[] obj)
    {
        var hash = new HashCode();
        foreach (var value in obj)
        {
            hash.Add(SqlValue.KeyHash(value));
        }

        return hash.ToHashCode();
    }
}
