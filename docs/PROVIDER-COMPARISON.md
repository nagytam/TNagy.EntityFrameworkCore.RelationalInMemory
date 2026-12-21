# RelationalInMemory vs. EF Core InMemory: test comparison

Each scenario below is a test in
[`ProviderComparisonTests.cs`](../tests/TNagy.EntityFrameworkCore.RelationalInMemory.Tests/ProviderComparisonTests.cs).
The same code runs against both providers. Every scenario passes on RelationalInMemory. Results on
EF Core InMemory (11.0.1) were recorded by the `InMemoryOutcomes_AreRecorded` test.

## Scenarios that work here but fail on EF Core InMemory

| # | Scenario | RelationalInMemory | EF Core InMemory | Why InMemory fails |
|---|----------|--------------------|------------------|--------------------|
| 1 | Orphan dependent is rejected | passes | fails | InMemory does not enforce foreign keys. |
| 2 | Rolled-back transaction leaves no data | passes | fails | InMemory ignores transactions, so the rolled-back row stays. |
| 3 | Duplicate unique key is rejected | passes | fails | InMemory does not enforce unique indexes. |
| 4 | Check constraint rejects a negative price | passes | fails | InMemory does not enforce check constraints. |
| 5 | NOT NULL is enforced for raw SQL writes | passes | fails | InMemory cannot run raw SQL. |
| 6 | Restrict blocks deleting a customer with orders (raw SQL) | passes | fails | InMemory cannot run raw SQL, and does not enforce restrict. |
| 7 | Failing SaveChanges is atomic | passes | fails | InMemory writes the valid row even when a later row is invalid. |
| 8 | Savepoint rollback keeps earlier work | passes | fails | InMemory does not support savepoints. |
| 9 | Bulk ExecuteDelete is rolled back in a transaction | passes | fails | InMemory does not support `ExecuteDelete` in a transaction. |
| 10 | `PRAGMA foreign_key_check` reports orphan rows | passes | fails | InMemory cannot run raw SQL. |
| 13 | Duplicate primary key via raw SQL is rejected | passes | fails | InMemory cannot run raw SQL, so the database never sees the duplicate key. |
| 14 | Duplicate primary key across contexts is rejected | passes | fails | InMemory throws `ArgumentException` ("An item with the same key has already been added") instead of a `DbUpdateException`. The key is rejected in both providers, but only this provider reports it as a database error. |

## Scenarios that pass on both providers

| # | Scenario | RelationalInMemory | EF Core InMemory |
|---|----------|--------------------|------------------|
| 11 | EnsureDeleted discards the data | passes | passes |
| 12 | Cascade delete removes dependent lines | passes | passes |

These are kept as a control: they show that the comparison fails only where InMemory really differs.

## Reading the results

- A failure on InMemory means the behaviour is missing or different there, not that the test is wrong.
- Scenarios 5, 6, 10 and 13 need raw SQL, which only this provider supports.
- Scenario 14 is a subtle one. Both providers refuse the duplicate key, so a test that only checks for an
  exception passes on both. A test that asserts the database error type or code fails on InMemory.
- The features that are not in this table (unique and filtered indexes, composite foreign keys, foreign keys to
  alternate keys) are listed with their tests in [DATABASE-FEATURES.md](DATABASE-FEATURES.md).
- Scenarios 2, 7 and 9 depend on transactions. An agent or CI job that relies on rollback passes here
  and gets a false green on InMemory.
