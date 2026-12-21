namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Simulates a server that accepts only a fixed number of connections at once. Opening a connection beyond the limit fails
/// with a <see cref="RelationalInMemoryErrorCode.TooManyConnections"/> error; closing one frees its place.
/// </summary>
/// <remarks>
/// <para>
/// A connection takes its place when it opens and gives it back when it closes, including when a fault closes it because the
/// connection was lost. A context that is never disposed keeps its connection open, and so keeps its place, as a leaking
/// application does on a real server.
/// </para>
/// <para>
/// The limit belongs to the options instance that carries it, so every context created from the same options shares it.
/// Methods are thread-safe.
/// </para>
/// </remarks>
public sealed class ConnectionLimit
{
    private readonly object _gate = new();
    private int _open;

    /// <summary>Creates a limit.</summary>
    /// <param name="maxConnections">How many connections may be open at once. Zero refuses every connection.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConnections"/> is negative.</exception>
    public ConnectionLimit(int maxConnections)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxConnections);
        MaxConnections = maxConnections;
    }

    /// <summary>How many connections may be open at once.</summary>
    public int MaxConnections { get; }

    /// <summary>How many connections are open now.</summary>
    public int OpenConnections
    {
        get
        {
            lock (_gate)
            {
                return _open;
            }
        }
    }

    /// <summary>Takes a place for a connection. Returns false when the limit is reached.</summary>
    internal bool TryAcquire()
    {
        lock (_gate)
        {
            if (_open >= MaxConnections)
            {
                return false;
            }

            _open++;
            return true;
        }
    }

    /// <summary>Gives back a place taken by <see cref="TryAcquire"/>.</summary>
    internal void Release()
    {
        lock (_gate)
        {
            if (_open > 0)
            {
                _open--;
            }
        }
    }
}
