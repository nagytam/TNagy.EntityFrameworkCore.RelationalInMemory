# TNagy.EntityFrameworkCore.RelationalInMemory

An in-memory Entity Framework Core relational provider that keeps relational integrity.
Unlike the EF Core InMemory provider, it enforces primary keys, foreign keys (single, composite,
self-referencing and to alternate keys), unique, filtered and composite indexes, check constraints,
NOT NULL, and transactions with savepoints. Every rule is checked by the database engine, so a test
that passes here fails the same way it would against a real relational database.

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
does the same without a context.

## How it works

The provider runs on the SQLite storage engine in shared-cache, in-memory mode. It turns on
`PRAGMA foreign_keys` for every connection, so constraint violations raise `DbUpdateException`
with the underlying SQLite error.

## Supported features

| Area | What works |
|------|-----------|
| Primary keys | Integer keys with `AUTOINCREMENT` (a deleted id is not reused), string keys, composite keys |
| Foreign keys | Single and composite keys, self-referencing keys, foreign keys to alternate keys, cascade, restrict and set-null actions, `PRAGMA foreign_key_check` |
| Indexes | Unique, non-unique, composite and filtered (partial) indexes; the query planner uses them; EF creates indexes on foreign key columns |
| Other constraints | Unique alternate keys, check constraints, NOT NULL |
| Transactions | Commit and rollback, atomic `SaveChanges`, savepoints, `ReadUncommitted` and `Serializable` isolation |
| Backup | XML backup and restore that keeps the schema, indexes, keys and id counters |

The complete list, with the test that covers each behaviour, is in
[docs/DATABASE-FEATURES.md](docs/DATABASE-FEATURES.md).

## Limitations

- Queries and SQL dialect follow SQLite, so results can differ from SQL Server or PostgreSQL.
  For example, `=` on strings is case-sensitive for all characters (SQLite's default BINARY collation),
  while `LIKE` is case-insensitive for ASCII only.
- Data lives in process memory only.
- Snapshot isolation is not supported (`BeginTransaction(IsolationLevel.Snapshot)` throws `ArgumentException`).
- Writers that share a database are serialised by SQLite's shared-cache table locks. A second writer waits about
  30 seconds, then fails with SQLite code 262 (`SQLITE_LOCKED_SHAREDCACHE`). Do not expect parallel writes to one
  database to succeed. Give each parallel test its own database name.
- `PRAGMA read_uncommitted` lets a `ReadUncommitted` transaction read rows another open transaction has not
  committed. Use it only where a dirty read is wanted.

## Why use this provider instead of the EF Core InMemory provider?

The EF Core InMemory provider is a dictionary of entity objects. It does not run SQL and does not
enforce relational rules, so code that passes its tests can still fail against a real database. This
provider keeps the relational rules that real databases enforce:

- **Foreign keys** are enforced on every connection. Inserting a dependent with a missing principal,
  deleting a principal that still has restricted dependents, or setting a required foreign key to
  `NULL` all fail, as they do in production.
- **Cascade, restrict and set-null delete behaviours** run inside the database, so the results match
  the schema you deploy.
- **Unique indexes, check constraints and NOT NULL columns** are enforced, so duplicate keys and invalid
  values are caught by tests instead of in production.
- **Transactions are real.** `SaveChanges` is atomic, explicit transactions commit or roll back, and
  savepoints (`CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint`) work. The InMemory
  provider ignores transactions, so a rolled-back change stays visible.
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
2. **Clear, actionable failures.** Violations surface as `DbUpdateException` with the SQLite error
   code (for example `787` for a foreign key failure, `2067` for a unique key, `1299` for NOT NULL)
   and the constraint name in the message. An agent can match the code to the fix without guessing.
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
Here each of them is enforced, and the schema can be inspected with `pragma_index_list`,
`pragma_foreign_key_list` and `EXPLAIN QUERY PLAN`.

### Use it for

- Unit and integration tests of services that depend on relational rules.
- Tests of transaction boundaries and rollback behaviour.
- Regression tests for constraint violations, such as an orphaned row or a duplicate SKU.
- Agent-driven development, where generated code must be checked against the real rules.

### Do not use it for

- Production data or any workload that needs a durable store. Data lives in process memory.
- Verifying SQL Server, PostgreSQL or MySQL specifics. This provider runs on SQLite. Its SQL and
  its query semantics follow SQLite (see Limitations above).

## Backup and restore to XML

A database can be written to an XML file and restored later, for example to start a test from a known
state or to keep a fixture that another test run can load.

```csharp
using var context = new AppDbContext(options);

// Write tables, indices and every row to a file.
context.Database.BackupToXml("fixture.xml");

// Later, in a fresh database: create the schema from the file and load the rows.
using var fresh = new AppDbContext(newOptions);
fresh.Database.RestoreFromXml("fixture.xml");
```

Streams work as well: `BackupToXml(Stream)` and `RestoreFromXml(Stream)`.

**What is stored.** The file records the schema (the `CREATE` statements of every table and index),
each row with a type for every value, and the `AUTOINCREMENT` counters, so an id that was deleted before
the backup is not handed out again after a restore. Integers, reals, text, blobs and NULLs round-trip exactly.
Text that XML cannot carry unchanged, such as control characters, carriage returns, or unpaired
surrogates, is base64-encoded, so those values also round-trip.

**How a restore behaves.**
- All existing rows are replaced by the rows in the file.
- Tables and indices that are missing in the target database are created from the stored schema.
  Tables that already exist are not altered, so the target must have compatible columns.
- The restore runs in one transaction. Foreign keys are checked with `PRAGMA foreign_key_check` before
  the commit. If the data violates a foreign key, or the file is malformed, the database is left unchanged.
- Foreign key enforcement is restored to its previous setting afterwards.
- A restore cannot run inside a transaction you opened yourself. A backup can: it then reads the rows
  you have written so far.

**The file format.** Version 1. The root element is `RelationalInMemoryBackup`, with `version`,
`database` (the database name) and `createdUtc` attributes. A restore rejects other versions.

**Limits.**
- The file is read and written in one pass, but the whole database is held in memory during a restore.
  It is meant for test fixtures and small databases, not for large data sets.
- The backup does not store EF Core model metadata, migrations history or the context type. Restore the
  database into a context whose model matches the file.
- A backup does not preserve the connection's keep-alive state. Restore into a database name you choose.

Backup and restore are tested in `BackupRestoreTests`: round trips across databases, control characters and
carriage returns, blobs, replacement of existing rows, schema creation from the file, rollback on a
foreign key violation, version checks, and foreign key enforcement after a restore.
