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

Call `RelationalInMemoryDatabase.Drop("tests")` to discard a named database.

## How it works

The provider runs on the SQLite storage engine in shared-cache, in-memory mode. It turns on
`PRAGMA foreign_keys` for every connection, so constraint violations raise `DbUpdateException`
with the underlying SQLite error.

## Limitations

- Queries and SQL dialect follow SQLite, so results can differ from SQL Server or PostgreSQL.
  For example, string comparison is case-sensitive only for non-ASCII text.
- Data lives in process memory only.
