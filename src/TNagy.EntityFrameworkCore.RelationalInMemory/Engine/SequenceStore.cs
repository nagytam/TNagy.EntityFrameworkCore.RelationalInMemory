namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The named sequences of a database (CREATE SEQUENCE). A catalog and all of its clones share one store, so a value
/// taken inside a transaction is not given out again after a rollback, as in PostgreSQL and SQL Server. Creating and
/// dropping a sequence take effect at once, even inside a transaction that later rolls back.
/// </summary>
internal sealed class SequenceStore
{
    private sealed class State(long next, long increment, long? minimum, long? maximum, bool cycle)
    {
        public long Next { get; set; } = next;

        public long Increment { get; set; } = increment;

        public long? Minimum { get; set; } = minimum;

        public long? Maximum { get; set; } = maximum;

        public bool Cycle { get; set; } = cycle;

        /// <summary>Where RESTART without a value begins.</summary>
        public long Start { get; set; } = next;

        /// <summary>True when the last value was at a bound and the sequence does not cycle.</summary>
        public bool Exhausted { get; set; }

        /// <summary>The last value handed out, or null before the first NEXTVAL.</summary>
        public long? Last { get; set; }
    }

    /// <summary>One sequence as a backup saves it.</summary>
    internal sealed record Definition(long Next, long Start, long Increment, long? Minimum, long? Maximum, bool Cycle, bool Exhausted);

    public IReadOnlyList<(string Name, Definition State)> Definitions()
    {
        lock (_gate)
        {
            return _sequences.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
                .Select(s => (s.Key, new Definition(s.Value.Next, s.Value.Start, s.Value.Increment, s.Value.Minimum, s.Value.Maximum, s.Value.Cycle, s.Value.Exhausted)))
                .ToList();
        }
    }

    public void SetState(string name, long next, long start, bool exhausted)
    {
        lock (_gate)
        {
            var state = Find(name);
            state.Next = next;
            state.Start = start;
            state.Exhausted = exhausted;
        }
    }

    private readonly Dictionary<string, State> _sequences = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public IReadOnlyList<string> Names
    {
        get
        {
            lock (_gate)
            {
                return _sequences.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
    }

    public bool Contains(string name)
    {
        lock (_gate)
        {
            return _sequences.ContainsKey(name);
        }
    }

    /// <summary>Creates a sequence. Returns false, without changing anything, when it exists and <paramref name="ifNotExists"/> is set.</summary>
    public bool Create(string name, long start, long increment, bool ifNotExists, long? minimum = null, long? maximum = null, bool cycle = false)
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

            if (minimum > maximum || start < minimum || start > maximum)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"START of sequence {name} is outside MINVALUE and MAXVALUE.");
            }

            _sequences[name] = new State(start, increment, minimum, maximum, cycle);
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
            if (state.Exhausted)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Sequence {name} has reached its limit.");
            }

            var value = state.Next;
            var high = state.Maximum ?? long.MaxValue;
            var low = state.Minimum ?? long.MinValue;
            var fits = state.Increment > 0 ? value <= high - state.Increment : value >= low - state.Increment;
            if (fits)
            {
                state.Next = value + state.Increment;
            }
            else if (state.Cycle)
            {
                state.Next = state.Increment > 0 ? state.Minimum ?? 1 : state.Maximum ?? -1;
            }
            else
            {
                state.Exhausted = true;
            }

            state.Last = value;
            return value;
        }
    }

    public void Rename(string name, string to)
    {
        lock (_gate)
        {
            var state = Find(name);
            if (!_sequences.TryAdd(to, state))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"Sequence {to} already exists.");
            }

            _sequences.Remove(name);
        }
    }

    /// <summary>ALTER SEQUENCE: the bounds, the cycling and where a restart begins.</summary>
    public void Configure(string name, Sql.SequenceOptions options, long? increment)
    {
        lock (_gate)
        {
            var state = Find(name);
            var minimum = options.NoMinimum ? null : options.Minimum ?? state.Minimum;
            var maximum = options.NoMaximum ? null : options.Maximum ?? state.Maximum;
            var start = options.Start ?? state.Start;
            if (minimum > maximum || (options.Start is not null && (start < minimum || start > maximum)))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"MINVALUE, MAXVALUE and START of sequence {name} do not agree.");
            }

            if (increment == 0)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "INCREMENT BY must not be zero.");
            }

            state.Increment = increment ?? state.Increment;
            state.Minimum = minimum;
            state.Maximum = maximum;
            state.Start = start;
            state.Cycle = options.Cycle ?? state.Cycle;
            if (options.RestartAtStart)
            {
                state.Next = start;
                state.Exhausted = false;
            }
            else if (state.Exhausted)
            {
                // Next still holds the value handed out last: move past it if the new settings allow.
                var value = state.Next;
                var high = state.Maximum ?? long.MaxValue;
                var low = state.Minimum ?? long.MinValue;
                if (state.Increment > 0 ? value <= high - state.Increment : value >= low - state.Increment)
                {
                    state.Next = value + state.Increment;
                    state.Exhausted = false;
                }
                else if (state.Cycle)
                {
                    state.Next = state.Increment > 0 ? state.Minimum ?? 1 : state.Maximum ?? -1;
                    state.Exhausted = false;
                }
            }
        }
    }

    /// <summary>ALTER SEQUENCE: restarts or changes the step.</summary>
    public void Alter(string name, long? restart, long? increment)
    {
        lock (_gate)
        {
            var state = Find(name);
            if (increment == 0)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, "INCREMENT BY must not be zero.");
            }

            state.Increment = increment ?? state.Increment;
            if (restart is { } value)
            {
                state.Next = value;
                state.Exhausted = false;
            }
        }
    }

    /// <summary>SETVAL: with isCalled, NEXTVAL gives the value after this one; without it, this one.</summary>
    public void SetValue(string name, long value, bool isCalled)
    {
        lock (_gate)
        {
            var state = Find(name);
            if (value < (state.Minimum ?? long.MinValue) || value > (state.Maximum ?? long.MaxValue))
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"setval: value {value} is out of bounds for sequence {name}.");
            }

            state.Exhausted = false;
            state.Next = value;
            if (isCalled)
            {
                NextValue(name);
            }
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
