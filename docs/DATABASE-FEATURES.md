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
| Indexes survive backup and restore | The index definition, including its filter, is stored with the schema | `Backup_IncludesIndicesAndTheirDefinitions`, `Backup_KeepsFilteredUniqueIndex_AndItsEnforcementAfterRestore` |

Lookups do not use indexes: a query scans its table. Unique indexes are enforced on every write, so uniqueness
does not depend on a scan. `EXPLAIN` is not supported.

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
| `CREATE TABLE IF NOT EXISTS`, `CREATE INDEX IF NOT EXISTS`, `DROP INDEX [IF EXISTS]` | Skipped or dropped when present or missing | `CreateTable_IfNotExists_KeepsExistingTableAndRows`, `CreateIndex_IfNotExists_CanBeRepeated`, `DropIndex_RemovesIndexFromSchema_AndItsUniqueRule`, `DropIndex_IfExists_IsNoOp_WhenMissing` |
| A single `INTEGER` primary key generates its value | Identity column of the emulated dialect (in `Sqlite` mode, `INTEGER PRIMARY KEY` is the rowid alias); the counter never reuses deleted ids | `IntegerPrimaryKey_GeneratesIds_WhenValueIsOmitted`, `IntegerPrimaryKey_DeclaredAsTableConstraint_GeneratesIds`, `EfStyleColumnConstraints_NamedPrimaryKey_WithAutoincrement_GeneratesIds` |
| Column-level `CONSTRAINT name ...`, `UNIQUE`, `REFERENCES` | Named column constraints; `UNIQUE` becomes a unique index; `REFERENCES` becomes a foreign key | `ColumnLevelUnique_IsEnforced_AndListedAsUniqueIndex`, `ColumnLevelReferences_IsEnforced_AndKeepsOnDeleteAction`, `ReferencesWithoutColumnList_ResolvesToPrincipalPrimaryKey` |
| Named table constraints and checks | The name is kept in the schema | `NamedTableConstraints_KeepTheirNames_InSchema`, `NamedCheckConstraint_KeepsItsName_InBackup_AndStillEnforces` |
| Type arguments such as `VARCHAR(20)` or `DECIMAL(10, 2)` | Arguments are skipped; affinity comes from the type name | `ParameterizedTypeNames_AreAccepted_WithTheirAffinity` |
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
| Statements outside the subset: `ALTER`, `CREATE VIEW`, `CREATE TRIGGER`, `CREATE TEMP`/`VIRTUAL TABLE` | `NotSupported` | `AlterTable_IsNotSupported`, `CreateView_AndTrigger_AreNotSupported`, `CreateTable_TemporaryOrVirtual_IsNotSupported` |

Foreign keys and the NOT NULL and CHECK constraints are checked when the statement ends, as SQLite checks immediate
constraints: a row may reference a row the same statement writes, and a `NO ACTION` key may be deleted together with its
dependents. `RESTRICT` and cascade or set-null actions are applied at the row that causes them.

Integer columns reject a fractional value (`InvalidValue`) instead of rounding it. Backups read every table in one
snapshot-isolation transaction.
| A failed statement leaves nothing behind, and a transaction's DDL rolls back | Definitions are validated before the table is added | `CreateTable_DuplicateName_IsRejected_AndLeavesTheExistingTable`, `Schema_Failures_RollBackWithTheTransaction` |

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

Not emulated: the PostgreSQL power operator `^` (`^` is XOR here); arrays and JSON are recognised by their text form and by
their `ARRAY[...]`, cast or JSON syntax, so a plain text column that holds `{a,b}` is compared as text unless the
expression is an array operator; EF Core mapping of array and JSON properties; collation rules beyond the case rule.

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

## Comparison with the EF Core InMemory provider

The scenarios that fail on the InMemory provider are listed in [PROVIDER-COMPARISON.md](PROVIDER-COMPARISON.md).
Those scenarios are run by `ProviderComparisonTests`, so the claims are checked by the test suite.
