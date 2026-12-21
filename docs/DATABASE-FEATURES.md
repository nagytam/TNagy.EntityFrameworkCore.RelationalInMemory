# Database feature coverage

This document lists what RelationalInMemory supports, how each behaviour is enforced, and the test class that
checks it. Run the suite with `dotnet test`. Every row below is covered by at least one test.

Behaviour is that of the SQLite engine underneath, so the error codes quoted here are SQLite extended codes
(exposed as `SqliteException.SqliteExtendedErrorCode`):

| Code | Meaning |
|------|---------|
| 787  | `SQLITE_CONSTRAINT_FOREIGNKEY`: a foreign key has no matching principal, or a referenced key is changed or deleted |
| 2067 | `SQLITE_CONSTRAINT_UNIQUE`: a unique index or alternate key is violated |
| 1555 | `SQLITE_CONSTRAINT_PRIMARYKEY`: a primary key is duplicated |
| 1299 | `SQLITE_CONSTRAINT_NOTNULL`: a required column is NULL |
| 275  | `SQLITE_CONSTRAINT_CHECK`: a check constraint fails |

## Primary keys

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| Single integer key, generated | `INTEGER PRIMARY KEY AUTOINCREMENT` | `IntegerPrimaryKey_IsDeclaredAsAutoincrement`, `IntegerPrimaryKey_IsGenerated_AndNotReusedAfterDelete` |
| Generated ids are not reused after a delete | `AUTOINCREMENT` counter in `sqlite_sequence`; the backup keeps it | `IntegerPrimaryKey_IsGenerated_AndNotReusedAfterDelete`, `Restore_KeepsAutoincrementCounter_SoDeletedIdsAreNotReused` |
| String key | `PRIMARY KEY` on the column (error 1555) | `StringPrimaryKey_RejectsDuplicate` |
| Composite key | `PRIMARY KEY (a, b)` (error 1555) | `CompositePrimaryKey_IsDeclaredOnBothColumns`, `CompositePrimaryKey_RejectsDuplicateAcrossContexts`, `CompositePrimaryKey_AllowsSameFirstColumn_WithDifferentSecond` |
| Duplicate key through raw SQL | Rejected by SQLite | `RawInsert_WithDuplicateIntegerKey_IsRejected`, `RawUpdate_OfCompositeKey_ToExistingKey_IsRejected`, scenario 13 in the comparison |
| Duplicate key across contexts | The database rejects the insert, whichever context writes it | `CompositePrimaryKey_RejectsDuplicateAcrossContexts`, scenario 14 in the comparison |

## Foreign keys

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| Enforced on every connection | `PRAGMA foreign_keys = ON` set when each connection opens | `ForeignKeys_AreEnforcedByDefault`, `ForeignKeys_AreEnforced_OnEveryNewConnection`, `ForeignKeys_AreEnforced_WhenConnectionIsOpenedAsynchronously` |
| Missing principal on insert or update | Error 787 | `InsertingDependent_WithMissingPrincipal_Throws`, `UpdatingForeignKey_ToMissingPrincipal_Throws` |
| Restrict | Error 787 when the principal is deleted | `DeletingPrincipal_WithRestrictedDependents_Throws` |
| Cascade | Dependents are deleted by SQLite | `DeletingAncestor_CascadesToDependents`, `Cascade_ThroughTwoLevels_IsRolledBack_WithTransaction` |
| Set null | The foreign key column becomes NULL | `DeletingOptionalPrincipal_SetsDependentForeignKeyToNull` |
| Composite foreign key | Matches the pair of columns, not each one alone (787) | `CompositeForeignKey_RejectsMissingPrincipal`, `CompositeForeignKey_RejectsPairThatDoesNotExist_EvenWhenEachColumnDoes`, `CompositeForeignKey_CascadeDelete_RemovesDependents` |
| Foreign key to an alternate key | Points at a unique non-key column (787) | `ForeignKeyToAlternateKey_AcceptsKnownName`, `ForeignKeyToAlternateKey_RejectsUnknownName`, `ForeignKeyToAlternateKey_RejectsRenamingReferencedName`, `ForeignKeyMetadata_DescribesCompositeAndAlternateKeyTargets` |
| Alternate key is unique | `UNIQUE` constraint (2067) | `AlternateKey_IsUnique` |
| Self-referencing foreign key | Same rules as any foreign key | `SelfReferencingForeignKey_RejectsMissingManager`, `SelfReferencingForeignKey_DeletingManager_SetsReportsToNull` |
| Foreign key metadata in the schema | `pragma_foreign_key_list` | `ForeignKeyMetadata_IsCreatedInSchema`, `ForeignKeyMetadata_DescribesCompositeAndAlternateKeyTargets` |
| Orphans found after the fact | `PRAGMA foreign_key_check` | `ForeignKeyCheck_FindsOrphans_InsertedBypassingEf`, `DeferredCheck_ViaForeignKeyCheckPragma_ReportsAllViolationsAtOnce` |
| Enforcement is off when asked | `enforceForeignKeys: false` | `ForeignKeys_AreOff_WhenDisabled`, `OrphanRows_CanBeInserted_WhenForeignKeysAreDisabled` |
| Foreign key pragma cannot change inside a transaction | SQLite ignores the pragma there | `ForeignKeyPragma_CannotBeDisabledInsideTransaction` |

## Indexes

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| Non-unique index | Created from the model and listed in the schema | `NonUniqueIndex_IsCreatedInSchema` |
| Index is used by queries | `EXPLAIN QUERY PLAN` shows the index | `NonUniqueIndex_IsUsedByTheQueryPlan`, `CompositeUniqueIndex_IsUsedByTheQueryPlan` |
| Non-unique index allows duplicates | Only the index exists | `NonUniqueIndex_AllowsDuplicateValues` |
| Unique index | Error 2067 | `DuplicateUniqueKey_Throws`, `UpdatingUniqueKey_ToExistingValue_Throws`, `DeletedUniqueKey_CanBeReused` |
| Composite unique index | Matches the tuple of columns (2067) | `CompositeUniqueIndex_RejectsDuplicateTuple_ButAllowsPartialMatch` |
| Filtered (partial) unique index | Only rows that match the filter are checked | `FilteredIndex_IsPartialInSchema`, `FilteredUniqueIndex_AllowsDuplicates_WhileRowsAreInactive`, `FilteredUniqueIndex_RejectsDuplicateActiveRows`, `FilteredUniqueIndex_IsEnforcedWhenAnInactiveRowIsActivated` |
| Indexes on foreign key columns | EF creates them, and the query plan uses them | `ForeignKeyColumns_AreIndexedByEf` |
| Indexes survive backup and restore | The index definition is stored with the schema | `Backup_IncludesIndicesAndTheirDefinitions`, `Backup_KeepsFilteredUniqueIndex_AndItsEnforcementAfterRestore` |

## Other constraints

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| NOT NULL | Error 1299 | `NullValue_InRequiredColumn_IsRejectedByTheDatabase`, `RequiredProperty_SetToNull_FailsSaveChanges` |
| Check constraint | Error 275 | `NegativePrice_ViolatesCheckConstraint`, `UpdatingPrice_ToNegative_ViolatesCheckConstraint`, `ZeroPrice_IsAccepted` |

## Transactions

| Feature | How it is enforced | Tests |
|---------|--------------------|-------|
| Commit makes changes visible to other contexts | Real SQLite transaction | `CommittedTransaction_PersistsChanges_ForOtherContexts` |
| Rollback discards changes | Real SQLite transaction | `RolledBackTransaction_DiscardsChanges`, `ForeignKeyCascade_IsRolledBack_WithTransaction` |
| Uncommitted changes are dropped when the transaction is disposed | Disposal rolls back | `UncommittedTransaction_IsRolledBack_WhenDisposed`, `DisposingContext_WithOpenTransaction_RollsBackOnDispose` |
| `SaveChanges` is atomic | One transaction per call | `SaveChanges_OutsideExplicitTransaction_IsAtomic`, `ForeignKeyViolation_RollsBackWholeSaveChanges`, `ConstraintViolationInsideTransaction_LeavesNoPartialWrites_AfterRollback` |
| Savepoints | `CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint` | `Savepoint_RollbackToSavepoint_KeepsWorkBeforeIt`, `Savepoint_ReleasedSavepoint_KeepsWorkOnCommit`, `NestedSavepoints_RollbackToMiddle_DiscardsInnerAndLaterWork_KeepsOuter`, `ForeignKeyViolation_InsideSavepoint_CanBeRolledBack_AndTransactionCommits` |
| Bulk `ExecuteDelete` rolls back | Part of the transaction | `BulkExecuteDelete_IsRolledBack` |
| Transactions cannot be nested with another `BeginTransaction` | Error | `Transaction_CanNotBeNested_UsingAnotherBeginTransaction` |
| Uncommitted rows are visible in their own transaction | Same connection | `UncommittedWrites_AreVisibleInsideTheTransaction` |
| Uncommitted rows are hidden from other contexts | Default isolation | `UncommittedWrites_AreNotVisibleToOtherContexts_UntilCommit` |
| `ReadUncommitted` isolation reads uncommitted rows | `PRAGMA read_uncommitted` | `ReadUncommitted_SeesRowsOfAnotherOpenTransaction` |
| The isolation level is reported | `DbTransaction.IsolationLevel` | `Transaction_ReportsItsIsolationLevel` |
| Snapshot isolation | Not supported: `ArgumentException` | `SnapshotIsolation_IsNotSupported` |
| Concurrent writers | Shared-cache table locks: the second writer waits for the busy timeout (about 30 seconds), then fails with 262 (`SQLITE_LOCKED_SHAREDCACHE`) | `ConcurrentWriter_WhileAnotherTransactionWritesTheSameTable_IsRejected` |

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
