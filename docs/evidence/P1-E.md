# P1-E — Commit cancellation semantics of tenant transactions

**Status: implementation evidence for a draft PR. Not merged and not a completion record.**
- **Authorization:** P1-E is a separately authorized technical remediation work package (owner instruction, 2026-12-03,
  after PR #23 was merged as `9d1ac7a`). It is not a backlog story: `progress.json` and `amendment_progress.json` are
  unchanged, and `backlog.py next` still selects D01.
- **Plan:** `docs/development/P1_FOUNDATION_REMEDIATION_PLAN.md`, step 1.

## 1. Preflight
- **Main:** `origin/main` = `9d1ac7aea3799b101da59f6c08e113e321319d7d`, the PR #23 merge commit (reviewed head
  `7e8eca6` included).
- **Post-merge main CI:** run 47111061047, push, **success**.
- **Open PRs:** only Dependabot #4; no P1 branch existed. The working tree was clean.
- **Branch:** `task/P1-E-commit-cancellation-semantics` from `9d1ac7a`.
- **Checks:** `backlog.py validate` and `check_dependency_plan.py` are OK.

## 2. Tenant commit-path inventory

| # | Path | Commit site (at `9d1ac7a`) | Used by |
|---|---|---|---|
| 1 | `TransactionBehavior` → `ITenantUnitOfWork.CommitAsync` → `TenantUnitOfWork.CommitAsync` | `TenantUnitOfWorkImpl.cs:88` `transaction.CommitAsync(cancellationToken)` (`NpgsqlTransaction`) | Every workspace-scoped pipeline command, including worker job commands. Each runs in a new DI scope with an authorized `Enter()` and its own unit of work |
| 2 | `ExecuteInTenantTransactionAsync`, **standalone** (no active unit of work) | `TenantTransactionExtensions.cs:39` `transaction.CommitAsync(cancellationToken)` (EF `IDbContextTransaction`) | Code outside the pipeline; no production caller today (tests use it) |
| – | `ExecuteInTenantTransactionAsync`, **joined** | none: joins the unit of work, never commits | Outbox, idempotency store, job commands and module handlers inside path 1 |

- **Rollback paths:** they already ignored the request token.
  - `TransactionBehavior` rolls back with `CancellationToken.None` (`TenantUnitOfWork.cs:87, 97`).
  - The commit failure path does too (`TenantUnitOfWorkImpl.cs:96`), and so does `DisposeAsync` (`:123`).
  - The standalone path rolls back by disposing the EF transaction.

## 3. Verified defect (characterization before the change)
- **Paths affected:** both commit sites passed the **request** token to the commit.
- **What happened:** a cancellation while COMMIT was executing made Npgsql cancel the statement on the server, so a
  commit that had already started was abandoned and rolled back.
- **Before the change, on real PostgreSQL:** both B tests (below) failed with
  `System.OperationCanceledException : Query was cancelled`.
- **Already correct:** the other characterization tests (cancellation before the commit, a failing `SaveChanges`, a
  failing commit, isolation) passed unchanged.

## 4. Change

| File | Lines | Change |
|---|---|---|
| `src/BuildingBlocks/Infrastructure/Persistence/TenantUnitOfWorkImpl.cs` | 83–101 | `cancellationToken.ThrowIfCancellationRequested()` (`:91`) inside the existing try, so it rolls back; then `CommitAsync(CancellationToken.None)` (`:92`) |
| `src/BuildingBlocks/Infrastructure/Persistence/TenantTransactionExtensions.cs` | 38–44 | Pre-commit check (`:42`), then `CommitAsync(CancellationToken.None)` (`:43`); disposal rolls back on cancellation |
| `src/BuildingBlocks/Application/Transactions/TenantUnitOfWork.cs` | 21–26 | Documentation of the `CommitAsync` token contract only |

Before and after, at each commit site:
```csharp
// before
await transaction.CommitAsync(cancellationToken);
// after
cancellationToken.ThrowIfCancellationRequested();          // cancellation applies until the commit starts
await transaction.CommitAsync(CancellationToken.None);     // a started commit is never abandoned
```

- **Not changed:**
  - the `TransactionBehavior` logic, which still passes the request token; it is now honoured only before the commit;
  - Result, idempotency and outbox semantics, connection ownership, scope handling, RLS and guards;
  - schema, migrations, grants, roles, API and packages.
- **No new abstraction.** The tenant executor unification remains P1-D.

## 5. Semantics after the change

| Situation | Behaviour |
|---|---|
| Cancellation during begin, work or `SaveChanges` | The operation throws `OperationCanceledException`; everything rolls back |
| Cancellation after the last write, before the commit | The pre-commit check throws; everything rolls back (unit of work: the existing catch; standalone: disposal) |
| Cancellation while COMMIT executes | The commit is not cancelled. It completes, and the committed result is returned (the pipeline returns its `Result`) |
| Commit fails (for example a deferred constraint) | The exception propagates, the rollback runs, and **no success** is reported |
| Ambiguous commit (the connection is lost after COMMIT was sent) | The exception propagates. It is reported as a failure, **never as success**, and it is **not retried**. The client may retry with the same idempotency key: idempotent commands then replay a committed result. This cannot be produced deterministically in a test (see §7) |

## 6. Tests (real PostgreSQL, real runtime role, per-test isolated database)
- **`TenantCommitCancellationTests` (9).**
  - **How the commit boundary is made deterministic:**
    - a deferred constraint trigger on the probe table runs **inside COMMIT**, installed only in the test's isolated
      database;
    - for `commit-wait*` rows it waits on an advisory lock the test holds;
    - the test polls `pg_stat_activity` and `pg_locks` until that backend is waiting **in `COMMIT`**, cancels the
      request token, gives a cancellation up to 2 s to reach the server, and releases the lock.

    The proof is the final committed state. The 2 s window only gives the old behaviour a chance to show itself (it did,
    immediately).
  - **A, cancellation before the commit:**
    - in the pipeline after all writes: parent, outbox, job and reservation all roll back;
    - standalone before it starts;
    - standalone after `SaveChanges` but before the commit (a `SaveChanges` interceptor hook).
  - **B, cancellation after the commit started:** pipeline (success returned; the parent, outbox and idempotency rows
    are committed) and standalone.
  - **C, a failing `SaveChanges`:** RLS `WITH CHECK` rejects a row of another workspace; nothing survives (no
    reservation, no cross-tenant row).
  - **D, a failing commit:** the deferred trigger raises at COMMIT; the error propagates on both paths; nothing is
    committed.
  - **D, ambiguous outcome:** the backend is terminated while it is executing COMMIT, so the connection is lost after
    COMMIT was sent. Both paths report a failure, never a success, and nothing is retried. Here the server had not
    finished, so nothing is committed. A later command on the same single-connection pool succeeds.
  - **E, isolation (single pooled runtime connection):**
    - a commit cancelled while running completes, so workspace A has a committed row;
    - the raw, reused physical connection then carries no `app.workspace_id`;
    - a unit of work for B sees B's setting and none of A's rows under RLS.
- **Test-only harness hooks in `MessagingHarness.cs`:** `AfterWrites`, `AfterSave`, `ForeignWorkspace`,
  `SwallowDatabaseError`, and a `SaveChanges` interceptor.

## 7. Aborted-transaction review (owner §7)
- **Demonstrated (reproducible, `TenantAbortedTransactionCharacterizationTests`, trait `KnownRisk-P1D`):** the tenant
  unit of work's `CommitAsync`, and the standalone `ExecuteInTenantTransactionAsync`, report success after work caught a
  failed raw statement. PostgreSQL had aborted the transaction, so its COMMIT silently rolled everything back.
- **Initial hypothesis disproved for idempotent commands:** in the pipeline, idempotent commands are protected
  incidentally. The receipt write after the handler fails with 25P02, so the command fails and nothing is reported as
  committed (`Idempotent_commands_are_protected_by_the_receipt_write`).
- **Affected:**
  - non-idempotent workspace-scoped commands (`TransactionBehavior` → `CommitAsync`) whose handler would swallow a
    provider exception;
  - standalone `ExecuteInTenantTransactionAsync` callers.
- **Severity: latent (medium if introduced).** No production code does this today. The only provider catch on a tenant
  path, the idempotency lock timeout, returns a failure result, which rolls back.
- **Smallest safe correction (for P1-D, not implemented):**
  - the tenant command interceptor (`TenantScopeInterceptor`) records failed or cancelled commands of the active
    transaction, and the commit refuses (rollback, exception), as the control plane does since PR #23;
  - this requires a decision about EF's automatic savepoints on tenant `SaveChanges`, which today keep a transaction
    usable after a failed `SaveChanges`.

  That exceeds P1-E, so it is **reported for owner authorization**. These tests must be inverted when it lands.
- **Not resolved by P1-E.**

## 8. Mutation and negative controls
**Method:** bash script; each mutant is applied alone. The build must report `0 Error(s)` and produce a fresh
`DocRelay.BuildingBlocks.Infrastructure.dll` before the result counts. Then restore and do a clean rebuild.

| Mutant | Result |
|---|---|
| P1E-M1: the unit of work commits with the request token (old behaviour) | Detected: `B_pipeline_*` fails |
| P1E-M2: standalone commits with the request token (old behaviour) | Detected: `B_standalone_*` fails |
| P1E-M3: the standalone pre-commit check is removed | **First survived** (the standalone test cancelled before the transaction began). A `SaveChanges`-completed hook test was added; re-run: detected (`A_standalone_cancellation_after_save_changes_*`) |
| P1E-M4: the unit-of-work pre-commit check is removed | Detected: `A_pipeline_*` and `E_*` fail |

- **Re-run after the review changes:** P1E-M1 is detected by `B_pipeline_*` and the new `E_*`; P1E-M2 by
  `B_standalone_*`.
- **Disclosed:** the first re-run script had a syntax error after its last mutant, so its final clean rebuild did not
  run. The sources had been restored per mutant. The binaries were rebuilt manually (`0 Error(s)`) before any further
  test run.

## 9. Security regression assessment
- **Tenant scope:** the `app.workspace_id` setting stays transaction-local and is set only by the interceptor
  (unchanged); test E shows nothing leaks across pooled reuse.
- **RLS:** `WITH CHECK` still rejects another workspace's row (test C).
- **Cancellation:** it can no longer turn a started commit into a rollback. It can still prevent a commit before it
  starts.
- **Unchanged:** grants, roles, guards and the fail-closed paths.
- **Ambiguous commits:** reported as failures, never retried.
- **A COMMIT blocked on the server** (for example a lock wait in a deferred trigger, or a synchronous-replication wait) is
  no longer bounded by the request. It is bounded by the database and provider limits, as in the control-plane executor.
  This is deliberate: abandoning it was the defect.

## 10. Remaining P1-D findings
1. Tenant commits after an aborted transaction (§7).
2. The tenant `EndAsync`/`RollbackAsync` cleanup is not exception-safe. Only two exception types are caught, and an
   `EndAsync` failure skips the transaction and connection disposal. A cleanup failure after a successful commit would be
   reported as a failure, which the control-plane executor already prevents. Separately, a failed enlistment (for
   example in the scope interceptor) leaves the context on the shared connection without it being reset.
3. There are two tenant transaction mechanisms with duplicated commit logic (unification).
4. The commit rule (`Result.IsSuccess`) differs from the control plane's explicit outcome.

## 11. Independent review (read-only agent, diff `9d1ac7a..3e7de42`)
- **Verdict:** **no merge-blocking finding.** The production change is correct for every tenant commit path, and no
  path reports a commit wrongly.

| Finding | Resolution |
|---|---|
| The standards doc still listed the tenant request-token commit as P1-E debt | **fixed** (§10 now covers both planes) |
| No test of an ambiguous commit | **fixed**: `D_a_connection_lost_during_commit_*` |
| Test E proved little (it cancelled before the commit; trivial assertions) | **fixed**: cancellation during commit, a committed row of A, the raw reused-connection setting, RLS visibility |
| Lock polls were cluster-wide | **fixed**: scoped to the test database |
| Doc comment misplaced in the harness; needless async helper | **fixed** |
| The 2 s grace window for the old behaviour | documented (§6); the proof is the final state |
| `KnownRisk-P1D` tests run green while asserting risky behaviour | stated in the class documentation, here and in the PR |
| A blocked COMMIT is now bounded by database and provider limits, not by the request | documented (§9) |
| P1-D: tenant cleanup is not exception-safe; a failed enlistment leaves a context on the shared connection | recorded in §10 and in the P1 plan (P1-D) |

## 12. Verification (final tree)

| Check | Result |
|---|---|
| `dotnet restore --locked-mode` | OK, no lockfile or package change |
| `dotnet build -c Release --no-incremental` | 0 warnings, 0 errors |
| Full backend, CI filter (`dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait Category=RemoteAws`) | **1587/1587 passed**, 0 failed, 0 skipped (main `9d1ac7a`: 1575; +12 P1-E tests). This includes the F02 tenant isolation, RLS, fail-closed and pool-reuse suites; the F03/F04 unit-of-work, idempotency, outbox, dispatch-queue and job suites; and the I01-T01 suites |
| P1-E classes | `TenantCommitCancellationTests` 9/9; `TenantAbortedTransactionCharacterizationTests` 3/3 |
| Python script tests; `backlog.py validate`; `check_dependency_plan.py`; hygiene; `git diff --check` | 90 OK; OK; OK; OK; OK |
| `check_openapi_breaking.sh origin/main`; exception controls | no ERR changes (no contract change); C1–C7 pass |
| **Not changed** | schema, migrations, RLS, grants, roles, API, packages |

**Full-tier CI on the final commit:** recorded in the PR description.

## Errata (added by P1-D.2, 2026-12-07; the text above is left as written)

- **§1, the code note "a started commit is never abandoned".** It holds for the request token only: the request's
  cancellation never cancels a started commit. The commit step is bounded by the data source's commit bound and by
  the server's transaction limit, and a lost transport or an expired bound leaves the outcome unknown (ADR-015
  A4.6, commit invariant; P1-D.1 evidence §11 and §12).
