using System.Data;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>One open transaction of a named database, as <see cref="RelationalInMemoryDatabase.InspectLocks"/> reports it.</summary>
/// <param name="Id">A number that identifies the transaction within its database. Numbers are not reused.</param>
/// <param name="Isolation">
/// The isolation level the engine enforces. <see cref="IsolationLevel.RepeatableRead"/> is reported as
/// <see cref="IsolationLevel.Snapshot"/>, and <see cref="IsolationLevel.Unspecified"/> as <see cref="IsolationLevel.Serializable"/>.
/// </param>
/// <param name="StartedAt">When the transaction began, read from the context's clock.</param>
/// <param name="HoldsWriterLock">True when the transaction holds the database's single writer lock.</param>
/// <param name="WaitingForWriterLock">True when the transaction's next write is waiting for the writer lock.</param>
/// <param name="SavepointCount">The savepoints the transaction has open.</param>
public sealed record OpenTransaction(
    long Id,
    IsolationLevel Isolation,
    DateTimeOffset StartedAt,
    bool HoldsWriterLock,
    bool WaitingForWriterLock,
    int SavepointCount);

/// <summary>
/// The lock state of a named database at one moment: whether its writer lock is taken, which transaction holds it, and
/// every open transaction with its state.
/// </summary>
/// <remarks>
/// <para>
/// The database has one writer lock. A transaction takes it on its first write and keeps it until it commits or rolls
/// back, so other writers wait for it. Readers never wait. A write made outside a transaction (autocommit) also takes
/// the lock for the length of the statement; it has no transaction, so <see cref="Holder"/> is null while
/// <see cref="WriterLockHeld"/> is true.
/// </para>
/// <para>
/// The snapshot is a point-in-time view. Read it again to see later changes.
/// </para>
/// </remarks>
/// <param name="DatabaseName">The name of the database.</param>
/// <param name="WriterLockHeld">True when the writer lock is taken, by a transaction or by an autocommit write.</param>
/// <param name="Holder">The transaction that holds the writer lock, or null when the lock is free or held by an autocommit write.</param>
/// <param name="Transactions">Every open transaction, oldest first.</param>
public sealed record DatabaseLockState(
    string DatabaseName,
    bool WriterLockHeld,
    OpenTransaction? Holder,
    IReadOnlyList<OpenTransaction> Transactions)
{
    /// <summary>The number of transactions whose next write is waiting for the writer lock.</summary>
    public int WaitingCount => Transactions.Count(t => t.WaitingForWriterLock);
}
