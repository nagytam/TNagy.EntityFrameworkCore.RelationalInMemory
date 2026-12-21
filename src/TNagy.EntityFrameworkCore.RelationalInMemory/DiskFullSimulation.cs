namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Simulates a full disk: write statements and commits fail with a <see cref="RelationalInMemoryErrorCode.DiskFull"/>
/// error, as a real database does when it cannot grow its files. Reads keep working.
/// </summary>
/// <remarks>
/// <para>
/// The failure surfaces as a <see cref="RelationalInMemoryException"/>, so EF Core wraps it in
/// <c>DbUpdateException</c> on <c>SaveChanges</c>. Its <see cref="RelationalInMemoryException.ErrorCode"/> and
/// <see cref="RelationalInMemoryException.SqlState"/> are those the emulated dialect reports for a full disk, so
/// application code that inspects them takes the same branch it would against the real database.
/// </para>
/// <para>
/// A write statement that fails has no effect. A commit that fails rolls the transaction back, as a real database
/// does. Statements are classified as in <see cref="BusyDatabaseSimulation"/>.
/// </para>
/// <para>
/// The disk state belongs to the options instance that carries the simulation, so every context created from the
/// same options shares it. Methods are thread-safe.
/// </para>
/// </remarks>
public sealed class DiskFullSimulation
{
    private readonly object _gate = new();
    private int? _writesLeft;
    private bool _full;

    /// <summary>
    /// Creates a simulation.
    /// </summary>
    /// <param name="writesBeforeFull">
    /// How many write statements succeed before the disk is full. Zero means the first write fails. Null, the default,
    /// means the disk does not fill by itself; use <see cref="Fill"/> to fill it.
    /// </param>
    /// <param name="full">Whether the disk starts full.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="writesBeforeFull"/> is negative.</exception>
    public DiskFullSimulation(int? writesBeforeFull = null, bool full = false)
    {
        if (writesBeforeFull is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(writesBeforeFull), "The number of writes cannot be negative.");
        }

        WritesBeforeFull = writesBeforeFull;
        _writesLeft = writesBeforeFull;
        _full = full;
    }

    /// <summary>How many write statements succeed before the disk is full, as configured. Null when it never fills by itself.</summary>
    public int? WritesBeforeFull { get; }

    /// <summary>Whether the disk is full: it was filled, or its write allowance is used up.</summary>
    public bool IsFull
    {
        get
        {
            lock (_gate)
            {
                return _full || _writesLeft is 0;
            }
        }
    }

    /// <summary>Fills the disk now. Writes and commits fail until <see cref="Free"/> is called.</summary>
    public void Fill()
    {
        lock (_gate)
        {
            _full = true;
        }
    }

    /// <summary>Frees the disk: writes and commits succeed again, with no write limit.</summary>
    public void Free()
    {
        lock (_gate)
        {
            _full = false;
            _writesLeft = null;
        }
    }

    /// <summary>
    /// Decides whether a statement may run. A read always passes. A write fails when the disk is full, and otherwise
    /// uses one write of the allowance. Returns the error to throw, or null when the statement may run.
    /// </summary>
    internal RelationalInMemoryException? CheckWrite(string commandText, RelationalInMemoryCompatibility compatibility)
    {
        if (BusyDatabaseSimulation.IsReadStatement(commandText))
        {
            return null;
        }

        lock (_gate)
        {
            if (_full || _writesLeft is 0)
            {
                _full = true;
                return DiskFullError(compatibility);
            }

            if (_writesLeft is { } left)
            {
                _writesLeft = left - 1;
            }

            return null;
        }
    }

    /// <summary>Decides whether a commit may run. Returns the error to throw, or null when the commit may proceed.</summary>
    internal RelationalInMemoryException? CheckCommit(RelationalInMemoryCompatibility compatibility)
    {
        lock (_gate)
        {
            return _full || _writesLeft is 0 ? DiskFullError(compatibility) : null;
        }
    }

    private static RelationalInMemoryException DiskFullError(RelationalInMemoryCompatibility compatibility) =>
        new RelationalInMemoryException(RelationalInMemoryErrorCode.DiskFull, "database or disk is full (simulated)")
            .InDialect(compatibility);
}
