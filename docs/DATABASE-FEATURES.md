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
| Foreign key pragma cannot change inside a transaction | `PRAGMA foreign_keys` is a no-op inside a transaction, as in SQLite | `ForeignKeyPragma_CannotBeDisabledInsideTransaction` |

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
| Uncommitted rows are hidden from other contexts | `ReadCommitted`/`Serializable` read the committed state | `UncommittedWrites_AreNotVisibleToOtherContexts_UntilCommit` |
| `ReadUncommitted` isolation reads uncommitted rows | Reads the working state of the open writer | `ReadUncommitted_SeesRowsOfAnotherOpenTransaction` |
| Snapshot isolation reads the state the transaction began with | The transaction keeps the committed state from its start | `SnapshotIsolation_ReadsTheStateItBeganWith` |
| Snapshot first committer wins | A commit fails with `WriteConflict` when a changed table was changed by another commit after the snapshot began | `SnapshotIsolation_FirstCommitterWins_WhenTheSameTableChanged` |
| The isolation level is reported | `DbTransaction.IsolationLevel` | `Transaction_ReportsItsIsolationLevel` |
| One writer at a time | A writer takes the database's writer lock; a second writer waits for the lock timeout (30 seconds by default, see `SetLockTimeout`), then fails with `LockTimeout` | `ConcurrentWriter_WhileAnotherTransactionWritesTheSameTable_IsRejected` |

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
