# Stop testing EF Core against a dictionary: an introduction to RelationalInMemory

Your tests pass. You deploy. A customer row is written with an order that points at nothing, and the
database rejects it, the first time anyone sees it, in production. The test that should have caught it
used the Entity Framework Core InMemory provider, which never checks foreign keys.

**TNagy.EntityFrameworkCore.RelationalInMemory** is an in-memory EF Core provider built for that gap. It is
as quick to start as the InMemory provider, but it keeps the rules a real database keeps: foreign keys,
unique and check constraints, NOT NULL, and transactions. It also emulates the SQL dialect and error
behaviour of twenty-four relational databases, so the tests run against the rules of the engine you deploy to.

## Why the InMemory provider is not enough

The InMemory provider stores entity objects in a dictionary. It does not run SQL, does not enforce
relational rules, and ignores transactions. That makes it fast, and it makes it easy to write tests that
pass for the wrong reasons. Some examples from the comparison in this repository:

- An orphan dependent (an order for a customer who does not exist) is accepted.
- A rolled-back transaction leaves its rows behind.
- A duplicate unique key is accepted.
- A check constraint that rejects a negative price does nothing.

Microsoft's own testing guidance says the InMemory provider does not behave like a real database, and it
points to SQLite in-memory mode as the closer option. The usual alternatives
each cost something. SQLite is faithful about constraints, but it is a different engine from SQL Server or
PostgreSQL, and its results differ in places such as string comparison. Testcontainers runs the real
engine, but it needs Docker on every machine and CI agent.

RelationalInMemory sits between them. It needs no Docker and no server, and its rules follow the database
you choose.

## Getting started

Install the package:

```bash
dotnet add package TNagy.EntityFrameworkCore.RelationalInMemory
```

Choose the database you deploy to and create the context:

```csharp
using Microsoft.EntityFrameworkCore;

var options = new DbContextOptionsBuilder<AppDbContext>()
    .UseRelationalInMemory("tests", compatibility: RelationalInMemoryCompatibility.SqlServer)
    .Options;

using var context = new AppDbContext(options);
context.Database.EnsureCreated();
```

The `compatibility` argument decides how identifiers are quoted, which parameter prefix is used, how
paging is written, how identity columns are declared, and how text comparison behaves. Pick the value
that matches production. The default is `PostgreSql`.

`databaseName` names a database that lives for the life of the process. Two contexts with the same name
share data, and omitting the name gives each context a fresh, private database. `EnsureDeleted()` discards
the database, and `RelationalInMemoryDatabase.Drop("tests")` does the same without a context.

## What it catches

Here is the test that the InMemory provider would have passed. The same code fails here, as it would
against the real database:

```csharp
[TestMethod]
public async Task Order_for_missing_customer_is_rejected()
{
    using var context = new AppDbContext(options);
    context.Orders.Add(new Order { CustomerId = 999, Total = 40m });

    await Assert.ThrowsExactlyAsync<DbUpdateException>(() => context.SaveChangesAsync());
}
```

Failures from `SaveChanges` surface as `DbUpdateException`, and the inner exception is a
`RelationalInMemoryException`. Its `Code` says what went wrong (`ForeignKeyViolation`, `UniqueViolation`,
`CheckViolation`, and so on). `ErrorCode` and `SqlState` carry the native error number and SQLSTATE of the
emulated database, so a duplicate key reports `2627` under SQL Server and `1062` under MySQL.

Transactions behave as they do in production. `SaveChanges` is atomic: if one row in a batch is invalid,
none of the batch is written. Explicit transactions commit or roll back, savepoints work, and snapshot
isolation gives each transaction a consistent view. A test that depends on rollback is trustworthy here.

## Behaviour you can rely on

- **Foreign keys** are enforced on every connection. Cascade, restrict and set-null delete rules run inside
  the engine.
- **Generated keys** are never reused, even after a delete, as in the real engines.
- **Raw SQL** runs, and the engine parses the dialect's identifiers, literals and paging. The InMemory
  provider cannot run raw SQL at all.
- **Diagnostics** are built in. You can record the statements a context sends, simulate a busy or full
  database, inject faults, and flag an unexpectedly large number of statements. These are useful for
  testing how your code behaves when the database misbehaves.

## Where it is not the same as a real server

Be honest about the limits. Check the Limitations section of the README before you rely on the provider
for a feature. In particular, a few engines do not enforce the constraints they declare. Redshift,
Snowflake, Databricks and Azure Synapse declare keys without enforcing them, and the provider follows
that behaviour. The emulation is also not the real engine: a few features are outside the engine's SQL
subset and raise `NotSupported`. For a final check of behaviour the engine itself decides, keep a small
number of integration tests against the real server.

## Try it on your own tests

If your tests use the InMemory provider today, the change is usually one line: replace
`UseInMemoryDatabase` with `UseRelationalInMemory` and choose the compatibility value that matches
production. Then run the suite. Tests that break are usually tests that were relying on a constraint that
the real database would have enforced.

The project is MIT-licensed. The source, the compatibility table and the feature-by-feature test map are
in the repository, at <https://github.com/nagytam/TNagy.EntityFrameworkCore.RelationalInMemory>.
