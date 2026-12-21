namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The named sequences of a database (CREATE SEQUENCE). A catalog and all of its clones share one store, so a value
/// taken inside a transaction is not given out again after a rollback, as in PostgreSQL and SQL Server. Creating and
/// dropping a sequence take effect at once, even inside a transaction that later rolls back.
/// </summary>
internal sealed class SequenceStore
{
    private sealed class State(long next, long increment)
    {
        public long Next { get; set; } = next;

        public long Increment { get; } = increment;

        /// <summary>The last value handed out, or null before the first NEXTVAL.</summary>
        public long? Last { get; set; }
    }

    private readonly Dictionary<string, State> _sequences = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public bool Contains(string name)
    {
        lock (_gate)
        {
            return _sequences.ContainsKey(name);
        }
    }

    /// <summary>Creates a sequence. Returns false, without changing anything, when it exists and <paramref name="ifNotExists"/> is set.</summary>
    public bool Create(string name, long start, long increment, bool ifNotExists)
    {
        lock (_gate)
        {
            if (_sequences.ContainsKey(name))
            {
                if (ifNotExists)
                {
                    return false;
                }

                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Sequence {name} already exists.");
            }

            if (increment == 0)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "INCREMENT BY must not be zero.");
            }

            _sequences[name] = new State(start, increment);
            return true;
        }
    }

    public void Drop(string name, bool ifExists)
    {
        lock (_gate)
        {
            if (!_sequences.Remove(name) && !ifExists)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such sequence: {name}.");
            }
        }
    }

    /// <summary>NEXTVAL: returns the next value and advances the sequence.</summary>
    public long NextValue(string name)
    {
        lock (_gate)
        {
            var state = Find(name);
            var value = state.Next;
            state.Next += state.Increment;
            state.Last = value;
            return value;
        }
    }

    /// <summary>CURRVAL: the value that the last NEXTVAL returned for this sequence.</summary>
    public long CurrentValue(string name)
    {
        lock (_gate)
        {
            return Find(name).Last ?? throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue,
                $"CURRVAL of sequence {name} is not yet defined; call NEXTVAL first.");
        }
    }

    private State Find(string name) =>
        _sequences.TryGetValue(name, out var state)
            ? state
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such sequence: {name}.");
}
