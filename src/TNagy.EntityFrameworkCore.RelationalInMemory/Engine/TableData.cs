using System.Collections.Immutable;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The rows of one table, and the maps that enforce its unique indexes and primary key.
/// </summary>
/// <remarks>
/// The rows and maps are persistent (immutable) collections. A <see cref="Clone"/> copies only a few references, and a
/// write replaces the instance's references with new versions that share most of their structure with the old ones.
/// Earlier catalogs (savepoints, snapshots, the published state) keep the versions they were built from, and a write costs
/// O(log n) instead of a copy of the whole table. Each map is ordered: rows enumerate in row id order without a sort.
/// </remarks>
internal sealed class TableData
{
    /// <summary>Name of the internal key map that holds the primary key.</summary>
    public const string PrimaryKeyMap = "$primary-key";

    private static readonly ImmutableDictionary<object?[], long> EmptyKeyMap =
        ImmutableDictionary.Create<object?[], long>(KeyComparer.Instance);

    private static readonly ImmutableDictionary<object?[], ImmutableSortedSet<long>> EmptyLookupMap =
        ImmutableDictionary.Create<object?[], ImmutableSortedSet<long>>(KeyComparer.Instance);

    private ImmutableSortedDictionary<long, object?[]> _rows = ImmutableSortedDictionary<long, object?[]>.Empty;
    private ImmutableDictionary<string, ImmutableDictionary<object?[], long>> _keys;
    private ImmutableDictionary<string, ImmutableDictionary<object?[], ImmutableSortedSet<long>>> _lookups;

    // The counters of the identity columns after the first, which has Sequence. PostgreSQL gives each its own.
    private ImmutableDictionary<string, long> _sequences = ImmutableDictionary.Create<string, long>(StringComparer.OrdinalIgnoreCase);

    public TableData(TableDef def)
    {
        Def = def;
        NextRowId = 1;
        Sequence = 0;
        _keys = InitialKeys();
        _lookups = InitialLookups();
    }

    private TableData(
        TableDef def,
        ImmutableSortedDictionary<long, object?[]> rows,
        long nextRowId,
        long sequence,
        ImmutableDictionary<string, ImmutableDictionary<object?[], long>> keys,
        ImmutableDictionary<string, ImmutableDictionary<object?[], ImmutableSortedSet<long>>> lookups)
    {
        Def = def;
        _rows = rows;
        NextRowId = nextRowId;
        Sequence = sequence;
        _keys = keys;
        _lookups = lookups;
    }

    public TableDef Def { get; }

    /// <summary>Rows keyed by an internal row id, in row id order (which is insertion order).</summary>
    public ImmutableSortedDictionary<long, object?[]> Rows => _rows;

    public long NextRowId { get; private set; }

    /// <summary>The highest id ever issued to an AUTOINCREMENT column. Never decreases, so ids are not reused.</summary>
    public long Sequence { get; private set; }

    /// <summary>
    /// A copy of this table that can be changed without affecting this one. Constant time: the copy shares the
    /// immutable versions of the rows and maps, and its own writes create new versions.
    /// </summary>
    public TableData Clone() => new(Def, _rows, NextRowId, Sequence, _keys, _lookups) { _sequences = _sequences };

    /// <summary>Adds a row. The values must already be coerced to the column types.</summary>
    /// <returns>The row id.</returns>
    public long Insert(object?[] row)
    {
        AssignSequence(row);
        var rowId = NextRowId;
        Put(rowId, row);
        NextRowId = rowId + 1;
        return rowId;
    }

    /// <summary>Replaces a row's values, keeping its row id.</summary>
    public void Update(long rowId, object?[] row)
    {
        var old = _rows[rowId];
        var keys = RemoveKeys(_keys, rowId, old);
        var lookups = RemoveLookups(_lookups, rowId, old);
        AssignSequence(row);
        keys = AddKeys(keys, rowId, row);
        lookups = AddLookups(lookups, rowId, row);
        _keys = keys;
        _lookups = lookups;
        _rows = _rows.SetItem(rowId, row);
    }

    /// <summary>Removes every row and every unique entry. With <paramref name="restartIdentity"/> the AUTOINCREMENT counter starts again.</summary>
    public void Truncate(bool restartIdentity)
    {
        _rows = _rows.Clear();
        _keys = InitialKeys();
        _lookups = InitialLookups();

        if (restartIdentity)
        {
            _sequences = _sequences.Clear();
            ReplaceSequence(0);
        }
    }

    public void Delete(long rowId)
    {
        var old = _rows[rowId];
        _keys = RemoveKeys(_keys, rowId, old);
        _lookups = RemoveLookups(_lookups, rowId, old);
        _rows = _rows.Remove(rowId);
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
        foreach (var (rowId, row) in _rows)
        {
            copy.Put(rowId, row);
        }

        copy.NextRowId = NextRowId;
        copy.Sequence = Sequence;
        copy._sequences = _sequences;
        return copy;
    }

    /// <summary>Gives every NULL AUTOINCREMENT value the next id, and advances the counter past explicit ids.</summary>
    public void AssignSequence(object?[] row)
    {
        var first = true;
        for (var i = 0; i < Def.Columns.Count; i++)
        {
            if (!Def.Columns[i].Autoincrement)
            {
                continue;
            }

            if (!first)
            {
                AssignFurtherSequence(row, i);
                continue;
            }

            first = false;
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

    private void AssignFurtherSequence(object?[] row, int column)
    {
        var name = Def.Columns[column].Name;
        if (!_sequences.TryGetValue(name, out var last))
        {
            // After a restore or a change of columns the counter continues from the rows.
            last = _rows.Values.Select(r => r[column] as long? ?? 0).DefaultIfEmpty(0).Max();
        }

        row[column] ??= last + 1;
        _sequences = _sequences.SetItem(name, row[column] is long value && value > last ? value : last);
    }

    /// <summary>Stores a row under an id, with its unique and lookup entries. Nothing is stored when an entry conflicts.</summary>
    private void Put(long rowId, object?[] row)
    {
        var keys = AddKeys(_keys, rowId, row);
        var lookups = AddLookups(_lookups, rowId, row);
        _keys = keys;
        _lookups = lookups;
        _rows = _rows.SetItem(rowId, row);
    }

    private ImmutableDictionary<string, ImmutableDictionary<object?[], long>> InitialKeys()
    {
        var keys = ImmutableDictionary.Create<string, ImmutableDictionary<object?[], long>>(StringComparer.OrdinalIgnoreCase);
        if (Def.PrimaryKey is not null)
        {
            keys = keys.SetItem(PrimaryKeyMap, EmptyKeyMap);
        }

        foreach (var index in Def.Indexes)
        {
            if (index.Unique)
            {
                keys = keys.SetItem(index.Name, EmptyKeyMap);
            }
        }

        return keys;
    }

    private ImmutableDictionary<string, ImmutableDictionary<object?[], ImmutableSortedSet<long>>> InitialLookups()
    {
        var lookups = ImmutableDictionary.Create<string, ImmutableDictionary<object?[], ImmutableSortedSet<long>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, _) in LookupIndexes())
        {
            lookups = lookups.SetItem(name, EmptyLookupMap);
        }

        return lookups;
    }

    /// <summary>The lookups a point query can use: the primary key, and every index without a filter, with its columns in key order.</summary>
    internal IEnumerable<(string Name, string[] Columns)> LookupIndexes()
    {
        if (Def.PrimaryKey is not null)
        {
            yield return (PrimaryKeyMap, Def.PrimaryKey);
        }

        foreach (var index in Def.Indexes)
        {
            if (index.Filter is null && index.FilterSql is null)
            {
                yield return (index.Name, index.Columns);
            }
        }
    }

    /// <summary>The row ids that hold exactly this key on a lookup, in row id order. Empty when none do.</summary>
    internal List<long> RowIdsWhere(string lookup, object?[] key)
    {
        if (!_lookups.TryGetValue(lookup, out var map) || !map.TryGetValue(key, out var ids))
        {
            return [];
        }

        return ids.ToList();
    }

    private ImmutableDictionary<string, ImmutableDictionary<object?[], ImmutableSortedSet<long>>> AddLookups(
        ImmutableDictionary<string, ImmutableDictionary<object?[], ImmutableSortedSet<long>>> lookups,
        long rowId,
        object?[] row)
    {
        foreach (var (name, columns) in LookupIndexes())
        {
            var key = KeyOf(columns, row);
            if (key is null)
            {
                // A NULL part never matches an equality, so the row is left out of the lookup.
                continue;
            }

            var map = lookups[name];
            var ids = map.TryGetValue(key, out var existing) ? existing : ImmutableSortedSet<long>.Empty;
            lookups = lookups.SetItem(name, map.SetItem(key, ids.Add(rowId)));
        }

        return lookups;
    }

    private ImmutableDictionary<string, ImmutableDictionary<object?[], ImmutableSortedSet<long>>> RemoveLookups(
        ImmutableDictionary<string, ImmutableDictionary<object?[], ImmutableSortedSet<long>>> lookups,
        long rowId,
        object?[] row)
    {
        foreach (var (name, columns) in LookupIndexes())
        {
            var key = KeyOf(columns, row);
            if (key is null)
            {
                continue;
            }

            var map = lookups[name];
            if (!map.TryGetValue(key, out var ids))
            {
                continue;
            }

            ids = ids.Remove(rowId);
            map = ids.IsEmpty ? map.Remove(key) : map.SetItem(key, ids);
            lookups = lookups.SetItem(name, map);
        }

        return lookups;
    }

    private ImmutableDictionary<string, ImmutableDictionary<object?[], long>> AddKeys(
        ImmutableDictionary<string, ImmutableDictionary<object?[], long>> keys,
        long rowId,
        object?[] row)
    {
        foreach (var (name, columns, _) in KeyMaps(row))
        {
            var key = KeyOf(columns, row);
            if (key is null)
            {
                continue;
            }

            var map = keys[name];
            if (map.TryGetValue(key, out var existing) && existing != rowId)
            {
                throw Violation(name, key);
            }

            keys = keys.SetItem(name, map.SetItem(key, rowId));
        }

        return keys;
    }

    private ImmutableDictionary<string, ImmutableDictionary<object?[], long>> RemoveKeys(
        ImmutableDictionary<string, ImmutableDictionary<object?[], long>> keys,
        long rowId,
        object?[] row)
    {
        foreach (var (name, columns, _) in KeyMaps(row))
        {
            var key = KeyOf(columns, row);
            if (key is null)
            {
                continue;
            }

            var map = keys[name];
            if (map.TryGetValue(key, out var holder) && holder == rowId)
            {
                keys = keys.SetItem(name, map.Remove(key));
            }
        }

        return keys;
    }

    /// <summary>The unique maps that apply to a row. A partial index only covers rows its filter accepts.</summary>
    private IEnumerable<(string Name, string[] Columns, bool Filtered)> KeyMaps(object?[] row)
    {
        // Redshift and Snowflake declare primary and unique keys without enforcing them: no key map rejects a duplicate.
        if (!Dialect.EnforcesKeys(DialectScope.Current))
        {
            yield break;
        }

        // A deferrable key is not enforced row by row: the executor checks it when the statement or transaction ends.
        if (Def.PrimaryKey is not null && Def.PrimaryKeyTiming == KeyTiming.Immediate)
        {
            yield return (PrimaryKeyMap, Def.PrimaryKey, false);
        }

        foreach (var index in Def.Indexes)
        {
            if (!index.Unique || index.Timing != KeyTiming.Immediate)
            {
                continue;
            }

            if (index.Filter is not null && RowEvaluator.Predicate(index.Filter, Def, row) != true)
            {
                continue;
            }

            yield return (index.Name, index.Columns, index.Filter is not null);
        }
    }

    /// <summary>
    /// The row id of the stored row that holds the same unique key as <paramref name="row"/>, or null. With a target, only
    /// the unique key over exactly those columns is checked; without one, every unique key is.
    /// </summary>
    internal long? FindConflict(object?[] row, IReadOnlyList<string>? target)
    {
        foreach (var (name, columns, _) in KeyMaps(row))
        {
            if (target is not null && !SameColumns(columns, target))
            {
                continue;
            }

            var key = KeyOf(columns, row);
            if (key is not null && _keys[name].TryGetValue(key, out var rowId))
            {
                return rowId;
            }
        }

        return null;
    }

    /// <summary>True when the primary key or a unique index covers exactly these columns.</summary>
    internal bool HasUniqueKeyOn(IReadOnlyList<string> target) =>
        (Def.PrimaryKey is not null && Def.PrimaryKeyTiming == KeyTiming.Immediate && SameColumns(Def.PrimaryKey, target))
        || Def.Indexes.Any(index => index.Unique && index.Timing == KeyTiming.Immediate && SameColumns(index.Columns, target));

    /// <summary>Fails when more than one row holds the unique key of <paramref name="row"/>. For the keys checked after the writes.</summary>
    internal void CheckDuplicate(string lookup, string[] columns, object?[] row)
    {
        if (KeyOf(columns, row) is { } key && RowIdsWhere(lookup, key).Count > 1)
        {
            throw Violation(lookup, key);
        }
    }

    /// <summary>
    /// The problems PRAGMA integrity_check reports for this table: a NULL in a NOT NULL column, a duplicate unique key, and an
    /// index entry that disagrees with the rows. An empty list means the table is consistent.
    /// </summary>
    internal List<string> IntegrityProblems()
    {
        var problems = new List<string>();
        var table = Def.Name;
        for (var i = 0; i < Def.Columns.Count; i++)
        {
            var column = Def.Columns[i];
            if (!column.NotNull)
            {
                continue;
            }

            foreach (var (rowId, row) in _rows)
            {
                if (row[i] is null)
                {
                    problems.Add($"NULL value in {table}.{column.Name} (row {rowId})");
                }
            }
        }

        foreach (var (name, columns) in LookupIndexes())
        {
            var unique = name == PrimaryKeyMap || Def.Indexes.Any(index => index.Name == name && index.Unique);
            var expected = new Dictionary<object?[], List<long>>(KeyComparer.Instance);
            foreach (var (rowId, row) in _rows)
            {
                if (KeyOf(columns, row) is not { } key)
                {
                    continue;
                }

                if (!expected.TryGetValue(key, out var ids))
                {
                    expected[key] = ids = [];
                }

                ids.Add(rowId);
            }

            foreach (var (key, ids) in expected)
            {
                if (unique && ids.Count > 1)
                {
                    problems.Add($"duplicate key in {name} of {table}: rows {string.Join(", ", ids)}");
                }

                if (!RowIdsWhere(name, key).SequenceEqual(ids))
                {
                    problems.Add($"index {name} of {table} disagrees with the rows for key ({string.Join(", ", key)})");
                }
            }

            if (_lookups.TryGetValue(name, out var map))
            {
                foreach (var (key, ids) in map)
                {
                    if (!ids.IsEmpty && !expected.ContainsKey(key))
                    {
                        problems.Add($"index {name} of {table} has an entry with no matching row: ({string.Join(", ", key)})");
                    }
                }
            }
        }

        return problems;
    }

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
