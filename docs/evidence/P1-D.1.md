# P1-D.1 — Control-plane verified commit

- **Type:** owner-authorized work package (not a backlog story; no `progress.json` entry).
- **Authorization:** the owner authorized the **design phase only** (2026-12-04, received about 11:03 UTC). Implementation
  waits for the owner's design approval (`docs/development/DEVELOPMENT_WORKFLOW.md` §3).
- **Risk level: HIGH.** It changes a transaction executor's commit mechanism (workflow §2).
- **Branch:** `task/P1-D.1-control-plane-verified-commit`, created from main `bdd83a8ea9ddb8b8697ed8a313c7340edb7a9d4c`
  (DEV-OPT-01 merged) before any file was written. Clean tree; no open PR covers P1-D.1.
- **Pilot:** the first HIGH-risk pilot of DEV-OPT-01 (`docs/evidence/DEV-OPT-01.md` §9). Metrics are in §6.

## 1. Ready check

**Objective:** resolve `KnownRisk-ControlPlaneMidStream` (P1-D evidence §16.6, §17.5). Today a control-plane
transaction can report success after PostgreSQL aborted it, when the work swallows a failure that EF command
interception never saw (a reader failing while its rows are consumed). The COMMIT then silently rolls back.

**Acceptance criteria (the owner's brief):**
1. An aborted transaction never reports success.
2. The existing characterization test becomes a regression test that proves the corrected behaviour.
3. The positive commit control stays valid.
4. Cancellation, atomicity, least privilege and the confirmed/ambiguous outcome semantics are preserved.
5. Cleanup never replaces the original failure or changes a confirmed commit outcome.

**Scope:** `ControlPlaneTransaction` and its relevant guards; a verified commit after mid-stream PostgreSQL failures;
the related outcome and cleanup guarantees; regression tests with the real `docrelay_control` role.

**Non-goals:**
- no change to the tenant executor, and no shared executor;
- no API, schema, grant, RLS or dependency change;
- no change to the guard's command scoping;
- no new behaviour for unawaited or parallel work (structured awaiting stays a programming contract, P1-D §19);
- the P1-D production-readiness requirements stay open.

**Prerequisites:** P1-D merged (`d49521a`); DEV-OPT-01 merged (`bdd83a8`).

## 2. Design

### 2.1 Current mechanism (main `bdd83a8`, `src/BuildingBlocks/Infrastructure/ControlPlane/`)

- `ControlPlaneTransaction.RunAsync`. For a commit outcome:
  1. it flushes the staged EF changes;
  2. it refuses the commit if `_commandFailed` is set;
  3. it checks cancellation;
  4. it calls `_transaction.CommitAsync(CancellationToken.None)`.

  Any exception leads to `RollbackAsync` (protected), then a rethrow. `EndAsync` resets the contexts and disposes the
  transaction and connection, every step protected; failures are logged as event 41001 with the step and exception
  type only.
- `ControlPlaneCommandGuard` sets `_commandFailed` from EF's `CommandFailed` and `CommandCanceled` hooks for commands of
  the active transaction.
- **The gap:** a reader that fails while its rows are consumed raises no `CommandFailed` (measured in P1-D, §2.5).
  Raw ADO commands on the shared connection are not intercepted either. PostgreSQL has aborted the transaction (no
  savepoints), Npgsql's `CommitAsync` on an aborted transaction returns normally (measured in P1-D), and the caller is
  told it committed. This is reproduced by `ControlPlaneMidStreamCharacterizationTests`.

### 2.2 Invariants

- **I1:** a commit outcome is reported only after PostgreSQL confirmed the COMMIT of a transaction that was not
  aborted.
- **I2:** under the structured-awaiting contract (P1-D §19), a transaction aborted for any reason (seen by the guard or
  not) never reports success. The caller gets an exception, and nothing of the transaction is committed.
- **I3:** P1-E holds. Cancellation applies until the commit starts. The commit step (probe plus COMMIT, one call) is
  never cancelled or abandoned once started.
- **I4:** a confirmed commit stays a success whatever cleanup does; a failure stays the original exception whatever
  cleanup does.
- **I5:** a COMMIT that fails at the server, or whose outcome is unknown (the connection was lost during it), is
  reported as a provider failure. It is never reported as success, never as the aborted-transaction refusal, and never
  as a confirmed rollback.
- **I6:** least privilege is unchanged. The probe and the COMMIT need no privilege and run as `docrelay_control` in the
  same transaction.
- **I7:** the first protection, refusing after a failed or cancelled command the guard saw, still works on its own,
  before any round trip.

### 2.3 Design (revised after the architect review, §3): a minimal pipelined verified commit (B′)

In the commit branch of `RunAsync`, after the existing `_commandFailed` refusal and the final cancellation check, the
call `_transaction.CommitAsync(CancellationToken.None)` is replaced by `VerifiedCommitAsync()`:

```
cancellationToken.ThrowIfCancellationRequested();   // unchanged: last cancellation point (P1-E)
await VerifiedCommitAsync();                         // new: one NpgsqlBatch { "SELECT 1", "COMMIT" }, CancellationToken.None
```

**`VerifiedCommitAsync`:**
1. It creates `new NpgsqlBatch(_connection, _transaction) { "SELECT 1", "COMMIT" }` and executes it with
   `CancellationToken.None`.
2. **PostgreSQL 25P02** (`in_failed_sql_transaction`) means the probe found the transaction aborted. PostgreSQL then
   skips the rest of the pipeline, so the COMMIT is never executed. The method throws
   `InvalidOperationException(<the existing refusal message>, inner: the 25P02)`.
3. **Only the probe can raise 25P02 here:** a COMMIT on an aborted transaction never raises it, and silently rolls back
   instead. That silent rollback is the defect itself (P1-D §2.5).
4. **Any other exception propagates unchanged:** a COMMIT failure at the server (I5), or a connection loss (I5,
   ambiguous). The existing catch then runs the protected rollback and rethrows.
5. **The batch is disposed in a protected step** (logged as event 41001, step "commit batch dispose"). A disposal
   failure can neither replace the original exception nor turn a confirmed commit into an error (I4).

**What does not change:** there is no new state. Committed and ended-by-server tracking is not needed: after a
confirmed commit nothing but protected cleanup runs, and `RollbackAsync` is already protected. The flush, the guard
and its refusal, the cancellation check, rollback, cleanup and logging all stay as they are.

**Why it holds:**
- **One round trip, as today.** ADR-015 A4.6 states "There is no extra round trip", so no ADR amendment is needed.
- **No timing change on the authentication paths.** The issuing paths keep one round trip at commit, so the accepted
  timing gap (ADR-015 A3.4, A4.5, A4.13) does not widen by design. R2 (§3) confirms this by measurement during
  implementation.
- **No window between the probe and the COMMIT.** Within one pipelined batch, under structured awaiting, nothing
  can run in between.

**Raw SQL:** RS-23 is the `NpgsqlBatch` (1 site) and RS-24 the two `NpgsqlBatchCommand` statements (2 sites) in
`ControlPlaneTransaction.VerifiedCommitAsync`, in the RS-21/RS-22 format (IL-checked).

### 2.4 Options considered (B row corrected after review)

| Option | Effect | Verdict |
|---|---|---|
| A. A separate `SELECT 1` probe, then `CommitAsync` | Closes I2; about 15 lines. But it adds **one round trip per control-plane commit**, which contradicts ADR-015 A4.6 ("no extra round trip"). It widens the owner-accepted registration timing gap on the issuing paths by about one round trip (Major-2), and leaves a probe-to-COMMIT window for contract violations (Minor-5) | Alternative only, if the owner prefers it: needs an ADR-015 A4.6 amendment and a timing re-measurement (R2) for owner acceptance |
| **B′. A minimal pipelined batch** (`SELECT 1; COMMIT`) | Same guarantee in one round trip. It adds only a 25P02 catch (unambiguous: only the probe raises it) and a protected batch disposal. No new state, and none of the tenant executor's lease, quiesce or rollback-state machinery | **Recommended** |
| C. Detect mid-stream failures (reader hooks or wrappers) | Must catch every reader path, including raw ADO; fragile | Rejected |
| D. Share the tenant executor | Combines the executors | Excluded by the brief |

### 2.5 Failure-mode table

"Test" refers to the matrix in §3.2.

| # | Situation | Today | After (B′) | Test |
|---|---|---|---|---|
| F1 | A reader fails mid-stream, the work swallows it and returns Commit | **Reports success**, nothing committed | Probe 25P02: the refusal, with 25P02 inner; nothing committed | T1, T1s |
| F1b | Staged EF changes plus a swallowed mid-stream failure | The flush fails (25P02 inside `DbUpdateException`) | Unchanged: the flush fails before the batch; never success | T6 |
| F2 | A failed command the guard saw, swallowed | Refused by `_commandFailed` | Unchanged; refused **before** the batch (no inner exception) | T4 |
| F3 | A cancelled command, swallowed | Refused (`CommandCanceled`) | Unchanged; refused before the batch | T5 |
| F4 | A raw ADO command on the shared connection fails, swallowed (bypasses the guard) | Reports success | Probe 25P02: the refusal | T3 |
| F5 | The flush at commit fails | Rollback, original exception | Unchanged | Existing `A_failing_flush_at_commit_…` |
| F6 | Cancellation before the commit starts | OperationCanceledException, rollback | Unchanged | T7 |
| F7 | Cancellation requested while the COMMIT runs | The commit completes | Unchanged: the batch uses `CancellationToken.None` | T8 (R1 confirmed it is testable) |
| F8 | The connection is lost before the commit step | The failure is reported | The failure is reported (a provider exception, not the refusal); COMMIT never sent | T11 (existing test, strengthened) |
| F9 | The connection is lost during the COMMIT (ambiguous) | A provider exception, never success | Unchanged | T10 (R1 confirmed) |
| F10 | The COMMIT itself fails at the server | A provider exception; not committed | Unchanged | T9 (R1 confirmed) |
| F11 | Cleanup fails after a confirmed commit | Success stands | Unchanged; the batch disposal is protected | T12 |
| F12 | Cleanup fails after a failure, including the refusal | The original exception stands | Unchanged | T13 |
| F13 | The work left a reader open and returns Commit | The COMMIT fails (operation in progress) | The batch fails the same way; never success | Programming error (no test) |
| F14 | Rollback outcome after a swallowed failure | The value is returned, no COMMIT | Unchanged (no batch) | T15 |
| F15 | Unawaited or parallel work inside the transaction | Prohibited by contract (P1-D §19); the claim prevents concurrent executor use | Not addressed (non-goal) | None |
| F16 | The transaction ended behind the executor (work sent a raw COMMIT or ROLLBACK, or EF ended it) | The commit fails (Npgsql: transaction completed) | The batch fails the same way, not the refusal. Production use is pinned by the IL lifecycle test and the raw-SQL inventory | T18 |
| F17 | A stalled server during the commit step | Bounded by the command timeout | Unchanged; a provider exception, the COMMIT state unknown (I5) | Review |
| F18 | A user-scoped (`ForUser`) transaction | — | As F1 | T1s |
| F19 | The next transaction after a refusal, same scope | — | Commits normally (`_commandFailed` reset; no state kept) | T16 |
| F20 | The issuing authentication paths' timing | One round trip at commit | One round trip at commit (the batch) | R2 (implementation) |

### 2.6 Programming contract

| Item | Enforced by | Kind |
|---|---|---|
| I1, I2: verified commit | T1, T1s, T3 | Test |
| I3: cancellation until the commit starts | T7 | Test |
| I3: the commit step is never cancelled | T8 (killed by "batch with the request token") | Test |
| I4: cleanup never changes the outcome | T12, T13 | Test |
| I5: server failure and ambiguous outcome | T9, T10, T11 | Test |
| I6: least privilege, raw SQL inventoried | T14 | Test |
| I7: the first protection on its own | T4, T5 | Test |
| No nesting or concurrent use | `Transactions_do_not_nest`, `Concurrent_use_of_one_executor_is_refused` | Test |
| Work awaits every database operation (P1-D §19) | — | Convention |
| Work that catches a database exception returns a rollback outcome. A violation fails closed (the refusal), but the caller sees an exception instead of the value it may expect | — | Convention |

### 2.7 Planned changes (after approval only)

- **`ControlPlaneTransaction.cs`:** `VerifiedCommitAsync` (batch, 25P02 catch, protected disposal) replaces the
  `CommitAsync` call. Its XML documentation describes the verified commit.
- **`IControlPlaneTransaction.cs`:** XML documentation mentions the verified commit.
- **Tests:**
  - `ControlPlaneMidStreamCharacterizationTests` becomes a regression test: renamed, the `KnownRisk` trait removed,
    assertions per T1;
  - the positive control is kept (T2);
  - new tests T1s, T3, T5, T6, T8–T10, T13, T15, T16 and T18, using a test-only deferred trigger in the isolated
    database for T8–T10, as in P1-E and R1;
  - strengthened assertions in T4 and T11.
- **Docs:**
  - `RAW_SQL_INVENTORY.md`: RS-23 and RS-24;
  - `BACKEND_ENGINEERING_STANDARDS.md`: both executors verify the commit, under structured awaiting;
  - ADR-015 A4.6: none needed under B′ (the "no extra round trip" statement stays true);
  - the P1 plan: row 2b status;
  - this file.

  Historical P1-D evidence stays unchanged.
- **Negative controls,** each on a fresh build:
  - a COMMIT-only batch (no probe) must fail T1;
  - swallowing the 25P02 must fail T1;
  - wrapping without the inner exception must fail T1;
  - passing the request token to the batch must fail T8;
  - removing the `_commandFailed` refusal must fail T4;
  - removing the `CommandCanceled` hook must fail T5;
  - mapping every batch exception to the refusal must fail T9, T10 and T11;
  - an unprotected batch disposal is reviewed by code (no deterministic fault point without a seam).
- **Implementation-phase reproduction requests** (they will be vetted before running): R2 (timing, before and after)
  and R3 (`_commandFailed` mutant against T4).

## 3. Independent design review (`architect-reviewer`)

### 3.1 Review of `e8e33cf` (Opus, separate read-only context)

**Verdict: Revise** (not redesign). There were 4 Majors, 3 Minors and 1 Nit, all found before implementation. Each was
checked against the sources.

| Finding | Severity | Resolution in this revision |
|---|---|---|
| Option A contradicts ADR-015 A4.6 ("no extra round trip"); option B's cost was overstated | Major-1 | **Confirmed** (ADR-015 line 1135). The B row is corrected; B′ is recommended. A remains as an alternative only with an ADR amendment |
| A widens the accepted registration timing gap on the issuing paths, undisclosed | Major-2 | **Confirmed** by analysis. B′ keeps one round trip; F20 and R2 added |
| I3 and I5 untested; F7, F9 and F10 wrongly called untestable; "probe with request token" not killable; F8 assertion too weak | Major-3 | **Confirmed by R1** (below). T8–T11 added; under B′ the request-token mutant becomes killable by T8 |
| The `_commandFailed` refusal loses its only killing test; F3 untested | Major-4 | Accepted: T4 asserts no inner exception, T5 added, negative controls added. R3 will confirm the survival on the current test during implementation |
| I2 overstated (probe-to-COMMIT window) | Minor-5 | I2 reworded (structured awaiting). B′ has no window |
| Missing failure modes (F1b, F16–F19) | Minor-6 | Rows added, each with a test or "review" |
| Probe command disposal could replace the original failure | Minor-7 | The batch disposal is protected (event 41001) |
| Interface XML; named tests for the claim | Nit-8 | Added to §2.6 and §2.7 |

### 3.2 Test matrix (from the review, adapted to B′)

Real PostgreSQL, the `docrelay_control` role, an isolated database per class, synthetic data, bounded waits.

| # | Invariant | Setup | Expected | Negative control |
|---|---|---|---|---|
| T1 | I1, I2 (inverted characterization test) | Unscoped; an UPDATE of 1 row (asserted); a reader failing at row 1500 of 3000, swallowed; Commit | `InvalidOperationException` with the refusal message, inner `PostgresException` 25P02; row unchanged; the next transaction in the scope succeeds | COMMIT-only batch; swallow 25P02; no inner exception |
| T1s | I2, scoped | As T1, with `ForUser(account)` | As T1 | Verify only unscoped transactions |
| T2 | AC3 positive control | As T1, but the reader does not fail | Value returned, row committed, 3000 rows read | A probe that always fails |
| T3 | I2, F4 | A raw `SELECT 1/0` on the shared connection and transaction, swallowed; Commit | The refusal with 25P02 inner; nothing committed | COMMIT-only batch |
| T4 | I7, F2 | The existing CHECK-violation test | The refusal with **no inner exception**; nothing committed | Remove the `_commandFailed` refusal |
| T5 | I7, F3 | A `pg_sleep(30)` query with a local token, cancelled once active, swallowed; Commit | The refusal with no inner exception; nothing committed | Remove the `CommandCanceled` hook |
| T6 | F1b | As T1, plus a staged entity | An exception rooted in 25P02; nothing committed; the tracker is cleared | Swallow flush exceptions |
| T7 | I3 | Existing `Cancellation_after_immediate_writes_only_rolls_back_before_the_commit` | `OperationCanceledException`; nothing committed | Remove the pre-commit check |
| T8 | I3, F7 | Test-only deferred trigger on `identity.users` waits on an advisory lock while COMMIT runs; cancel the request token; release | Value returned; row committed | Batch with the request token |
| T9 | I5, F10 | The same trigger raises inside COMMIT | A provider exception, not the refusal; not committed; the executor is reusable | Map batch exceptions to the refusal; swallow COMMIT exceptions |
| T10 | I5, F9 | The trigger waits; admin terminates the backend while it is in COMMIT | An exception, never the value, not the refusal; not committed; the executor is reusable | Treat the connection loss as success |
| T11 | F8 (existing test, strengthened) | The backend is terminated during the work | An exception that is not the refusal; nothing committed; reusable | Map every exception to the refusal |
| T12 | I4 | Existing `A_cleanup_failure_after_a_commit_never_reports_the_commit_as_failed` | Value; committed; exactly one 41001 ("context reset") | Rethrow the cleanup failure |
| T13 | I4 | T1 with the faulty context armed | The refusal stands; 41001 logged; nothing committed | Let the cleanup exception propagate |
| T14 | I6 | Architecture suite | The inventory matches RS-23 and RS-24 exactly; catalog tests unchanged | Omit an inventory row |
| T15 | F14 | As T1, but returns `Rollback(5)` | Returns 5; nothing committed | Run the batch for every outcome |
| T16 | F19 | T1, then a committing transaction in the same scope | The second commit succeeds and is visible | Keep the refusal state |
| T18 | F16 | The work sends a raw `ROLLBACK` on the shared connection, then Commit | An exception that is not the refusal; nothing committed | — (production pinned by the IL lifecycle test) |
| T17 | Claim | Existing nesting and concurrency tests | Unchanged | Remove the atomic claim |

### 3.3 Reproduction request R1 (design phase), vetted and run

- **Vetting:**
  - a temporary experiment test, not committed and deleted afterwards;
  - synthetic data;
  - a trigger created only in the test's isolated database, by the admin test role;
  - no product schema or grant change, no production system, no credentials.
- **Result** (current main code, `docrelay_control` observed in `pg_stat_activity`):
  - **(a)** COMMIT fails in the trigger: `PostgresException` P0001 reported, stamp unchanged.
  - **(b)** The backend reached the COMMIT lock wait; the request token was cancelled, then the lock released: the
    value was returned and the stamp committed. The started COMMIT was not abandoned.
  - **(c)** The backend reached the COMMIT lock wait and was terminated: `PostgresException` 57P01 reported, stamp not
    committed.
- **Conclusion:** F7, F9 and F10 are deterministically testable as `docrelay_control` without any product change.
  Major-3 is confirmed.

## 4. Owner design approval

**Decision requested:**
- **(1) Recommended: B′,** the minimal pipelined batch. No ADR change, no timing change by design (confirmed by R2
  during implementation).
- **(2) Alternatively A,** the separate probe. It needs an ADR-015 A4.6 amendment and owner acceptance of the
  re-measured timing gap.

**Pending.** Implementation does not start before the approval. To be recorded here: the approval date, the approved
design commit SHA and the reviewed main baseline (`bdd83a8`).

## 5. Implementation evidence

Not started.

## 6. Pilot metrics (DEV-OPT-01 §9)

| Metric | Value so far |
|---|---|
| Owner interactions | 1 (design-phase authorization) |
| Owner rounds with a Blocker or Major | 0 |
| Blockers and Majors found before implementation (architect review) | 0 Blockers, 4 Majors (3 confirmed by verification, 1 accepted; 1 also confirmed by reproduction R1); 3 Minors, 1 Nit |
| Blockers and Majors found after implementation | n/a (not implemented) |
| Authorization → design ready for approval | about 11:03 → 11:35 UTC on 2026-12-04 (wall clock; one architect review round, about 14 min of it, plus R1) |
| Commits after the first "complete" claim | n/a |
| Design review rounds before owner approval | 1 (architect: Revise; revised here, not re-reviewed) |
| CI job minutes | 0 (no CI run yet; the design phase is local, and the branch is not pushed) |
