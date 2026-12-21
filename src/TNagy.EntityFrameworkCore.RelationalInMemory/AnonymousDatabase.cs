using Microsoft.Data.Sqlite;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Owns the keep-alive connection of an unnamed database. The database lives as long as this object,
/// which is referenced by the options extension, so it is released once its options are collected.
/// </summary>
/// <remarks>
/// After <see cref="Dispose"/> (for example from <c>EnsureDeleted</c>) the database is empty. It is
/// recreated on the next connection, so the same options remain usable.
/// </remarks>
internal sealed class AnonymousDatabase : IDisposable
{
    private readonly object _gate = new();
    private SqliteConnection? _keepAlive;

    public AnonymousDatabase()
    {
        Name = $"relational-in-memory-{Guid.NewGuid():N}";
        EnsureOpen();
    }

    public string Name { get; }

    /// <summary>Opens the keep-alive connection if it is not open.</summary>
    public void EnsureOpen()
    {
        lock (_gate)
        {
            _keepAlive ??= RelationalInMemoryDatabase.OpenKeepAlive(Name);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_keepAlive is null)
            {
                return;
            }

            _keepAlive.Dispose();
            _keepAlive = null;
        }

        RelationalInMemoryDatabase.ForgetSchemaGate(Name);
    }

    ~AnonymousDatabase() => Dispose();
}
