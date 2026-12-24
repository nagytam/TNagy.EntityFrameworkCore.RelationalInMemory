namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>BACKUP and RESTORE, in the dialects that have them.</summary>
internal sealed partial class Parser
{
    /// <summary>Options that change nothing about a backup held in one file.</summary>
    private static readonly HashSet<string> BackupOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "INIT", "FORMAT", "SKIP", "NOSKIP", "COMPRESSION", "NO_COMPRESSION", "CHECKSUM", "NO_CHECKSUM", "COPY_ONLY", "STATS",
        "NAME", "DESCRIPTION", "MEDIANAME", "MEDIADESCRIPTION", "BLOCKSIZE", "BUFFERCOUNT", "MAXTRANSFERSIZE",
        "REPLACE", "RECOVERY", "MOVE", "FILE", "NOREWIND", "NOUNLOAD", "REWIND", "UNLOAD",
    };

    private DatabaseFileStmt BackupOrRestore()
    {
        var verb = Advance().Text.ToUpperInvariant();
        if (verb == "BACKUP" && _compatibility == RelationalInMemoryCompatibility.H2)
        {
            ExpectWord("TO");
            return new DatabaseFileStmt("BACKUP", null, Expression());
        }

        var tidb = _compatibility == RelationalInMemoryCompatibility.TiDb;
        var verify = verb == "RESTORE" && !tidb && AcceptWord("VERIFYONLY");
        Expr? database = null;
        if (!verify)
        {
            if (!AcceptWord("DATABASE") && !(tidb && AcceptWord("SCHEMA")))
            {
                throw NotSupported($"Only {verb} DATABASE is supported: there are no transaction logs, files or file groups.");
            }

            if (!(tidb && AcceptSymbol("*")))
            {
                database = Peek().Kind == TokenKind.Parameter ? Expression() : new Literal(Identifier());
            }
        }

        ExpectWord(verb == "BACKUP" ? "TO" : "FROM");
        if (tidb)
        {
            return new DatabaseFileStmt(verb, database, Expression()) { Url = true };
        }

        ExpectWord("DISK");
        ExpectSymbol("=");
        var path = Expression();
        if (IsSymbol(","))
        {
            throw NotSupported("A backup is written to one file.");
        }

        var keepExisting = false;
        if (AcceptWord("WITH"))
        {
            do
            {
                var option = Advance().Text.ToUpperInvariant();
                if (option == "NOINIT")
                {
                    keepExisting = true;
                }
                else if (!BackupOptions.Contains(option))
                {
                    throw NotSupported($"The {verb} option {option} is not supported.");
                }
                else if (option == "FILE" && AcceptSymbol("=") && Advance().Text != "1")
                {
                    throw NotSupported("A file holds one backup, FILE = 1.");
                }
                else if (option == "MOVE")
                {
                    // There are no database files to move.
                    Expression();
                    ExpectWord("TO");
                    Expression();
                }
                else if (AcceptSymbol("="))
                {
                    Expression();
                }
            }
            while (AcceptSymbol(","));
        }

        return new DatabaseFileStmt(verify ? "RESTORE VERIFYONLY" : verb, database, path) { KeepExisting = keepExisting };
    }

    /// <summary>SQLite's VACUUM [schema] INTO 'file', which writes a copy and, as SQLite does, overwrites nothing.</summary>
    private DatabaseFileStmt VacuumInto()
    {
        _index += IsWord("INTO", 1) ? 2 : 3;
        return new DatabaseFileStmt("BACKUP", null, Expression()) { KeepExisting = true };
    }
}
