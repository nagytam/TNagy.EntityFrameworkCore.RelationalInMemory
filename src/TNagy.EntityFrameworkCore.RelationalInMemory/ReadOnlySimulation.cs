using TNagy.EntityFrameworkCore.RelationalInMemory.Data;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Simulates a read-only database: every statement that writes, including DDL, fails with a
/// <see cref="RelationalInMemoryErrorCode.ReadOnly"/> error, as a replica or a database opened read-only does. Reads keep working.
/// </summary>
/// <remarks>
/// <para>
/// The failure surfaces as a <see cref="RelationalInMemoryException"/>, so EF Core wraps it in <c>DbUpdateException</c> on
/// <c>SaveChanges</c>. Its <see cref="RelationalInMemoryException.ErrorCode"/> and <see cref="RelationalInMemoryException.SqlState"/>
/// are those the emulated dialect reports for a read-only database.
/// </para>
/// <para>
/// A refused statement has no effect. Commits are not refused: a transaction can only hold writes that were allowed to run, so
/// it has none to commit once the database is read-only. Statements are classified as in <see cref="BusyDatabaseSimulation"/>.
/// </para>
/// <para>
/// The read-only state belongs to the options instance that carries the simulation, so every context created from the same
/// options shares it. Methods are thread-safe.
/// </para>
/// </remarks>
public sealed class ReadOnlySimulation
{
    private readonly object _gate = new();
    private bool _readOnly;

    /// <summary>Creates a simulation.</summary>
    /// <param name="readOnly">Whether the database starts read-only. Defaults to true.</param>
    public ReadOnlySimulation(bool readOnly = true)
    {
        _readOnly = readOnly;
    }

    /// <summary>Whether the database refuses writes.</summary>
    public bool IsReadOnly
    {
        get
        {
            lock (_gate)
            {
                return _readOnly;
            }
        }
    }

    /// <summary>Makes the database read-only now. Writes fail until <see cref="Disable"/> is called.</summary>
    public void Enable()
    {
        lock (_gate)
        {
            _readOnly = true;
        }
    }

    /// <summary>Makes the database writable again.</summary>
    public void Disable()
    {
        lock (_gate)
        {
            _readOnly = false;
        }
    }

    /// <summary>
    /// Decides whether a statement may run. A read always passes. A write fails while the database is read-only. Returns the
    /// error to throw, or null when the statement may run.
    /// </summary>
    internal RelationalInMemoryException? CheckWrite(string commandText, RelationalInMemoryCompatibility compatibility)
    {
        if (BusyDatabaseSimulation.IsReadStatement(commandText))
        {
            return null;
        }

        lock (_gate)
        {
            return _readOnly
                ? new RelationalInMemoryException(RelationalInMemoryErrorCode.ReadOnly, "The database is read-only (simulated).").InDialect(compatibility)
                : null;
        }
    }
}
