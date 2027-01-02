# Database feature coverage

This document lists what RelationalInMemory supports, how each behaviour is enforced, and the test that
checks it. Run the suite with `dotnet test`. Every row below is covered by at least one test.

Failures are reported as `RelationalInMemoryException`, whose `Code` is one of these values of
`RelationalInMemoryErrorCode`. EF Core wraps them in `DbUpdateException` when they come from `SaveChanges`.

| Code | Meaning |
|------|---------|
| `ForeignKeyViolation` | A foreign key has no matching principal, or a referenced key is changed or deleted |
| `UniqueViolation` | A unique index or alternate key is violated |
| `PrimaryKeyViolation` | A primary key is duplicated |
| `NotNullViolation` | A required column is NULL |
| `CheckViolation` | A check constraint fails |
| `SyntaxError` | The SQL text could not be parsed |
| `NotFound` | A table, column, index, parameter or savepoint does not exist |
| `LockTimeout` | Another writer held the database for longer than the lock timeout |
| `WriteConflict` | A snapshot transaction changed a table that another transaction changed after the snapshot began |
| `NotSupported` | The statement or value is outside the engine's SQL subset |
| `InvalidValue` | A value does not match its column type, or an argument is invalid |

## Primary keys

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| Single integer key, generated | Autoincrement column: the id is the next value of the table's counter | `IntegerPrimaryKey_IsDeclaredAsAutoincrement`, `IntegerPrimaryKey_IsGenerated_AndNotReusedAfterDelete` |
| Generated ids are not reused after a delete | The counter is kept with the table and is written to the backup | `IntegerPrimaryKey_IsGenerated_AndNotReusedAfterDelete`, `Restore_KeepsAutoincrementCounter_SoDeletedIdsAreNotReused` |
| Primary key declared on a column | `PRIMARY KEY` in the table definition; `PRAGMA table_info` reports `pk` | `CompositePrimaryKey_IsDeclaredOnBothColumns` |
| String key | Primary key map (`PrimaryKeyViolation`) | `StringPrimaryKey_RejectsDuplicate` |
| Composite key | Primary key map over the column tuple (`PrimaryKeyViolation`) | `CompositePrimaryKey_RejectsDuplicateAcrossContexts`, `CompositePrimaryKey_AllowsSameFirstColumn_WithDifferentSecond` |
| Duplicate key through raw SQL | Rejected by the engine | `RawInsert_WithDuplicateIntegerKey_IsRejected`, `RawUpdate_OfCompositeKey_ToExistingKey_IsRejected`, scenario 13 in the comparison |
| Duplicate key across contexts | The database rejects the insert, whichever context writes it | `CompositePrimaryKey_RejectsDuplicateAcrossContexts`, scenario 14 in the comparison |

## Foreign keys

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| Enforced on every connection | Each connection starts with enforcement on (`PRAGMA foreign_keys`) | `ForeignKeys_AreEnforcedByDefault`, `ForeignKeys_AreEnforced_OnEveryNewConnection`, `ForeignKeys_AreEnforced_WhenConnectionIsOpenedAsynchronously` |
| Missing principal on insert or update | `ForeignKeyViolation` | `InsertingDependent_WithMissingPrincipal_Throws`, `UpdatingForeignKey_ToMissingPrincipal_Throws` |
| Restrict | `ForeignKeyViolation` when the principal is deleted | `DeletingPrincipal_WithRestrictedDependents_Throws` |
| Cascade | Dependents are deleted by the delete itself | `DeletingAncestor_CascadesToDependents`, `Cascade_ThroughTwoLevels_IsRolledBack_WithTransaction` |
| Set null | The foreign key column becomes NULL | `DeletingOptionalPrincipal_SetsDependentForeignKeyToNull` |
| Composite foreign key | Matches the pair of columns, not each one alone (`ForeignKeyViolation`) | `CompositeForeignKey_RejectsMissingPrincipal`, `CompositeForeignKey_RejectsPairThatDoesNotExist_EvenWhenEachColumnDoes`, `CompositeForeignKey_CascadeDelete_RemovesDependents` |
| Foreign key to an alternate key | Points at a unique non-key column (`ForeignKeyViolation`) | `ForeignKeyToAlternateKey_AcceptsKnownName`, `ForeignKeyToAlternateKey_RejectsUnknownName`, `ForeignKeyToAlternateKey_RejectsRenamingReferencedName`, `ForeignKeyMetadata_DescribesCompositeAndAlternateKeyTargets` |
| Alternate key is unique | Unique key map (`UniqueViolation`) | `AlternateKey_IsUnique` |
| Self-referencing foreign key | Same rules as any foreign key | `SelfReferencingForeignKey_RejectsMissingManager`, `SelfReferencingForeignKey_DeletingManager_SetsReportsToNull` |
| Foreign key metadata in the schema | `PRAGMA foreign_key_list('Table')` | `ForeignKeyMetadata_IsCreatedInSchema`, `ForeignKeyMetadata_DescribesCompositeAndAlternateKeyTargets` |
| Orphans found after the fact | `PRAGMA foreign_key_check` | `ForeignKeyCheck_FindsOrphans_InsertedBypassingEf`, `DeferredCheck_ViaForeignKeyCheckPragma_ReportsAllViolationsAtOnce` |
| Enforcement is off when asked | `enforceForeignKeys: false` | `ForeignKeys_AreOff_WhenDisabled`, `OrphanRows_CanBeInserted_WhenForeignKeysAreDisabled` |
| Foreign key pragma cannot change inside a transaction | `PRAGMA foreign_keys` is a no-op inside a transaction | `ForeignKeyPragma_CannotBeDisabledInsideTransaction` |

## Indexes

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| Non-unique index | Created from the model and listed by `PRAGMA index_list` | `NonUniqueIndex_IsCreatedInSchema` |
| Non-unique index allows duplicates | Only the index exists; it does not constrain values | `NonUniqueIndex_AllowsDuplicateValues` |
| Unique index | `UniqueViolation` | `DuplicateUniqueKey_Throws`, `UpdatingUniqueKey_ToExistingValue_Throws`, `DeletedUniqueKey_CanBeReused` |
| Composite unique index | Matches the tuple of columns (`UniqueViolation`) | `CompositeUniqueIndex_RejectsDuplicateTuple_ButAllowsPartialMatch` |
| Filtered (partial) unique index | Only rows that match the filter are checked | `FilteredIndex_IsPartialInSchema`, `FilteredUniqueIndex_AllowsDuplicates_WhileRowsAreInactive`, `FilteredUniqueIndex_RejectsDuplicateActiveRows`, `FilteredUniqueIndex_IsEnforcedWhenAnInactiveRowIsActivated` |
| Descending key column | `CREATE INDEX … (col DESC)`, or EF Core `IsDescending`. The order is stored in the schema and survives backup and restore; a unique descending index is enforced like any unique index | `IndexSupportTests` (`CreateIndex_DescendingColumn_IsStoredWithItsOrder`, `DescendingIndex_SurvivesBackupAndRestore`, `EntityFrameworkModel_DescendingIndex_IsCreatedDescending`, `MigrationOperations_DescendingIndex_IsGeneratedWithDesc`) |
| Index rename | `ALTER INDEX name RENAME TO new`, the MySQL form `ALTER TABLE t RENAME INDEX a TO b`, and EF Core `RenameIndexOperation`. The index keeps its columns, filter and uniqueness. The new name must be free | `IndexSupportTests` (`AlterIndexRenameTo_ChangesTheNameAndKeepsTheUniqueRule`, `AlterTableRenameIndex_MySqlForm_ChangesTheName`, `AlterIndexRenameTo_ExistingName_IsRejected_AndLeavesBothIndexes`, `MigrationOperations_RenameIndex_IsGeneratedAndRuns`) |
| Indexes survive backup and restore | The index definition, including its filter, is stored with the schema | `Backup_IncludesIndicesAndTheirDefinitions`, `Backup_KeepsFilteredUniqueIndex_AndItsEnforcementAfterRestore` |
| MySQL index forms | `INDEX`/`KEY [name] (cols)` and `UNIQUE KEY [name] (cols)` inside `CREATE TABLE`; `ALTER TABLE t ADD INDEX`/`ADD KEY`/`ADD UNIQUE KEY`; `ALTER TABLE t DROP INDEX`/`DROP KEY`. A name is optional; the default is `IX_t_cols` or `UQ_t_cols`. A unique index is checked against the existing rows | `IndexSupportTests` (`CreateTable_InlineIndexAndUniqueKey_AreDeclaredWithTheTable`, `CreateTable_KeyWithoutName_GetsADefaultNameAndIsNotUnique`, `AlterTableAddIndex_IsNotUnique_AndDuplicatesAreAllowed`, `AlterTableAddUniqueKey_ChecksExistingRows`, `AlterTableDropIndex_RemovesPlainAndUniqueIndexes`, `AlterTableDropIndex_MissingIndex_IsNotFound_UnlessIfExists`) |
| `INCLUDE` columns | `CREATE INDEX … (key) INCLUDE (cols)`. Included columns are stored and must exist, but they do not order or constrain the index. They are kept by backup and by column rename, and a column they use cannot be dropped | `IndexSupportTests` (`CreateIndex_IncludeColumns_AreStoredAsNonKeyColumns`, `CreateIndex_IncludeOfMissingColumn_IsNotFound`, `IncludeColumn_IsKeptByRenameAndProtectedFromDrop`, `IncludeColumns_SurviveBackupAndRestore`) |
| `USING` method and `CONCURRENTLY` | `CREATE INDEX CONCURRENTLY … USING btree (…)` (PostgreSQL) and `… (…) USING BTREE` (MySQL) are accepted. The method is read and not stored, because it does not change what the index enforces | `IndexSupportTests` (`CreateIndex_UsingMethodAndConcurrently_AreAccepted`) |
| Index introspection | `PRAGMA index_info(name)` lists the key columns in order (`seqno`, `cid`, `name`). `PRAGMA index_xinfo(name)` adds `desc`, `coll` and `key`, and lists the INCLUDE columns with `key` 0. An unknown index gives no rows, as in SQLite | `IndexSupportTests` (`IndexInfo_ListsKeyColumnsInOrder_WithTheirSortOrder`, `IndexInfo_UnknownIndex_ReturnsNoRows`) |

Equality lookups use indexes. For `WHERE col = value` (ANDed with other conditions), where the columns of the primary key
or of an unfiltered index all have such a condition, the engine reads only the rows with that key, in row order. The
WHERE clause is still applied to them, so the result is the same as a scan. A lookup is not used when the constant is
NULL, the constant's type is not the column's storage type, or the column has a COLLATE clause; a filtered index is not
used for lookups. Every other query scans its table. `EXPLAIN` names the primary key or index each table is searched through, or says that it is scanned.

| Lookup | Tests |
|--------|-------|
| Primary key, non-unique, composite, and ANDed lookups; NULL, contradictory and aliased columns; joins and correlated subqueries | `IndexLookupTests` |
| Lookups stay correct across updates, deletes, rollback, truncate, DROP INDEX, column rename and restore | `IndexLookupTests` |

## Other constraints

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| NOT NULL | `NotNullViolation` | `NullValue_InRequiredColumn_IsRejectedByTheDatabase`, `RequiredProperty_SetToNull_FailsSaveChanges` |
| Check constraint | `CheckViolation` | `NegativePrice_ViolatesCheckConstraint`, `UpdatingPrice_ToNegative_ViolatesCheckConstraint`, `ZeroPrice_IsAccepted` |

## Transactions

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| Commit makes changes visible to other contexts | Commit publishes the transaction's state | `CommittedTransaction_PersistsChanges_ForOtherContexts` |
| Rollback discards changes | The transaction's state is dropped | `RolledBackTransaction_DiscardsChanges`, `ForeignKeyCascade_IsRolledBack_WithTransaction` |
| Uncommitted changes are dropped when the transaction is disposed | Disposal rolls back | `UncommittedTransaction_IsRolledBack_WhenDisposed`, `DisposingContext_WithOpenTransaction_RollsBackOnDispose` |
| `SaveChanges` is atomic | One transaction per call | `SaveChanges_OutsideExplicitTransaction_IsAtomic`, `ForeignKeyViolation_RollsBackWholeSaveChanges`, `ConstraintViolationInsideTransaction_LeavesNoPartialWrites_AfterRollback` |
| Savepoints | `CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint` | `Savepoint_RollbackToSavepoint_KeepsWorkBeforeIt`, `Savepoint_ReleasedSavepoint_KeepsWorkOnCommit`, `NestedSavepoints_RollbackToMiddle_DiscardsInnerAndLaterWork_KeepsOuter`, `ForeignKeyViolation_InsideSavepoint_CanBeRolledBack_AndTransactionCommits` |
| Bulk `ExecuteDelete` rolls back | Part of the transaction | `BulkExecuteDelete_IsRolledBack` |
| Transactions cannot be nested with another `BeginTransaction` | Error | `Transaction_CanNotBeNested_UsingAnotherBeginTransaction` |
| Uncommitted rows are visible in their own transaction | Same connection | `UncommittedWrites_AreVisibleInsideTheTransaction` |
| Uncommitted rows are hidden from other contexts | `ReadCommitted` reads the committed state; `Serializable` reads its begin-time snapshot | `UncommittedWrites_AreNotVisibleToOtherContexts_UntilCommit` |
| `ReadUncommitted` isolation reads uncommitted rows | Reads the working state of the open writer | `ReadUncommitted_SeesRowsOfAnotherOpenTransaction` |
| Snapshot isolation reads the state the transaction began with | The transaction keeps the committed state from its start | `SnapshotIsolation_ReadsTheStateItBeganWith` |
| Snapshot first committer wins | A commit fails with `WriteConflict` when a changed table was changed by another commit after the snapshot began | `SnapshotIsolation_FirstCommitterWins_WhenTheSameTableChanged` |
| The isolation level is reported | `DbTransaction.IsolationLevel` | `Transaction_ReportsItsIsolationLevel` |
| One writer at a time | A writer takes the database's writer lock; a second writer waits for the lock timeout (30 seconds by default, see `SetLockTimeout`), then fails with `LockTimeout` | `ConcurrentWriter_WhileAnotherTransactionWritesTheSameTable_IsRejected` |

## Schema statements (DDL)

The engine reads the DDL of the emulated dialect, and the schema it writes to a backup is that same DDL, so a backup restores by running it.

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| `ALTER TABLE` with `ADD [COLUMN]`, `DROP [COLUMN]`, `RENAME [COLUMN] … TO`, `RENAME TO`, `ALTER COLUMN … SET/DROP NOT NULL`, `SET/DROP DEFAULT`, `[SET DATA] TYPE`, `ADD [CONSTRAINT] FOREIGN KEY / UNIQUE / CHECK / PRIMARY KEY`, `DROP CONSTRAINT`. The rows are rebuilt, so new constraints are checked against existing data | A change that would break a constraint or a value fails the statement (`NotNullViolation`, `UniqueViolation`, `CheckViolation`, `ForeignKeyViolation`). Renaming a column rewrites the checks, generated expressions and index filters that use it. Dropping a column drops what depends on it where the dialect does; SQLite and SQL Server refuse | `AddColumn_ExistingRowsTakeTheDefault`, `AddForeignKey_ExistingOrphans_AreRejected`, `AddCheck_ViolatingRows_AreRejected_AndDropRemovesIt`, `AlterColumn_TypeChange_ConvertsTheValues`, `RenameTable_UpdatesReferencingForeignKeys`, `DropColumn_DropsItsIndex_AsPostgreSqlDoes` |
| Other `ALTER` statements: `ADD … USING INDEX`, `DROP UNIQUE`, `ALTER … SET/DROP EXPRESSION`, `TYPE … USING`, `INHERIT`, `READ ONLY`, `SWAP WITH`, `SWITCH TO`, and `ALTER` of views, materialized views, sequences, domains, types, functions, procedures, triggers, roles and users | See [ALTER support](../README.md#alter-support) | `AlterSupportTests` |
| EF Core migrations: `Database.Migrate()`, `__EFMigrationsHistory`, `GetAppliedMigrations`, rollback with `IMigrator` | The generated SQL is run by the engine. Renames and ALTER COLUMN changes use the forms in `RelationalInMemoryMigrationsSqlGenerator` | `Migrate_AppliesEveryMigrationInOrder`, `Migrate_EnforcesTheMigratedSchema`, `Migrate_Down_RollsBackToAnEarlierMigration` |
| `CREATE TABLE IF NOT EXISTS`, `CREATE INDEX IF NOT EXISTS`, `DROP INDEX [IF EXISTS]` | Skipped or dropped when present or missing | `CreateTable_IfNotExists_KeepsExistingTableAndRows`, `CreateIndex_IfNotExists_CanBeRepeated`, `DropIndex_RemovesIndexFromSchema_AndItsUniqueRule`, `DropIndex_IfExists_IsNoOp_WhenMissing` |
| A single `INTEGER` primary key generates its value | Identity column of the emulated dialect (in `Sqlite` mode, `INTEGER PRIMARY KEY` is the rowid alias); the counter never reuses deleted ids | `IntegerPrimaryKey_GeneratesIds_WhenValueIsOmitted`, `IntegerPrimaryKey_DeclaredAsTableConstraint_GeneratesIds`, `EfStyleColumnConstraints_NamedPrimaryKey_WithAutoincrement_GeneratesIds` |
| Column-level `CONSTRAINT name ...`, `UNIQUE`, `REFERENCES` | Named column constraints; `UNIQUE` becomes a unique index; `REFERENCES` becomes a foreign key | `ColumnLevelUnique_IsEnforced_AndListedAsUniqueIndex`, `ColumnLevelReferences_IsEnforced_AndKeepsOnDeleteAction`, `ReferencesWithoutColumnList_ResolvesToPrincipalPrimaryKey` |
| Named table constraints and checks | The name is kept in the schema | `NamedTableConstraints_KeepTheirNames_InSchema`, `NamedCheckConstraint_KeepsItsName_InBackup_AndStillEnforces` |
| Type arguments such as `VARCHAR(20)` or `DECIMAL(10, 2)` | Arguments are skipped; affinity comes from the type name | `ParameterizedTypeNames_AreAccepted_WithTheirAffinity` |
| Decimal column rounds to its scale and rejects overflow | A `decimal(p, s)` value is rounded half away from zero to `s` digits and rejected when it has more than `p - s` digits before the point. A `CAST(x AS DECIMAL(p, s))` rounds and checks the same way, and keeps the decimal type, so `/` divides exactly. Not enforced in `Sqlite` | `DecimalColumn_RoundsToItsScale`, `DecimalColumn_RejectsAValueThatOverflowsItsPrecision`, `CastToDecimalWithSize_RoundsToItsScale`, `CastToDecimalWithSize_RejectsAValueThatOverflowsItsPrecision`, `CastToDecimalWithSize_DividesAsADecimal` |
| Decimal column compared with a number in every dialect | In `Sqlite` mode a decimal column has NUMERIC affinity and compares numerically. Affinity is taken from each table's own dialect when the schema is built | `EveryDialect_RunsCommonEfCorePatterns` (Decimal sum and comparison) |
| Unsigned 64-bit column in every dialect | Stored as exact text in every dialect, including `Sqlite`, so values above `long.MaxValue` are not rounded | `EveryCommonClrType_RoundTrips_InEveryDialect` |
| `DROP TABLE` of a table that rows still reference | `ForeignKeyViolation` while enforcement is on; the table stays. Cascades are not run for a drop | `DropTable_ReferencedByRows_IsForeignKeyViolation_AndTableRemains`, `DropTable_OfReferencedTable_SucceedsOnceReferencingRowsAreGone`, `DropTable_OfReferencedTable_IsAllowed_WhenForeignKeysAreOff` |
| Schema survives a backup and restore | The restored keys, indexes and foreign keys match the source | `SchemaRoundTrip_RestoresEveryDeclaredForm` |

Definitions are checked when they are created. Errors use these codes:

| Case | Code | Tests |
|------|------|-------|
| Table already exists; index name already used by an index or table | `NotSupported` | `CreateTable_DuplicateName_IsRejected_AndLeavesTheExistingTable`, `CreateTable_IndexNameAlreadyUsedByAnotherTable_IsRejected`, `CreateIndex_DuplicateName_IsRejected`, `CreateIndex_NameOfAnExistingTable_IsRejected` |
| Duplicate column; two primary keys; malformed clause | `SyntaxError` | `CreateTable_DuplicateColumn_IsSyntaxError`, `CreateTable_TwoPrimaryKeys_IsSyntaxError_AndNoTableIsCreated`, `CreateTable_UnterminatedTypeArguments_IsSyntaxError`, `CreateTable_ConstraintNameWithoutAConstraint_IsSyntaxError`, `CreateTable_Unbalanced_IsSyntaxError` |
| Key, index or foreign key names a missing column; table or index missing | `NotFound` | `CreateTable_PrimaryKeyOnUnknownColumn_IsNotFound`, `CreateTable_UniqueConstraintOnUnknownColumn_IsNotFound`, `CreateTable_ForeignKeyFromUnknownColumn_IsNotFound`, `CreateTable_ForeignKeyToUnknownPrincipalColumn_IsNotFound`, `CreateIndex_OnMissingTable_IsNotFound`, `CreateIndex_OnMissingColumn_IsNotFound`, `DropTable_Missing_IsNotFound_AndIfExistsIsNoOp`, `DropIndex_Missing_IsNotFound` |
| Foreign key column count differs from the principal's; principal has no primary key | `InvalidValue` | `CreateTable_ForeignKeyColumnCountMismatch_IsInvalidValue`, `CreateTable_ReferencesWithoutColumnList_ToTableWithoutKey_IsInvalidValue` |
| Column `DEFAULT` clause | Stored with the column, applied when an INSERT omits it (an explicit NULL stays NULL); written to backups | `CreateTable_DefaultValue_IsAccepted_AndAppliedOnInsert`, `DefaultClause_IsAppliedWhenTheColumnIsOmitted_AndNotWhenNullIsGiven`, `EfDefault_SurvivesBackupAndRestore` |
| Statements outside the subset: `CREATE VIRTUAL TABLE` other than FTS5 and rtree, `ALTER` actions not listed in the README | `NotSupported` | `CreateView_AndTrigger_AreNotSupported`, `CreateTable_Virtual_IsNotSupported`, `AlterTable_UnknownAction_IsRejected` |

Foreign keys and the NOT NULL and CHECK constraints are checked when the statement ends, as SQLite checks immediate
constraints: a row may reference a row the same statement writes, and a `NO ACTION` key may be deleted together with its
dependents. `RESTRICT` and cascade or set-null actions are applied at the row that causes them.

Integer columns reject a fractional value (`InvalidValue`) instead of rounding it, except in `Sqlite` mode, where a fractional value is stored as a REAL, as SQLite does. Backups read every table in one
snapshot-isolation transaction.
| A failed statement leaves nothing behind, and a transaction's DDL rolls back | Definitions are validated before the table is added | `CreateTable_DuplicateName_IsRejected_AndLeavesTheExistingTable`, `Schema_Failures_RollBackWithTheTransaction` |

## Schema objects

Tested by `SchemaObjectTests`.

| Feature | Behaviour |
|---------|-----------|
| PostgreSQL `INHERITS`, `ONLY` | Reading, updating, deleting and truncating a parent includes its children; `INSERT` stays in the table named; added and altered columns reach the children |
| PostgreSQL `PARTITION BY RANGE` or `LIST`, `PARTITION OF`, `ATTACH` and `DETACH PARTITION` | Rows are routed to partitions (also nested and `DEFAULT`), bounds are checked for overlap and on every write, and an `UPDATE` of the parent moves rows. A unique key must include the partition key. `HASH` is refused |
| SQL Server `AS NODE`, `AS EDGE`, `MATCH` | `$node_id`, `$edge_id`, `$from_id`, `$to_id` columns; `MATCH` patterns of any fixed length |
| PostgreSQL composite types | `CREATE TYPE .. AS (..)`, `ROW(..)`, `(value).field`; values are stored in PostgreSQL's record text form |
| PostgreSQL `ALTER TYPE` | Enum `ADD VALUE`, `RENAME VALUE`; `RENAME TO`; composite `ADD`, `DROP` and `RENAME ATTRIBUTE` |
| SQL Server table types and table variables | `CREATE TYPE .. AS TABLE`, `DECLARE @t`, table-valued procedure parameters, within one batch or procedure |
| `ALTER VIEW` (rename, or redefine in SQL Server and MySQL), `CREATE OR ALTER` | A view that other objects name cannot be renamed |
| Synonyms (SQL Server, Oracle, Db2) | For tables, views, procedures and functions; DDL through a synonym is refused |
| `CREATE EXTENSION` | Known extensions only; unknown ones are refused |
| `CREATE RULE .. DO INSTEAD NOTHING`, `CREATE AGGREGATE` | One-argument aggregates over SQL functions, with `FINALFUNC` and `INITCOND` |
| SQL Server indexes | `CLUSTERED`, `NONCLUSTERED`, `COLUMNSTORE`, `WITH` options, `ALTER INDEX .. REBUILD`, `REORGANIZE`, `DISABLE` (a disabled unique index is not enforced; a rebuild checks it again) |
| SQLite `rtree`, `rtree_i32` | Id generation, min/max check and SQLite's 32-bit rounding, compared with SQLite |
| Catalog views | `sys.objects`, `indexes`, `index_columns`, `views`, `procedures`, `triggers`, `synonyms`, `types`, `foreign_keys`, `schemas`, `sequences`; `information_schema.table_constraints`, `key_column_usage`, `routines`; `pg_views`, `pg_indexes`, `pg_extension`, `pg_publication`. `OBJECT_ID` returns the matching id |

## Operators

Every operator is evaluated with SQL's three-valued logic: a comparison with NULL is NULL, and `NULL` propagates
through arithmetic, bitwise and concatenation operators.

| Operators | Behaviour | Dialects |
|---|---|---|
| `=` `==` `<>` `!=` `<` `<=` `>` `>=` | Comparison | all |
| `<=>`, `IS [NOT] DISTINCT FROM` | Null-safe equality: two NULLs are equal, NULL differs from any value | `<=>` is MySQL's spelling; `IS DISTINCT FROM` is accepted everywhere |
| `IS [NOT] NULL`, `ISNULL`, `NOTNULL` | NULL test | `ISNULL`/`NOTNULL` are PostgreSQL's spellings |
| `IS [NOT] TRUE`, `FALSE`, `UNKNOWN` | Truth test; never returns NULL | all |
| `+` `-` `*` `/` `%`, `DIV`, `MOD` | Arithmetic | `/` on two integers truncates, except MySQL, MariaDB and Oracle, which return a fraction; `DIV` is integer division; `MOD` is `%` |
| `+` on two strings | Concatenation | SQL Server; elsewhere `+` adds numbers |
| `\|\|` | Concatenation | all; in MySQL and MariaDB it is logical OR |
| `&` `\|` `^` `<<` `>>` `~` | 64-bit bitwise operators | all |
| `NOT` `!` `AND` `OR` `XOR` | Logic. `!` and `XOR` are MySQL's spellings | all |
| `-` `+` (unary) | Sign | all |
| `value::type` | PostgreSQL cast | all |
| `BETWEEN [NOT]` | `low <= value AND value <= high`, three-valued | all |
| `IN [NOT]` | List or subquery membership | all |
| `[NOT] LIKE ... [ESCAPE]` | `%` and `_` wildcards; case rule above | all |
| `[NOT] ILIKE` | `LIKE` that ignores case | accepted in every dialect; PostgreSQL's operator |
| `[NOT] GLOB` | `*`, `?`, `[...]`; case-sensitive | SQLite |
| `[NOT] REGEXP`, `[NOT] RLIKE` | Regular-expression search; ignores case under the default collation | MySQL, MariaDB |
| `~` `~*` `!~` `!~*` | Regular-expression search; `*` variants ignore case | PostgreSQL |
| `[NOT] SIMILAR TO` | SQL regular expression, matched against the whole value | PostgreSQL |
| `op ANY`, `SOME`, `ALL (subquery)` | Quantified comparison; an empty subquery gives FALSE for ANY and TRUE for ALL | all |
| `[NOT] EXISTS (subquery)`, `CASE`, `CAST` | As documented for each dialect's type names | all |
| `expr COLLATE name`, and `COLLATE name` in a column definition | Sets the case rule of text comparisons, `BETWEEN`, `IN`, `LIKE`, `ANY`/`ALL` and `ORDER BY`. `_CI`, `_AI_CI`, `NOCASE` ignore case; `_CS`, `_BIN`, `BINARY`, `C`, `POSIX` do not. Other names use the dialect's default | all |
| `#` | Bitwise XOR | PostgreSQL |
| `&&` | Array overlap | PostgreSQL; in MySQL and MariaDB it is logical AND |
| `->`, `->>`, `#>`, `#>>` | JSON element by key or index (`->`, `->>` as text), or by path (`#>`, `#>>`). JSON null and a missing element are SQL NULL | PostgreSQL. In MySQL and MariaDB a string starting `$` is a JSON path, such as `'$.a[0]'` |
| `@>`, `<@`, `?`, `?|`, `?&` | Containment and key existence. JSON when either operand is a JSON document, otherwise arrays | PostgreSQL |
| `ARRAY[...]`, `array[i]`, `type[]` | Array constructor; 1-based subscript, NULL out of range. An array is stored as its literal, such as `{1,2}`, in a column declared `type[]` | PostgreSQL |
| `ANY`/`ALL` over an array | `value op ANY (array)` | PostgreSQL |
| `||` on arrays | Joins arrays when an operand is written as `ARRAY[...]` or cast to an array type; otherwise text concatenation | PostgreSQL |
| `(a, b) OVERLAPS (c, d)` | Overlap of half-open periods; a period whose start equals its end is an instant. Periods given end-first are swapped | PostgreSQL, SQL standard |
| Number compared with text | Outside `Sqlite`, the text is read as a number, so `10 < '9'` is false and `'2' > 10` is false. A text that is not a number is an error in PostgreSQL, SQL Server and Oracle, and its leading number is read in the MySQL family. `Sqlite` orders every number before any text | `SqlCompatibilityFixTests` (`Comparison_NumberWithText_ReadsTheTextAsANumberExceptInSqlite`, `Comparison_TextWithNumber_ReadsTheTextAsANumberExceptInSqlite`, `Comparison_NumberWithNonNumericText_IsAnErrorInStrictDialects`) |
| Decimal literal arithmetic | Outside `Sqlite`, a decimal literal is exact, so `0.1 + 0.2 = 0.3` is true. The arithmetic is done in decimal and the result is carried as a double. Integer division keeps its own rules (`1 / 3 * 3.0` is 0 in PostgreSQL). Arithmetic on decimal column values is still done in double | `DialectSemanticsTests` (`DecimalLiterals_AreExactOutsideSqlite`, `DecimalLiterals_EqualTheirDecimalSum`, `IntegerDivision_StaysIntegerNextToADecimalLiteral`) |
| `CAST(text AS DATE)` in PostgreSQL, Oracle and SQL Server | Text that is not a date is an error there. MySQL gives NULL and is not changed | `SqlCompatibilityFixTests` (`Cast_StrictDialectsRejectTextThatIsNotADate`, `Cast_PostgreSqlDateText_IsKept`) |
| MySQL `CAST` targets | `CAST(x AS SIGNED [INTEGER])` and `UNSIGNED [INTEGER]` are integers. `CAST(x AS INTEGER)` and `AS INT` are a syntax error, as in MySQL | `SqlCompatibilityFixTests` (`Cast_MySqlHasNoIntegerTarget_SoIntegerIsASyntaxError`, `Cast_MySqlSignedAndUnsigned_AreIntegers`), `DialectSemanticsTests` (`CastToInteger_RoundsOnlyWhereTheDialectDoes`) |
| Functions that exist in only some dialects | `LEN` (SQL Server), `CHARINDEX` (SQL Server), `LENGTH` (not SQL Server), `ISNULL`, `IIF`, `STRPOS`, `SPLIT_PART`, `INSTR`, `LOCATE`, `NVL`, `CHR`. Any other dialect reports the name as unknown, and a user-defined function of that name still works. `POSITION(x IN y)` is accepted everywhere | `SqlCompatibilityFixTests` (`Function_IsAvailableInItsOwnDialects`, `Function_IsUnknownOutsideItsDialects`) |
| `CAST('1.5' AS INTEGER)` in PostgreSQL and SQL Server | A text literal that is not a whole number is an error there, as the server rejects it. The MySQL family and Oracle round it. Only literals are checked, so a decimal column still casts as a number | `SqlCompatibilityFixTests` (`Cast_StrictDialectsRejectAFractionalTextLiteralAsAnInteger`, `Cast_LenientDialectsRoundAFractionalTextLiteral`) |
| Text read as a number, and integer overflow (SQLite) | `CAST(text AS INTEGER)` keeps the leading whole digits (`'1e3z'` is 1). Arithmetic and `CAST(... AS REAL)` read the longest leading number (`'1e3z' + 0` is 1000.0). A text with no leading number is 0. An integer `+`, `-` or `*` that overflows gives a REAL instead of wrapping | `Cast_TextWithLeadingNumber_ReadsThePrefixLikeSqlite`, `Arithmetic_TextWithLeadingNumber_ReadsThePrefixLikeSqlite`, `Arithmetic_OverflowingInteger_BecomesARealLikeSqlite`, `Arithmetic_IntegerThatFits_StaysAnInteger` |
| Integer `+`, `-`, `*` overflow | Two operands that are 32-bit (an int column or cast, or a literal that fits) overflow at 32 bits in PostgreSQL, SQL Server, Db2, H2, HSQLDB, DuckDB, Firebird, Derby, Redshift, CockroachDB, Azure Synapse, SAP HANA, Teradata and Informix, which raise an error. The MySQL family, Oracle, Snowflake, Databricks and Sqlite widen the result. Any other overflow past 64 bits is an error, except in Oracle and Snowflake, which compute a larger number. A bigint column is 64-bit | `IntegerArithmetic_OverflowingThirtyTwoBits_IsAnErrorOnlyWhereTheDialectErrors`, `IntegerArithmetic_OnAnIntColumn_OverflowsButABigintColumnDoesNot`, `IntegerArithmetic_OverflowingSixtyFourBits_IsAnErrorUnlessTheDialectComputesExactly` |
| `LIKE` escape in PostgreSQL | Without an `ESCAPE` clause the backslash escapes the next character, as in PostgreSQL. Other dialects have no default escape here | `SqlCompatibilityFixTests` (`Like_PostgreSqlEscapesWithBackslashByDefault`, `Like_PostgreSqlWithExplicitEscape_UsesThatEscape`) |
| `::type`, `CAST(x AS JSON)` | Cast; a JSON cast normalises the text and rejects malformed JSON | all |

Operators are accepted in every dialect even where another dialect would reject them, so a query written for one
dialect runs against the engine; the table names the dialect that defines each spelling.

Precedence follows PostgreSQL, from loosest to tightest:

1. `OR`, `XOR`
2. `AND`
3. `NOT`
4. Comparisons: `=`, `IS`, `IN`, `BETWEEN`, `LIKE` and the other pattern operators, `OVERLAPS`, `ANY`/`ALL`, `ISNULL`
5. `||`, the bitwise operators, `&&`, and the array and JSON operators
6. `+` and `-`
7. `*`, `/`, `%`, `DIV` and `MOD`
8. Unary `-`, `+`, `~` and `!`
9. `::`, subscripts `[i]` and `COLLATE`

`^` is the power operator in the PostgreSQL, CockroachDB, Redshift and DuckDB dialects, and XOR elsewhere. Not emulated: arrays and JSON are recognised by their text form and by
their `ARRAY[...]`, cast or JSON syntax, so a plain text column that holds `{a,b}` is compared as text unless the
expression is an array operator; EF Core mapping of JSON properties and of array properties other than `string[]`, `int[]`, `long[]`, `short[]` and `double[]`; EF Core translation of primitive collection operators over array columns other than those five; collation rules beyond the case rule.

A `string[]` property is stored as a PostgreSQL array literal (`{"a","b,c",NULL}`) in a `text[]` column under the `PostgreSql` compatibility, and in the dialect's text column otherwise. It reads back as the same array, with null elements preserved. Queries over a `string[]` column are translated for the `PostgreSql` compatibility:

- `column.Contains(value)` becomes `value = ANY(column)`.
- `parameters.Any(p => column.Contains(p))` becomes an `EXISTS` over `unnest(column) AS alias("value")`, which the engine evaluates. This is the query in [#35619](https://github.com/dotnet/efcore/issues/35619).

`int[]`, `long[]`, `short[]` and `double[]` properties follow the same rules: they are stored as array literals (`{1,2,3}`), read back by value, and queried with the same translations. A nullable array column (`int[]?`) works too. Tests: `PrimitiveArrayTests`.

Tests: `StringArray_RoundTrips_ThroughSaveAndQuery`, `StringArray_WrittenByTheEngine_ReadsBack`, `StringArray_StoredValue_WorksWithPostgreSqlArrayOverlap`, `Contains_OverArrayColumn_FilterOnTheServer`, `Any_OfParameterArray_ContainsInArrayColumn_FilterOnTheServer`, `Any_OfParameterArray_WithNoMatch_ReturnsNothing`. The `int` mapping now derives from EF Core's `IntTypeMapping`, which EF Core needs to expand parameter lists into VALUES tables.

## Queries

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| `UNION`, `UNION ALL` | Rows of both operands; without `ALL` duplicates are removed, and NULLs count as equal rows | `Union_RemovesDuplicateRows`, `UnionAll_KeepsDuplicateRows`, `Union_TreatsNullsAsEqualRows`, `Union_OfTables_MatchesSqlite` |
| `INTERSECT`, `EXCEPT` | Distinct rows of the left operand that are (or are not) in the right operand | `Intersect_ReturnsDistinctRowsInBothOperands`, `Except_RemovesRowsOfTheRightOperand` |
| `INTERSECT ALL`, `EXCEPT ALL` | Multiset form: each right row cancels one copy of a left row. SQLite has no ALL form; the rule is PostgreSQL's | `IntersectAll_KeepsRowsAsOftenAsBothSidesHoldThem`, `ExceptAll_CancelsOneCopyPerRightRow` |
| Set operations associate to the left, and parentheses override it | Left-to-right evaluation | `SetOperations_AssociateToTheLeft`, `ParenthesisedOperand_OverridesTheOrder` |
| Operands with different column counts | `InvalidValue`; the result takes its column names from the first operand | `UnionOfDifferentColumnCounts_IsAnError`, `Result_TakesItsColumnNamesFromTheFirstSelect` |
| `ORDER BY`, `LIMIT` and `OFFSET` on a compound query | They apply to the whole result; ORDER BY names a result column or gives its position | `OrderBy_AndLimit_ApplyToTheWholeResult`, `OrderBy_ByPosition_OnACompoundQuery`, `OrderBy_OnACompoundQuery_NamesAResultColumn`, `OrderBy_PositionOutOfRange_IsAnError` |
| `WITH name AS (...)` | Named subqueries, bound in order, readable by the body and by subqueries; a name hides a table of the same name for that query only | `With_NamesASubquery_ThatTheBodyReads`, `With_LaterExpressions_ReadEarlierOnes`, `With_NameHidesTheTableOfTheSameName_OnlyInsideTheQuery`, `With_CanBeReadByASubqueryAndAScalarSubquery` |
| `FROM (SELECT ...)` with no alias | SQLite accepts a derived table without an alias. Other dialects still require one | `DerivedTable_WithoutAlias_IsAcceptedInSqlite`, `DerivedTable_WithoutAlias_StillNeedsAliasInSqlServer` |
| `VALUES (a, b), (c, d)` as a query or derived table | One row after another, joined by `UNION ALL`; the columns are `column1`, `column2`, ... as SQLite names them. Accepted in SQLite and PostgreSQL; MySQL and MariaDB spell a row as `ROW(...)` | `Values_AsDerivedTable_NamesItsColumnsLikeSqlite`, `Values_JoinedToATable_MatchesSqlite`, `Values_InsertStillUsesTheValuesClause` |
| `GROUP BY alias` | A GROUP BY name that no input column has is the expression of the select item with that alias. An input column of the same name wins. Accepted in SQLite, PostgreSQL, MySQL and MariaDB; SQL Server rejects it | `GroupBy_SelectAlias_GroupsByItsExpression_LikeSqlite`, `GroupBy_InputColumnWinsOverSelectAlias_LikeSqlite`, `GroupBy_SelectAlias_IsRejectedInSqlServer` |
| `WITH name(col, ...) AS (...)` | Renames the columns; a count mismatch is `InvalidValue` | `With_ColumnList_RenamesTheColumns`, `With_ColumnListWithTheWrongCount_IsAnError` |
| `WITH RECURSIVE` | The anchor (left operand of `UNION`) runs once; the recursive term runs on the rows the last step added until a step adds none. With `UNION`, a repeated row is dropped, which ends a cycle. A recursive term that never stops loops, as in SQLite, unless the compound has a `LIMIT` or `OFFSET`: then the recursion stops once enough rows exist. A `LIMIT` with an `ORDER BY` on the same compound is refused. In SQLite, a `LIMIT` that only the outer query applies stops it when the outer query is a `SELECT` of plain columns from the CTE with no `WHERE`, `ORDER BY`, join or grouping; other outer queries do not stop an endless recursion | `RecursiveWith_CountsUpWithUnionAll`, `RecursiveWith_WalksAHierarchy`, `RecursiveWith_WithUnion_StopsWhenNoNewRowIsProduced`, `RecursiveWith_OfTwoNames_BindsEachOneSeparately`, `RecursiveCte_LimitInsideTheRecursion_StopsTheRecursion`, `RecursiveCte_LimitAndOffsetInsideTheRecursion_PagesTheRows` |
| `RIGHT [OUTER] JOIN`, `FULL [OUTER] JOIN` | Unmatched rows of the right side (RIGHT) or of either side (FULL) are kept, with NULLs for the other side | `RightJoin_KeepsEveryRowOfTheRightSide`, `FullJoin_KeepsUnmatchedRowsOfBothSides`, `FullJoin_WithoutTheOuterKeyword_IsAccepted` |
| `JOIN ... USING (cols)` | The shared columns are compared with `=`; the right side's copies are hidden from `*` and from unqualified names. In a RIGHT or FULL join an unmatched row takes the right side's value for a shared column. A qualified reference to the left copy still reads the left table | `UsingJoin_ListsTheSharedColumnOnce_InStar`, `UsingJoin_AllowsQualifiedAndUnqualifiedReferences`, `UsingJoin_MatchesSqlite`, `FullUsingJoin_CoalescesTheSharedColumn` |
| `NATURAL [LEFT, RIGHT, FULL, INNER] JOIN` | `USING` on every column name the two sides share; with none it is a cross join | `NaturalJoin_JoinsOnEveryCommonColumn`, `NaturalJoin_WithNoCommonColumn_IsACrossJoin`, `NaturalRightJoin_KeepsTheUnmatchedRightRow` |
| `USING` column missing from a side | `NotFound` | `UsingWithAMissingColumn_IsAnError` |
| `ORDER BY 2` | A bare integer sorts by that output column; out of range is `InvalidValue` | `OrderByPosition_SortsByTheSelectedColumn`, `OrderByPosition_OutOfRange_IsAnError` |
| `ORDER BY ... NULLS FIRST`, `NULLS LAST` | Placement of NULL overrides the dialect's default. Without the clause, the default is the dialect's (see the README) | `OrderBy_NullsFirst_PutsNullBeforeTheValues`, `OrderBy_NullsLast_PutsNullAfterTheValues`, `OrderBy_DefaultNullPlacement_FollowsTheDialect` |
| `LIMIT -1` | A negative LIMIT means no limit, as in SQLite; a negative OFFSET skips nothing | `Limit_NegativeMeansNoLimit_AsInSqlite`, `Offset_NegativeSkipsNothing` |
| `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `PERCENT_RANK`, `CUME_DIST`, `NTILE` with `OVER (...)` | Computed per `PARTITION BY` group in the window's `ORDER BY`; peers share a rank. Usable in the select list and in ORDER BY, over the rows or over the groups of an aggregate query | `RowNumber_NumbersTheRows`, `RowNumber_RestartsInEachPartition`, `Rank_AndDenseRank_ShareARankForPeers`, `PercentRank_AndCumeDist`, `Ntile_SplitsIntoBuckets`, `Window_CanBeUsedInOrderBy`, `Window_OverAGroupedQuery_RanksTheGroups`, `Window_OnEmptyTable_ReturnsNoRows` |
| Aggregates over a window: `SUM`, `AVG`, `MIN`, `MAX`, `COUNT`, `TOTAL`, `GROUP_CONCAT`, `STRING_AGG`, `COUNT(*) OVER ()` | Folded over the frame. Without ORDER BY the frame is the whole partition; with ORDER BY it runs from the partition start to the last peer of the current row | `RunningSum_WithRowsFrame`, `DefaultFrame_WithOrderBy_IncludesPeers`, `DefaultFrame_WithoutOrderBy_IsWholePartition`, `SlidingFrame_ReadsNeighbours`, `Window_WithDistinctAggregate` |
| `LAG`, `LEAD`, `FIRST_VALUE`, `LAST_VALUE`, `NTH_VALUE` | Offsets and defaults as in SQLite; a frame that does not reach a row gives NULL | `Lag_AndLead_WithOffsetAndDefault`, `FirstValue_AndLastValue_OverWholePartition`, `NthValue_ReadsTheNamedRowOfTheFrame` |
| Window frames `ROWS BETWEEN ... AND ...` and `RANGE BETWEEN n PRECEDING ...` | Any bounds. A `RANGE` frame with an offset needs exactly one `ORDER BY` term (`SyntaxError` otherwise) | `SlidingFrame_ReadsNeighbours`, `Unsupported_Syntax_IsRejectedWithAnError` |
| A window function in WHERE | `NotSupported` | `Unsupported_Syntax_IsRejectedWithAnError`, `Window_WithAnUnknownFunction_IsNotSupported` |

## Dialect query syntax

Each row is available only in the dialects it names. The tests are in `QuerySyntaxTests`.

| Feature | Behaviour | Tests |
|---------|-----------|-------|
| `GROUPS` window frames | Offsets count groups of peers, with `EXCLUDE`. Not in SQL Server or the MySQL family. Needs `ORDER BY` except in SQLite | `GroupsFrames_CountPeerGroups` |
| Array slices `a[1:2]`, `a[:2]`, `a[2:]` (PostgreSQL, DuckDB) | Bounds are clipped to the array; a NULL bound gives NULL. One dimension only | `ArraySlices` |
| `json_to_record[set](..) AS x(a int, ..)`, `json_populate_record[set](NULL::table, ..)`, `json_each[_text]`, `json_object_keys` and their `jsonb_` forms (PostgreSQL, CockroachDB) | In `FROM` and joins only, not in the select list | `JsonRecordFunctions` |
| `FOR XML RAW`, `AUTO`, `PATH` (SQL Server) | `ELEMENTS [XSINIL]`, `ROOT`, `TYPE`, column paths, `@` attributes, `text()`. `AUTO` over a join needs qualified columns. Values are written as stored | `ForXml_RawPathAndAuto` |
| `OPTION (...)` (SQL Server) | `MAXRECURSION n` fails a recursion deeper than `n`; other hints change nothing. Without an OPTION clause, SQL Server stops a recursion after 100 steps; `MAXRECURSION 0` removes the limit. A `UNION` expression that reads itself is recursive without the `RECURSIVE` keyword (also Oracle) | `OptionHints_AndMaxRecursion` |
| `GROUP BY ... WITH ROLLUP` (MySQL family, SQL Server; `WITH CUBE` SQL Server) | In the MySQL family each subtotal follows its rows | `MySqlWithRollup_ListsSubtotalsAfterTheirRows` |
| `@v := expr`, `SET @a = 1, @b = 2` (MySQL family) | Variables last as long as the connection. A bound parameter of the same name wins; reading a variable that was never set is an error, not NULL | `MySqlUserVariables` |
| SQLite placeholders `?`, `?NNN` and `$name` | A bare `?` takes the number after the largest used so far, `?NNN` takes NNN, and `$name` binds like `@name`. An unnamed ADO.NET parameter binds by its position | `Placeholder_QuestionMark_BindsUnnamedParametersInOrder`, `Placeholder_QuestionMarkWithNumber_BindsThatNumber`, `Placeholder_DollarName_BindsTheNamedParameter` |
| SQLite `STRICT` tables (`CREATE TABLE … (…) STRICT`, alone or with `WITHOUT ROWID`, comma-separated) | Each column is `INT`, `INTEGER`, `REAL`, `TEXT`, `BLOB` or `ANY`; other or missing types are a `SyntaxError`. A value is converted only when nothing is lost (for example `'5'` into `INT`, `7` into `TEXT`), and any other value fails with `InvalidValue`. Columns added later with `ALTER TABLE` are not checked | `Strict_ConvertsValuesThatLoseNothing_ToTheDeclaredType`, `Strict_RejectsAValueThatDoesNotFitTheType`, `Strict_TableDeclaresOnlySqliteTypes`, `Strict_CanBeCombinedWithWithoutRowId` |
| SQLite table-valued pragmas `pragma_table_info('t')`, `pragma_index_list('t')`, `pragma_foreign_key_list('t')` | Usable in FROM, with the columns and rows of the matching PRAGMA statement | `PragmaTableFunction_TableInfo_ReturnsTheColumnsAsARowSource`, `PragmaTableFunction_IndexList_MatchesThePragmaStatement` |
| PostgreSQL `format()` width from an argument (`%*s`, `%*2$s`) | Read before the value it pads, as PostgreSQL reads it: a NULL width gives no padding, and a negative width left-aligns. A width that is not an integer is `InvalidValue` | `PostgreSql_Format`, `PostgreSql_Format_WidthArgumentMustBeAnInteger` |
| EF Core stored procedure mapping (`InsertUsingStoredProcedure`, `UpdateUsingStoredProcedure`, `DeleteUsingStoredProcedure`, result-column keys, `HasRowsAffectedReturnValue`) | The procedure is called with `CALL` (PostgreSQL) or `EXEC` (SQL Server). In SQL Server, `EXEC @n = procedure` stores the RETURN value, and `@@ROWCOUNT` reads the last write of the running procedure. A mapped update that reports zero rows raises EF Core's concurrency conflict (delete not tested this way). | `Mapped_InsertUpdateAndDelete_RunTheProcedures_OnSqlServer`, `Mapped_Insert_RunsTheProcedure_OnPostgreSql`, `Mapped_Insert_ReturnsTheGeneratedKeyFromTheResultSet_OnSqlServer`, `Mapped_Update_ReportsRowsAffected_SoAConflictIsDetected_OnSqlServer`, `Mapped_Update_OfAMissingRow_RaisesAConcurrencyConflict_OnSqlServer`, `ExecReturnValue_StoresTheProcedureReturnInTheVariable_OnSqlServer` |
| `STRAIGHT_JOIN`, `SQL_CALC_FOUND_ROWS`, `FOUND_ROWS()` (MySQL family) | `STRAIGHT_JOIN` is an inner join; the other select modifiers are accepted | `MySqlStraightJoin_AndFoundRows` |
| `JSON_TABLE` with `$[*]`, `FOR ORDINALITY`, `EXISTS PATH`, `DEFAULT`/`NULL`/`ERROR ON EMPTY`/`ERROR`, `NESTED PATH` | Paths support members, indexes and wildcards, not `**` or filters | `JsonTable_WildcardsOrdinalityAndNestedPaths` |
| `(+)` outer joins (Oracle) | Become left joins. The marked column must be qualified; `OR`, two marked tables in one predicate, cycles and ANSI joins are refused | `OracleOuterJoinOperator` |
| `MATCH_RECOGNIZE` (Oracle, Snowflake) | `PARTITION BY`, `ORDER BY`, `MEASURES`, `ONE ROW`/`ALL ROWS PER MATCH`, `AFTER MATCH SKIP`, patterns with sequences, `\|`, groups and greedy or reluctant quantifiers, `PREV`, `NEXT`, `FIRST`, `LAST`, `CLASSIFIER`, `MATCH_NUMBER`, aggregates, `RUNNING`/`FINAL`. No `SUBSET`, `PERMUTE`, anchors or exclusions | `OracleMatchRecognize` |
| `MODEL` (Oracle), a subset | `PARTITION BY`, `DIMENSION BY`, `MEASURES`, rules in written order with `UPSERT`/`UPDATE`, values, `FOR .. IN`, `ANY` and conditions, `CV()`, aggregates over ranges, `IGNORE NAV`, `RETURN UPDATED ROWS`. No `AUTOMATIC ORDER`, `ITERATE`, `REFERENCE`, `UPSERT ALL` or rule `ORDER BY` | `OracleModel` |
| `AS OF TIMESTAMP` (Oracle) | Reads system-versioned tables. Other tables keep no history, so it is `NotSupported`, as are `AS OF SCN` and `VERSIONS BETWEEN` | `OracleFlashback_NeedsHistory` |
| `json_each`, `json_tree` (SQLite) | The same columns as SQLite. `id` and `parent` number the rows of the walk; SQLite's ids are byte offsets and differ | `SqliteJsonEachAndTree_MatchSqlite` |
| `INDEXED BY`, `NOT INDEXED` (SQLite) | The named index must exist; the plan is not changed | `SqliteIndexedBy` |

## Inserts and upserts

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| `INSERT INTO t (cols) SELECT ...` | The query runs first, so `INSERT INTO t SELECT ... FROM t` reads the rows before it writes them; the column count is checked | `InsertSelect_CopiesTheQueryRows`, `InsertSelect_FromTheSameTable_ReadsTheRowsBeforeWritingThem`, `InsertSelect_WithAWrongColumnCount_IsAnError`, `InsertSelect_ReturningRows_IsSupported` |
| `INSERT OR IGNORE` | A row that breaks a unique key, NOT NULL or CHECK constraint is skipped; the others are inserted | `InsertOrIgnore_SkipsARowThatBreaksAUniqueKey`, `InsertOrIgnore_SkipsARowThatBreaksNotNullOrCheck_ButKeepsTheOthers`, `InsertOrIgnore_MatchesSqlite_ForRowCounts` |
| `INSERT OR REPLACE`, `REPLACE INTO` | A row that breaks any unique key, the primary key included, first deletes the row that holds that key, then the new row is inserted. Unlike SQLite, a NULL in a NOT NULL column is not replaced by the column default: the statement fails | `InsertOrReplace_ReplacesTheRowWithTheSameKey`, `Replace_DeletesARowThatHoldsAnyUniqueKeyOfTheNewRow`, `InsertOrReplace_WithoutConflict_InsertsTheRow`, `InsertOrReplace_ANotNullViolation_IsStillAnError` |
| `INSERT OR ABORT`, `UPDATE OR ABORT` (SQLite) | The default: the statement stops at the first conflict and changes nothing | `InsertOrAbort_IsTheDefault_AndStillRaisesTheConflict` |
| `INSERT OR FAIL`, `INSERT OR ROLLBACK`, `UPDATE OR FAIL`, `UPDATE OR ROLLBACK` (SQLite) | `OR FAIL` keeps the rows the statement wrote before the violation, then fails with it. `OR ROLLBACK` fails with the violation and, inside a transaction, ends the transaction with all its changes undone; outside one it acts as ABORT | `InsertOrFail_KeepsTheRowsBeforeTheViolation_AndStillFails`, `InsertOrRollback_InsideATransaction_UndoesTheWholeTransaction`, `InsertOrRollback_OutsideATransaction_ActsAsAbort`, `UpdateOrFail_KeepsTheRowsBeforeTheViolation_AndStillFails`, `UpdateOrRollback_InsideATransaction_UndoesTheWholeTransaction` |
| `UPDATE OR IGNORE` (SQLite) | A row whose new values break a unique key, NOT NULL or CHECK constraint is not updated; the others are. A key the row keeps is not a conflict. Single-table UPDATE only | `UpdateOrIgnore_SkipsTheRowThatWouldConflict_AndUpdatesTheOthers`, `UpdateOrIgnore_SkipsTheRowThatWouldViolateNotNull`, `UpdateOrIgnore_WithoutConflict_IsAnOrdinaryUpdate` |
| `UPDATE OR REPLACE` (SQLite) | A row whose new values take a key that another row holds deletes that other row first. Single-table UPDATE only | `UpdateOrReplace_DeletesTheRowThatHoldsTheKey` |
| `ON DUPLICATE KEY UPDATE col = expr` (MySQL) | Any unique key counts as the conflict; `VALUES(col)` is the proposed value of the column | `OnDuplicateKeyUpdate_UpdatesTheExistingRow_AndInsertsTheRest`, `OnDuplicateKeyUpdate_CanMatchAnyUniqueKey` |
| `ON CONFLICT [(target)] DO NOTHING` | A row that conflicts is skipped and the stored row is kept. Without a target, any unique key counts | `OnConflictDoNothing_KeepsTheExistingRow`, `OnConflictWithoutTarget_MatchesAnyUniqueKey`, `OnConflictDoNothing_ForAConflictOnAnotherKey_StillFails` |
| `ON CONFLICT (target) DO UPDATE SET col = expr [WHERE expr]` | The stored row's columns are unqualified or qualified by the table name; `excluded.col` is the proposed row. The row is checked like any update, and RETURNING returns the updated row | `OnConflictDoUpdate_SetsColumnsFromTheProposedRow`, `OnConflictDoUpdate_CanAddToTheStoredValue`, `OnConflictDoUpdate_WhereFalse_LeavesTheRowAlone`, `OnConflictDoUpdate_ReturningTheUpdatedRow`, `OnConflictDoUpdate_ChecksTheTableConstraints`, `OnConflict_MatchesSqlite_ForTheUpdatedValues` |
| `ON CONFLICT ON CONSTRAINT name` (PostgreSQL, CockroachDB) | A unique constraint or index by name, or the primary key as `table_pkey` or `PK_table` | `OnConflict_OnConstraint_NamesTheTarget` |
| MySQL `INSERT INTO t SET col = value, ...` | As an insert of one row, with `ON DUPLICATE KEY UPDATE`; also `REPLACE` and `IGNORE` | `MySql_InsertSet` |
| `ON CONFLICT (target)` where the target is not a primary key or unique index | `InvalidValue` | `OnConflictTarget_ThatIsNoUniqueKey_IsAnError` |
| A conflict on a key other than the target | Not covered by the target, so it fails as a unique violation | `OnConflictDoNothing_ForAConflictOnAnotherKey_StillFails` |

## Functions

| Function | Behaviour | Tests |
|----------|-----------|-------|
| `SUBSTR(x, start, length)` | Position 0 is the place before the first character, so it shortens the length by one; a negative start counts from the end; a negative length counts back; a NULL argument gives NULL | `Substr_PositionZero_ShortensTheLengthByOne`, `Substr_NegativeStart_CountsFromTheEnd`, `Substr_NegativeLength_ReturnsTheCharactersBeforeTheStart`, `Substr_PastTheEnd_IsEmpty_AndANullArgumentIsNull` |
| `TRIM`, `LTRIM`, `RTRIM` with a second argument | The second argument is the set of characters to remove | `Trim_WithACharacterSet_RemovesOnlyThoseCharacters`, `Trim_WithoutACharacterSet_RemovesSpaces` |
| `GROUP_CONCAT(x, separator)`, `STRING_AGG(x, separator)` | Joins the non-NULL values with the separator (`,` by default for GROUP_CONCAT) | `GroupConcat_UsesTheSeparatorArgument`, `StringAgg_JoinsTheValuesWithTheDelimiter_AndSkipsNulls` |
| `LENGTH(blob)` | The number of bytes | `Length_OfABlob_IsItsByteCount` |
| `LENGTH(text)`, `CHAR_LENGTH(text)` | Characters (code points), so an emoji counts once. `LENGTH` of text counts bytes (UTF-8) in the MySQL family | `Length_OfAccentedText_CountsBytesOnlyInTheMySqlFamily`, `CharLength_CountsASupplementaryCharacterOnce` |
| `IIF(condition, a, b)` | `a` when the condition is true, otherwise `b` | `Iif_ChoosesByTheCondition` |
| `INSTR(x, y)` | The one-based position of `y` in `x`, or 0 | `Instr_ReturnsTheOneBasedPositionOrZero` |
| `INSTR(x, y, position, occurrence)` | Oracle only: searches from `position` (a negative position counts back from the end) for the `occurrence`-th match, or returns 0 | `SqlCompatibilityFixTests` (`Instr_OracleWithPositionAndOccurrence_FollowsOracleRules`) |
| `ROUND(x, n)` with a negative `n` | Rounds to tens, hundreds and so on, half away from zero: `ROUND(123.456, -1)` is 120. An integer stays an integer | `SqlCompatibilityFixTests` (`Round_WithNegativeCount_RoundsToTens`, `Round_WithNegativeCountOnAnInteger_RoundsHalfAwayFromZero`) |
| `MOD(x, 0)` | Oracle returns `x`; the MySQL family and SQLite return NULL; the others raise an error | `SqlCompatibilityFixTests` (`Mod_ByZeroInOracle_ReturnsTheDividend`, `Mod_ByZeroInMySql_IsNull`, `Mod_ByZeroInSqlServer_IsAnError`) |
| `REPLACE(x, search[, replacement])` | Oracle treats an empty search as NULL, so the text is returned unchanged; an omitted replacement removes the matches. Elsewhere an empty search changes nothing | `SqlCompatibilityFixTests` (`Replace_WithEmptySearchInOracle_ReturnsTheTextUnchanged`, `Replace_WithOmittedReplacementInOracle_RemovesTheMatches`, `Replace_WithEmptySearchElsewhere_ReturnsTheTextUnchanged`) |
| `LEFT(x, n)`, `RIGHT(x, n)` with a negative `n` | The MySQL family returns an empty string; SQL Server raises an error; PostgreSQL drops the characters at the other end | `SqlCompatibilityFixTests` (`Right_MySqlWithNegativeLength_IsEmpty`, `Left_SqlServerWithNegativeLength_IsAnError`, `Right_PostgreSqlWithNegativeLength_DropsTheFirstCharacters`) |
| `SUBSTRING(x, n)` with a negative `n` in PostgreSQL | A start before the text is a position before the first character, so the whole text is returned. Elsewhere a negative start counts from the end | `SqlCompatibilityFixTests` (`Substring_PostgreSqlWithNegativeStart_CountsFromTheBeginning`, `Substring_WithNegativeStartElsewhere_CountsFromTheEnd`) |
| `DATALENGTH(x)` | SQL Server only: the byte count. A text counts its UTF-8 bytes, as the engine does not track varchar against nvarchar | `SqlCompatibilityFixTests` (`DataLength_SqlServer_CountsBytes`) |
| `GREATEST`, `LEAST` | Not in SQLite, where the name is unknown (its MAX and MIN take several arguments) | `SqlCompatibilityFixTests` (`Greatest_IsUnknownInSqlite`) |

### Functions of particular dialects

Each name is known only in the dialects listed; elsewhere it is an unknown function. CockroachDB follows PostgreSQL;
MariaDB, TiDB and Doris follow MySQL; Azure Synapse follows SQL Server. Tests: `BuiltinFunctionTests`.

| Dialect | Functions |
|---------|-----------|
| Several | `SIN`, `COS`, `TAN`, their inverses, `LOG` (each dialect's base and argument order), `LOG10`, `DEGREES`, `RADIANS`, `TRUNC`, `OCTET_LENGTH`, `SOUNDEX`, `WIDTH_BUCKET` |
| PostgreSQL | `initcap`, `translate`, `btrim`, `ascii`, `chr`, `starts_with`, `sha256`/`384`/`512`, `to_hex`, `quote_ident`, `quote_literal`, `quote_nullable`, `div`, `gcd`, `lcm`, `factorial`, `cbrt`, `random`, `num_nulls`, `num_nonnulls`, `make_date`, `make_time`, `make_timestamp`, `make_interval`, `to_timestamp(epoch)`, `date_bin`, `clock_timestamp`, `timezone`, the `array_*` functions, `string_to_array`, `to_json`, `to_jsonb`, `row_to_json`, `row`, the `json_`/`jsonb_` inspection, edit and path functions, `regexp_matches`, `regexp_split_to_array`, `version`, `current_database`, `current_schema`, `current_setting('search_path')`, `pg_typeof`, `setval`, `point`, the `regr_*` aggregates |
| SQL Server | `DATENAME`, `DATETRUNC`, `DATE_BUCKET`, `PARSE`, `TRY_PARSE`, the `...FROMPARTS` functions, `SYSDATETIMEOFFSET`, `SWITCHOFFSET`, `TODATETIMEOFFSET`, `ISDATE`, `ISNUMERIC`, `QUOTENAME`, `REPLICATE`, `STR`, `DIFFERENCE`, `UNICODE`, `NCHAR`, `TRANSLATE`, `STRING_ESCAPE`, `JSON_PATH_EXISTS`, `NEWSEQUENTIALID`, `HASHBYTES`, `CHECKSUM`, `BINARY_CHECKSUM`, `COMPRESS`, `DECOMPRESS`, `RAND`, `SQUARE`, `ATN2`, `STDEV`, `STDEVP`, `VAR`, `VARP`, `APPROX_COUNT_DISTINCT`, `@@TRANCOUNT`, `@@VERSION`, `@@SPID`, `@@ERROR`, `DB_NAME`, `SCHEMA_NAME`, `SUSER_SNAME`, `HOST_NAME`, `APP_NAME`, `SERVERPROPERTY`, `IDENT_CURRENT`, `geometry::STGeomFromText` |
| MySQL | `IF`, `ELT`, `FIELD`, `FIND_IN_SET`, `SUBSTRING_INDEX`, `DATE_FORMAT`, `STR_TO_DATE`, `UNIX_TIMESTAMP`, `FROM_UNIXTIME`, the week and calendar functions, `INET_ATON`, `INET_NTOA`, `SHA1`, `SHA2`, `CRC32`, `CONV`, `BIN`, `OCT`, `HEX`, `UNHEX`, `RAND`, `TRUNCATE`, `BIT_COUNT`, `DATABASE`, `CONNECTION_ID`, `SLEEP`, `GET_LOCK` and the other named-lock functions, `ROW_COUNT` |
| Oracle | `MONTHS_BETWEEN`, `NEXT_DAY`, `LAST_DAY`, `TRUNC` of dates and numbers, `NUMTODSINTERVAL`, `NUMTOYMINTERVAL`, `RAWTOHEX`, `HEXTORAW`, `ORA_HASH`, `SYS_GUID`, `BITAND`, `REMAINDER`, `NANVL`, `LNNVL`, `WM_CONCAT`, `SYS_CONTEXT('USERENV', …)`, `USER` |
| SQLite | `json_group_array`, `json_group_object`, `timediff`, `octet_length`, `soundex`, `sqlite_version` |

Where the answer differs from the real database:

- `CHECKSUM`, `BINARY_CHECKSUM`, `ORA_HASH` and a seeded `RAND` are stable here but give other values.
- `HASHBYTES` and `COMPRESS` read a string as UTF-8, as for `varchar`; SQL Server reads `nvarchar` as UTF-16.
- `make_interval`, `NUMTODSINTERVAL` and `NUMTOYMINTERVAL` only add to or subtract from a date; there is no interval value.
- `row_to_json` takes `row(…)` or a table alias, and `pg_typeof` takes a constant or a cast.
- `jsonb_path_*` reads member, index and `*` steps; filters are refused. `regexp_matches` and `jsonb_path_query` with
  several results must be read with `FROM`.
- Range constructors such as `int4range` are not provided.

## Updates, deletes and MERGE

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| `UPDATE t SET ... FROM u [JOIN ...] WHERE ...` | Each target row is updated by the first combination of the FROM tables that satisfies WHERE, and at most once. The SET expressions may read both sides; RETURNING reads the target, under its alias if it has one | `UpdateFrom_SetsEachRowFromTheMatchingSourceRow`, `UpdateFrom_CanUseBothSidesInTheSetExpression`, `UpdateFrom_WithAliases_AndReturning`, `UpdateFrom_WithJoin_UsesTheJoinedTables` |
| `DELETE FROM t USING u [JOIN ...] WHERE ...` | A target row is deleted when some combination of the USING tables satisfies WHERE with it. RETURNING gives the deleted rows | `DeleteUsing_RemovesTheRowsThatMatchTheUsingTable`, `DeleteUsing_KeepsARowThatMatchesNothing`, `DeleteUsing_ReturningGivesTheDeletedRows` |
| `MERGE INTO t USING s ON ...` with `WHEN [NOT] MATCHED [AND cond] THEN UPDATE SET ... \| DELETE \| INSERT [(cols)] VALUES (...)` | Each source row is matched against the target rows. A matched target row takes the first MATCHED clause that applies; an unmatched source row takes the first NOT MATCHED clause that applies. A target row matched by two source rows is `InvalidValue`, and the statement is atomic, so nothing is written | `Merge_UpdatesDeletesAndInserts`, `Merge_WithOnlyNotMatched_InsertsTheMissingRows`, `Merge_MatchingOneTargetRowTwice_IsAnError` |
| MySQL `UPDATE t JOIN u ON ... SET ...` and `UPDATE t, u SET ... WHERE ...` | Assignments may write several tables. Each target row is changed once, by the first joined row that reaches it, and every new value is computed before any row is written. No `ORDER BY`, `LIMIT` or `RETURNING` | `MySql_UpdatesJoinedTables` |
| MySQL `DELETE t[, u] FROM ... [WHERE ...]` and `DELETE FROM t[, u] USING ...` | The named tables (by alias when they have one) lose the rows that take part in a joined row passing WHERE | `MySql_DeletesFromJoinedTables` |
| SQL Server `UPDATE x SET ... FROM t AS x JOIN u ...`, `DELETE x FROM t AS x JOIN u ...` | A target named in FROM is that table, not a second copy of it | `SqlServer_NamesTheWrittenTableInFrom` |
| `UPDATE t SET (a, b) = (1, 2)`, `= ROW(...)` or `= (SELECT ...)` | Not in the SQL Server and MySQL families; Oracle takes the subquery form only. A subquery with no row sets NULL, with several rows is an error | `Set_AssignsARowOfColumns` |
| `WITH ... INSERT`, `UPDATE`, `DELETE` | The common table expressions are bound before the write and can be read by it; they are not visible to later statements | `WithBeforeInsert_CanReadTheCommonTable`, `WithBeforeUpdate_CanReadTheCommonTable`, `WithBeforeDelete_CanReadTheCommonTable`, `WithRecursiveBeforeInsert_GeneratesTheRows`, `WithBeforeWrite_DoesNotLeakTheCommonTableToLaterStatements` |

`WHEN NOT MATCHED BY SOURCE` and SQL Server's `OUTPUT` clause (with `$action`) are also supported.

## Commands with several statements

One command may hold several statements, separated by semicolons; T-SQL may leave them out before a statement keyword.
Tests are in `BatchStatementTests`.

| Behaviour | Detail |
|-----------|--------|
| Results | `DbDataReader.NextResult` moves through the result sets; `RecordsAffected` and `ExecuteNonQuery` total the rows changed; `ExecuteScalar` reads the first result set |
| Variables | `DECLARE` and `SET @x` are shared by the statements of the command. An output parameter takes the value of its variable |
| Errors | The command is parsed first, so a syntax error runs nothing. A failing statement stops the command. PostgreSQL, CockroachDB and Redshift run it as one implicit transaction; the others keep the earlier statements |
| Statement features | The command is one statement to the recorder, fault injection, the statement and row limits, duration and latency. It counts as a write, for the read-only and full-disk simulations, if any statement writes |
| Dialects | Oracle, Db2, Derby, Firebird and the other dialects not listed in the README refuse a second statement |

## Date and format functions

| Feature | Dialects | Tests |
|---------|----------|-------|
| `format('%s %I %L %%', ...)` | PostgreSQL, CockroachDB | `BatchAreaFixTests` |
| `DATEDIFF(end, start)`, `DATE_ADD`, `DATE_SUB`, `ADDDATE`, `SUBDATE` with `INTERVAL` | MySQL family, Databricks | `BatchAreaFixTests` |
| `TIMESTAMPDIFF`, `TIMESTAMPADD` | MySQL family, Databricks, Snowflake | `BatchAreaFixTests` |
| `ALTER INDEX ... RENAME` of an expression index | where `ALTER INDEX` is accepted | `BatchAreaFixTests` |

## Cursors, prepared statements and commands

| Feature | Behaviour |
|---------|-----------|
| Cursors | T-SQL `DECLARE`, `OPEN`, `FETCH`, `CLOSE`, `DEALLOCATE` and `@@FETCH_STATUS`; PostgreSQL's top-level `DECLARE`, `FETCH` in every direction, `MOVE`, `CLOSE`, `WITH HOLD`; PL/SQL and PL/pgSQL cursor parameters, `FOR` loops over a cursor, `OPEN ... FOR`, `%FOUND`, `%NOTFOUND`, `%ISOPEN`, `%ROWCOUNT`. A cursor reads the rows as they were when it opened, so `KEYSET`, `DYNAMIC` and `WHERE CURRENT OF` are refused |
| Prepared statements | `PREPARE`, `EXECUTE`, `DEALLOCATE` in PostgreSQL and MySQL, kept by the connection |
| `LISTEN`, `NOTIFY`, `UNLISTEN`, `pg_notify` | PostgreSQL. Sent when the transaction commits, to the `Notification` event of `RelationalInMemoryConnection`, on the committing thread |
| `PRINT`, `WAITFOR` | SQL Server. `PRINT` raises the connection's `InfoMessage` event; `WAITFOR` really waits, up to the command timeout |
| Exception conditions | The common PL/pgSQL condition names, `SQLSTATE '...'`, the PL/SQL predefined exceptions and declared exceptions |
| Packages | Specification and body declarations of record, collection and `REF CURSOR` types, cursors, variables and exceptions; an initialisation block that sets variables; unqualified calls between members |
| Records, objects and arrays | `RECORD` types, `record` and `%ROWTYPE` variables, Oracle object types for variables, associative arrays with string keys |
| `SHOW` | PostgreSQL settings; MySQL `SHOW COLUMNS`, `SHOW CREATE TABLE`, `SHOW TABLES` |
| MySQL | `DESCRIBE table`, `RENAME TABLE`, `HANDLER` reads in table order |
| `FLASHBACK TABLE ... TO BEFORE DROP`, `PURGE` | Oracle. A dropped table is kept without its foreign keys |
| `DBCC` | The consistency checks and cache clearing do nothing; `CHECKIDENT ... RESEED` sets the identity counter |
| `BACKUP`, `RESTORE` | SQL Server, TiDB and H2 forms and SQLite's `VACUUM INTO`, over the XML backup |
| Refused | `ATTACH`, `DETACH`, `KILL`, transaction log, differential and file backups, `COPY` to `STDOUT` or from `STDIN` (ADO.NET has no surface for the stream), other `DBCC` commands, two-phase commit |

## Features covered by their own test files

| Feature | Tests |
|---------|-------|
| Referential actions on delete and update, deferrable keys, sequence bounds, SQL functions, updatable and materialized views, `CREATE TABLE AS`, enums and domains, integer ranges, `CHAR` padding | `SchemaFeatureTests` |
| `OUTPUT`, procedure variables, control flow and `OUTPUT` parameters, statement, `INSTEAD OF` and row-changing triggers | `ProceduralFeatureTests` |
| Row value comparisons, multi-table writes, row assignments, view check options, `INSTEAD OF` triggers on tables | `DmlSyntaxTests` |
| pgvector operators, intervals, keyword function forms, writable CTEs, MySQL, SQL Server, Oracle and Db2 syntax, `QUALIFY` | `DialectSyntaxTests` |
| Named windows, table functions, system views, exact decimal ordering | `QueryClauseTests` |
| PL/pgSQL, PL/SQL and MySQL blocks, loops, cursors, handlers and trigger functions | `ProceduralLanguageTests` |
| Full-text search, planar geometry, frame `EXCLUDE`, `CONNECT BY NOCYCLE` and `ORDER SIBLINGS BY`, `VALUES` lists, `SUMMARIZE` | `SearchFeatureTests` |
| Temporary tables, expression indexes and exclusion constraints | `SchemaFeatureTests` |
| Triggers that skip rows, set-returning functions, `age()`, append-only and FTS5 tables | `RowsAndTableKindTests` |
| Package variables, collection methods, English stemming and quantified graph paths | `PackageAndPathTests` |
| Property graphs, `COPY`, XML schema collections, temporal keys and `NOT ENFORCED` constraints | `SpecialisedFeatureTests` |
| Cursors, prepared statements, `LISTEN`/`NOTIFY`, `PRINT`, `WAITFOR`, exception conditions, package types and cursors, and utility commands | `ProceduralCommandTests` |
| `CREATE TABLE … LIKE`, further `ALTER TABLE` forms, `ALTER SCHEMA`, `ALTER POLICY` and security policies | `SchemaChangeAndSecurityPolicyTests` |
| Roles, `GRANT` and `REVOKE`, row level security, `LOAD DATA` and `BULK INSERT` | `SecurityAndBulkLoadTests` |
| Column, schema, routine and sequence privileges, SQL Server `DENY`, object owners and `FORCE ROW LEVEL SECURITY` | `LimitsTests` |
| `NOCHECK`, `DISABLE`/`ENABLE CONSTRAINT` and `TRIGGER`, `NOT VALID`, `VALIDATE CONSTRAINT`, MySQL `foreign_key_checks`, deferrable primary and unique keys, named defaults | `LimitsTests` |
| `EXPLAIN` access paths; `simple`, `german` and `swedish` text search; `SKIP LOCKED` without another writer | `LimitsTests`, `Tier1ClauseTests` |

## Backup and restore

| Feature | Tests |
|---------|-------|
| Round trip into another database, including values with control characters, carriage returns and blobs | `RoundTrip_RestoresEveryRowAndValue_IntoAnotherDatabase`, `RoundTrip_PreservesControlCharactersAndCarriageReturns`, `Blobs_AndUserTables_RoundTrip` |
| Restore creates the schema from the file | `Restore_IntoEmptyDatabase_CreatesTheSchemaFromTheFile` |
| Restore is atomic, and a foreign key violation leaves the data unchanged | `Restore_WithForeignKeyViolation_RollsBackAndLeavesDataUnchanged` |
| Foreign key enforcement is kept after a restore | `Restore_KeepsForeignKeysEnforced_Afterwards`, `Restore_KeepsAutoincrementCounter_SoDeletedIdsAreNotReused` |
| Composite foreign keys are enforced after a restore | `Backup_KeepsCompositeForeignKeys_AndRejectsOrphansAfterRestore` |
| Unsupported or foreign files are rejected | `Restore_RejectsAnUnsupportedVersion`, `Restore_RejectsAFileThatIsNotABackup` |
| Streams and open transactions | `Backup_AndRestore_WorkWithStreams`, `Restore_InsideAnOpenTransaction_IsRejected`, `Backup_InsideAnOpenTransaction_SeesUncommittedRows` |
| SQL `BACKUP` and `RESTORE`, sequences and triggers across a restore | `BackupStatementTests` |

## Comparison with the EF Core InMemory provider

The scenarios that fail on the InMemory provider are listed in [PROVIDER-COMPARISON.md](PROVIDER-COMPARISON.md).
Those scenarios are run by `ProviderComparisonTests`, so the claims are checked by the test suite.
