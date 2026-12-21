# TNagy.EntityFrameworkCore.RelationalInMemory

An in-memory Entity Framework Core relational provider that keeps relational integrity.
Unlike the EF Core InMemory provider, it enforces foreign keys, unique and check constraints,
NOT NULL, and transactions.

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

## Limitations

- Queries and SQL dialect follow SQLite, so results can differ from SQL Server or PostgreSQL.
  For example, `=` on strings is case-sensitive for all characters (SQLite's default BINARY collation),
  while `LIKE` is case-insensitive for ASCII only.
- Data lives in process memory only.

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

Ten of the scenarios in [`docs/PROVIDER-COMPARISON.md`](docs/PROVIDER-COMPARISON.md) pass here and
fail on the InMemory provider, including the constraint, transaction and raw SQL cases.

### Use it for

- Unit and integration tests of services that depend on relational rules.
- Tests of transaction boundaries and rollback behaviour.
- Regression tests for constraint violations, such as an orphaned row or a duplicate SKU.
- Agent-driven development, where generated code must be checked against the real rules.

### Do not use it for

- Production data or any workload that needs a durable store. Data lives in process memory.
- Verifying SQL Server, PostgreSQL or MySQL specifics. This provider runs on SQLite. Its SQL and
  its query semantics follow SQLite (see Limitations above).
