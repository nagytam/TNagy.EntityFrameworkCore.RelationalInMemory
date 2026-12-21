# TNagy.EntityFrameworkCore.RelationalInMemory

An in-memory Entity Framework Core relational provider that keeps relational integrity.
Unlike the EF Core InMemory provider, it enforces primary keys, foreign keys (single, composite,
self-referencing and to alternate keys), unique, filtered and composite indexes, check constraints,
NOT NULL, and transactions with savepoints and snapshot isolation. Every rule is checked by the
provider's own relational engine, so a test that passes here fails the same way it would against a
real relational database.

## Usage

```csharp
using Microsoft.EntityFrameworkCore;

var options = new DbContextOptionsBuilder<AppDbContext>()
    .UseRelationalInMemory("tests")          // shared by every context using the name "tests"
    .Options;

using var context = new AppDbContext(options);
context.Database.EnsureCreated();
```

`UseRelationalInMemory` accepts:

- `databaseName`: the named database. Omit it to get a fresh, unique database.
- `enforceForeignKeys`: defaults to `true`.

`context.Database.EnsureDeleted()` discards the named database. `RelationalInMemoryDatabase.Drop("tests")`
does the same without a context. `RelationalInMemoryDatabase.Exists("tests")` tells whether it is alive, and
`RelationalInMemoryDatabase.SetLockTimeout("tests", timeout)` changes how long a writer waits for another writer.

## How it works

The provider has its own in-process relational engine. It has no dependency on SQLite or any other
database library, and its only runtime dependency is Entity Framework Core's relational layer.

- Data lives in process memory, in tables that the engine checks on every write.
- Entity Framework generates the SQL, and the engine runs it. It implements the SQL subset that EF Core
  generates for relational providers: `SELECT` with joins, subqueries, grouping and paging; `INSERT`,
  `UPDATE` and `DELETE` with `RETURNING`; `CREATE`/`DROP` for tables and indexes; transaction and savepoint
  statements; and the `PRAGMA` statements listed below.
- Readers never wait for writers. Writers take one lock per database, held from their first write until
  they commit or roll back.
- Constraint violations raise `DbUpdateException` (from `SaveChanges`) or `RelationalInMemoryException`
  (from raw SQL and commits), with a `Code` from `RelationalInMemoryErrorCode`.

## Supported features

| Area | What works |
|------|-----------|
| Primary keys | Integer keys with `AUTOINCREMENT` (a deleted id is not reused), string keys, composite keys |
| Foreign keys | Single and composite keys, self-referencing keys, foreign keys to alternate keys, cascade, restrict and set-null actions, `PRAGMA foreign_key_check` |
| Indexes | Unique, non-unique, composite and filtered (partial) indexes. Unique and filtered unique indexes are enforced; all of them are stored and reported by `PRAGMA index_list` |
| Other constraints | Unique alternate keys, check constraints, NOT NULL |
| Transactions | Commit and rollback, atomic `SaveChanges`, savepoints, and the isolation levels `ReadUncommitted`, `ReadCommitted`, `Serializable` and `Snapshot` (see Limitations) |
| Backup | XML backup and restore that keeps the schema, indexes, keys and id counters |

The complete list, with the test that covers each behaviour, is in
[docs/DATABASE-FEATURES.md](docs/DATABASE-FEATURES.md).

### Schema introspection

The schema can be inspected with `PRAGMA table_info('Table')`, `PRAGMA index_list('Table')` and
`PRAGMA foreign_key_list('Table')`, which return the columns that SQLite uses for these pragmas.
`PRAGMA foreign_keys` reads or sets enforcement for the connection.

## Limitations

- The engine implements the SQL that EF Core generates plus a common subset of SQL. It is not a complete
  SQL database. Statements outside that subset fail with a `NotSupported` or `SyntaxError` error code.
- Strings compare case-sensitively, character by character. `LIKE` is case-insensitive for ASCII letters only.
- Query plans are not computed: lookups scan the table. Unique indexes are still enforced, so uniqueness
  is checked on every write, but queries do not use non-unique or filtered indexes for speed.
  `EXPLAIN` is not supported.
- Data lives in process memory only.
- A writer waits for the database's writer lock for 30 seconds by default, then fails with
  `RelationalInMemoryErrorCode.LockTimeout`. Use `SetLockTimeout` to change the wait. Give each parallel test
  its own database name rather than sharing one database across parallel writers.
- `Snapshot` transactions read the state they began with. When two snapshot transactions change the same
  table, the first to commit wins and the other fails with `RelationalInMemoryErrorCode.WriteConflict`.
- `ReadCommitted` and `Serializable` do not hold a read snapshot: each read sees the latest committed state, so
  a transaction can see another transaction's commit between two reads. Writers are serialised under both, so
  two writers never interleave their changes. Use `Snapshot` when a transaction needs a stable view.
- `ReadUncommitted` lets a transaction read rows another open transaction has not committed. Use it only where a
  dirty read is wanted.
- `PRAGMA foreign_keys` cannot change inside a transaction, as in SQLite: the statement does nothing there.

## Why use this provider instead of the EF Core InMemory provider?

The EF Core InMemory provider is a dictionary of entity objects. It does not run SQL and does not
enforce relational rules, so code that passes its tests can still fail against a real database. This
provider keeps the relational rules that real databases enforce:

- **Foreign keys** are enforced on every connection. Inserting a dependent with a missing principal,
  deleting a principal that still has restricted dependents, or setting a required foreign key to
  `NULL` all fail, as they do in production.
- **Cascade, restrict and set-null delete behaviours** run inside the engine, so the results match
  the schema you deploy.
- **Unique indexes, check constraints and NOT NULL columns** are enforced, so duplicate keys and invalid
  values are caught by tests instead of in production.
- **Transactions are real.** `SaveChanges` is atomic, explicit transactions commit or roll back, savepoints
  (`CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint`) work, and snapshot isolation gives each
  transaction a consistent view. The InMemory provider ignores transactions, so a rolled-back change stays visible.
- **Raw SQL works.** Tests can run `ExecuteSqlRaw` and `SqlQueryRaw`, and they see the same rules
  as EF writes. The InMemory provider cannot run raw SQL.
- **`EnsureDeleted` and `Drop` discard the database,** so each test can start from a clean state.

### Why AI agents and automated testing benefit

Agents and automated pipelines write code, run the tests, read the failures and fix them. A test
suite is only useful to them if a green result means the code is correct. The InMemory provider
weakens that signal in four ways:

1. **False greens.** An agent that inserts an orphaned `Order` sees the test pass with the InMemory
   provider. It then ships code that fails in production. With this provider, the same mistake
   fails the test, so the agent fixes it before merging.
2. **Clear, actionable failures.** Violations carry a `RelationalInMemoryErrorCode` such as
   `ForeignKeyViolation`, `UniqueViolation`, `PrimaryKeyViolation` or `NotNullViolation`, and the
   constraint name in the message. An agent can match the code to the fix without guessing.
3. **Deterministic, isolated state.** Each test can open a uniquely named database with
   `UseRelationalInMemory(name)` and drop it afterwards. Tests run in parallel without sharing state,
   and nothing has to be provisioned on a server, so the same suite runs on a laptop, in a sandboxed
   agent, or in CI.
4. **Fast feedback without infrastructure.** No Docker, no database server and no network. An agent
   can run the full suite in its own sandbox after every edit, which keeps the feedback loop short.

Twelve of the scenarios in [`docs/PROVIDER-COMPARISON.md`](docs/PROVIDER-COMPARISON.md) pass here and
fail on the InMemory provider, including the constraint, transaction, primary key and raw SQL cases.

The InMemory provider does not check unique indexes or foreign keys at all, so a unique index, a filtered
unique index or a foreign key to an alternate key is simply not checked there (see scenarios 1 and 3).
Here each of them is enforced, and the schema can be inspected with `PRAGMA index_list` and
`PRAGMA foreign_key_list`.

### Use it for

- Unit and integration tests of services that depend on relational rules.
- Tests of transaction boundaries, isolation and rollback behaviour.
- Regression tests for constraint violations, such as an orphaned row or a duplicate SKU.
- Agent-driven development, where generated code must be checked against the real rules.

### Do not use it for

- Production data or any workload that needs a durable store. Data lives in process memory.
- Verifying the specifics of SQL Server, PostgreSQL or MySQL. The engine implements its own SQL subset and
  its own semantics (see Limitations above).
- Large data sets or performance tests. Lookups scan tables, and each write copies the rows it changes.

## Backup and restore to XML

A database can be written to an XML file and restored later, for example to start a test from a known
state or to keep a fixture that another test run can load.

```csharp
using var context = new AppDbContext(options);

// Write tables, indexes and every row to a file.
context.Database.BackupToXml("fixture.xml");

// Later, in a fresh database: create the schema from the file and load the rows.
using var fresh = new AppDbContext(newOptions);
fresh.Database.RestoreFromXml("fixture.xml");
```

Streams work as well: `BackupToXml(Stream)` and `RestoreFromXml(Stream)`.

**What is stored.** The file records the schema of every table and index as DDL, each row with a type for
every value, and the `AUTOINCREMENT` counters, so an id that was deleted before the backup is not handed out
again after a restore. Integers, reals, text, blobs and NULLs round-trip exactly. Text that XML cannot carry
unchanged, such as control characters, carriage returns, or unpaired surrogates, is base64-encoded, so those
values also round-trip.

**How a restore behaves.**
- All existing rows are replaced by the rows in the file.
- Tables and indexes that are missing in the target database are created from the stored schema.
  Tables that already exist are not altered, so the target must have compatible columns.
- The restore runs in one transaction. Foreign keys are checked with `PRAGMA foreign_key_check` before
  the commit. If the data violates a foreign key, or the file is malformed, the database is left unchanged.
- Foreign key enforcement is restored to its previous setting afterwards.
- A restore cannot run inside a transaction you opened yourself. A backup can: it then reads the state the
  transaction sees.

**The file format.** Version 1. The root element is `RelationalInMemoryBackup`, with `version`,
`database` (the database name) and `createdUtc` attributes. A restore rejects other versions. Files written
by earlier releases (which stored SQLite DDL under the same version number) must be recreated from the database.

**Limits.**
- The file is read and written in one pass, but the whole database is held in memory during a restore.
  It is meant for test fixtures and small databases, not for large data sets.
- The backup does not store EF Core model metadata, migrations history or the context type. Restore the
  database into a context whose model matches the file.
- A backup does not preserve the connection's keep-alive state. Restore into a database name you choose.

Backup and restore are tested in `BackupRestoreTests` and `KeysBackupTests`: round trips across databases,
control characters and carriage returns, blobs, replacement of existing rows, schema creation from the file,
rollback on a foreign key violation, version checks, and foreign key enforcement after a restore.
