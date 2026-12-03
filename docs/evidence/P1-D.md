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
- **Internal steps:** `BeginAsync`, `CommitAsync` and `RollbackAsync` remain internal for test choreography (two
  concurrent units of work in the idempotency contract tests). They use the same lifecycle and carry no flow owner. An
  architecture test proves that no production code calls them, or the fault hook.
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
   - A failed scope application on an executor transaction marks it failed instead of rolling it back.
   - Any enlistment failure marks it failed.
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
1. The context is recorded together with its savepoint setting, so a partially enlisted context is always reset.
2. Its connection is switched (`contextOwnsConnection: false`).
3. Savepoints are turned off.
4. `UseTransactionAsync`: the interceptor applies `app.workspace_id` transaction-locally, and binds the scope marker to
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
1. The generation ends, so its markers and failure reports go stale.
2. Each context is reset:
   - the change tracker is cleared after a rollback; a committed tracker is kept (existing semantics);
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
| Executor-owned | the generation object | valid only while the generation is live and owns the transaction object, so a stale marker on an object Npgsql reused never authorizes a command |
| EF-native (F02) | a native marker | removed by EF's commit, rollback and failure events (unchanged) |

- `app.workspace_id` stays transaction-local (`set_config(…, true)`), with a bind parameter. RS-07/08 are unchanged.
- The reuse is demonstrated by `A_reused_provider_transaction_object_never_carries_scope_or_failure_into_the_next_transaction`:
  `Assert.Same` on the provider object across two generations.

## 9. Tests

### 9.1 Changed tests

- `TenantAbortedTransactionCharacterizationTests` (trait `KnownRisk-P1D`) is **inverted** and renamed
  `TenantAbortedTransactionTests`, without the trait.
- The tests that drive the manual steps use the concrete executor (`UnitOfWorkAndIdempotencyTests`,
  `PostgresIdempotencyStoreContractTests`, `ReviewRegressionTests`, `TenantCommitCancellationTests`). Their assertions
  are unchanged, including the deterministic COMMIT-boundary tests.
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

**`TenantAbortedTransactionTests` (11):**
- the unit of work refuses after a swallowed failed statement;
- a non-idempotent pipeline command (`TransactionBehavior`) whose handler swallows a failure;
- the standalone path refuses;
- a swallowed `SaveChanges` failure never commits the earlier flush;
- a swallowed cancelled command;
- a command cancelled before reaching the server (a healthy server transaction: layer 1 alone refuses);
- a failure in one context with another context enlisted;
- a reader failing mid-stream (interception never saw it: layer 2 refuses);
- a transaction ended behind the executor (raw `ROLLBACK`);
- no failure leaks into the next transaction in the same scope;
- the idempotent-command protection is kept.

**`TenantTransactionExecutorTests` (16):**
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
- a reused provider transaction object carries neither scope nor failure into the next transaction.

**`TenantTransactionFaultTests` (11):**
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
- **Logs:** event 41002 records only the step and exception type, with no detail and no exception object.

**Architecture (`BackendStandardsTests`, 3 new):**
- `Only_the_transaction_executors_control_transaction_lifecycles` (IL): begin, adopt, commit and rollback calls in
  production code are owned only by `ControlPlaneTransaction`, `TenantScopeInterceptor` (F02 native rollback) and
  `TenantUnitOfWork`. **Baseline shrank:** `TenantTransactionExtensions` is no longer an owner.
- `The_tenant_executor_port_exposes_explicit_outcomes_only`.
- `The_tenant_executor_manual_steps_and_fault_hook_have_no_production_callers`.

**Raw-SQL inventory:**
- RS-21/RS-22 added (the verified commit);
- `Runtime_raw_sql_matches_the_reviewed_inventory_exactly` passes.

**Fault injection, how it works:** the internal hook `TenantUnitOfWork.FaultPoint` (test-only, null in production) is
invoked before each protected step and during enlistment. Rollback and connection loss are also tested with real
faults (`pg_terminate_backend`).

**Not implementable reliably:**
- a genuine provider failure inside `NpgsqlTransaction.DisposeAsync` or `NpgsqlConnection.DisposeAsync`;
- pool behaviour after a disposal that genuinely failed.

Both disposal steps are covered by the hook; pool recovery after a real disposal failure is not claimed.

## 10. Mutation and negative controls

Recorded in §13 with the actual run results.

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
| `src/BuildingBlocks/Infrastructure/Persistence/TenantTransaction.cs` | new: the generation object and `Enlistment` |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantScopeInterceptor.cs` | failure reporting; generation-bound markers; no rollback of executor transactions; unusable contexts rejected (connection, transaction, command) |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantTransactionExtensions.cs` | delegates to the executor (join or exclusive standalone) |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantDbContext.cs` | the internal unusable flag |
| `src/BuildingBlocks/Infrastructure/Persistence/PersistenceServiceCollectionExtensions.cs` | the interceptor receives the executor accessor |
| `tests/…` | §9 |
| `docs/development/RAW_SQL_INVENTORY.md` | RS-21/RS-22, and the "New (P1-D)" status |
| `docs/development/BACKEND_ENGINEERING_STANDARDS.md` | §10 commit rules, the verified commit, the lifecycle bullets, and the debt list |
| `docs/development/P1_FOUNDATION_REMEDIATION_PLAN.md` | the sequencing decision, and P1-D status |
| `docs/evidence/CI-OPT-01.md` §14 | the backend-only automatic CI observation (after the PR run) |

## 13. Verification and mutation results

Filled in after the final runs (below).

## 14. Remaining limitations and owner decisions

- **"Success but roll back"** is still not expressible through `TransactionBehavior`: the pipeline maps
  `Result.IsSuccess`. A handler-level outcome would change the CQRS contract and needs an owner decision. Not required
  today.
- **Defence in depth** (honest mutation results, §13): some layers are proven only together.
- **The manual executor steps and the fault hook** remain internal, for tests. Production cannot call them (architecture
  test).
- **A context with an open connection of its own** can no longer run the standalone transaction on that connection.
  No production code does this; the F02 test was adapted (§9.1).
- **EF behaviour:** after EF rejects a native `BeginTransaction`, it leaves the context's connection open (observed in
  `FailClosedTests`). Such a context can then not join a tenant transaction in that scope (fail closed with a clear
  message). This happens only after a programming error.
- **Pool recovery** after a genuinely failed provider disposal is not claimed (§9.2).
- **Out of scope** (P1 plan): P1-H (shared test infrastructure), P1-C, P1-B, P1-A, P1-F, P1-G and the P2 service-locator
  redesign.
