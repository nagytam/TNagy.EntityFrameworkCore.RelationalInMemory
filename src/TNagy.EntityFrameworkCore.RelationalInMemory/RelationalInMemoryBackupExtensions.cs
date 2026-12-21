using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using TNagy.EntityFrameworkCore.RelationalInMemory;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Backs up and restores a RelationalInMemory database as an XML file.
/// </summary>
public static class RelationalInMemoryBackupExtensions
{
    /// <summary>
    /// Writes the database's tables, indices and rows to an XML file, replacing the file if it exists.
    /// The snapshot is taken in a single serializable transaction.
    /// </summary>
    /// <param name="database">The context's database facade.</param>
    /// <param name="path">The file to write.</param>
    public static void BackupToXml(this DatabaseFacade database, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var file = File.Create(path);
        database.BackupToXml(file);
    }

    /// <summary>
    /// Writes the database's tables, indices and rows as XML to <paramref name="stream"/>.
    /// The snapshot is taken in a single serializable transaction, or in the current transaction if one is open.
    /// </summary>
    public static void BackupToXml(this DatabaseFacade database, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(stream);

        var openedHere = OpenIfClosed(database);
        try
        {
            var ownsTransaction = database.CurrentTransaction is null;
            var transaction = ownsTransaction
                ? database.BeginTransaction(IsolationLevel.Serializable)
                : database.CurrentTransaction!;
            try
            {
                RelationalInMemoryBackup.Backup(database.GetDbConnection(), stream, () => transaction.GetDbTransaction());
                if (ownsTransaction)
                {
                    transaction.Commit();
                }
            }
            finally
            {
                if (ownsTransaction)
                {
                    transaction.Dispose();
                }
            }
        }
        finally
        {
            CloseIfOpened(database, openedHere);
        }
    }

    /// <summary>
    /// Replaces the database's rows with the contents of an XML file written by <see cref="BackupToXml(DatabaseFacade, string)"/>.
    /// Missing tables and indices are created from the schema stored in the file. Everything runs in one transaction:
    /// on any error, including a foreign key violation in the restored data, the database is left unchanged.
    /// </summary>
    /// <param name="database">The context's database facade. It must not have an open transaction.</param>
    /// <param name="path">The file to read.</param>
    public static void RestoreFromXml(this DatabaseFacade database, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var file = File.OpenRead(path);
        database.RestoreFromXml(file);
    }

    /// <summary>
    /// Replaces the database's rows with the contents of an XML snapshot read from <paramref name="stream"/>.
    /// See <see cref="RestoreFromXml(DatabaseFacade, string)"/>.
    /// </summary>
    public static void RestoreFromXml(this DatabaseFacade database, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(stream);

        if (database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("RestoreFromXml cannot run inside a transaction: foreign key enforcement must be switched off first.");
        }

        var connection = database.GetDbConnection();
        var openedHere = OpenIfClosed(database);
        var foreignKeysWereOn = ReadForeignKeysPragma(connection);
        try
        {
            // PRAGMA foreign_keys is a no-op inside a transaction, so it is switched off before the restore
            // transaction starts. The restored data is then checked with PRAGMA foreign_key_check instead.
            SetForeignKeysPragma(connection, enabled: false);
            try
            {
                RelationalInMemoryBackup.Restore(connection, stream, () => database.BeginTransaction());
            }
            finally
            {
                SetForeignKeysPragma(connection, foreignKeysWereOn);
            }
        }
        finally
        {
            CloseIfOpened(database, openedHere);
        }
    }

    private static bool OpenIfClosed(DatabaseFacade database)
    {
        if (database.GetDbConnection().State == ConnectionState.Open)
        {
            return false;
        }

        database.OpenConnection();
        return true;
    }

    private static void CloseIfOpened(DatabaseFacade database, bool openedHere)
    {
        if (openedHere)
        {
            database.CloseConnection();
        }
    }

    private static bool ReadForeignKeysPragma(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys";
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }

    private static void SetForeignKeysPragma(DbConnection connection, bool enabled)
    {
        using var command = connection.CreateCommand();
        command.CommandText = enabled ? "PRAGMA foreign_keys = ON" : "PRAGMA foreign_keys = OFF";
        command.ExecuteNonQuery();
    }
}
