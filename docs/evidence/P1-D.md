# P1-D — One tenant transaction executor (no false commit outcomes)

- **Authorization:** the owner authorized P1-D only (2026-12-03), together with the P1 sequencing adjustment recorded in
  the P1 plan.
- **Branch:** `task/P1-D-tenant-transaction-executor`, from main `8d7678a` (PR #25 merged).
- **Status:** a technical remediation in a draft PR, not merged. It is not a backlog story, and no completion record is
  written.
- **Unchanged:** schema, migrations, RLS, grants, roles, the public API, packages and CI policy.

## 1. Preflight

- **Main:** `8d7678a97d6fcf157896c097bc3c62d354feb1f2`.
- **Merged prerequisites:**
  - PR #24 (P1-E), merged at `c7fd489`;
  - PR #25 (CI-OPT-01), merged at `8d7678a`, 2026-12-03T16:28:40Z.
- **Post-merge main CI:** run 47151033490 (push) succeeded, 9/9 jobs. It was the first change-aware push run, and it
  selected every scope because the workflow itself had changed.
- **Working tree and other work:** the tree was clean; the only other open PR is Dependabot #4.
- **Checks:** `backlog.py validate` and `check_dependency_plan.py` passed.
- **P1 plan:** it recorded P1-E as merged.

## 2. Read-only audit (before any change)

### 2.1 Transaction ownership paths (main `8d7678a`)

| Path | Begin | Commit | Rollback | Connection |
|---|---|---|---|---|
| `TransactionBehavior` → `TenantUnitOfWork` (pipeline commands with a workspace scope) | raw `NpgsqlConnection.BeginTransactionAsync` | `NpgsqlTransaction.CommitAsync(None)` when `Result.IsSuccess` | on failure result or exception; only `InvalidOperationException` and `NpgsqlException` caught | own connection from `RuntimeDataSource` |
| Standalone `ExecuteInTenantTransactionAsync` (no active unit of work) | EF `Database.BeginTransactionAsync` | EF `CommitAsync(None)` | by EF disposal | the context's own connection |
| Joined `ExecuteInTenantTransactionAsync` (unit of work active) | — (enlists: `SetDbConnection` + `UseTransaction`) | never | never | the unit of work's |
| EF-native (F02 tests only): implicit `SaveChanges`, `Database.BeginTransaction`, adopted external transaction | EF | EF | EF | the context's |

### 2.2 Callers

- **Production:**
  - the job handlers (`StartJob`, `CompleteJob`, `FinalizeDeadJob` in `JobCommands.cs`);
  - `Outbox.EnqueueAsync`;
  - `PostgresIdempotencyStore.ReserveAsync` and `CompleteAsync`.

  The job-type handlers (`OutboxPublishJob`, `EventDeliveryJob`) do not call the extension themselves: they run inside
  `CompleteJob`'s call and flush with `SaveChanges`.
- **How they run:** every production caller runs inside a pipeline command (`JobOrchestrator.SendAsync` creates one
  scope per command), so in production the calls are joined. The standalone path is used by tests and by module code
  outside the pipeline.

### 2.3 Other inventory

| Item | Finding |
|---|---|
| `SaveChanges` calls | in joined or standalone work only (`Outbox`, `JobCommands` 269/275), plus the extension's flush after the work |
| Explicit savepoints | none |
| Automatic savepoints | EF's default (on) for every enlisted context, because `UseTransaction` counts as a user transaction |
| Retries inside a transaction | none (no execution strategy, by design, `ModuleDbContextOptions`) |
| Direct provider commands on the tenant connection | the interceptor's `set_config` (RS-07/08); the unit of work runs no other SQL. `DispatchQueue` uses the separate scheduler role, which is not a tenant transaction |
| Catch blocks on tenant paths | only `PostgresIdempotencyStore`'s lock-timeout catch. It returns `InProgress`, so the pipeline returns a failure and rolls back; nothing recovers inside the transaction. `IdentityUserStore`'s catch is control plane |

### 2.4 Confirmed defects

| # | Defect | Evidence |
|---|---|---|
| D1 | **False success after an aborted transaction**, in the unit of work and in the standalone path | P1-E `KnownRisk-P1D` tests; audit experiment E2b: `NpgsqlTransaction.CommitAsync` returns normally on an aborted transaction |
| D2 | **Interception cannot see every failure.** A reader failing mid-stream raises no `CommandFailed`, yet PostgreSQL has aborted the transaction | experiment E1 |
| D3 | **Automatic savepoints keep a transaction usable after a failed `SaveChanges`.** Swallowing the exception would commit the earlier flushes: a partial commit | experiment E4 |
| D4 | **Unsafe cleanup:** only two exception types caught; an `EndAsync` failure skipped transaction and connection disposal; a cleanup failure after commit was reported as a failure | P1-E §10 |
| D5 | **Unsafe failed enlistment:** the context stayed on the shared connection without a reset. A failed scope application made the interceptor roll back the unit of work's transaction behind its back | code review |
| D6 | **Stale scope markers.** The unit of work's raw commit and rollback are invisible to EF, so the interceptor never removed its markers, while Npgsql reuses the transaction object per pooled connector. RLS remained the backstop | code review; reuse proven by `A_reused_provider_transaction_object_…` |
| D7 | **Two lifecycles** with duplicated commit logic, and an implicit commit rule | P1-E §10 |

**Theoretical only:**
- concurrent joins from a foreign async flow;
- a transaction ended behind the executor's back.

Both are now covered.

### 2.5 Experiments (real PostgreSQL 17, Npgsql 10.0.4, EF Core 10)

The experiments ran in a temporary test file, which was not committed.

| ID | Case | Result |
|---|---|---|
| E1 | `SqlQuery` failing at row 1500 of 3000 | throws; **no interceptor event**; transaction aborted (25P02) |
| E1b | failing at the first row | `CommandFailedAsync`; aborted |
| E3 | `pg_sleep` cancelled by token | `CommandCanceledAsync`; aborted |
| E2 | `COMMIT` sent as a batch command | `StatementType` is `Other` both for a real commit and for a silent rollback; Npgsql exposes no commit tag |
| E2b | `NpgsqlTransaction.CommitAsync` on an aborted transaction | returns without error; nothing persisted |
| E4 | failed `SaveChanges` on an enlisted context | savepoints on: transaction **usable**; off: aborted (25P02). The interceptor sees the failure either way |
| E5 | transaction ended behind the owner (raw `ROLLBACK`, or `NpgsqlTransaction.Rollback`), then a batch on it | Npgsql throws "Transaction is already completed" |
| E6 | pipelined batch `SELECT 1; COMMIT` | healthy: commits, after which Npgsql treats the transaction as completed; aborted: 25P02 at the probe, and the COMMIT is skipped |

## 3. Architecture after P1-D

```
TransactionBehavior ──ExecuteAsync(work → TransactionOutcome)──┐
                                                               ▼
ExecuteInTenantTransactionAsync ──join (active, joinable)──► TenantUnitOfWork (one per scope)
                                └─standalone (exclusive)─────►  claim → open generation → work → commit|rollback → end
                                                               ▲
TenantScopeInterceptor ──failed/cancelled command, scope failure┘ (reports to the live generation)
```

- **Port** (`ITenantUnitOfWork`, Application): `IsAvailable`, `IsActive`, and `ExecuteAsync<T>(work → TransactionOutcome<T>)`.
  There are no EF or Npgsql types, and no Begin, Commit or Rollback.
  - `TransactionBehavior` maps `Result.IsSuccess` to `Commit(result)` and a failed result to `Rollback(result)`.
  - `UnavailableTenantUnitOfWork` stays fail-closed (503).
- **Executor** (`TenantUnitOfWork`, `TenantUnitOfWorkImpl.cs`): the only tenant lifecycle. For each run:
  1. an atomic claim (no nesting, no concurrent owner);
  2. a new `TenantTransaction` generation (`TenantTransaction.cs`), holding the connection, the transaction, the
     enlisted contexts and the failure flag;
  3. ownership: the work's async flow becomes the only flow allowed to join;
  4. explicit commit or rollback;
  5. protected cleanup.
- **One lifecycle, no test seam** (targeted review §3): the executor has no Begin, Commit, Rollback or Enlist entry point
  and no fault hook, of any visibility (architecture test `The_tenant_executor_has_one_lifecycle_and_no_test_seam`).
  The first version kept internal manual steps and a `FaultPoint` hook for tests; both were removed (§16).
- **One operation at a time** (targeted review §2): joined operations hold a lease (top-level, or a child lease of the
  parent operation for nested joins). An overlapping operation is rejected and disqualifies the transaction. A flow of an
  ended generation can neither join a later transaction nor start its own.
- **Standalone extension:**
  - inside an active joinable unit of work it joins, from the owner's flow only;
  - otherwise it runs an exclusive transaction on the same executor;
  - its contract is unchanged: it commits whenever the work returns (whatever value it returns), rolls back on an
    exception, and rejects nested calls ("must not be nested", F02).
- **Unchanged:**
  - authorization and validation run before the transaction;
  - the transaction begins before idempotency reserves;
  - handler, outbox and receipt share the transaction;
  - a failed `Result` or an exception rolls back;
  - queries and scope-less requests pass through.

## 4. Aborted-transaction protection (two independent layers)

1. **Recorded failure.** `TenantScopeInterceptor` implements `CommandFailed` and `CommandCanceled`, synchronous and
   asynchronous, covering reader, scalar and non-query execution. It reports to the live generation only if the
   command's transaction is that generation's (`TenantTransaction.Owns`).
   - The same interceptor also reports every failed or cancelled `SaveChanges`, including a concurrency failure
     (`ThrowingConcurrencyException`). That covers a `SaveChanges` that fails without any failed command: an UPDATE
     affecting no row, after the INSERT of the same call succeeded (found by the independent review).
   - A failed scope application on an executor transaction marks it failed instead of rolling it back.
   - Any enlistment failure marks it failed.
   - Joined work that tries to commit or roll back the executor's transaction through EF (`Database.CommitTransaction`,
     `IDbContextTransaction.Commit`/`Rollback`) is refused, which also marks the transaction failed.
   - The commit is then refused before anything is sent: rollback, then `InvalidOperationException` "…aborted…".
2. **Verified commit** (`VerifiedCommitAsync`; RS-21/RS-22): the commit is one pipelined batch, `SELECT 1; COMMIT`,
   executed with `CancellationToken.None`.
   - On an aborted transaction the probe fails (25P02) and PostgreSQL skips the COMMIT. The executor then rolls back and
     reports the failure.
   - A transaction ended behind the executor is refused by Npgsql.
   - This also covers failures interception never sees (E1) and direct provider paths.
   - It costs no extra round trip.
   - It does not assume that a successful `CommitAsync` proves a commit.

**Failure-state isolation:** the generation is a new object per transaction, so the failure flag never leaks into the
next transaction. It ends first in cleanup, so later reports are ignored. Proven by
`A_refused_transaction_does_not_leak_its_failure_into_the_next_one_in_the_same_scope` and the reused-object test.

## 5. Savepoint decision

- **Evidence:**
  - no production caller recovers from a `SaveChanges` failure inside a transaction;
  - no code uses explicit savepoints;
  - no retries run inside a transaction;
  - the only tenant catch (the lock timeout) ends in a rollback;
  - idempotency, job leasing, fencing and concurrency do not depend on savepoints (their suites pass unchanged).
- **Decision:** automatic savepoints are disabled only on contexts enlisted in executor-owned transactions, and each
  context's own setting is restored at the end. EF's global defaults and EF-native transactions are unchanged.
- **Consequence:** a failed `SaveChanges` fails the whole unit of work.
- **Proof on PostgreSQL:**
  - `A_failed_SaveChanges_aborts_the_whole_transaction_instead_of_recovering_to_a_savepoint`: the next statement fails
    with 25P02, and nothing commits;
  - `A_swallowed_SaveChanges_failure_never_commits_the_earlier_flush`;
  - `Enlisted_contexts_run_without_automatic_savepoints_and_get_their_setting_back`.
- **Independent of the setting:** the recorded failure refuses the commit even if a savepoint had made the connection
  usable again.

## 6. Context enlistment

**Checks before the context is touched** (any failure marks the transaction failed):
- **Already enlisted:** returns (idempotent).
- **Unusable context:** rejected.
- **Context with its own transaction:** rejected.
- **Context holding an open connection of its own:** rejected, because it would stay open, unscoped, behind the
  executor's. For the standalone path this is checked before a pooled connection is taken; the scope check comes first.

**Steps of the enlistment:**
1. The context is recorded together with its savepoint setting, so a partially enlisted context is always reset. The
   record is **pending** until adoption completed: no operation treats a pending enlistment as joined (a reentrant join
   of that context is rejected).
2. Its connection is switched (`contextOwnsConnection: false`).
3. Savepoints are turned off.
4. `UseTransactionAsync`, then the record is marked complete. The interceptor applies `app.workspace_id`
   transaction-locally, and binds the scope marker to
   the generation.

**What is preserved:**
- **Staged changes** made before enlistment are flushed by that call's `SaveChanges` inside the authorized transaction,
  under the same, immutable `WorkspaceScope`: the existing semantics. They are never committed outside an authorized
  transaction.
- **The interceptor's scope check** still rejects scope-less transactions, on both the synchronous and asynchronous
  paths.

## 7. Cleanup and failure semantics

**Rollback** uses `CancellationToken.None`. It is skipped after a confirmed commit, and when the COMMIT itself failed
(PostgreSQL already ended the transaction).

**End, whatever the outcome:**
1. The generation ends, so its markers and failure reports go stale, and its enlistment records are released.
2. Each context is reset:
   - the change tracker is cleared, whatever the outcome (targeted review §4, §16.3);
   - the transaction is detached;
   - the savepoint setting is restored;
   - the context gets a fresh, unopened connection of its own.
3. The transaction is disposed.
4. The connection is disposed (Npgsql resets it, `DISCARD ALL`, when the pool reuses it).

**Every step is protected:**
- A non-fatal failure is logged as event 41002, "Tenant transaction cleanup failed ({Step}, {ErrorType}); the outcome
  stands". No exception object, message, SQL, parameters or PII is logged.
- The remaining steps still run.
- The original exception or the committed value stands.
- A context with any failed reset step is marked unusable. The interceptor then rejects its connection opening,
  transactions and commands, and enlistment refuses it, until the DI scope is disposed.
- `OutOfMemoryException` is not caught (fatal behaviour preserved).

**Proven by** `TenantTransactionFaultTests` (§9.2).

## 8. Scope-marker lifecycle

| Transaction kind | Marker | How it ends |
|---|---|---|
| Executor-owned | the generation's `ScopeMarker`: a tiny liveness token with no reference back to the generation or its contexts | valid only while the generation is live, so a stale marker on an object Npgsql reused never authorizes a command. The token outlives the request (it lives as long as the provider object, that is, the physical connection) but keeps nothing alive; the first version stored the generation itself, which kept every request's contexts reachable (found by the independent review) |
| EF-native (F02) | a native marker | removed by EF's commit, rollback and failure events (unchanged) |

- `app.workspace_id` stays transaction-local (`set_config(…, true)`), with a bind parameter. RS-07/08 are unchanged.
- The reuse is demonstrated by `A_reused_provider_transaction_object_never_carries_scope_or_failure_into_the_next_transaction`:
  `Assert.Same` on the provider object across two generations.

## 9. Tests

### 9.1 Changed tests

- `TenantAbortedTransactionCharacterizationTests` (trait `KnownRisk-P1D`) is **inverted** and renamed
  `TenantAbortedTransactionTests`, without the trait.
- The tests that drove manual unit-of-work steps run through the production `ExecuteAsync` (`UnitOfWorkAndIdempotencyTests`,
  `PostgresIdempotencyStoreContractTests`, `ReviewRegressionTests`, `TenantCommitCancellationTests`). Their assertions
  are unchanged, including the deterministic COMMIT-boundary tests. The idempotency contract tests keep two concurrent
  units of work open through a test-side `Request` helper: each request's `ExecuteAsync` work processes the queued store
  operations inside its own owner flow until the test commits or rolls back (separate DI scopes, real PostgreSQL locks).
- The in-memory pipeline double `TestTenantUnitOfWork` implements `ExecuteAsync`.
- **Adapted F02 test (`Interceptor_setting_is_transaction_local_on_a_connection_held_open`):**
  - **Why:** the original ran the standalone transaction on a connection the context itself held open. The executor
    owns its connection by design, so that mechanism no longer exists.
  - **What it proves now:** the same property, on the same held-open physical connection, with the same assertions:
    after COMMIT no `app.workspace_id` remains and nothing is visible.
  - **How:** through F02's adopted-external-transaction path, which applies the scope with the same interceptor code
    as the executor.
  - **Added:** `A_context_holding_its_own_open_connection_cannot_join_a_tenant_transaction`.
- `MessagingHarness.Create` gained an optional `configureApi` hook (logging for the fault tests).

### 9.2 New tests (real PostgreSQL, real `docrelay_app` role, isolated database per class)

**`TenantAbortedTransactionTests` (12):**
- the unit of work refuses after a swallowed failed statement;
- a non-idempotent pipeline command (`TransactionBehavior`) whose handler swallows a failure;
- the standalone path refuses;
- a swallowed `SaveChanges` failure never commits the earlier flush;
- a swallowed `SaveChanges` concurrency failure with no failed command never commits its executed INSERT;
- a swallowed cancelled command;
- a command cancelled before reaching the server (a healthy server transaction: layer 1 alone refuses);
- a failure in one context with another context enlisted;
- a reader failing mid-stream (interception never saw it: layer 2 refuses);
- a transaction ended behind the executor (raw `ROLLBACK`);
- no failure leaks into the next transaction in the same scope;
- the idempotent-command protection is kept.

**`TenantTransactionExecutorTests` (20 after the targeted review; 19 before):**
- commit and rollback outcomes; joined work never commits on its own;
- an exception rolls back;
- repeated enlistment shares one backend, transaction and scope;
- the standalone return-value contract (a failed `Result` still commits; an exception rolls back);
- trackers are cleared after a rollback and kept after a commit;
- independent nesting is rejected (`ExecuteAsync` inside `ExecuteAsync`, EF `BeginTransaction`, nested standalone);
- concurrent owners and joins from a foreign flow are rejected;
- no scope means no transaction;
- the savepoint setting is off while enlisted and restored afterwards;
- a failed `SaveChanges` aborts the transaction (25P02);
- a context with its own transaction cannot join, and its transaction is left intact;
- cancellation during enlistment;
- a scope-initialization failure (backend terminated while a context joins);
- **the pooled connection carries nothing to the next tenant**, with a pool of one, after each of: a rollback outcome,
  an exception, cancellation before the commit, a refused commit, and a failed enlistment;
- a reused provider transaction object carries neither scope nor failure into the next transaction;
- an ended generation's scope marker never authorizes a command on the reused provider object (calls the context's own
  interceptor);
- joined work cannot commit or roll back the executor's transaction through EF;
- after a request, the context is garbage-collected although the pooled connection, and its transaction object, live on.

**`TenantTransactionConcurrencyTests` (11, new in the targeted review):** see §16.1.

**`TenantTransactionFaultTests` (12 before the targeted review; 9 after, rewritten to real faults without a production
seam, §16.2):**
- **Cleanup after a commit:** a detach failure keeps the commit and every remaining step still runs (checked step by
  step); only the affected context becomes unusable, and the other context and the executor work again.
- **Each other cleanup step, failing alone after a commit:** transaction dispose, connection dispose, savepoint
  restore, connection reset. The outcome is kept, and after a transaction-dispose failure the connection dispose still
  runs.
- **Cleanup after an error:** the original exception is kept, and everything rolls back.
- **Rollback failure:** the original exception is kept, and the connection is still disposed.
- **A real lost connection:** the original exception is kept, and the executor recovers.
- **Change-tracker reset failure:** the context becomes unusable.
- **Partial enlistment:** the transaction fails, and the context is reset and joins the next one.
- **Partial enlistment with a failed reset:** the context stays unusable.
- **Scope failure while joining:** it never ends the executor's transaction behind its back; the executor's own rollback
  succeeds, with no cleanup failure logged.
- **Unusable contexts** are rejected with the specific unusable message, both directly and when joining.
- **Logs:** event 41002 records only the step and exception type, with no detail and no exception object.

**Architecture (`BackendStandardsTests`, 3 new):**
- `Only_the_transaction_executors_control_transaction_lifecycles` (IL): begin, adopt, commit and rollback calls in
  production code are owned only by `ControlPlaneTransaction`, `TenantScopeInterceptor` (F02 native rollback) and
  `TenantUnitOfWork`. The calls covered:
  - `DbTransaction`, `NpgsqlTransaction`, `IDbContextTransaction` and `RelationalTransaction` `Commit*`/`Rollback*`;
  - `DbConnection` `BeginTransaction*` and `EnlistTransaction`;
  - `DatabaseFacade` `Begin`/`Commit`/`RollbackTransaction*`;
  - `UseTransaction*`.

  **Baseline shrank:** `TenantTransactionExtensions` is no longer an owner.
- `The_tenant_executor_port_exposes_explicit_outcomes_only`.
- `The_tenant_executor_has_one_lifecycle_and_no_test_seam` (replaces the first version's "manual steps have no
  production callers" test).
- `Only_reviewed_production_code_calls_SaveChanges` (§16.5).

**Raw-SQL inventory:**
- RS-21/RS-22 added (the verified commit);
- `Runtime_raw_sql_matches_the_reviewed_inventory_exactly` passes.

**Fault injection, how it works (no production seam since §16):**
- a test tenant context (`FaultyContext`) whose `ChangeTracker` or `Database` facade throws once armed, as the
  control-plane fault tests do;
- an EF transaction interceptor that fails the adoption after the scope was applied (partial enlistment);
- a terminated backend (`pg_terminate_backend`) for rollback and connection loss;
- a throwing logger provider.

With one physical connection, a later transaction proves that the transaction and the connection were still disposed.

**Not deterministically simulated** (documented, not claimed):
- a genuine provider failure inside `NpgsqlTransaction.DisposeAsync`, `NpgsqlConnection.DisposeAsync` or
  `NpgsqlBatch.DisposeAsync`. These steps use the same protected cleanup as the tested ones; a dedicated hook was
  removed (§16.2);
- pool behaviour after a disposal that genuinely failed.

## 10. Mutation and negative controls

**Method:**
- Each mutant is applied to `src/`, then built: `dotnet build` must report "0 Error(s)" and a fresh
  `DocRelay.BuildingBlocks.Infrastructure.dll` newer than the mutation.
- The suite then runs: the 9 transaction-related classes (91–96 tests), including P1-E's `TenantCommitCancellationTests`,
  the unit-of-work, idempotency and review regressions, `FailClosedTests` and `ConnectionPoolReuseTests`.
- Then `git checkout -- src`. After each batch the final tree is rebuilt and verified fresh.
- Driver: a scratch script outside the repository.

**Result: 20 of 20 killed.**

| Mutant | Killed by |
|---|---|
| M01 no refusal of a recorded failure | the cancelled-before-the-server test (layer 1 alone), the partial-enlistment tests, the pooled-connection test (6 failures) |
| M02 failed or cancelled commands ignored | `A_command_cancelled_before_reaching_the_server_still_refuses_the_commit` |
| M03 failure state leaks into the next transaction | the fault and enlistment tests (6) |
| M04 final cancellation check removed | P1-E `A_pipeline_cancellation_before_commit…`, `A_standalone_cancellation_after_save_changes…`, the pooled-connection test |
| M05 request token passed into the commit | P1-E `B_standalone…`, `B_pipeline…` (commit not abandoned), `E_after_a_cancellation_during_commit…` |
| M06 partial enlistment not tracked | both partial-enlistment fault tests |
| M07 cleanup failure masks the original | the rollback-failure test and others (10) |
| M08 reset stops at the first failed step | `A_context_reset_failure_after_a_commit_keeps_the_commit_and_runs_every_remaining_step` |
| M09 stale scope marker accepted | **survived the first run** (only defence in depth covered it); killed after adding `An_ended_generations_scope_marker_never_authorizes_…` |
| M10 independent nesting allowed | `Independent_nesting_is_rejected`; `L2_an_independent_transaction_is_refused…` |
| M11 savepoints left on | `A_failed_SaveChanges_aborts_the_whole_transaction…`; `Enlisted_contexts_run_without_automatic_savepoints…` |
| M12 unverified commit (no probe) | `A_reader_failing_mid_stream_refuses_the_commit…` |
| M13 unusable flag ignored | the unusable-context fault tests (5) |
| M14 tracker kept after rollback | `Change_trackers_are_cleared_after_a_rollback_and_kept_after_a_commit`; the clear-failure fault test |
| M15 joins from a foreign flow allowed | `Concurrent_ownership_and_joins_from_another_flow_are_rejected` |
| M16 interceptor rolls back the executor's transaction | **survived the first run**; killed after adding `A_scope_failure_while_joining_never_ends_the_executors_transaction_behind_it` |
| M17 concurrent owners allowed | `U3_…`, `Independent_nesting_is_rejected`, the concurrency test |
| M18 `SaveChanges` failures ignored (review fix) | `A_swallowed_SaveChanges_failure_without_a_failed_command…` |
| M19 EF may end the executor's transaction (review fix) | `Joined_work_cannot_commit_or_roll_back_the_executors_transaction_through_ef` |
| M20 marker keeps the request alive (review fix) | `A_finished_request_leaves_no_context_reachable_from_the_pooled_connection` |

**Not mutated:** the thread-safety of the enlistment records (a lock), which cannot be tested deterministically.

**Final run on the code after the targeted review (`11806c6`): 32 of 33 killed.**
- Each mutant ran on a fresh build, against 105 tests in 10 classes; the new `TenantTransactionConcurrencyTests` were
  added to the set.
- The 20 mutants above were re-targeted to the rewritten code where it moved, and are all killed again. Two of them
  first failed to build: a constant `if (false)` makes code unreachable and warnings are errors; a non-constant false
  fixed that.
- The 13 new mutants:

| Mutant | Killed by |
|---|---|
| R01 overlapping joins allowed | the lease, overlap and incomplete-enlistment tests (5) |
| R02 a rejected overlap does not disqualify | the overlap theory (both cases), the incomplete-enlistment and running-child tests (5) |
| R03 nested overlap allowed (no child lease) | `Overlapping_children_inside_a_joined_operation_are_rejected_too`, `An_operation_returning_while_its_child_still_runs…` (3) |
| R04 stale flow allowed | `A_delayed_child_of_an_ended_transaction_can_neither_join_a_later_one_nor_start_its_own` (2) |
| R05 a pending enlistment treated as joined | `A_reentrant_join_never_treats_a_pending_enlistment_as_joined` |
| R06 logger failure unguarded | `A_failing_logger_during_cleanup_never_changes_a_confirmed_commit` |
| R07 a nested owner attempt does not disqualify | `A_swallowed_nested_owner_attempt_disqualifies_the_transaction` (**survived first**; this test was added for it) |
| R08 a finished operation lends its lease | `A_child_that_outlives_its_joined_operation_cannot_overlap_the_next_one` |
| R09 no quiesce before the outcome | `A_commit_while_a_child_join_is_still_running_is_refused_and_nothing_commits` |
| R10 an unfinished child does not disqualify | `An_operation_returning_while_its_child_still_runs_disqualifies_the_transaction` |
| R11 a nested call in a standalone transaction does not disqualify | `A_swallowed_nested_call_inside_a_standalone_transaction_disqualifies_it` |
| R12 EF-native transaction from a stale flow | `A_commit_while_a_child_join_is_still_running_is_refused_and_nothing_commits` (its "running-b" write) |
| R13 a late enlistment record accepted after cleanup | **survived: equivalent under the other guards.** A join can reach the record only from a flow whose transaction has ended, which `RejectStaleFlow` rejects first; `Quiesce` and the finished-operation leases stop new operations during the end. Kept as defence in depth |

## 11. Security regression assessment

**Unchanged:**
- `docrelay_app` remains the only tenant runtime role, and the control-plane and mailer roles are untouched;
- no grant, RLS, role, schema or privilege change;
- the role verification on connection open (RS-06) is unchanged.

**Strengthened:**
- **Scope application:** `app.workspace_id` is still set only by the interceptor, transaction-locally, with a bind
  parameter.
- **Scope markers** are generation-bound, so a stale marker is refused.
- **No independent transaction** can start while the executor is active, including during a standalone transaction:
  previously, a second context could open an independent transaction beside a standalone one.
- **Rejected:** joins from a foreign flow, concurrent owners, unusable contexts, and contexts with their own transaction
  or open connection.
- **Pool reuse** after a rollback, cancellation, refused commit or failed enlistment carries neither scope nor data to
  the next tenant: proven with a pool of one.

**Logs** contain no SQL, parameters, exception messages, tokens or PII (asserted).

**Raw SQL:** the only new SQL is the constant commit batch (RS-21/22). No SQL is interpolated, and no new unrestricted
SQL access exists.

## 12. Changed files

| File | Change |
|---|---|
| `src/BuildingBlocks/Application/Transactions/TenantUnitOfWork.cs` | the port (`ExecuteAsync` with explicit outcomes); `UnavailableTenantUnitOfWork`; `TransactionBehavior` maps `Result` to an outcome |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantUnitOfWorkImpl.cs` | the executor (ownership, enlistment, verified commit, protected cleanup, internal test steps and hook); `TenantUnitOfWorkAccess.For` |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantTransaction.cs` | new: the generation object, thread-safe `Enlistment` records and the `ScopeMarker` liveness token |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantScopeInterceptor.cs` | failure reporting; generation-bound markers; no rollback of executor transactions; unusable contexts rejected (connection, transaction, command) |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantTransactionExtensions.cs` | delegates to the executor (join or exclusive standalone) |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantDbContext.cs` | the internal unusable flag |
| `src/BuildingBlocks/Infrastructure/Persistence/PersistenceServiceCollectionExtensions.cs` | the interceptor receives the executor accessor |
| `tests/…` | §9 |
| `docs/development/RAW_SQL_INVENTORY.md` | RS-21/RS-22, and the "New (P1-D)" status |
| `docs/development/BACKEND_ENGINEERING_STANDARDS.md` | §10 commit rules, the verified commit, the lifecycle bullets, and the debt list |
| `docs/development/P1_FOUNDATION_REMEDIATION_PLAN.md` | the sequencing decision, and P1-D status |
| `docs/evidence/CI-OPT-01.md` §14 | the backend-only automatic CI observation (after the PR run) |

## 13. Verification (final tree)

| Check | Result |
|---|---|
| `dotnet restore DocRelay.slnx --locked-mode` | OK, no lockfile or package change |
| `dotnet build DocRelay.slnx -c Release --no-incremental` | 0 warnings, 0 errors |
| **Final acceptance tree (wording corrections and owner decisions, §19)** | **1665/1665 passed**, 0 failed, 0 skipped with the CI filter; locked restore and a `--no-incremental` Release build: 0 warnings, 0 errors; hygiene (1590 files), 183 script tests, backlog, dependency plan, problem resources and `git diff --check`: OK; classification: backend only |
| **Final tree after the final resource lifecycle review (`3a4f7f5` + docs)** | **1665/1665 passed**, 0 failed, 0 skipped with the CI filter (main `8d7678a`: 1587; +78). Locked restore and a `--no-incremental` Release build: 0 warnings, 0 errors. Hygiene (1590 files), 183 script tests, backlog, dependency plan, problem resources and `git diff --check`: OK. Classification: backend only |
| **Final tree after the final concurrency boundary review (`43a61d5` + docs)** | **1660/1660 passed**, 0 failed, 0 skipped with the CI filter (`--filter-not-trait "Category=RemoteAws"`; main `8d7678a`: 1587; +73). Without the filter, 1660 passed and 1 skipped (the operator-gated remote storage spike). Locked restore and a `--no-incremental` Release build: 0 warnings, 0 errors. Hygiene (1590 files), 183 script tests, backlog, dependency plan, problem resources and `git diff --check`: OK. Classification: backend only |
| **Final tree after the targeted review (`11806c6`)** | **1643/1643 passed**, 0 failed, 0 skipped (main `8d7678a`: 1587; +56); architecture 88/88; hygiene (1588 files), 183 script tests, backlog, dependency plan, problem resources: OK; classification backend only |
| Full backend, CI filter, before the targeted review (`d505b18`; `dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait "Category=RemoteAws"`) | **1631/1631 passed**, 0 failed, 0 skipped (main `8d7678a`: 1587; +44). Includes the F02 isolation, RLS, fail-closed and pool-reuse suites; F03/F04 pipeline, unit-of-work, idempotency, outbox, inbox, dispatch-queue, job, lease, fencing and poison suites; P1-E; I01-T01 (control plane); the offline storage suites |
| P1-D classes | `TenantAbortedTransactionTests` 12/12; `TenantTransactionExecutorTests` 19/19; `TenantTransactionFaultTests` 12/12; `ConnectionPoolReuseTests` 6/6; architecture 87/87 |
| Python script tests; `backlog.py validate`; `check_dependency_plan.py`; problem resources; hygiene; `git diff --check` | 183 OK; OK; OK; OK; OK (1586 files); OK |
| Change classification of the branch diff (`ci_scope.py --classify`) | backend only (frontend and contract false) |
| **Not run** | RemoteAws (excluded, operator-gated); frontend, E2E and visual (not selected); production or deployment checks |

**Change-aware CI (first automatic backend-only PR):**
- **Run:** [47200722390](https://github.com/ersngn/docrelay/actions/runs/47200722390), on `67b5065`.
- **Classification:** backend only.
- **Ran:** classification, hygiene and backend (1631/1631, D01 regression passed).
- **Skipped:** frontend, both E2E suites, Storybook and visual, and OpenAPI.
- **Gate:** `CI gate` passed.
- **Measured:** 4.78 runner minutes (job durations).

Details are in `docs/evidence/CI-OPT-01.md` §14.1. No manual full run was triggered.

## 14. Independent focused review (read-only agent, commit `2e54f78`)

**Verdict:** no blocker. It found no case in which a transaction with a failed command that PostgreSQL saw is
reported as committed. Confirmed correct:
- the verified-commit outcomes, including ambiguous commits;
- P1-E;
- flow ownership;
- manual steps unreachable from production;
- the claim and `_current` handling;
- the interceptor ordering;
- the CQRS order;
- the standalone contract;
- the savepoint scoping;
- the enlistment and cleanup guarantees;
- no package, RLS, grant or role change.

| Finding | Resolution (`8b16195`) |
|---|---|
| **Major:** the scope marker stored the generation, which (through its enlistments) kept every request's contexts, interceptor and scope reachable for as long as the pooled connection lives (a memory leak) | The marker is a tiny `ScopeMarker` liveness token, and the enlistment records are released at the end. Test `A_finished_request_leaves_no_context_reachable_…` (`WeakReference` collected); mutant M20 |
| **Major:** a `SaveChanges` that fails without a failed command (concurrency: 0 rows affected) was not recorded. Without savepoints, a swallowed exception could commit its executed INSERT | The interceptor reports `SaveChangesFailed`, `SaveChangesCanceled` and `ThrowingConcurrencyException`. The first fix missed the last hook; the new test caught it. Test plus mutant M18 |
| Minor: the IL allowlist missed `DatabaseFacade.CommitTransaction*`/`RollbackTransaction*`, and joined work could commit the shared transaction through EF | The interceptor refuses EF commit and rollback of an executor transaction at runtime (test, M19); the architecture test covers those APIs, `RelationalTransaction` and `EnlistTransaction` |
| Minor: parallel joins from the owner's flow race on an unsynchronized list | Thread-safe enlistment records. Concurrent commands on one physical connection are still refused by Npgsql and then fail the transaction |
| Minor: weak assertions | The unusable checks assert the specific message; the mid-stream test asserts the wrapped 25P02 (layer 2); the pooled test reads the setting raw before any scope and no longer over-claims (transaction-locality is proven by the adapted held-open test); the reuse test's comment is corrected; the fault-hook placement is documented |
| Nit: errors thrown synchronously instead of as faulted tasks | The extension and the standalone path are `async` again |

## 15. Remaining limitations and owner decisions

- **"Success but roll back"** is still not expressible through `TransactionBehavior`: the pipeline maps
  `Result.IsSuccess`. A handler-level outcome would change the CQRS contract and needs an owner decision. Not required
  today.
- **Defence in depth:** two mutants (M09, M16) survived the first run because another layer masked them; dedicated
  tests now kill both (§10).
- **A context with an open connection of its own** can no longer run the standalone transaction on that connection.
  No production code does this; the F02 test was adapted (§9.1).
- **EF behaviour:** after EF rejects a native `BeginTransaction`, it leaves the context's connection open (observed in
  `FailClosedTests`). Such a context can then not join a tenant transaction in that scope (fail closed with a clear
  message). This happens only after a programming error.
- **Pool recovery** after a genuinely failed provider disposal is not claimed (§9.2).
- **Client-side materialization failures** after a statement the server completed successfully (for example a raw
  `INSERT … RETURNING` whose result cannot be mapped) are not database failures. The server transaction is valid and
  committable, and work that swallows such an exception owns that decision. EF's savepoints never covered this case
  either.
- **Parallel database operations** on one tenant transaction are not supported (§16.1, §17.6). What is enforced and what remains a
  programming contract is listed in §16.1.
- **Control-plane mid-stream false commit:** latent, reproduced and characterized (§16.6). The owner accepted the finding
  as a demonstrated latent infrastructure defect (not a production data-loss incident). The correction is the separate
  follow-up **P1-D.1 — Control-plane Verified Commit** (after P1-D merges, before P1-C; §17.5). The risk stays open in
  this PR; the characterization test and its positive control are kept unchanged.
- **Unawaited children (§18):** a transaction that ends with a command or reader of an unawaited child still running keeps
  its connection and its (never committing) server transaction until that command or reader ends. A reader the child
  never disposes holds both until the process ends: neither the request scope, the data source nor garbage collection
  releases it (measured). The owner accepted this as a development-stage limitation (§19). The executor itself waits for
  nothing.
- **Out of scope** (P1 plan): P1-H (shared test infrastructure), P1-C, P1-B, P1-A, P1-F, P1-G and the P2 service-locator
  redesign.

## 16. Owner's targeted architecture and correctness review (reviewed head `d505b18`)

The architecture was accepted in principle. Corrections at `4d950f7`, `6013180`, `65fb549` and `11806c6`. Main is
unchanged (`8d7678a`).

### 16.1 Concurrency and ownership (§2 of the review)

**Confirmed:**
- AsyncLocal flow ownership does not make execution exclusive. Child tasks started inside the owner's work inherit its
  flow, and before this round two such children joined concurrently.
- Enlistment was recorded before adoption completed, so a racing caller could see the context as enlisted.
- A child task started inside a joined operation and outliving it kept the operation's child lease (found by me before
  the second review; also its scenario B).
- The owner could return `Commit` while a child join it did not await was still running. That committed the child's
  first statements: a partial commit (second review, scenario A).

**Correction** (`TenantUnitOfWorkImpl.cs` `JoinAsync`, `Quiesce`, `RejectStaleFlow`; `TenantTransaction.cs`
`JoinedOperation`, `TryRecord`):

| Case | Result |
|---|---|
| A. Two child tasks join the same context | the second is rejected ("never overlap"); the transaction is disqualified, so a swallowed rejection still commits nothing |
| B. Two child tasks join different contexts on one connection | same as A |
| Overlapping children inside a joined operation | rejected by the operation's child lease |
| C. A join while an enlistment is incomplete | rejected by the lease. A reentrant join of the same context from inside its own adoption is rejected by the pending-enlistment state ("still being enlisted") |
| D. A delayed child of an ended transaction | can neither join a later transaction (which is not disqualified) nor start its own (executor or EF-native: the scope interceptor also checks it) |
| E. A swallowed rejection, nested owner attempt or nested call inside a standalone transaction | disqualifies the transaction |
| A child that outlives its joined operation | the finished operation lends no lease; an operation returning while its child still runs disqualifies the transaction |
| Commit while a child operation is still running | `Quiesce` takes the top-level lease before the outcome and holds it through the end. If it is still held, the transaction is disqualified: never a partial commit |
| Sequential joins, and nested joins (a consumer inside `CompleteJob`) | unchanged and tested |

- **Enlistment records** are atomic (a racing second record is refused) and are refused after cleanup took them.
- **Enforced:** everything in the table above.
- **Programming contract (not enforced):**
  - parallel database operations on one tenant transaction are not supported;
  - direct commands of an operation's own work that overlap its child operations are not leased. They fail closed only
    through the provider (Npgsql refuses concurrent use of a connection, and that failed command disqualifies the
    transaction); EF's same-context concurrency detector fires before a command exists.

**Tests** (`TenantTransactionConcurrencyTests`, deterministic task-completion-source gates; `Task.Run` children inherit
the owner's flow):
- legitimate sequential and nested joins;
- cases A and B (theory), including a swallowed rejection;
- nested overlap;
- the outliving child;
- a commit while a child is still running;
- an operation returning with a running child;
- a swallowed nested owner attempt;
- the lease rejection during incomplete enlistment;
- the reentrant pending enlistment;
- delayed children (no active generation, and a later generation).

### 16.2 Test seams removed (§3)

**Removed:** the internal `BeginAsync`/`CommitAsync`/`RollbackAsync`, `EnlistAsync`, `DisposeAsync` and the `FaultPoint`
hook. The executor's only lifecycle is `ExecuteAsync`, plus the extension's standalone path running the same lifecycle.

**Guard:** `The_tenant_executor_has_one_lifecycle_and_no_test_seam` pins its non-private members exactly, accessors
included: `ExecuteAsync`, `ExecuteStandaloneAsync`, `JoinAsync`, `RejectStaleFlow`, `get_Current`, `get_IsActive`,
`get_IsAvailable`. It also bans any `*Fault*` member and any disposal interface.

**The tests now use:**
- `ExecuteAsync` in separate DI scopes;
- a test-side `Request` helper that keeps two concurrent units of work open in the idempotency contract tests;
- real faults (a faulty test context, a failing adoption interceptor, `pg_terminate_backend`, a throwing logger).

The blocking-on-the-unique-key proof now waits on `pg_locks` for a lock wait instead of a fixed delay.

**Retained seam:** none.

**Consequence:** a genuine provider failure inside the transaction, connection or batch disposal is no longer
fault-injected. Those calls use the same protected cleanup as the tested steps.

### 16.3 Change tracker (§4)

**Decision:** cleared after every completed executor transaction: commit, rollback outcome, exception, and refused or
failed commit.

**Why:** tracked state can be stale after immediate SQL (raw UPDATEs, `ExecuteUpdate`/`ExecuteDelete`), triggers or
database-generated values, and after a rollback it describes nothing.

**Caller audit (production):**

| Caller | Finding |
|---|---|
| `TransactionBehavior` | returns the `Result`; the command's DI scope ends with it |
| `StartJob`, `CompleteJob`, `FinalizeDeadJob` | return outcome records. `OutboxPublishJob` loads and saves its message inside `CompleteJob`'s join |
| `Outbox.EnqueueAsync` | returns an id |
| `PostgresIdempotencyStore` | `AsNoTracking` and SQL; returns reservation records |
| `SaveChanges(acceptAllChangesOnSuccess: false)` | none |
| Tenant `ExecuteUpdate`/`ExecuteDelete` | none (RS-13/RS-15 are raw) |

**No approved contract depends on post-transaction tracking.** Returned objects keep their values, detached.

**Test:** `Change_trackers_are_cleared_after_every_completed_transaction_and_returned_objects_are_kept`. It includes a
row changed behind the context, which a later transaction reads from the database, not from the stale tracker.

### 16.4 Verified commit and cleanup (§5)

**Success boundary:** the commit is confirmed the moment the batch returns (`transaction.Committed` is set before
anything else). Disposing the batch is protected cleanup (step `commit batch dispose`), and a logger failure inside
cleanup is swallowed. So no cleanup step, the batch disposal included, can turn a confirmed commit into an error.

| Case | Behaviour |
|---|---|
| Probe failure (25P02) | refusal and rollback |
| Deferred-constraint COMMIT failure | the server ended the transaction (`EndedByServer`); no rollback; the provider error is reported |
| Connection lost during the batch | the provider error is reported; a rollback is attempted (protected); success is never claimed, and neither is a rollback |
| Retries | none |

**Tests:**
- `A_failing_logger_during_cleanup_never_changes_a_confirmed_commit`;
- the P1-E COMMIT-boundary tests (failing, ambiguous, cancelled);
- the cleanup fault tests.

**Not deterministically simulated:** a failure of `NpgsqlBatch.DisposeAsync`, transaction or connection disposal.

### 16.5 Native EF transaction boundaries (§6)

**What stays, for F02 tests only (approved semantics, unchanged):** implicit `SaveChanges` transactions,
`Database.BeginTransaction` and adopted external transactions.

**Production:**
- **No other transaction owner:** `Only_the_transaction_executors_control_transaction_lifecycles` (IL) pins
  `ControlPlaneTransaction`, `TenantScopeInterceptor` (F02 native rollback) and `TenantUnitOfWork`.
- **Reviewed `SaveChanges` callers:** the new `Only_reviewed_production_code_calls_SaveChanges` (IL) pins the reviewed
  callers. Each runs inside an executor: `Outbox`, `OutboxPublishJob` (inside `CompleteJob`'s join), the executor's own
  flush, the `TenantDbContext` overrides, and the control-plane Identity stores inside `IControlPlaneTransaction` work.
  A new caller must be reviewed.
- **Native transactions cannot slip in:**
  - while an executor transaction is active, an EF-native transaction is refused;
  - a stale child flow cannot open one either (§16.1).
- **Pool reuse** of the production path is proven independently by the executor's own tests (a pool of one, after every
  failure kind; the reused provider object; the collected context).
- **Unusable or partially reset contexts** stay fail-closed (fault tests).
- **F02 security assertions** are unchanged, apart from the one adapted held-open-connection test (§9.1).

### 16.6 Control-plane residual risk (§7, read-only)

**Reproduced:** `ControlPlaneMidStreamCharacterizationTests` (trait `KnownRisk-ControlPlaneMidStream`) on real
PostgreSQL with `docrelay_control`:
1. an UPDATE affects 1 row (asserted);
2. a reader then fails mid-stream, and the work swallows that;
3. the work returns `Commit`.

The executor reports success, and the row is unchanged. A positive control without the failing reader commits.

**Cause:** the control plane relies on command-failure tracking and a plain `CommitAsync`. EF interception does not see
mid-stream reader failures.

**Reachability:** **latent**, not currently reachable in production. The only control-plane catch, `IdentityUserStore`'s
unique violation on `SaveChanges`, is a failed command the guard sees, and no control-plane code swallows a query
failure.

**Smallest correction (follow-up proposal, needs separate owner approval):**
- use the same verified commit in `ControlPlaneTransaction`: a pipelined `SELECT 1; COMMIT`, which is one round trip and
  a raw-SQL inventory entry;
- invert the characterization test.

Not implemented here.

### 16.7 Second focused independent review (read-only agent, `d505b18..6013180`)

| Finding | Resolution |
|---|---|
| Major: a finished operation's child lease could still be taken (the review's scenario B) | Already fixed in `65fb549` (finished operations lend no lease; test `A_child_that_outlives_its_joined_operation_cannot_overlap_the_next_one`) |
| Major: a commit while a child join was still running committed part of it (scenario A) | `Quiesce` before the outcome; an operation finishing with a running child disqualifies the transaction. Tests for both |
| Major (same root cause): a late `Record` after cleanup; racing records of one context | Atomic `TryRecord`, refused after `TakeEnlisted` |
| Minor: a swallowed nested call in a standalone transaction committed | Disqualifies the transaction (test) |
| Minor: the control-plane reproduction lacked a positive control | Row count asserted; a positive-control test was added |
| Nit: blocking proved only by timing | `pg_locks` lock-wait condition |
| Nit: the seam guard was narrower than claimed | Exact non-private member allowlist, accessors included |
| Nit: a test name overstated what it proves | Renamed (`…_rejected_by_the_operation_lease`); it asserts the message |
| Nit: dangling §16 references | This section |
| Also found while fixing scenario A | A stale child's `SaveChanges` could open an EF-native transaction after the end. The scope interceptor now rejects it (asserted by the running-child test) |

## 17. Final concurrency boundary review (reviewed head `3cd6423`)

Accepted mechanisms were kept (executor, outcomes, verified commit, no seams, tracker clearing, protected cleanup,
pending/completed enlistments, operation leases, savepoint decision, CQRS `Result` semantics). Each boundary was
reproduced on the reviewed head **before** any change; the corrections are in `43a61d5`. Main is unchanged (`8d7678a`).

### 17.1 Atomic child lease (§2 of the review) — confirmed

**Defect:** `JoinedOperation.TryEnterChild` read `_finished` and then took `_childBusy`; `Finish` wrote `_finished` and
then read `_childBusy`. Interleaving: the child sees "not finished", the parent finishes (sees no child, so the
transaction is **not** disqualified) and releases its own lease, then the child takes the child lease. The late child
then runs inside a transaction whose outcome no longer accounts for it, overlapping whatever comes next.

**Reproduction:** `JoinedOperationLeaseTests.No_interleaving_admits_a_child_that_Finish_did_not_report` races
`TryEnterChild` against `Finish` on two real threads (barrier start) 200,000 times and counts "admitted but not
reported". On `3cd6423`: **521 violations**. After the fix: 0 (and 0 in every later run).

**Correction:** one `int` state (`Idle`, `ChildBusy`, `Finished`, `FinishedWhileBusy`) with compare-exchange
transitions. A child is admitted only from `Idle`; `Finish` moves `Idle → Finished` or `ChildBusy → FinishedWhileBusy`
(reported, which disqualifies the transaction); a finished operation never lends its lease again.

### 17.2 Stale-flow direct EF access (§3) — confirmed

**Defect:** a delayed child of transaction A that used a shared context **directly** (no join) after transaction B of
the same scope enlisted that context sent B's live transaction, so B's live scope marker authorized it. Query,
non-query and `SaveChanges`, sync and async, all executed inside B. Its refused or failed commands would also have
been reported to B (`Current`), disqualifying B for a failure that was not B's.

**Reproduction:** `TenantTransactionConcurrencyTests.A_delayed_child_cannot_use_a_shared_context_directly_inside_a_later_transaction`
(theory: query, non-query, SaveChanges × sync, async). On `3cd6423`: **6/6 executed** (no exception).

**Correction:**
- the command guard requires, for an executor marker, the owner's flow (`RejectStaleFlow` plus `OwnedByCaller`) before
  the provider executes anything;
- `SavingChanges` applies the same check to a context enlisted in the live generation, before EF builds a command;
- failure reports count only for the owner's flow (`OwnedByCaller`), so a refused stale command never disqualifies B.

The test asserts the "has ended" refusal, that B committed its own row, and that nothing of the stale child exists.
Legitimate owner commands, sequential and nested joins and the F02 native-transaction tests are unchanged (full suite).

### 17.3 Outstanding operations at finalization (§4) — confirmed

**Experiment (raw Npgsql 10.0.4, pool of one):** while another task's command was in flight, `RollbackAsync` threw
`NpgsqlOperationInProgressException` at once, `NpgsqlTransaction.DisposeAsync` **blocked for more than 4 s**, and a
connection disposed meanwhile went back to the pool still busy: the next rental failed with "Exception while reading
from stream" and the child's own read was corrupted. With the child idle between commands, the same cleanup was clean.

**Executor reproduction on `3cd6423`** (`TenantTransactionFaultTests`, real runtime role, pool of one):
- `A_command_still_running_when_the_work_returns_…`: the owner returns `Commit` while an unawaited child's
  `INSERT … FROM pg_sleep(2)` is running (confirmed through `pg_stat_activity`). `ExecuteAsync` **blocked for 30 s**
  (the test's bound) in cleanup.
- `A_reader_still_open_when_the_work_returns_…`: the child holds a reader open. Nothing was disqualified; the commit
  batch failed with a raw `NpgsqlOperationInProgressException` (no commit, but not the fail-closed outcome).

No partial commit was observed (Npgsql refuses the commit batch while a command is in flight), but the executor could
hang and could return a busy connection to the pool.

**Correction (no waits for application code).** *Superseded in part by §18: the pool is no longer cleared, the
connection is no longer closed by a detached task after an idle wait, abandoned contexts are decided by any running
work (not only commands), and the outcome no longer claims a rollback that is pending.*
- The generation's `ScopeMarker` admits EF commands only until the outcome is decided and counts them in flight (ended
  by the executed, failed and cancelled hooks, and for readers by `DataReaderDisposing`). The enlistment's scope command
  (`set_config`, which runs outside EF interception) is admitted the same way.
- `Quiesce` closes the admission atomically with reading that count, then takes the top-level lease. A command in
  flight, or an operation still holding a lease, disqualifies the transaction. After that, no command and no nested
  join of the generation can start (refused with the "outcome is being decided" message).
- While a command is in flight, rollback is skipped. At the end, a busy generation is **abandoned safely**: its
  contexts are marked unusable (they are in use on another flow, so they are not reset), the runtime pool is cleared
  (`NpgsqlDataSource.Clear()`: a connection busy now is closed when it is returned, never pooled again), and the
  transaction and connection are disposed on the thread pool once the last command ended and the provider reports idle
  (bounded, 10 s). Closing the physical connection ends the server transaction.
- `ExecuteAsync` returns at once with the aborted outcome.

**After the fix** (both tests, 3 consecutive runs each): the outcome is the aborted `InvalidOperationException`, decided
while the child is still running; the child completes undisturbed; nothing of the owner or the child is committed; the
shared context is unusable; and the next transaction (new scope, pool of one) runs on a **different backend pid** and
commits. `ScopeMarkerAdmissionTests` proves the admission atomicity (200,000 two-thread races: 0 admitted commands
missed by `CloseAdmission`) and the single deferred close.

**Note:** `NpgsqlConnection.ClearPool(connection)` is keyed by connection string and is a no-op for data-source
connections (measured: the next transaction reused the same backend pid). The data source's `Clear()` is used.

### 17.4 Final concurrency and cleanup invariants

1. A transaction commits only if, when its outcome is decided, no joined operation holds a lease, no EF command (or
   enlistment scope command) of the generation is in flight, and nothing reported a failure.
2. Once the outcome is being decided, the generation admits no command and no join; once it ended, its flows can
   neither join nor start a transaction (executor or EF-native) nor run a command.
3. A live generation's marker authorizes only its owner's flow; only the owner's failures disqualify it.
4. A child lease is admitted only while its operation is running; an admitted child is always reported by `Finish`.
5. An enlistment is recorded atomically and never after cleanup took the records (`TryRecord`).
6. The executor never waits for application code and never touches a connection or context another flow is still
   using. *(§18: a busy connection is released by the thread that ends its last command, and pooled again only after
   the provider rolled it back.)*
7. Cleanup never changes a confirmed outcome (§16.4).

**R13 re-assessment:** the earlier claim that a late enlistment record was unreachable did **not** hold. A join admitted
before the outcome can reach `TryRecord` after `TakeEnlisted`. The new test
`A_join_that_records_its_enlistment_after_the_cleanup_is_refused_and_leaves_its_context_untouched` holds such a join
(a test context whose database facade waits on a gate, between admission and record) and asserts the refusal and an
untouched context (savepoints on, no transaction, closed connection). R13 is therefore a real guard with a killing test
(§17.6), not an equivalent mutant.

### 17.5 Control-plane follow-up decision (§5)

The owner accepted `KnownRisk-ControlPlaneMidStream` as a demonstrated latent infrastructure defect, not an established
production data-loss incident. Follow-up: **P1-D.1 — Control-plane Verified Commit**, a separate scoped PR after P1-D
merges and before P1-C. `ControlPlaneTransaction` is unchanged in this PR, the characterization test and its positive
control are kept, and the risk is **not** marked resolved.

### 17.6 Regression and negative controls

Each mutant was applied to the committed tree (`43a61d5`), the solution rebuilt (0 errors, fresh unit and integration
binaries verified by timestamp), then the persistence unit tests (11) and the four executor integration classes (61)
were run; `src` was restored and rebuilt afterwards. Historical mutants (§10) were not repeated.

| Mutant | What it breaks | Result | Killed by |
|---|---|---|---|
| F01 | the pre-fix child lease (separate finished check, then acquisition) | **killed** | `No_interleaving_admits_a_child_that_Finish_did_not_report` |
| F02 | a live marker authorizes any flow (no owner check on commands) | **killed** | stale direct access: query and non-query, sync and async |
| F03 | no owner check on `SaveChanges` of an enlisted context | **killed** | stale direct access: SaveChanges, sync and async |
| F04 | failure reports count for `Current` instead of the owner's flow | **killed** | stale direct access (B wrongly disqualified) |
| F05 | a command in flight at the outcome does not disqualify | **killed** | the command-in-flight and reader-open tests |
| F06 | a busy generation is cleaned up like an idle one | **killed** | command in flight (executor blocked 30 s), reader open |
| F07 | the busy connection may be pooled again | **killed** | both busy tests (same backend pid reused) |
| F08 | the in-flight count is read before the admission closes | **killed** (first attempt did not build: `Monitor` on a `Lock`; rewritten with `Lock.Exit/Enter`) | `No_interleaving_admits_a_command_that_closing_did_not_see` |
| F09 | a reader's end is never counted | **killed** (22 tests) | aborted-transaction, concurrency and fault tests |
| F10 | the admission never closes | **killed** | `ScopeMarkerAdmissionTests` (2) |
| R13 | a late enlistment record is accepted after cleanup | **killed** | `A_join_that_records_its_enlistment_after_the_cleanup_is_refused_and_leaves_its_context_untouched` |

**11 of 11 killed.** R13, which survived the previous run, is no longer claimed equivalent (§17.4).

**Not covered by a deterministic test:** a nested join or enlistment scope command that passes its admission check in
the microseconds between the outcome being decided and the generation ending. Without a seam the executor cannot be
paused there. The admission atomicity is proven at unit level, and such a command is counted as in flight, so it takes
the busy path (§17.3).

**Busy path and the change tracker:** a context abandoned on the busy path is not reset (its change tracker is not
cleared) because another flow is still using it, and EF contexts are not thread-safe. It is unusable for the rest of its
DI scope instead. Every other outcome still clears the tracker (§16.3).

## 18. Final resource lifecycle review (reviewed head `7c58dd7`)

Only the busy-resource lifecycle introduced in §17.3 was in scope; every accepted mechanism is unchanged. Each finding
was measured on `7c58dd7` before any change (temporary experiment classes, not committed, and the new tests run on that
head). Corrections are in `3a4f7f5`. Main is unchanged (`8d7678a`).

### 18.1 Findings

| Review item | Verdict | Evidence on `7c58dd7` |
|---|---|---|
| §2 the fire-and-forget close (`Task.Run(CloseWhenIdleAsync)`) | **Confirmed** | Reader held 12 s past the outcome (pool of one): the server session stayed in a transaction at 0, 4, 8 and 12 s (`active`, then `idle in transaction`) and every other scope's attempt failed with a pool timeout. The 10 s idle wait starts only after the last command ended, so it never bounded the transaction's lifetime. |
| §2 request scope disposed | **Confirmed** (no effect) | After `scope.DisposeAsync()` the session was still `active` in its transaction; it ended only when the child released the reader. |
| §2 data source disposed | **Confirmed** (no effect) | `RuntimeDataSource.DisposeAsync()` left the busy session `idle in transaction`. |
| §2 never released; garbage collection | **Confirmed** | An undisposed rented connection (raw data source, pool of one) was not reclaimed after three full GC cycles: the session stayed, and the next rental timed out. GC never releases a database resource here. |
| §2 cleanup failure and provider busy after the deadline | **Confirmed by inspection** | A failed deferred close was only logged (the connection could stay rented). After the 10 s deadline the old code disposed the connection even if the provider was still busy (concurrent use). |
| §4 A: child suspended between commands, then C: owner reuse | **Confirmed** | The commit was refused, but the contexts were reset and stayed usable. The entity the child tracked after the outcome was **committed by the owner's next transaction in the same scope**, `stale-a=1`. |
| §4 B: child suspended inside SaveChanges, outside the command hooks | **Confirmed** | No command was in flight and no lease was held, so the owner's **commit succeeded** while the child's SaveChanges was still in progress (outcome `null`). |
| §5 pool-wide `NpgsqlDataSource.Clear()` | **Confirmed** | Clearing closes the idle connections of every workspace using the runtime data source; measured by negative control G3 (§18.8). |
| §6 untruthful outcome | **Confirmed** | The outcome said "rolled back, not committed" 131 ms after the decision, while the server transaction stayed open for the next 12 s. |

### 18.2 Provider behaviour (Npgsql 10.0.4, XML documentation and measurements)

- **`NpgsqlCommand.Cancel()`:** documented only as "attempts to cancel … no exception will be thrown in case of
  failure"; thread safety is not documented. It is **not used**, because a cancel request that arrives late can affect a
  later statement on the same backend.
- **`NpgsqlDataSource.Clear()`:** pool-wide by documentation (idle connections closed now, busy ones when returned).
  `NpgsqlConnection.ClearPool(connection)` is keyed by connection string and does nothing for data-source connections
  (§17.3).
- **No public API** retires one rented connection or reclaims a connection that another thread holds.
- **Concurrent use** of a connection is unsupported (rollback throws `NpgsqlOperationInProgressException`, transaction
  disposal blocks; §17.3).
- **Closing a connection** "releases" it to the pool. Measured on the releasing thread inside its EF hook, sequentially:
  - an open reader is closed;
  - the server transaction ends (`xact_start` null, session idle);
  - the physical connection is pooled again and serves the next scope.
- **Npgsql reuses the `NpgsqlTransaction` object** per physical connection, so it must never be disposed after the
  connection was released.
- **A broken connection is discarded on its own:** after `pg_terminate_backend`, the next scope (pool of one) got a new
  backend without any pool clearing.

### 18.3 Selected resource ownership model

No detached task, no hosted service, no background subsystem, no new dependency, no waiting by the executor.

1. **Owner:** the executor owns the connection until the outcome is decided.
2. **Closing:** at that point the command admission closes. Commands and, new here, SaveChanges calls of enlisted
   contexts are counted while in progress (§17.3).
3. **Idle connection:** if no command is in flight, the executor rolls back and disposes the connection itself, as
   before. This also covers a running operation or SaveChanges that is between commands.
4. **Busy connection:** if a command or reader is still in flight, ownership passes to it. The executor does not touch
   the connection. The thread whose admitted command or reader ends last closes the connection inside that EF hook
   (`ReleaseAfterLastCommand`): sequential use, never concurrent. No other command can be admitted any more. Npgsql
   rolls the transaction back before pooling the connection again, or discards a broken one. A failure there is caught
   and logged (event 41002, step and exception type only).
5. **Contexts:** if any work was still running (lease, SaveChanges or command), every enlisted context is marked
   unusable instead of reset (§18.5).
6. **Visibility:** an abandonment is logged as a warning (event 41003, with no SQL, identifier or exception detail).

### 18.4 Cleanup time bounds and their limits

| Phase | Bound |
|---|---|
| The executor's outcome and cleanup | Never waits for application code. An idle connection is rolled back and disposed at once. |
| A command still executing | The release follows the command's end, bounded by its command timeout (Npgsql default 30 s, unchanged). |
| A reader the child holds open | **Unbounded by the executor.** Released when the child disposes it (test: held 1.5 s; the pool of one served nobody until then). |
| A reader or command never released | **Never released:** the connection and the server transaction (which never commits) stay until the process ends. The request scope, the data source and GC do not release it (§18.1). **Owner decision §18.9.** |

### 18.5 Context safety guarantees

- **Abandoned contexts are never reset concurrently and never reused.** When work was still running at the outcome,
  every context enlisted in the transaction is marked unusable without touching it. It then refuses connections,
  transactions, commands and joins, so the owner's next transaction in the same scope is rejected (C), and nothing an
  unawaited child tracked can reach a later transaction (A).
- **A command counter alone is never taken as proof of idleness.** A running joined operation (lease) or a SaveChanges
  in progress also abandons the contexts (A, B).
- **Not detectable:** an unawaited child that uses a context directly (outside a join and outside SaveChanges) and is
  suspended between its own commands. It is indistinguishable from the owner's own sequential work. Its completed
  commands are part of the transaction by definition. After the outcome it can neither run a command, join, nor start a
  transaction (§17.4), so nothing crosses generations through the database.
- **Collateral:** a context abandoned this way is unusable for the rest of its request scope. Other contexts enlisted in
  the same transaction are abandoned too, because the executor cannot know which one the child uses.

### 18.6 Connection-pool impact

- **Pool-wide clearing is removed.** A busy connection is released by its last user and pooled again only after Npgsql
  rolled back its transaction. That connection was never used concurrently, because the executor no longer touches it,
  so no retirement is needed. A connection broken meanwhile is discarded individually.
- **Measured** by `Abandoning_a_busy_transaction_does_not_disturb_other_workspace_scopes_or_their_pooled_connections`
  (pool of three, workspaces A, B and C):
  - while A's abandoned transaction still holds its connection, B and C run concurrently on the same pooled physical
    connections as before (the one A did not take is reused, nothing is closed);
  - every warm session still exists, without a transaction, after A's child released;
  - A commits again afterwards.

  With `Clear()` restored (G3) the test fails.
- **Availability risk that remains:** an abandoned transaction occupies one pool slot for its lifetime (§18.4).

### 18.7 Truthful outcome behaviour

The public API and the exception type (`InvalidOperationException`) are unchanged. Every refusal message keeps
"aborted". Messages contain no SQL, identifiers or exception detail.

| Situation | Reported |
|---|---|
| Commit confirmed | The value is returned (cleanup never changes it; §16.4) |
| Commit refused, rollback confirmed | "…aborted and its commit refused …; it was rolled back, not committed (fail closed)." |
| Commit refused, a command or reader still uses the connection | "…; it was not committed. Its rollback is pending: … the transaction stays open, uncommitted, until that operation's command or reader ends; only then is the connection released for the provider to roll the transaction back (fail closed)." |
| Commit refused, rollback failed (or any state other than confirmed or pending) | "…; it was not committed. Its rollback could not be confirmed; the executor never sends COMMIT for it, so it can never commit (fail closed)." |
| Commit outcome ambiguous (the connection was lost during COMMIT, or COMMIT itself failed) | The provider exception, unchanged (§16.4); never success, never a claimed rollback |
| Work threw | The original exception, unchanged |

There are no retries.

### 18.8 Tests and negative controls

**New and replaced tests** (`TenantTransactionFaultTests`: real PostgreSQL, the real runtime role, a pool of one unless
stated otherwise, every wait bounded):

| Test | Proves |
|---|---|
| `A_command_still_running_refuses_the_commit_and_its_rollback_is_pending_until_the_child_releases_the_connection` | an outstanding command: pending outcome while the server transaction is open; release after the command; nothing commits; owner reuse rejected; pool of one recovers |
| `A_reader_held_open_keeps_the_transaction_until_the_child_disposes_it_then_the_pool_recovers` | a reader held beyond the normal window: the transaction lives as long as the reader; another scope waits; it proceeds on release |
| `A_child_suspended_between_commands_leaves_its_contexts_unusable_and_no_stale_tracking_reaches_a_later_transaction` | §4 A and C: a running operation without a command in flight; confirmed rollback; contexts unusable; the stale entity never commits |
| `A_child_suspended_inside_SaveChanges_outside_the_command_hooks_disqualifies_the_transaction` | §4 B: a SaveChanges in progress, held by a test interceptor before any command, disqualifies the transaction |
| `Abandoning_a_busy_transaction_does_not_disturb_other_workspace_scopes_or_their_pooled_connections` | three workspace scopes on a pool of three: no pool clearing; independent scopes keep their physical connections and commit |
| `A_provider_failure_during_the_deferred_release_discards_only_that_connection` | a cleanup failure: the backend is terminated while the child holds its reader; the broken connection is discarded alone; nothing commits; the pool recovers |
| `ScopeMarkerAdmissionTests.A_SaveChanges_in_progress_is_reported_at_closing_but_does_not_make_the_provider_busy` | SaveChanges admission at unit level |

The fault suite (16 tests) passed three consecutive runs.

**Negative controls.** Each was run on a freshly built binary (the same driver as §17.6), against the persistence unit
tests (12) and the four executor classes (65). Earlier batches were not repeated.

| Mutant | What it breaks | Result | Killed by |
|---|---|---|---|
| G1 | a SaveChanges in progress is not counted | **killed** | §4 B test; the unit test |
| G2 | abandoned contexts are reset (usable) instead of unusable | **killed** | §4 A/C, §4 B, command and reader tests |
| G3 | pool-wide `Clear()` restored | **killed** | the multi-workspace test |
| G4 | a pending rollback is reported as confirmed | **killed** | command, reader, terminated-release and multi-workspace tests |
| G5 | the release after the last command never runs | **killed** | command, reader and multi-workspace tests |
| G6 | the executor closes a busy connection itself (concurrently) | **killed** | command, reader, terminated-release and multi-workspace tests |
| G7 | rollback attempted while a command is in flight | **killed** | the same four tests |
| G8 | a running operation does not abandon the contexts | **killed** | §4 A/C, §4 B, command and reader tests |

**8 of 8 killed.**

### 18.9 Remaining owner decisions

1. **A reader or command an unawaited child never releases** keeps one pooled connection and an uncommitted server
   transaction (with its locks) until the process ends. The provider offers no supported way to reclaim a connection
   another thread holds. Options:
   - **(a)** Accept it as a programming-error leak, made visible by event 41003 (current state).
   - **(b)** Bound it on the server: a transaction-local `idle_in_transaction_session_timeout` (and possibly
     `statement_timeout`) applied with the workspace scope. PostgreSQL then ends such a session. This is a policy for
     every tenant transaction and needs a value chosen by the owner. A reader the server is still sending to is
     `active`, not idle, during that time.
   - **(c)** Terminate it from another connection (`pg_terminate_backend`, allowed for the same role). This needs a
     timer, a free pool slot and a new raw-SQL entry, which comes close to the excluded background mechanism.

   None of the options returns the client-side pool slot before the child disposes its reader or connection: that is
   a provider limitation.
2. **Collateral unusability:** all contexts of an abandoned transaction are unusable for the rest of their scope
   (§18.5). A finer rule would need to know which context the child uses.

## 19. Owner decisions and readiness (reviewed head `ebaeae3`)

### 19.1 Decisions

1. **Option (a) accepted as a development-stage limitation:** an abandoned reader or command may keep its connection
   and an uncommitted server transaction (§18.4).
2. **Production-readiness requirements** (not implemented in P1-D; tracked here and in the backend standard):
   - a server-side transaction timeout policy;
   - abandoned-connection recovery;
   - a pool exhaustion assessment.
3. **Option (c) rejected:** no backend termination, no background cleanup service, no new dependency.
4. **Accepted:** every context enlisted in an abandoned transaction is unusable for the rest of its scope.
5. **Programming contract:** every database operation inside a transaction is awaited (structured). Parallel database
   operations and fire-and-forget database work inside a transaction are prohibited.

### 19.2 Production caller audit (contract 5)

Read-only, over `src/` at `ebaeae3`:
- **Concurrency primitives:** no `Task.Run`, `Task.WhenAll`, `Task.WhenAny`, `Parallel.*`, `ContinueWith`,
  `ThreadPool`, `new Thread`, discarded `_ = …Async(…)` or `async void` anywhere in production code.
- **Executor entry points:** every call to `ITenantUnitOfWork.ExecuteAsync`, `ExecuteInTenantTransactionAsync` and the
  control-plane `ExecuteAsync` is awaited or returned to an awaiting caller:
  - `TransactionBehavior`;
  - `Outbox`;
  - `PostgresIdempotencyStore`;
  - the job commands;
  - `RegisterHandler`, `VerifyEmailHandler` and `VerificationReissue` (`FindAsync` returns its task, expression-bodied).
- **Inside the transactional work:** every database call (EF queries, `ExecuteSql`, `SaveChanges`, and the
  `JobCommands`, `AccountStore` and `IdentityUserStore` helpers) is awaited, or returned from an expression-bodied
  method whose caller awaits it.

**No violation found.** No currently reachable production data-integrity or security defect was found.

### 19.3 Remaining provider limitations (Npgsql 10.0.4)

- There is no supported API to reclaim, cancel safely or retire a single connection that another thread holds. Pool
  clearing is pool-wide, and `NpgsqlCommand.Cancel` has no documented thread-safety guarantee.
- Request-scope disposal, data-source disposal and garbage collection never release a rented connection, nor end its
  server transaction (measured, §18.1).
- Npgsql reuses the `NpgsqlTransaction` object per physical connection, so it is never disposed after the connection
  is released.
- Concurrent use of one connection is unsupported (rollback throws, transaction disposal blocks; §17.3).

### 19.4 Outcome wording corrections

Only misleading wording was changed (no behaviour change):
- **Unconfirmed rollback:** no longer claims that the connection "was disposed". The message is built before disposal,
  and disposal can fail. It now says only what is certain: COMMIT is never sent.
- **Pending rollback:** says the transaction stays open and uncommitted until the operation ends, and only then is
  released. It no longer reads as a promise that this happens.
- **Fallback branch:** every state other than a confirmed rollback (or a pending one) is now reported as unconfirmed.
- **Warning 41003:** reports whether the connection is still in use, instead of "rollback is pending: False".

## Errata (added by P1-D.2, 2026-12-07; the text above is left as written)

- **§4, "A transaction ended behind the executor is refused by Npgsql."** True only for a transaction that was
  ended and not restarted (the provider refuses to build the commit batch). A transaction ended and **begun again**
  behind the executor was committed and reported as success until P1-D.2 added the ownership check
  (`docs/evidence/P1-D.2.md` §11).
- **§16.4 and the commit comments, "a started commit is never abandoned".** It holds for the request token only.
  The commit step is bounded by the data source's commit bound and by the server's transaction limit, and a lost
  transport or an expired bound leaves the outcome unknown (ADR-015 A4.6, commit invariant; P1-D.1 evidence §11
  and §12).
