using System.Data;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// One connection's view of a database: its transaction, savepoints and settings.
/// </summary>
internal sealed partial class InMemorySession : IDisposable
{
    private readonly InMemoryDatabase _database;
    private readonly RelationalInMemoryCompatibility _compatibility;
    private readonly TimeProvider? _clock;
    private Transaction? _transaction;

    public InMemorySession(InMemoryDatabase database, bool foreignKeys, RelationalInMemoryCompatibility compatibility, TimeProvider? clock = null)
    {
        _database = database;
        ForeignKeys = foreignKeys;
        _compatibility = compatibility;
        _clock = clock;
        _sqliteState.Database = database;
        _sqliteState.InTransaction = () => InTransaction;
    }

    public bool ForeignKeys { get; set; }

    public bool InTransaction => _transaction is not null;

    /// <summary>Parses and runs the statements of one command with the given parameters (names without a prefix).</summary>
    public QueryResult Execute(string sql, IReadOnlyDictionary<string, object?> parameters)
    {
        using var dialect = DialectScope.Enter(_compatibility, _clock);
        _sqliteState.HasOpenTransaction = InTransaction;
        _sqliteState.Isolation = _transaction?.Isolation ?? IsolationLevel.Unspecified;
        QueryResult result;
        try
        {
            result = ExecuteCommand(sql, parameters);
        }
        catch (RelationalInMemoryException exception)
        {
            _sqliteState.Signals.Clear();
            var error = exception.InDialect(_compatibility);
            _sqliteState.LastError = error.ErrorCode;
            throw error;
        }
        finally
        {
            SendMessages();
        }

        SendSignals();
        return result;
    }

    private QueryResult ExecuteStatement(Statement statement, IReadOnlyDictionary<string, object?> parameters)
    {
        if (statement is ExecutePreparedStmt execute)
        {
            (statement, parameters) = Unprepare(execute, parameters);
        }

        switch (statement)
        {
            case TransactionStmt transaction:
                return RunTransactionStatement(transaction);

            case PragmaStmt { Value: not null } when _sqliteState.Role is not null && !IsSuperuser:
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.PermissionDenied, "Only the superuser may change a PRAGMA.");

            case PragmaStmt pragma when string.Equals(pragma.Name, "foreign_keys", StringComparison.OrdinalIgnoreCase):
                if (pragma.Value is null)
                {
                    return new QueryResult(["foreign_keys"], [[ForeignKeys ? 1L : 0L]], 0);
                }

                // The setting cannot change inside a transaction: the statement is a no-op there.
                if (!InTransaction)
                {
                    ForeignKeys = Truthy(pragma.Value);
                }

                return QueryResult.Empty();

            // MySQL's foreign_key_checks is the session's foreign key switch.
            case SetForeignKeyChecksStmt checks:
                if (!IsSuperuser)
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.PermissionDenied, "Only the superuser may change foreign_key_checks.");
                }

                ForeignKeys = checks.Enabled && Dialect.EnforcesForeignKeys(_compatibility);
                return QueryResult.Empty();

            case NoOpStmt:
                return QueryResult.Empty();

            case DatabaseFileStmt file:
                return RunDatabaseFile(file, parameters);

            // Changing the identity or a setting writes nothing, so a read-only database allows it.
            case SetRoleStmt or SetSettingStmt or SessionContextStmt:
                return new Executor(ReadCatalog(), parameters, ForeignKeys) { ConnectionState = _sqliteState }.Run(statement);

            case QueryStmt query when Writes(query):
                return Write(statement, parameters);

            case QueryStmt query when LockingOf(query) is { } locking:
                LockRows(locking);
                return new Executor(WithTemps(ReadCatalog()), parameters, ForeignKeys) { ConnectionState = _sqliteState }.Run(statement);

            // A variable lives only in the command, so setting one writes nothing and takes no lock.
            case DeclareStmt or SetVariableStmt or AssignSelectStmt:
                var assigned = new Executor(WithTemps(ReadCatalog()), parameters, ForeignKeys) { ConnectionState = _sqliteState }.Run(statement);
                return new QueryResult(assigned.Columns, assigned.Rows, assigned.RowsAffected) { Outputs = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase) };

            // Setting user_version changes the database, so it runs as a write.
            case PragmaStmt { Value: not null } version when string.Equals(version.Name, "user_version", StringComparison.OrdinalIgnoreCase):
                return Write(statement, parameters);

            case QueryStmt or PragmaStmt:
                return new Executor(WithTemps(ReadCatalog()), parameters, ForeignKeys) { ConnectionState = _sqliteState }.Run(statement);

            case ICommandStmt or DeclareCursorStmt or CursorStmt or FetchStmt:
                return new Executor(WithTemps(ReadCatalog()), parameters, ForeignKeys) { ConnectionState = _sqliteState, SessionCursors = true }.Run(statement);

            default:
                return Write(statement, parameters);
        }
    }

    /// <summary>True for a query that writes: a writable common table expression, or Db2's FINAL TABLE.</summary>
    private static bool Writes(QueryStmt query) => query switch
    {
        WriteQuery => true,
        WithStmt with => with.Ctes.Any(c => Writes(c.Query)) || Writes(with.Body),
        SelectStmt { From.Subquery: { } source } => Writes(source),
        _ => false,
    };

    /// <summary>The locking mode of a SELECT, such as "UPDATE NOWAIT", or null when the query takes no lock.</summary>
    private static string? LockingOf(QueryStmt query) => query switch
    {
        SelectStmt select => select.Locking,
        WithStmt with => LockingOf(with.Body),
        _ => null,
    };

    /// <summary>
    /// FOR UPDATE and FOR SHARE. The engine has one writer lock per database rather than row locks, so a locking read takes that
    /// lock for the rest of its transaction, which blocks other writers as a row lock would for the rows it reads. Outside a
    /// transaction the lock would be released at once, so the read takes none. NOWAIT fails at once when another writer holds the
    /// lock. SKIP LOCKED is exact when no other writer holds the lock, since no row is locked then. While one does, the engine
    /// does not know which rows it locked, so SKIP LOCKED is refused rather than answered wrongly.
    /// </summary>
    private void LockRows(string locking)
    {
        var skipLocked = locking.EndsWith("SKIP LOCKED", StringComparison.Ordinal);
        var lockedElsewhere = _transaction is not { HoldsLock: true } && _database.WriterLock.CurrentCount == 0;
        if (skipLocked && lockedElsewhere)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                "SKIP LOCKED is not emulated while another writer holds the database lock: there are no row locks to skip.");
        }

        if (_transaction is not { } transaction)
        {
            return;
        }

        if (locking.EndsWith("NOWAIT", StringComparison.Ordinal) && lockedElsewhere)
        {
            throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.LockTimeout,
                $"Database '{_database.Name}' is locked by another writer, and NOWAIT was given.");
        }

        EnsureWriter(transaction);
    }

    private readonly SqliteConnectionState _sqliteState = new();

    // The connection's temporary tables. Each entry is replaced, never changed, so a transaction can keep the old list.
    private List<(TempDef Marker, TableData Table)> _temps = [];
    private List<(TempDef Marker, TableData Table)> _tempsAtBegin = [];
    private readonly List<List<(TempDef Marker, TableData Table)>> _tempSavepoints = [];

    /// <summary>The catalog with this connection's temporary tables added, so that statements see them.</summary>
    private Catalog WithTemps(Catalog catalog)
    {
        if (_temps.Count == 0)
        {
            return catalog;
        }

        var overlaid = catalog.Clone();
        foreach (var (marker, table) in _temps)
        {
            overlaid.Share(table);
            overlaid.SetObject("temporary:" + marker.Name, marker);
        }

        return overlaid;
    }

    /// <summary>Takes the temporary tables out of a written catalog, putting back whatever they hid.</summary>
    private void KeepTemps(Catalog working, Catalog before)
    {
        var temps = new List<(TempDef, TableData)>();
        foreach (var marker in working.Objects.OfType<TempDef>().ToList())
        {
            if (working.Find(marker.Name) is { } table)
            {
                temps.Add((marker, table));
                if (before.Find(marker.Name) is { } hidden && before.FindObject("temporary:" + marker.Name) is null)
                {
                    working.Replace(hidden);
                }
                else
                {
                    working.Remove(marker.Name);
                }
            }

            working.SetObject("temporary:" + marker.Name, null);
        }

        _temps = temps;
    }

    /// <summary>ON COMMIT DROP and ON COMMIT DELETE ROWS.</summary>
    private void EndTempsAtCommit() =>
        _temps = _temps
            .Where(t => t.Marker.OnCommit != "DROP")
            .Select(t =>
            {
                if (t.Marker.OnCommit != "DELETE")
                {
                    return t;
                }

                var emptied = t.Table.Clone();
                emptied.Truncate(restartIdentity: false);
                return (t.Marker, emptied);
            })
            .ToList();

    public void Begin(IsolationLevel level)
    {
        if (_transaction is not null)
        {
            throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "A transaction is already active.");
        }

        var startedAt = (_clock ?? TimeProvider.System).GetUtcNow();
        _transaction = new Transaction(ToEngineIsolation(level), _database.Committed, _database.NextTransactionId(), startedAt);
        _tempsAtBegin = _temps;
        _tempSavepoints.Clear();
        _database.Register(_transaction);
    }

    public void Commit()
    {
        var transaction = RequireTransaction();
        List<Signal> signals = [];
        try
        {
            if (transaction.Working is not null)
            {
                var checker = new Executor(transaction.Working, new Dictionary<string, object?>(), true);
                if (ForeignKeys)
                {
                    checker.CheckDeferredForeignKeys();
                }

                checker.CheckDeferredKeys();

                _database.Publish(transaction.Base, transaction.Working);
                EndTempsAtCommit();
            }

            KeepCursors();
            signals.AddRange(_pendingSignals);
        }
        catch (RelationalInMemoryException exception)
        {
            transaction.Working?.Undo(0);
            throw exception.InDialect(_compatibility);
        }
        finally
        {
            // A commit that fails sends none of them.
            _pendingSignals.Clear();
            EndTransaction(transaction);
        }

        Apply(signals);
    }

    public void Rollback()
    {
        if (_transaction is { } transaction)
        {
            _temps = _tempsAtBegin;
            _pendingSignals.Clear();
            transaction.Working?.Undo(0);
            EndTransaction(transaction);
        }
    }

    public void Savepoint(string name)
    {
        // Outside a transaction, SAVEPOINT starts one, which the release of the outermost savepoint commits (as in SQLite).
        if (_transaction is null)
        {
            Begin(IsolationLevel.Serializable);
            _transaction!.StartedBySavepoint = true;
        }

        var transaction = RequireTransaction();
        EnsureWriter(transaction);
        transaction.Savepoints.Add((name, transaction.Working!));
        SaveSignals(transaction.Savepoints.Count);
        _tempSavepoints.RemoveRange(transaction.Savepoints.Count - 1, _tempSavepoints.Count - (transaction.Savepoints.Count - 1));
        _tempSavepoints.Add(_temps);
    }

    public void RollbackToSavepoint(string name)
    {
        var transaction = RequireTransaction();
        var index = FindSavepoint(transaction, name);
        transaction.Working!.Undo(transaction.Savepoints[index].State.UndoCount);
        transaction.Working = transaction.Savepoints[index].State;
        RestoreSignals(index);
        _temps = _tempSavepoints[index];
        transaction.Savepoints.RemoveRange(index + 1, transaction.Savepoints.Count - index - 1);
        _database.ActiveWorking = transaction.Working;
    }

    public void ReleaseSavepoint(string name)
    {
        var transaction = RequireTransaction();
        var index = FindSavepoint(transaction, name);
        transaction.Savepoints.RemoveRange(index, transaction.Savepoints.Count - index);
        if (index == 0 && transaction.StartedBySavepoint)
        {
            Commit();
        }
    }

    public void Dispose()
    {
        Rollback();
        _sqliteState.ReleaseNamedLocks();
        _temps = [];
        _database.RemoveListener(this);
    }

    /// <summary>Whether a table exists. Reflects this session's transaction, if any.</summary>
    internal bool HasTable(string name) => ReadCatalog().Contains(name);

    /// <summary>The tables and indexes as DDL, tables first. Reflects this session's transaction, if any.</summary>
    internal IReadOnlyList<SchemaObject> SchemaObjects() => SchemaObjectsOf(ReadCatalog(), _compatibility);

    /// <summary>The schema of a catalog, as the objects that sqlite_master lists them.</summary>
    internal static IReadOnlyList<SchemaObject> SchemaObjectsOf(Catalog catalog, RelationalInMemoryCompatibility compatibility)
    {
        var tables = catalog.Tables.OrderBy(t => t.Def.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var objects = new List<SchemaObject>();
        // Sequences come first: a column default may take its values from one.
        foreach (var (name, state) in catalog.Sequences.Definitions())
        {
            objects.Add(new SchemaObject("sequence", name, Ddl.CreateSequence(name, state, compatibility)) { Replay = true });
        }

        foreach (var table in tables)
        {
            objects.Add(new SchemaObject("table", table.Def.Name, Ddl.CreateTable(table.Def, compatibility), table.Def.Name));
        }

        foreach (var table in tables)
        {
            // A deferrable unique constraint is part of CREATE TABLE.
            foreach (var index in table.Def.Indexes.Where(i => i.Timing == KeyTiming.Immediate))
            {
                objects.Add(new SchemaObject("index", index.Name, Ddl.CreateIndex(table.Def.Name, index, compatibility), table.Def.Name));
            }
        }

        // Views, procedures and triggers are written as their CREATE statements, in creation order, after the tables they use.
        foreach (var item in catalog.Objects)
        {
            switch (item)
            {
                case ViewDef view:
                    objects.Add(new SchemaObject("view", view.Name, view.Sql));
                    break;
                case ProcedureDef procedure:
                    objects.Add(new SchemaObject("procedure", procedure.Name, procedure.Sql));
                    break;
                case TriggerDef trigger:
                    objects.Add(new SchemaObject("trigger", trigger.Name, trigger.Sql));
                    if (trigger.Disabled)
                    {
                        objects.Add(new SchemaObject("index", "disabled " + trigger.Name, $"ALTER TABLE {trigger.Table} DISABLE TRIGGER {trigger.Name}", trigger.Table) { Replay = true });
                    }

                    break;
                case FunctionDef function:
                    objects.Add(new SchemaObject("function", function.Name, function.Sql));
                    break;
                case ExclusionDef exclusion:
                    objects.Add(new SchemaObject("index", exclusion.Name, exclusion.Sql, exclusion.Table));
                    break;
                case MaterializedViewDef materialized:
                    objects.Add(new SchemaObject("materialized view", materialized.Name, materialized.Sql));
                    break;
                case ReadOnlyTableDef readOnly:
                    objects.Add(new SchemaObject("index", "readonly_" + readOnly.Name, readOnly.Sql, readOnly.Name) { AfterRows = true });
                    break;
                case AppendOnlyDef appendOnly:
                    objects.Add(new SchemaObject("index", "appendonly_" + appendOnly.Table, appendOnly.Sql, appendOnly.Table));
                    break;
                case FtsDef fts:
                    objects.Add(new SchemaObject("index", "fts_" + fts.Table, fts.Sql, fts.Table));
                    break;
                case XmlSchemaDef schema:
                    objects.Add(new SchemaObject("type", schema.Name, schema.Sql));
                    break;
                case PropertyGraphDef graph:
                    objects.Add(new SchemaObject("property graph", graph.Name, graph.Sql));
                    break;
                case ObjectTypeDef type:
                    objects.Add(new SchemaObject("type", type.Name, type.Sql));
                    break;
                case RoleDef role:
                    objects.Add(new SchemaObject("type", "role " + role.Name,
                        $"CREATE ROLE \"{role.Name}\"{(role.Superuser ? " SUPERUSER" : "")}{(role.BypassRls ? " BYPASSRLS" : "")}") { Security = true });
                    break;
                case PermissionDef grant:
                    objects.AddRange(GrantObjects(grant, compatibility));
                    break;
                case OwnerDef owner:
                    objects.Add(new SchemaObject("index", "owner " + owner.Object, OwnerSql(catalog, owner)) { Security = true });
                    break;
                case RowSecurityDef security:
                    if (security.Enabled)
                    {
                        objects.Add(new SchemaObject("index", "rls " + security.Table, $"ALTER TABLE {security.Table} ENABLE ROW LEVEL SECURITY", security.Table) { Security = true });
                    }

                    if (security.Force)
                    {
                        objects.Add(new SchemaObject("index", "force rls " + security.Table, $"ALTER TABLE {security.Table} FORCE ROW LEVEL SECURITY", security.Table) { Security = true });
                    }

                    break;
                case SecurityPolicyDef security:
                    objects.Add(new SchemaObject("index", "securitypolicy " + security.Name, security.Sql) { Security = true });
                    break;
                case PolicyDef policy:
                    objects.Add(new SchemaObject("index", $"policy {policy.Table} {policy.Name}", policy.Sql, policy.Table) { Security = true });
                    break;
                case UserTypeDef type:
                    objects.Add(new SchemaObject("type", type.Name, type.Sql));
                    break;
                case ScriptedDef scripted when scripted.Sql.Length > 0:
                    objects.Add(new SchemaObject("type", scripted.Key, scripted.Sql));
                    break;
            }
        }

        // Memberships come last, when every role exists.
        foreach (var role in catalog.Objects.OfType<RoleDef>().Where(r => r.MemberOf.Count > 0))
        {
            foreach (var parent in role.MemberOf)
            {
                objects.Add(new SchemaObject("index", $"member {role.Name} {parent}", $"GRANT \"{parent}\" TO \"{role.Name}\"") { Security = true });
            }
        }

        return objects;
    }

    /// <summary>The statements that make one grantee's privileges on one object.</summary>
    private static IEnumerable<SchemaObject> GrantObjects(PermissionDef grant, RelationalInMemoryCompatibility compatibility)
    {
        var target = grant.Object == PermissionDef.AllTables ? "*.*"
            : grant.Object.StartsWith("sequence::", StringComparison.Ordinal) ? "SEQUENCE " + grant.Object["sequence::".Length..]
            : grant.Object == "routine::*" ? "ALL FUNCTIONS IN SCHEMA public"
            : grant.Object.StartsWith("routine::", StringComparison.Ordinal) ? "FUNCTION " + grant.Object["routine::".Length..]
            : grant.Object == "schema::" ? "SCHEMA public"
            : grant.Object.StartsWith("schema::", StringComparison.Ordinal) ? "SCHEMA " + grant.Object["schema::".Length..]
            : grant.Object;

        string Written(string privilege) => privilege.IndexOf('(') is var open and > 0
            ? $"{privilege[..open]} ({Dialect.Quote(compatibility, privilege[(open + 1)..^1])})"
            : privilege;

        var kinds = grant.Privileges
            .GroupBy(p => p.StartsWith("DENY ", StringComparison.Ordinal) ? "DENY" : p.StartsWith("NOPUBLIC ", StringComparison.Ordinal) ? "REVOKE" : "GRANT");
        foreach (var kind in kinds)
        {
            var privileges = string.Join(", ", kind.Select(p => Written(kind.Key == "GRANT" ? p : p[(p.IndexOf(' ') + 1)..])));
            var suffix = kind.Key == "GRANT" ? "" : " " + kind.Key.ToLowerInvariant();
            yield return new SchemaObject("index", $"grant {grant.Object} {grant.Grantee}{suffix}",
                $"{kind.Key} {privileges} ON {target} {(kind.Key == "REVOKE" ? "FROM" : "TO")} \"{grant.Grantee}\"") { Security = true };
        }
    }

    private static string OwnerSql(Catalog catalog, OwnerDef owner)
    {
        var name = owner.Object;
        var kind = "TABLE";
        if (name.StartsWith("schema::", StringComparison.Ordinal))
        {
            (kind, name) = ("SCHEMA", name.Length == "schema::".Length ? "public" : name["schema::".Length..]);
        }
        else if (name.StartsWith("routine::", StringComparison.Ordinal))
        {
            name = name["routine::".Length..];
            kind = catalog.FindObject("procedure:" + name) is null ? "FUNCTION" : "PROCEDURE";
        }
        else if (name.StartsWith("sequence::", StringComparison.Ordinal))
        {
            (kind, name) = ("SEQUENCE", name["sequence::".Length..]);
        }
        else if (catalog.FindObject("view:" + name) is not null)
        {
            kind = "VIEW";
        }

        return $"ALTER {kind} {name} OWNER TO \"{owner.Owner}\"";
    }

    /// <summary>The AUTOINCREMENT counters of the tables that have one. Reflects this session's transaction, if any.</summary>
    internal IReadOnlyList<(string Table, long Value)> Sequences() =>
        ReadCatalog().Tables
            .Where(t => t.Def.Columns.Any(c => c.Autoincrement))
            .Select(t => (t.Def.Name, t.Sequence))
            .ToList();

    /// <summary>Where each sequence stands, which a backup writes after the rows.</summary>
    internal IReadOnlyList<(string Name, SequenceStore.Definition State)> SequenceStates() => ReadCatalog().Sequences.Definitions();

    /// <summary>Puts a sequence where a backup says it stood.</summary>
    internal void SetSequenceState(string name, long next, long start, bool exhausted) =>
        Mutate(catalog =>
        {
            // Sequences are not copied with the catalog, so a restore that fails has to put this one back itself.
            var sequences = catalog.Sequences;
            var before = sequences.Definitions().FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).State;
            sequences.SetState(name, next, start, exhausted);
            catalog.OnRollback(() => sequences.SetState(name, before.Next, before.Start, before.Exhausted));
        });

    /// <summary>The names of a table's generated columns. Their values are computed, so a backup leaves them out.</summary>
    internal IReadOnlySet<string> GeneratedColumns(string table) =>
        new HashSet<string>(
            ReadCatalog().Find(table)?.Def.Columns.Where(c => c.Generated is not null).Select(c => c.Name) ?? [],
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Lets a backup or restore see and write rows that security predicates would hide or refuse, until disposed.</summary>
    internal IDisposable IgnoringSecurityPolicies()
    {
        _sqliteState.IgnoreSecurityPolicies = true;
        return new Restored(_sqliteState);
    }

    private sealed class Restored(SqliteConnectionState state) : IDisposable
    {
        public void Dispose() => state.IgnoreSecurityPolicies = false;
    }

    /// <summary>True when statements run without privilege checks.</summary>
    internal bool IsSuperuser => _sqliteState.Role is not { } name || ReadCatalog().FindObject("role:" + name) is RoleDef { Superuser: true };

    /// <summary>True when a package declares variables, which a backup does not save.</summary>
    internal bool HasPackageVariables() => ReadCatalog().Objects.Any(o => o is PackageDef { Variables.Count: > 0 } or PackageDef { NeedsContext: true } or PackageSpecDef);

    /// <summary>True when the database has objects that no CREATE statement in a backup would bring back.</summary>
    internal bool HasUnscriptableObjects() => ReadCatalog().Objects.OfType<ScriptedDef>().Any(d => d.Sql.Length == 0 && d is not IndexKindDef);

    /// <summary>True when the database has a system-versioned table, whose history a backup does not yet save.</summary>
    internal bool HasSystemVersionedTables() => ReadCatalog().Tables.Any(t => t.Def.Versioning is not null);

    /// <summary>Sets a table's AUTOINCREMENT counter exactly. Used by restore.</summary>
    internal void SetSequence(string table, long value) =>
        Mutate(catalog => catalog.GetForWrite(table).ReplaceSequence(value));

    /// <summary>Applies a schema or counter change like a write statement: inside the transaction, or as its own commit.</summary>
    internal void Mutate(Action<Catalog> change)
    {
        if (_transaction is { } transaction)
        {
            EnsureWriter(transaction);
            var working = transaction.Working!.Clone();
            change(working);
            transaction.Working = working;
            _database.ActiveWorking = working;
            return;
        }

        AcquireWriter();
        try
        {
            var baseCatalog = _database.Committed;
            var working = baseCatalog.Clone();
            change(working);
            _database.Publish(baseCatalog, working);
        }
        finally
        {
            _database.WriterLock.Release();
        }
    }

    /// <summary>One table or index of the schema, with the DDL that creates it.</summary>
    internal sealed record SchemaObject(string Type, string Name, string Sql, string? Table = null, bool Security = false, bool Replay = false, bool AfterRows = false);

    private QueryResult RunTransactionStatement(TransactionStmt statement)
    {
        switch (statement.Kind)
        {
            case "BEGIN":
                Begin(statement.Isolation is null ? IsolationLevel.Serializable : ParseIsolation(statement.Isolation));
                break;

            case "COMMIT":
                Commit();
                break;

            case "ROLLBACK":
                RequireTransaction();
                Rollback();
                break;

            case "ROLLBACK TO":
                RollbackToSavepoint(statement.Name!);
                break;

            case "SAVEPOINT":
                Savepoint(statement.Name!);
                break;

            case "RELEASE":
                ReleaseSavepoint(statement.Name!);
                break;
        }

        return QueryResult.Empty();
    }

    private QueryResult Write(Statement statement, IReadOnlyDictionary<string, object?> parameters)
    {
        if (_transaction is { } transaction)
        {
            EnsureWriter(transaction);
            var working = WithTemps(transaction.Working!.Clone());
            var executor = new Executor(working, parameters, ForeignKeys)
            {
                ConnectionState = _sqliteState,
                KeepTableVariables = _keepTableVariables,
                DeferForeignKeys = !transaction.ImmediateForeignKeys,
                SessionCursors = Dialect.IsSqlServerFamily(_compatibility),
            };
            QueryResult result;
            try
            {
                result = executor.Run(statement);
            }
            catch (RelationalInMemoryException error) when (IsRollbackConflict(statement, error))
            {
                // OR ROLLBACK ends the transaction with the violation, so every change of the transaction is undone.
                Rollback();
                throw;
            }

            _returned = executor.RanReturn;
            RecordChanges(statement, result);
            KeepTemps(working, transaction.Working!);
            transaction.Working = working;
            _database.ActiveWorking = working;
            // OR FAIL keeps the rows it wrote before the violation, and then fails with it.
            if (executor.PartialFailure is { } partial)
            {
                throw partial;
            }

            return result;
        }

        // Autocommit: the statement is its own transaction.
        AcquireWriter();
        try
        {
            var baseCatalog = _database.Committed;
            var working = WithTemps(baseCatalog.Clone());
            var executor = new Executor(working, parameters, ForeignKeys)
            {
                ConnectionState = _sqliteState,
                KeepTableVariables = _keepTableVariables,
                SessionCursors = Dialect.IsSqlServerFamily(_compatibility),
            };
            var result = executor.Run(statement);
            _returned = executor.RanReturn;
            RecordChanges(statement, result);
            KeepTemps(working, baseCatalog);
            // Outside a transaction every statement commits by itself.
            EndTempsAtCommit();
            _database.Publish(baseCatalog, working);
            if (executor.PartialFailure is { } partial)
            {
                throw partial;
            }

            return result;
        }
        finally
        {
            _database.WriterLock.Release();
        }
    }

    private static bool IsRollbackConflict(Statement statement, RelationalInMemoryException error) =>
        statement is InsertStmt { ConflictAction: "ROLLBACK" } or UpdateStmt { ConflictAction: "ROLLBACK" }
        && Executor.IsConstraintViolation(error.Code);

    /// <summary>The rows a write changed, for SQLite's changes() and total_changes().</summary>
    private void RecordChanges(Statement statement, QueryResult result)
    {
        if (statement is InsertStmt or UpdateStmt or DeleteStmt or MergeStmt or WithWriteStmt)
        {
            _sqliteState.Changes = result.RowsAffected;
            _sqliteState.TotalChanges += result.RowsAffected;
        }
    }

    /// <summary>Takes the writer lock for the transaction on its first write and sets its working state.</summary>
    private void EnsureWriter(Transaction transaction)
    {
        if (transaction.Working is not null)
        {
            return;
        }

        transaction.WaitingForLock = true;
        try
        {
            AcquireWriter();
        }
        finally
        {
            transaction.WaitingForLock = false;
        }

        if (transaction.Isolation is IsolationLevel.Snapshot or IsolationLevel.Serializable)
        {
            // Snapshot and serializable transactions keep the state they began with.
            // A serializable transaction also needs its reads to still hold once it writes: any table a commit
            // changed since BEGIN makes the transaction fail (a table-level conflict, since reads are not tracked per table).
            if (transaction.Isolation == IsolationLevel.Serializable && _database.ChangedSince(transaction.Base))
            {
                _database.WriterLock.Release();
                throw new RelationalInMemoryException(
                    RelationalInMemoryErrorCode.WriteConflict,
                    "A table was changed by another transaction after this serializable transaction began.");
            }

            transaction.HoldsLock = true;
            transaction.Working = transaction.Base.Clone();
        }
        else
        {
            // Read committed and read uncommitted writers start from the latest committed state.
            transaction.HoldsLock = true;
            transaction.Base = _database.Committed;
            transaction.Working = transaction.Base.Clone();
        }

        _database.ActiveWorking = transaction.Working;
    }

    private void AcquireWriter() => _database.AcquireWriter();

    private void EndTransaction(Transaction transaction)
    {
        _sqliteState.EndTransaction();
        EndCursors();
        _signalSavepoints.Clear();
        if (transaction.HoldsLock)
        {
            _database.ActiveWorking = null;
            _database.WriterLock.Release();
        }

        _database.Unregister(transaction);
        _transaction = null;
    }

    /// <summary>The catalog a read sees: its own writes, the snapshot, or the latest committed state.</summary>
    private Catalog ReadCatalog()
    {
        if (_transaction is null)
        {
            return _database.Committed;
        }

        if (_transaction.Working is not null)
        {
            return _transaction.Working;
        }

        return _transaction.Isolation switch
        {
            IsolationLevel.Snapshot or IsolationLevel.Serializable => _transaction.Base,
            IsolationLevel.ReadUncommitted => _database.ActiveWorking ?? _database.Committed,
            _ => _database.Committed,
        };
    }

    private Transaction RequireTransaction() =>
        _transaction ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "No transaction is active.");

    private static int FindSavepoint(Transaction transaction, string name)
    {
        for (var i = transaction.Savepoints.Count - 1; i >= 0; i--)
        {
            if (string.Equals(transaction.Savepoints[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No such savepoint: {name}.");
    }

    private static IsolationLevel ToEngineIsolation(IsolationLevel level) => level switch
    {
        IsolationLevel.Snapshot or IsolationLevel.RepeatableRead => IsolationLevel.Snapshot,
        IsolationLevel.ReadUncommitted => IsolationLevel.ReadUncommitted,
        IsolationLevel.ReadCommitted => IsolationLevel.ReadCommitted,
        IsolationLevel.Serializable or IsolationLevel.Unspecified => IsolationLevel.Serializable,
        _ => throw new ArgumentException($"The isolation level '{level}' is not supported.", nameof(level)),
    };

    private static IsolationLevel ParseIsolation(string text) => text.ToUpperInvariant() switch
    {
        "SNAPSHOT" => IsolationLevel.Snapshot,
        "READ UNCOMMITTED" => IsolationLevel.ReadUncommitted,
        "SERIALIZABLE" => IsolationLevel.Serializable,
        "READ COMMITTED" => IsolationLevel.ReadCommitted,
        _ => throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"Unknown isolation level {text}."),
    };

    private static bool Truthy(object value) => value switch
    {
        long l => l != 0,
        double d => d != 0,
        string s => s.Equals("ON", StringComparison.OrdinalIgnoreCase) || s.Equals("TRUE", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    internal sealed class Transaction
    {
        private volatile bool _holdsLock;
        private volatile bool _waitingForLock;

        public Transaction(IsolationLevel isolation, Catalog snapshot, long id, DateTimeOffset startedAt)
        {
            Isolation = isolation;
            Base = snapshot;
            Id = id;
            StartedAt = startedAt;
        }

        public long Id { get; }

        /// <summary>True for the transaction around a PostgreSQL batch, whose statements check foreign keys as they run.</summary>
        public bool ImmediateForeignKeys { get; set; }

        public DateTimeOffset StartedAt { get; }

        public IsolationLevel Isolation { get; }

        /// <summary>The state the transaction started from (snapshot) or from its lock (serialised).</summary>
        public Catalog Base { get; set; }

        /// <summary>The transaction's own state. Null until its first write.</summary>
        public Catalog? Working { get; set; }

        /// <summary>True once the transaction holds the database's writer lock. Read by the lock inspector on any thread.</summary>
        public bool HoldsLock
        {
            get => _holdsLock;
            set => _holdsLock = value;
        }

        /// <summary>True while the transaction waits for the writer lock on its first write. Read by the lock inspector.</summary>
        public bool WaitingForLock
        {
            get => _waitingForLock;
            set => _waitingForLock = value;
        }

        public List<(string Name, Catalog State)> Savepoints { get; } = [];

        /// <summary>The number of savepoints the transaction has open.</summary>
        public int SavepointCount => Savepoints.Count;

        /// <summary>True when a SAVEPOINT outside a transaction began this one.</summary>
        public bool StartedBySavepoint { get; set; }
    }
}
