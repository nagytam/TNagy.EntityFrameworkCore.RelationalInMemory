using System.Data;
using System.Data.Common;
using TNagy.EntityFrameworkCore.RelationalInMemory.Data;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The SQL BACKUP and RESTORE statements. A backup file is the XML that <c>BackupToXml</c> writes. A restore replaces the
/// whole database: the file is read into an empty database first, which then takes this one's place in one step.
/// </summary>
internal sealed partial class InMemorySession
{
    private QueryResult RunDatabaseFile(DatabaseFileStmt statement, IReadOnlyDictionary<string, object?> parameters)
    {
        if (!IsSuperuser)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.PermissionDenied, "Only the superuser may back up or restore the database.");
        }

        if (InTransaction)
        {
            throw Refused($"{statement.Action} cannot run inside a transaction.");
        }

        if (statement.Database is not null)
        {
            var name = Text(statement.Database, parameters);
            if (!name.Equals(_database.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.NotFound, $"No database named {name}: this connection's database is {_database.Name}.");
            }
        }

        var path = Text(statement.Path, parameters);
        if (statement.Url)
        {
            const string Local = "local://";
            if (!path.StartsWith(Local, StringComparison.OrdinalIgnoreCase))
            {
                throw Refused($"Only {Local} storage is supported, not {path}.");
            }

            path = path[Local.Length..];
        }

        path = TemporaryFiles.Require(path, statement.Action);
        try
        {
            if (statement.Action == "BACKUP")
            {
                Backup(path, statement.KeepExisting);
            }
            else
            {
                Restore(path, verifyOnly: statement.Action == "RESTORE VERIFYONLY");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.InvalidValue, $"{statement.Action} failed: {e.Message}");
        }

        return QueryResult.Empty();
    }

    private static RelationalInMemoryException Refused(string message) => new(RelationalInMemoryErrorCode.NotSupported, message);

    private static string Text(Expr value, IReadOnlyDictionary<string, object?> parameters) =>
        value switch
        {
            Literal { Value: string text } => text,
            Parameter parameter when parameters.GetValueOrDefault(parameter.Name) is string text => text,
            _ => throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.InvalidValue, "A database name or backup path is a string, a variable or a parameter."),
        };

    private void Backup(string path, bool keepExisting)
    {
        if (keepExisting && File.Exists(path) && new FileInfo(path).Length > 0)
        {
            throw Refused($"{path} already exists, and a file holds one backup. Write to another file.");
        }

        // A failed backup leaves an earlier file as it was.
        var written = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // A connection of its own: the backup holds nothing that is private to this one.
            using var connection = new RelationalInMemoryConnection(_database, ForeignKeys, _compatibility);
            connection.Open();
            using (var file = File.Create(written))
            using (var transaction = connection.BeginTransaction(IsolationLevel.Snapshot))
            {
                RelationalInMemoryBackup.Backup(connection, file, () => transaction);
                transaction.Commit();
            }

            File.Move(written, path, overwrite: true);
        }
        finally
        {
            File.Delete(written);
        }
    }

    private void Restore(string path, bool verifyOnly)
    {
        using var file = File.OpenRead(path);
        var restored = new InMemoryDatabase(_database.Name);
        using (var connection = new RelationalInMemoryConnection(restored, foreignKeys: false, _compatibility))
        {
            connection.Open();
            RelationalInMemoryBackup.Restore(connection, file, () => connection.BeginTransaction());
        }

        if (!verifyOnly)
        {
            _database.Replace(restored.Committed);
        }
    }
}
