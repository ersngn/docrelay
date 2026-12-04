# P1-D.1 — Control-plane verified commit

- **Type:** owner-authorized work package (not a backlog story; no `progress.json` entry).
- **Authorization:** the owner authorized the design phase (2026-12-04, about 11:03 UTC). The owner then approved B′
  and the implementation, subject to the architect's confirmation, which was given (§4). No merge or deployment.
- **Status:** implemented in PR #28. It merges, if the owner approves, with one owner-accepted **development-only**
  limitation (M-1) and open production-readiness requirements (§12).
- **Risk level: HIGH.** It changes a transaction executor's commit mechanism (workflow §2).
- **Branch:** `task/P1-D.1-control-plane-verified-commit`, created from main `bdd83a8ea9ddb8b8697ed8a313c7340edb7a9d4c`
  (DEV-OPT-01 merged) before any file was written. Clean tree; no open PR covered P1-D.1 at the ready check.
- **Pilot:** the first HIGH-risk pilot of DEV-OPT-01 (`docs/evidence/DEV-OPT-01.md` §9). Metrics are in §10.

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
  - **Correction (§11, owner-authorized diagnostic):** "never cancelled" holds for the **request token** only.
    - **The provider's command timeout still applies to the commit step.** That is Npgsql's default of 30 s, unless a
      connection string overrides it; it is not pinned in code.
    - **On timeout,** Npgsql tries to cancel and reports a failure:
      - with the COMMIT still executing on the server, a timeout failure was reported and nothing was committed
        (tenant, TC-06, observed); that the server honoured the cancel is inferred;
      - with a transport delay, or a response lost after the COMMIT completed, the COMMIT may have been applied (an
        ambiguous outcome, inferred).
    - **The control plane** uses the same batch API, so this applies to it by code reading.
    - **The executed tests T7 and T8** (cancellation before the commit; the request token during the commit) are
      unaffected.
    - **This narrows I3 and adds a path to I5.** It is Major class (M-1).
  - **Owner amendment (2026-12-04, narrowly scoped; §12.1):**
    - the intended invariant above stands, and restoring it is a production-readiness obligation;
    - for development only, to merge P1-D.1, the implemented guarantee is accepted as narrower: the request token never
      cancels a started commit, and the provider's command timeout still applies;
    - this is not production risk acceptance.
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
- **Timing, measured rather than inferred:** the issuing paths keep one round trip at commit. The probe still adds a small
  server-side cost (parse, bind and execute of `SELECT 1`), and only on the paths that commit, which on registration
  and resend are the issuing paths. It can therefore only widen the accepted gap (ADR-015 A3.4, A4.5, A4.13), by that
  cost. §5.5 measures it: no change above the local resolution of about 0.02–0.05 ms. It is an input to I01-T03. The
  probe is a correctness check, not an A4.13 "dummy database operation": it does not narrow the gap, and it is not a
  timing mitigation.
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
| F17 | A stalled server during the commit step | Bounded by the command timeout (by code reading; the baseline was not measured, §12.1) | Unchanged; a provider exception, the COMMIT state unknown (I5) | Review |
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

- **Decision (owner, 2026-12-04):** design **B′** approved; option A rejected; ADR-015 A4.6 preserved. No separate
  design-only PR or push.
- **Condition:** a focused independent architect confirmation of the revised design.
- **Approved design commit:** `0c782191d1e59614b33179ab3b45721fc122855c`.
- **Reviewed baseline:** main `bdd83a8ea9ddb8b8697ed8a313c7340edb7a9d4c`.
- **Architect confirmation** (same `architect-reviewer` instance, Opus, focused):
  - **CONFIRMED**, no open Blocker or Major. Major-1 to Major-4 are resolved, and B′ adds no new Blocker or Major.
  - **Minors (non-blocking):**
    - **(a)** attribute the 25P02 exactly. Adopted in a refined form after a measurement (§5.2).
    - **(b)** an unguarded cleanup logger could change an outcome. This is an existing weakness of every control-plane
      cleanup step; fixed for all steps (I4; also an explicit owner requirement).
    - **(c)** T9, T10 and T18 must not assert "no 41001". Followed.
    - **(d)** record this decision. Done here.
- **Resulting state:** the condition is met and the design is unchanged, so the conditional approval applies.
  Implementation proceeded without another owner round (workflow §3, resuming an approved HIGH design).

## 5. Implementation evidence

### 5.1 Changes (approved design B′, no material change)

- **`ControlPlaneTransaction.cs`:** `VerifiedCommitAsync`.
  - It replaces `CommitAsync` with one `NpgsqlBatch { "SELECT 1", "COMMIT" }` run with `CancellationToken.None`.
  - A 25P02 not attributed to the COMMIT becomes the existing refusal, with the 25P02 as its inner exception.
  - Every other exception propagates unchanged.
  - The batch disposal is protected.
  - Every cleanup log call goes through `LogCleanup`, which swallows a failing logger (Minor-b, I4).
  - The guard, its refusal, the cancellation check, rollback and cleanup are unchanged.
- **`IControlPlaneTransaction.cs`:** documentation only.
- **`RAW_SQL_INVENTORY.md`:** RS-23 (`NpgsqlBatch`, 1 site) and RS-24 (`NpgsqlBatchCommand`, 2 sites).
- **`BACKEND_ENGINEERING_STANDARDS.md`:** both executors verify the commit.
- **The P1 plan:** row 2b.
- **Not changed:** the tenant executor, the guard, the API, the schema, grants, RLS, dependencies, CI and ADR-015.

### 5.2 Provider observation (Minor-a)

The architect suggested attributing the 25P02 by reference to the probe command. Measured on Npgsql 10.0.4 (T1,
unscoped): the 25P02 arrived with `PostgresException.BatchCommand == null`, so a reference match on the probe never
fired, and T1 failed.

The approved design's argument does not depend on attribution: only the probe can raise 25P02, because a COMMIT on an
aborted transaction silently rolls back and PostgreSQL skips it once the probe failed. The refusal therefore excludes
only an error that Npgsql attributes to the COMMIT command. This is a refinement within B′, not a design change.

### 5.3 Tests (test-first)

The tests were written and run against the **unchanged** executor first.
- **Red on the baseline, as expected:**
  - T1, T1s, T3 and T16: a false success;
  - T13: no refusal existed yet;
  - the throwing-logger test: the existing unguarded logger changed the outcome.
- **A test bug, fixed:** T6 first failed on the baseline because the role may not read the whole user row (42501,
  column grants). It was rewritten to stage the production verification e-mail through `IVerificationEmailQueue` in a
  user-scoped transaction.
- **Green after the change:** all 41 tests of `ControlPlaneVerifiedCommitTests`, `ControlPlaneFaultTests` and
  `ControlPlaneTransactionTests`. Architecture 88/88, including the raw-SQL inventory test.

| Matrix row | Test |
|---|---|
| T1, T1s, T2, T3, T6, T8, T9, T10, T15, T16, T18 | `ControlPlaneVerifiedCommitTests`, which replaces `ControlPlaneMidStreamCharacterizationTests` (the `KnownRisk` trait is removed) |
| T4 (strengthened), T5, T11 (strengthened), T13, I4 throwing logger | `ControlPlaneFaultTests` |
| T7, T12, T17 | Existing tests, unchanged |
| T14 | `BackendStandardsTests` (inventory, lifecycle owners) |

**Commit-boundary tests T8–T10:**
- they use a test-only deferred constraint trigger, created in the `identity` schema of the class's isolated test
  database by the admin role, which waits on an advisory lock or raises inside COMMIT;
- the trigger exists only in that database (dropped with it), never in a migration, template or grant.

### 5.4 Negative controls (fresh builds; `ControlPlaneVerifiedCommitTests`, `ControlPlaneFaultTests`, `ControlPlaneTransactionTests`)

| Mutant | Breaks | Result | Killed by |
|---|---|---|---|
| N1 | COMMIT-only batch (no probe) | **killed** (6) | T1, T1s, T3, T13, T16, throwing logger |
| N2 | 25P02 swallowed (success reported) | **killed** (6) | Same |
| N3 | Refusal without the 25P02 inner | **killed** (6) | Same |
| N4 | Batch with the request token | **killed** | T8 |
| N5 | `_commandFailed` refusal removed | **killed** (2) | T4 (strengthened), T5 |
| N6 | Guard `CommandCanceled` hook removed | **killed** | T5 |
| N7 | Every batch exception mapped to the refusal | **killed** (3) | T9, T10, T11 |
| N8 | Unguarded cleanup logger | **killed** | Throwing-logger test |
| N9 | Pre-commit cancellation check removed | **killed** | T7 |

**9 of 9 killed.** An unprotected batch disposal has no deterministic fault point without a seam, so it is reviewed by
code (§2.7).

### 5.5 Reproduction requests R2 and R3 (vetted, run)

- **R3** (vetted: one temporary mutant and the original test, locally, both restored). With N5 applied and T4 in its
  original form (without `Assert.Null(InnerException)`), T4 **passed**: the mutant survived. With the strengthened T4
  it is killed (N5). This confirms Major-4 and its fix.
- **R2** (vetted: an existing characterization test, synthetic data, isolated databases, report written to the
  scratchpad, a temporary baseline worktree at `bdd83a8` removed afterwards).
  - **Method:** `VerificationTimingCharacterizationTests` with `DOCRELAY_TIMING_REPORT`, baseline and implementation
    builds alternating, three runs each, the same machine, local PostgreSQL 17. Medians in ms per run:

| Case | Baseline | Implementation |
|---|---|---|
| register: new email (issues) | 4.36, 4.16, 4.26 | 4.55, 4.30, 4.24 |
| register: pending, valid token | 2.21, 2.14, 2.25 | 2.44, 2.30, 2.20 |
| register: confirmed | 2.16, 2.06, 2.14 | 2.31, 2.22, 2.16 |
| resend: unknown email | 2.12, 2.06, 2.09 | 2.28, 2.17, 2.12 |
| resend: pending, eligible (issues) | 3.40, 3.43, 3.38 | 3.63, 3.48, 3.40 |
| resend: pending, capped | 2.24, 2.17, 2.22 | 2.36, 2.21, 2.17 |
| resend: confirmed | 2.11, 2.09, 2.12 | 2.29, 2.11, 2.11 |

  - **Issuing minus non-issuing gap per run:**
    - register: baseline 2.20, 2.10, 2.12; implementation 2.24, 2.08, 2.08;
    - resend: baseline 1.29, 1.34, 1.26; implementation 1.34, 1.37, 1.29.
  - **Result:** no measurable widening of the gap locally. Run-to-run drift (up to +0.23 ms on single runs) affects
    issuing and non-issuing cases alike.
  - **Limitations:**
    - local PostgreSQL only: a remote database adds network latency per round trip, which B′ does not increase, but
      this was not measured;
    - 15 samples per case;
    - timing equivalence is not claimed from the round-trip count, only measured locally.
  - **The gap itself (about 2.1 ms register, about 1.3 ms resend at 15 samples) remains, and I01-T03 stays open.**
  - **Exact command:**
    `DOCRELAY_TIMING_REPORT=<file> dotnet test --project tests/DocRelay.IntegrationTests -c Release --no-build --filter-class "DocRelay.IntegrationTests.Identity.VerificationTimingCharacterizationTests"`,
    run in a baseline worktree at `bdd83a8` and at the implementation head, alternating `base-1, impl-1, …, impl-3`.

**Reproduction B** (security review Minor-1: does the measurement resolve the probe's cost?):
- **Vetting:** the same test with `Samples` temporarily raised from 15 to 200 (not committed); local and synthetic;
  alternating 3 + 3 runs. Median (min–max) in ms per run:

| Case | Baseline | Implementation |
|---|---|---|
| register: new email (issues) | 2.68 (2.26–5.58); 2.67 (2.48–5.52); 2.67 (2.39–6.43) | 2.70 (2.43–11.10); 2.64 (2.36–6.08); 2.70 (2.40–6.09) |
| register: pending, valid token | 1.41 (1.13–3.99); 1.42 (1.27–3.44); 1.42 (1.26–4.64) | 1.42 (1.28–3.95); 1.39 (1.21–2.49); 1.42 (1.27–3.57) |
| register: confirmed | 1.37 (1.13–3.66); 1.37 (1.27–3.24); 1.38 (1.22–3.45) | 1.37 (1.25–4.31); 1.37 (1.20–3.88); 1.38 (1.24–3.65) |
| resend: unknown email | 1.38 (1.11–5.21); 1.37 (1.22–4.06); 1.37 (1.23–5.54) | 1.37 (1.24–4.48); 1.36 (1.22–3.96); 1.38 (1.17–4.02) |
| resend: pending, eligible (issues) | 2.14 (1.79–4.05); 2.12 (1.93–5.06); 2.14 (1.80–6.44) | 2.16 (1.99–4.58); 2.12 (1.92–4.83); 2.13 (1.96–4.85) |
| resend: pending, capped | 1.41 (1.17–3.40); 1.41 (1.28–3.93); 1.42 (1.24–3.82) | 1.41 (1.25–3.74); 1.40 (1.13–4.00); 1.41 (1.27–3.54) |
| resend: confirmed | 1.38 (1.08–2.40); 1.38 (1.23–3.33); 1.38 (1.18–2.74) | 1.38 (1.23–4.51); 1.36 (1.21–4.12); 1.38 (1.14–3.34) |

- **Issuing minus non-issuing gap (median of run-medians):**
  - register: baseline 1.300 (1.31, 1.30, 1.29), implementation 1.320 (1.33, 1.27, 1.32), **Δ +0.02 ms**;
  - resend: baseline 0.760 (0.76, 0.74, 0.76), implementation 0.760 (0.78, 0.76, 0.75), **Δ 0.00 ms**.
  - Non-issuing medians: Δ 0.00 ms.
- **Result:** any probe cost is at or below about 0.02–0.05 ms, the run-to-run spread of the gap, locally. Absolute
  values differ from R2 (warm-up, 200 samples). Not measured against a remote database.
- **The gap remains (about 1.3 ms register, about 0.76 ms resend), and I01-T03 stays open.**

## 6. Pilot metrics

Moved to §10.

## 7. Independent post-implementation reviews (base `bdd83a8`, head `fa7536d`)

**Reviewers:** `code-reviewer` (Opus, HIGH) and `security-reviewer`, in separate read-only contexts. Each received only
the fixed inputs: task, criteria, SHAs, a diff file outside the repository, source paths and the design.

**Verdict:** **no Blocker or Major** in either review.

| Finding | Severity | Resolution |
|---|---|---|
| Code M1: batch-disposal protection has no test (the mutant "unprotected dispose" survives) | Minor (I4) | **Listed for the owner:** no deterministic fault point without a production seam. Verified by code review in both reviews |
| Code M2: T5's activity poll not limited to the test database | Minor | Fixed (`datname = current_database()`) |
| Code M3: T6 does not pin the failing step | Minor | Fixed: asserts `DbUpdateException` with a 25P02 inner exception (the flush, not the probe) |
| Code N1–N4 (defensive clause wording, line wrap, stale evidence and plan wording, R2 reproducibility) | Nit | Fixed: comment reworded; §1, §5.3 and §5.5 updated (exact R2 command recorded). The plan row is made true by this PR |
| Security Minor-1: timing equivalence inferred from round trips in §2.3; R2 resolution too coarse; min and max missing | Minor | Fixed: §2.3 reworded; reproduction B (200 samples) recorded with min and max (§5.5) |
| Security Minor-2: ADR-015 A4.6 credits "never reported as committed" to the guard alone; is the probe an A4.13 "dummy operation"? | Minor | **Owner decision:** a clarifying ADR note, or leave the ADR as is. Here §2.3 states that the probe is a correctness check, not an A4.13 dummy operation, and A4.6's "no extra round trip" holds |
| Security Nit-1: "never created in a product schema" | Nit | Fixed (§5.3) |
| Security Nit-2: a transaction replaced behind the executor (raw ROLLBACK, then BEGIN) | **Confirmed by reproduction A** | See §7.1 |

### 7.1 Reproduction A: a transaction replaced behind the executor (pre-existing latent risk)

- **Vetting:** a test in the isolated database, synthetic data.
- **Result on the implementation:** work sends a raw `ROLLBACK` and then a raw `BEGIN` on the shared connection, then
  returns Commit. The executor **returns the value (success)**, and the work's write is **not committed**. The probe
  succeeds on the new, empty transaction; Npgsql does not treat the original transaction as completed.
- **Result on the baseline executor (`bdd83a8`, same test):** **identical**. This predates P1-D.1 (plain `CommitAsync`).
- **Reachability:** no known production path; excluded only by development-time controls, not at runtime (§9.1). Every raw-SQL call site (`CreateCommand`, `CommandText`,
  `ExecuteSql`, `SqlQuery`, `new NpgsqlCommand`, batches) is pinned by the IL-checked raw-SQL inventory, and every
  transaction lifecycle call by `Only_the_transaction_executors_control_transaction_lifecycles`.
- **Classification:** not a P1-D.1 regression, and not a defect of the approved design's mechanism. It corrects the
  design note's F16 claim ("the batch fails the same way"), which holds for a raw ROLLBACK but not for a ROLLBACK
  followed by BEGIN.
- **Recorded as:** the characterization test
  `Known_risk_a_transaction_replaced_behind_the_executor_is_reported_as_committed` (trait
  `KnownRisk-ControlPlaneReplacedTransaction`).
- **A correction is a design change for a separate owner decision:** detecting a replaced transaction, for example by
  comparing the transaction id at the commit.
- **Out of scope, not verified:** whether the tenant executor shares this behaviour.

### 7.2 Other reproduction requests

- **R-A (code review):** run. 42/42 control-plane tests (including T18b) and 88/88 architecture tests after the fixes.
- **R-B (code review, optional, "no ROLLBACK after a successful batch"):** not run. A ROLLBACK at disposal would add a
  round trip after every commit on the issuing paths. R2 and reproduction B measure the whole handler latency, and
  show no such cost above about 0.02–0.05 ms.
- **R-C (code review, outside scope):** not run. Whether the tenant executor's COMMIT-failure attribution
  (`EndedByServer`) works on Npgsql 10.0.4 is information for the owner. It is not a P1-D.1 change.

## 8. Verification

| Check | Result |
|---|---|
| Full backend suite, CI filter, at `fa7536d` (before the review fixes) | **1677/1677 passed**, 0 skipped; locked restore; `--no-incremental` Release build with 0 warnings |
| After the review fixes (tests, comments and docs only): control-plane suites and architecture | 42/42 (`ControlPlaneVerifiedCommitTests`, `ControlPlaneFaultTests`, `ControlPlaneTransactionTests`) and 88/88 |
| Hygiene, 183 script tests, backlog, dependency plan, problem resources, `git diff --check` on the final tree | OK |
| **Full backend suite on the final tree, locally** | **Not run: environment blocker.** The host disk filled up (about 650 MiB free, 100%) and Docker Desktop could not start, so the PostgreSQL test containers were unavailable. The attempted run reported mass failures and an inflated count, which are environment errors, not results. Freeing space would touch the owner's other worktrees and caches, so it was not done |
| Automatic PR CI (full backend suite on the final commit) | Recorded in the PR |

## 9. Owner closeout decisions (2026-12-04)

The approved B′ design is unchanged. The production implementation scope was not broadened.

### 9.1 `KnownRisk-ControlPlaneReplacedTransaction`: acknowledged, not resolved

**Mechanism (executed, variant ROLLBACK then BEGIN):**
1. Work running inside `ExecuteAsync` sends a raw `ROLLBACK` on the executor's shared connection. PostgreSQL ends the
   transaction and discards the work's writes.
2. The work then sends a raw `BEGIN`. PostgreSQL opens a new, empty transaction on the same connection.
3. The work returns Commit. Npgsql tracks the connection's transaction state from the server's ReadyForQuery status,
   which reports "in transaction", so the executor's `NpgsqlTransaction` object is not treated as completed.
4. The verified commit's probe succeeds on the new transaction, and the COMMIT commits that empty transaction.
5. The caller receives the value (success), while none of its writes exist.

**Reproduction:**
- `Known_risk_a_transaction_replaced_behind_the_executor_is_reported_as_committed` (trait
  `KnownRisk-ControlPlaneReplacedTransaction`, kept) asserts the current behaviour: the value returned and the write
  absent.
- The same scenario on the baseline executor (`bdd83a8`, plain `CommitAsync`) gave the identical result, so the risk
  predates P1-D.1 (§7.1).

**Potential impact:**
- **ROLLBACK then BEGIN (executed):** a **false success with lost writes**. A caller (for example the registration
  flow) acts on a committed result that does not exist.
- **COMMIT then BEGIN (by code reading, not executed):**
  - the writes made before it are durable whatever happens next;
  - if the work then throws or returns Rollback, the caller is told rollback or failure while those writes are
    committed;
  - if it returns Commit, the "atomic" unit was in fact two transactions.
- **COMMIT alone (F16; by code reading, not executed):** the commit step fails, so the caller gets a **false failure**
  while the writes are committed.
- **Retries:** callers that retry after a reported failure would then duplicate side effects (for example outbound
  message rows). This is a data-integrity impact of the idempotency and retry class.
- **Isolation (by code reading, unverified):**
  - the replacing transaction carries no transaction-local `app.user_id` or `app.workspace_id`, so the current
    workspace expression is NULL;
  - reads after the replacement return nothing, and writes fail row-level security, which aborts the transaction and
    makes the probe refuse the commit;
  - so a false success needs every write to happen before the replacement, and no tenant-isolation breach follows from
    this mechanism alone.
- **Severity scale:** a false success or a false failure with committed writes is Blocker class if reachable.

**Production reachability:** no known production path. Basis:
- a reading of `src/**`: outside migrations, the only transaction-control SQL strings are the two executors' `COMMIT`
  constants (confirmed independently by the security review);
- every raw-SQL site uses constant SQL with bind parameters.

**The controls are development-time only, not runtime guarantees:**
- The **IL-checked raw-SQL inventory** pins raw-SQL **call sites** (member, API, count: `CreateCommand`, `CommandText`,
  `ExecuteSql*`, `SqlQuery`, `new NpgsqlCommand`, batches), **not their SQL text**. Changing the text of an existing
  inventoried site, or a reviewed new row containing such SQL, is caught only by human review.
- The **lifecycle-owner test** (`Only_the_transaction_executors_control_transaction_lifecycles`) pins transaction
  **API** calls, such as `NpgsqlTransaction.Rollback` and `NpgsqlConnection.BeginTransaction`. That is a second,
  API-level way to replace a transaction. Whether Npgsql reuses the transaction object across such a replacement, which
  would defeat reference-based checks, is unverified (security review RR-4; a P1-D.2 design input).
- **Neither executor** verifies at runtime that the transaction it commits is the one it began.

**Tenant executor:** presumed affected by code reading, because `VerifiedCommitAsync` uses the same `NpgsqlBatch` over
the stored `NpgsqlTransaction` and has no ownership check, until P1-D.2 shows otherwise. Its comment "on a transaction
already ended (behind the executor) Npgsql refuses to execute" states the same F16 claim that §7.1 corrected for the
control plane. It is listed for correction in P1-D.2 (no tenant production edit is in scope here).

**Follow-up:** the proposed **P1-D.2 — Transaction Ownership Integrity** (HIGH; P1 plan row 2c). It covers both
executors, and requires resolution, or an explicit evidence-based production risk decision, before production
readiness. It is not implemented, selected or scheduled here, and no backlog or completion record was changed.

**Not run, because the environment is blocked (§9.5) and P1-D.2 is not authorized:**
- security review RR-1: the COMMIT variants;
- RR-2: the tenant ROLLBACK+BEGIN case and fail-closed isolation;
- RR-4: transaction-object reuse.

They are design inputs for P1-D.2.

### 9.2 ADR-015 A4.6 clarification

ADR-015 A4.6 now states the complementary responsibilities of:
- **the command guard:** failed or cancelled EF commands, refused before the commit round trip;
- **the verified commit:** a pipelined `SELECT 1` probe and COMMIT, which covers failures the guard cannot see.

It keeps "no extra round trip", the cancellation semantics, the fail-closed refusal and the handling of failed or
ambiguous COMMITs. It qualifies the guarantee with the structured-awaiting contract.

It says the probe:
- is a correctness check, not an A4.13 "dummy database operation";
- runs only on committing (issuing) paths, so it can only widen the A4.13 gap;
- was bounded locally at or below the run-to-run spread;
- leaves I01-T03 open.

It says explicitly that B′ does **not** detect a transaction ended or replaced behind the executor, and names the
variants' impact. No invariant, contract or design changed.

### 9.3 Batch-disposal verification limitation (accepted)

- **Kept:** the batch disposal stays protected (`VerifiedCommitAsync`, `finally`, `LogCleanup`).
- **Evidence:** code review only. `code-reviewer` and `security-reviewer` both read it as correct. No executed test
  covers it.
- **Not claimed:** that an "unprotected batch disposal" mutant was killed. It was not run, because there is no
  deterministic fault point without a production seam, and no seam was added.
- **Executed coverage that does exist:** the throwing-logger test. It shows that a failing cleanup logger never changes
  a confirmed commit or a refusal.

### 9.4 Tenant executor COMMIT attribution (bounded investigation)

**Owner's classification scale (verbatim):**
- **A.** No defect found.
- **B.** Conservative classification or observability limitation without a correctness violation.
- **C.** Transaction correctness, security, or data-integrity defect.
- **D.** Unresolved because the environment or available evidence prevents a reliable conclusion.

**Static analysis** (`TenantUnitOfWorkImpl.CommitAsync` and `VerifiedCommitAsync` at main `bdd83a8`):
- `EndedByServer` is set only when the `PostgresException.BatchCommand` is the COMMIT batch command.
- **Attribution observed in this work package (Npgsql 10.0.4):**
  - unscoped control-plane probe failure: `BatchCommand == null` (measured, §5.2);
  - user-scoped: **inferred** to be attributed, because T1s passed while the refusal still required a reference match.
    That was an earlier, discarded implementation iteration, not a recorded `BatchCommand` measurement.
  - Attribution of a probe error (the first command, 25P02) does not predict attribution of a COMMIT-time error (the
    second command, a different class). The tenant branch's reachability therefore cannot be inferred.

**By code reading, independent of attribution:**
- **A COMMIT rejected by the server** (for example a deferred constraint) makes the batch throw, so `Committed` stays
  false and the original provider exception is rethrown unchanged. It is never reported as success, and nothing claims
  a rollback.
- **If the error is attributed to the COMMIT:** `EndedByServer` is set and no rollback is attempted.
- **If it is not attributed:** a rollback is attempted on a transaction the server already ended, and its status is
  discarded on this path. What happens next is **expected, unverified**: Npgsql refuses (a 41002 "rollback" log line),
  or sends ROLLBACK on an idle connection (a server warning, no log).
- **Connection loss:**
  - a backend **terminated by the server** (as in `D_a_connection_lost_during_commit…` and T10) surfaces as a
    `PostgresException` 57P01 when the message arrives, and takes the same attribution-dependent path;
  - a **pure transport loss** is a plain `NpgsqlException` and takes the rollback-attempt path;
  - both are reported as the provider failure. In this ambiguous case the COMMIT **may have been applied** while a
    failure is reported (accepted semantics, I5).

**Existing executed tests:** `TenantCommitCancellationTests.D_a_failing_commit_propagates_and_nothing_is_committed`
and `D_a_connection_lost_during_commit_is_reported_as_a_failure_never_as_success`. They prove "an exception, nothing
committed, the pool recovered". They use `ThrowsAnyAsync<Exception>` and do **not** pin the attribution, the rollback
classification or the logging. P1-D evidence §16.4's statement "EndedByServer; no rollback" is therefore unverified.

**Deterministic reproduction:** necessary, and possible with the existing infrastructure. `TenantCommitCancellationTests`
already installs the deferred `commit-fail` and `commit-wait` trigger. A temporary characterization would record, on
the real runtime role:
- the exception type, `SqlState` and `BatchCommand` for a server-rejected COMMIT, and for a termination inside COMMIT;
- whether a 41002 "rollback" line is logged;
- the database state.

**Not executed:** the local environment is blocked (§9.5). The investigation test is outside PR #28's control-plane
scope, so it was not added here.

**Classification at the time: D (unresolved)**, because the environment prevented a reliable conclusion.
**Superseded by §11** (the owner-authorized remote diagnostic): classification **B**.
- **Bounded by code reading:** no path reports success.
- **Unknown:** whether the `EndedByServer` classification is reachable. If it is not, the expected effect is a futile
  rollback attempt and possibly a spurious cleanup log: an observability limitation (class B), not a correctness
  violation (C).

### 9.5 Local environment

The local Docker test environment was unavailable (host disk full); nothing owner-owned was deleted. A read-only
diagnosis with cleanup candidates went to the owner, outside this file.

### 9.6 Closeout test changes (provider-failure specificity)

| Test | Before | Change and reason |
|---|---|---|
| T9 `A_commit_failing_at_the_server_is_reported_as_a_provider_failure` | Pinned to `PostgresException` P0001, not the refusal, state unchanged | None needed |
| T10 `A_connection_lost_during_the_commit_is_never_reported_as_success` | Not the refusal, state unchanged | Requires the provider's exception family (`NpgsqlException`), and 57P01 whenever the server's termination message arrives. R1 and the PR CI observed 57P01. A pure transport loss stays acceptable, so the assertion cannot be raced (security review Minor-6) |
| T11 `A_failing_commit_is_reported_as_a_failure_never_as_success` | `ThrowsAnyAsync<Exception>` | Requires `NpgsqlException`, and never a raw 25P02 (`SqlState` of the exception itself) |
| T18 `A_transaction_ended_behind_the_executor_is_never_reported_as_committed` | Not the refusal, state unchanged | Left as is: a lifecycle violation, not a provider failure. Its invariant ("never reported as committed") is proven by the exception plus the unchanged state |
| T18b (KnownRisk characterization) | Asserted "no exception" | Now asserts the value returned (the false success), as §9.1 describes |

**Execution:**
- **CI:** an earlier pin (T10 as an exact `PostgresException` 57P01; T11 `NpgsqlException`) passed in automatic PR CI
  [47357465601](https://github.com/ersngn/docrelay/actions/runs/47357465601) on `024e4ed` (1678/1678). The final
  versions run in the automatic PR CI of the final head (recorded in the PR).
- **Locally:** not run (§9.5).
- **Repeated runs** (code review RR-1, security review RR-3): not run locally. Each CI run counts as one iteration.

## 10. Pilot metrics (DEV-OPT-01 §9)

| Metric | Value |
|---|---|
| Owner interactions | 5 (design-phase authorization; conditional B′ approval; closeout decisions; remote diagnostic authorization; risk decision and final closeout) |
| Owner rounds with a Blocker or Major | 0 found by the owner. The owner did reject classification D as insufficient evidence, which led to the diagnostic |
| Blockers and Majors found before implementation (architect review) | 0 Blockers, 4 Majors (3 confirmed by verification, 1 accepted; 1 also confirmed by reproduction R1); 3 Minors, 1 Nit |
| Blockers and Majors found after implementation | **1 Major:** M-1, found by the security reviewer in the diagnostic result review (§11); owner-accepted for development only (§12.1). 0 in the post-implementation reviews (§7), the closeout reviews (§9) and the final reviews (§12.7). Also 1 pre-existing latent risk confirmed by reproduction A (not a regression; no known production path) |
| Authorization → design ready for approval | about 11:03 → 11:35 UTC on 2026-12-04 (wall clock; one architect review round, about 14 min of it, plus R1) |
| Commits after the first "complete" claim | 6 after the implementation commit `9405070` (`fdd6caf`, `024e4ed`, `77b6aad`, `ed4ebf9`, `980e466`, `d88165d`), plus the final closeout commits. Test assertions changed in `fdd6caf`, `024e4ed` and `77b6aad`; `980e466` changed one test summary comment; the rest are comments and documentation |
| Design review rounds before owner approval | 2 (architect: Revise; then a focused confirmation: CONFIRMED) |
| Diagnostic CI | 1 manual backend run on the diagnostic branch (47370249725). It **failed by design** (7 intentionally failing tests), so it is not a passing run. Matrix review before it: 5 Majors, then ready. Result review: 0 Majors (code), 1 Major (security M-1; accepted by the owner for development only) |
| PR CI runs (measured job minutes) | 47354231419 (`fdd6caf`, success, 6.40); 47357465601 (`024e4ed`, success, 5.20); 47359384554 (`77b6aad`, success, 6.38); 47376887225 (`980e466`, cancelled: superseded by the next push); 47377226328 (`d88165d`, success, 5.20). The final head's runs are recorded in the PR |

## 11. Tenant executor COMMIT attribution: remote diagnostic (owner-authorized, 2026-12-04)

### 11.1 Setup

- **Authorization:** a temporary diagnostic branch and remote GitHub Actions backend CI. Test-only; no production,
  API, schema, grant, RLS, package or workflow change; never merged or cherry-picked into PR #28.
- **Branch:** `diagnostic/p1-d-tenant-commit-attribution`, from main `bdd83a8`. Kept for owner review.
- **Tested commit:** `407e2514cdad8a9880f9405849a91c6137afac54`. Its only change is the test class
  `tests/DocRelay.IntegrationTests/Messaging/TenantCommitAttributionDiagnosticTests.cs`.
- **Run:** [47370249725](https://github.com/ersngn/docrelay/actions/runs/47370249725) (`workflow_dispatch`,
  `scope=backend`, head confirmed as `407e2514`).
  - Classification and hygiene: success.
  - Backend: 1672 tests, **7 failed by design**, 1665 succeeded.
  - Frontend, E2E, Storybook and OpenAPI: skipped.
  - `CI gate (manual backend)`: failure, as expected.
- **Why the 7 failures are by design:** the existing CI shows output only for failing tests and has no artifact upload.
  Each diagnostic test therefore builds its report first, then fails with `DIAG-REPORT …`, or with
  `SAFETY-VIOLATION …` if "never success" or "nothing committed when not applied" was broken. All 7 reported
  `DIAG-REPORT`. The other 1665 tests (main's suite) passed.
- **Matrix review before execution:** `code-reviewer` (Opus). The first verdict was "revise first", with 5 Majors:
  - an unjoined follow-up query;
  - follow-up events mixed into the scenario's;
  - inferred rather than observed signals;
  - racy termination;
  - TC-05 wrongly declared impossible.

  The revision added the executor's internal generation flags (read-only), a calibration case, deterministic
  termination and an in-test TCP relay for TC-05. Focused re-review: **ready to execute**, no new Blocker or Major.
  Three labelling Minors were fixed before the run.
- **Environment:** the real runtime role (`docrelay_app`); an isolated database per test (xUnit creates one per test instance); a pool of one; synthetic
  data. A test-only deferred trigger on `tenancy_probe.parents` blocks or raises inside COMMIT. TC-00 runs on the admin
  connection; it calibrates Npgsql's client-side state machine, which is role-independent.
- **What is observed and what is inferred:**
  - `EndedByServer`, `Committed` and `Failed` were **read** from the executor's live generation (internal getter, never
    set).
  - "Rollback attempted" is **observed** through two signals: event 41002 "rollback" (an attempt refused client-side or
    on a broken connection), or a server notice 25P01 (an attempt sent to the server). TC-00 calibrated the negative case only (no positive control that a sent ROLLBACK produces a captured notice).
  - Everything else in the table is a recorded observation, unless marked "inference".

### 11.2 Observations (summarized; the raw report lines are in §11.7)

"Observed" means recorded in the raw report. "Inference" marks a conclusion drawn from it.

| Case | Observed | Inference |
|---|---|---|
| TC-00 calibration (raw Npgsql, same batch shape, admin connection) | `PostgresException(ERROR, P0001, batchCommand=null)`; `ReferenceEquals(BatchCommand, COMMIT)=False`; `RollbackAsync` throws `InvalidOperationException` whose message says "completed"; no notice; rows 0 | Npgsql refuses the rollback client-side and sends nothing (no 25P01 notice). Only the negative case is calibrated: there is no positive control that a sent ROLLBACK produces a captured notice |
| TC-01 successful COMMIT | value 1; `EndedByServer=False Committed=True Failed=False`; rows 1; no 41002/41003; no notice; same scope (joined) ok, count 1; next scope (pool of one) committed | — |
| TC-02 server-rejected COMMIT (deferred trigger raises) | no value; `PostgresException(ERROR, P0001, batchCommand=null)`; `EndedByServer=False Committed=False Failed=False`; rows 0; one 41002 "(rollback, InvalidOperationException)"; no notice; same scope ok, count 0; next scope committed | The rollback was refused client-side, because the transaction was completed: inferred from the exception type plus TC-00 (the message was not captured here) |
| TC-03 aborted before COMMIT (swallowed mid-stream failure) | no value; `InvalidOperationException` with the confirmed-rollback refusal, inner `PostgresException(ERROR, 25P02, batchCommand=null)`; `Failed=True`; rows 0; no 41002; same scope ok; next scope committed | The probe caught the abort; the guard did not see it |
| TC-04 server termination inside COMMIT (pid-specific, backend gone before the lock release) | no value; `PostgresException(FATAL, 57P01, batchCommand=null)` reported; `EndedByServer=False`; rows 0; one 41002 "(rollback, ObjectDisposedException)"; same scope ok; next scope committed | The next scope used a new physical connection |
| TC-05 COMMIT applied, acknowledgement lost (in-test relay) | the row was committed on the server before the client reset (1); 106 server bytes discarded; no value; `NpgsqlException(inner=EndOfStreamException)`; `EndedByServer=False`; rows after 1; one 41002 "(rollback, ObjectDisposedException)"; next scope committed. No same-scope check and no notices were captured in this case | — |
| TC-06 COMMIT longer than the command timeout (`CommandTimeout=2`, COMMIT held in the trigger, the operation ended while the lock was held) | no value; `NpgsqlException(inner=TimeoutException)`; `EndedByServer=False`; rows 0 after the lock release (+500 ms); one 41002 "(rollback, InvalidOperationException)"; no notice; same scope ok; next scope committed | Npgsql's cancel was honoured on the server (the COMMIT was still executing), so nothing committed |

### 11.3 Findings

1. **Attribution.** Every `PostgresException` observed (TC-00, TC-02, TC-03 probe 25P02, TC-04) had
   `BatchCommand == null`. TC-05 and TC-06 surfaced no `PostgresException` (transport and timeout failures); their
   `EndedByServer=False` was observed directly. The tenant executor's
   `ReferenceEquals(error.BatchCommand, batch.BatchCommands[1])` (`TenantUnitOfWorkImpl.VerifiedCommitAsync`) never
   matched, and **`EndedByServer` was not set in any tested case** (observed `False` in TC-02, TC-04, TC-05 and TC-06).
   This holds for Npgsql 10.0.4 and PostgreSQL 17.8 only (§11.6).
2. **The futile rollback attempt.**
   - **Implementation path:**
     1. `CommitAsync`: `catch when (!transaction.Committed)`;
     2. → `RollbackAsync`: `EndedByServer` false and not Busy;
     3. → `ProtectedAsync(Points.Rollback, Transaction.RollbackAsync)`: it fails, logs 41002, and returns
        `Unconfirmed`;
     4. the result is discarded, and the original exception is rethrown.
   - **Observed consequences:**
     - an error-level 41002 in TC-02, TC-04, TC-05 and TC-06, with step and exception type only;
     - the original provider exception is the reported failure;
     - rows as listed;
     - the pool recovers in all cases, and the same scope in every case where it was checked (TC-05 not checked);
     - no 25P01 notice where notices were captured (TC-02, TC-04, TC-06).
   - **Inferred from TC-00 and the exception types:** nothing reaches the server. Npgsql refuses client-side (completed
     transaction), or the connector is disposed. Even a ROLLBACK sent on an idle connection would be harmless (a
     warning).
   - **The real cost is the log:**
     - **observed** in the tested failure cases (TC-02, TC-04, TC-05, TC-06): an error-level "cleanup failed (rollback,
       …)" although the reported outcome was the original failure. Whether every failed or ambiguous COMMIT logs it
       was not tested;
     - **inferred by code reading, not executed:** the control plane's `RollbackAsync` runs after a failed COMMIT and
       would log 41001 "(rollback, …)" the same way;
     - **inferred by code reading:** such a log has the same signature as the only runtime signal of
       `KnownRisk-ControlPlaneReplacedTransaction` (a transaction ended behind the executor also ends in a refused
       rollback). Operators could learn to ignore it.

     P1-D.2 input: classify by the batch exception, and give a client-side "transaction already ended" refusal its own
     distinct event.
3. **Never false success.** No scenario returned a value unless the COMMIT was confirmed (TC-01).
4. **Ambiguous outcome, observed (TC-05).** A genuinely applied COMMIT whose acknowledgement is lost is reported as a
   **failure while the row is committed**: the accepted I5 semantics.
   - This is a pure transport failure (`EndOfStreamException`, no server error), not a termination before COMMIT
     completed.
   - TC-04 (57P01, a FATAL `PostgresException`) is a different family.
   - **Mitigation is caller idempotency where it exists:** the F04 idempotency store on the tenant plane. Whether it
     covers an ambiguous commit of the effect transaction is not verified here. **The control-plane (identity) flows
     are not covered.**
5. **Command timeout: a Major-class finding (security review M-1).**
   - **The narrowing:** "a started commit is never abandoned" holds for the **request token** only. The provider's
     command timeout (Npgsql's default, 30 s, **unless a deployed connection string overrides it**; neither data
     source pins it or `CancellationTimeout`) still applies to the commit step. On timeout, Npgsql tries to cancel and
     reports `NpgsqlException(TimeoutException)`.
   - **Observed (TC-06):** with the COMMIT still executing on the server, a timeout failure was reported and nothing
     was committed. That the server honoured the cancel is inferred from that result.
   - **Inferred, not observed:** with a transport delay, or a response lost after the COMMIT completed, the server
     ignores the cancel (no statement running). Npgsql then breaks the connector after `CancellationTimeout` and
     reports a timeout while the COMMIT may have been applied: **a previously undocumented, connection-loss-free path to the ambiguous
     outcome**, on both planes. A response that arrives before the timeout is a truthful success. None of these is a
     false success.
   - **Server-side delays are not always cancelled with nothing committed** (from PostgreSQL's documented behaviour;
     not executed here). A cancel arriving after the commit record was written, for example during a
     synchronous-replication wait, leaves the COMMIT committed locally (PostgreSQL reports success with a warning). The rule "a timed-out commit may have been applied; never treat it as not
     applied" covers every such case.
   - **Effect on the approved design:** this narrows I3 and adds an I5 path. It is not an observability matter.
   - **Evidence limits:**
     - a timeout after an applied COMMIT was **not reproduced** (security review RR-1 was not run);
     - the control-plane timeout scenarios were **not executed**;
     - **no baseline comparison was run.** TC-06 ran on merged main's tenant executor, which P1-D.1 does not change. For
       the control plane, the commit path before P1-D.1 (a plain `CommitAsync`) was not measured under a timeout. This
       record therefore does not claim that P1-D.1 introduced a timeout regression.

### 11.4 Classification

**The open question (tenant COMMIT attribution, §9.4): B.** A conservative-classification and observability
limitation, with no correctness violation. The affirmative evidence, scoped to what was captured:
- **Transaction correctness:** no false success in TC-02 to TC-06; the database state matches the reported outcome in
  every case except TC-05's accepted ambiguity.
- **Cleanup guarantees:** the original failure is always preserved, and the pool recovers in all cases.
- **Data integrity:** the rollback attempts change nothing (observed rows; nothing sent, inferred from TC-00).
- **Security:** the executor's own events and the diagnostic reports carry only SQLSTATE, step and exception type. The
  provider exceptions themselves still carry PostgreSQL's message text (detail suppressed by
  `IncludeErrorDetail=false`), as before.

**Supporting:** EF and provider retries are banned (`PersistenceGuardrailTests`, `TenantModelTests`), and neither
executor retries.

**Separately, the command-timeout finding (§11.3 item 5) is Major class.** Under the workflow's merge criteria
(§6) it may stand only as a limitation the **owner explicitly accepts**, with the account above.

**Owner decision (2026-12-04, §12):**
- classification B is accepted, strictly limited to the tested tenant COMMIT attribution scenarios;
- M-1 is accepted as a temporary development-only limitation, with conditions. It stays Major and unresolved.

### 11.5 Corrected historical claims (not rewritten in place)

- **P1-D evidence §16.4** ("Deferred-constraint COMMIT failure: the server ended the transaction (`EndedByServer`); no
  rollback; the provider error is reported"): **not supported** (TC-02).
  - In TC-02 `EndedByServer` was not set, and a rollback **was attempted** (event 41002, `InvalidOperationException`).
    That Npgsql refused it client-side is inferred from TC-00.
  - The provider error is reported, as stated.
  - The earlier tests asserted only "an exception, nothing committed".
- **§9.4's inference** ("user-scoped: inferred to be attributed") is **not supported** by TC-03: a probe-time 25P02 had
  `BatchCommand == null` on the tenant path. The control-plane refusal does not depend on it: its filter accepts null.
- **"A started commit is never abandoned":** true for the request token only (§11.3 item 5).
  - **Corrected in this PR (in scope):**
    - ADR-015 A4.6;
    - the `IControlPlaneTransaction` and `ControlPlaneTransaction` comments;
    - the `ControlPlaneVerifiedCommitTests` summary;
    - `BACKEND_ENGINEERING_STANDARDS.md` (a correction note; the standard is normative);
    - `RAW_SQL_INVENTORY.md` RS-21 and RS-23;
    - the P1-E row of the P1 plan;
    - the I3 note in §2.2.
  - **Outside PR #28 (recorded as P1-D.2 closeout obligations by owner decision, §12.4):**
    - errata in `docs/evidence/P1-D.md` §16.4 (no forward pointer was added there, which is the owner's choice);
    - the statement "a transaction ended behind the executor is refused by Npgsql", which does not hold for ROLLBACK
      followed by BEGIN (§7.1): `docs/evidence/P1-D.md` §4, `RAW_SQL_INVENTORY.md` RS-21 (the tenant row; its tenant
      semantics are not edited in this PR), and the tenant `VerifiedCommitAsync` comment;
    - errata in `docs/evidence/P1-E.md` (the code note, §1);
    - errata in `docs/evidence/I01-T01.md` (the cancellation row);
    - tenant comments: `TenantUnitOfWork.cs` (port XML), `TenantTransactionExtensions.cs`, and
      `TenantUnitOfWorkImpl.cs` (class XML, the `CommitAsync` comment, the `VerifiedCommitAsync` summary, and the
      comment on the `EndedByServer` branch, which was not reached in the tested scenarios).

### 11.6 Limitations

- **Single run:** one CI run on Npgsql 10.0.4 and PostgreSQL 17.8. Attribution could change with provider upgrades.
- **Control plane:** the timeout and 41001 behaviour is inferred by code reading (the same `NpgsqlBatch` API and
  rollback path), not executed. Security review RR-2 was not run.
- **Transport failures:** TC-05 covers one shape (an RST after discarded bytes). The timeout-with-applied-COMMIT path
  (security review RR-1) was not run. The conclusions avoid depending on it by stating the outcome as possibly
  ambiguous.
- **Configuration pinning:** the command and cancellation timeout settings are not pinned in code (RR-3 not run; a
  P1-D.2 input).
- **TC-00** runs on the admin connection. It calibrates Npgsql's client-side state machine, which is role-independent.

### 11.7 Raw report lines (run 47370249725, unedited; extracted with `gh run view 47370249725 --log | grep -o 'DIAG-REPORT TC-0[0-9].*'`)

```
DIAG-REPORT TC-00 batch=PostgresException(severity=ERROR sqlstate=P0001 batchCommand=null) referenceEqualsCommit=False rollback=InvalidOperationException(inner=none) rollback-message-says-completed=True notices=[] rows=0
DIAG-REPORT TC-01 value=1 error=none EndedByServer=False Committed=True Failed=False rows=1 events=[] notices=[] same-scope=ok(count=1) next-scope=ok(value=7 rows=1)
DIAG-REPORT TC-02 value=none error=PostgresException(severity=ERROR sqlstate=P0001 batchCommand=null) EndedByServer=False Committed=False Failed=False rows=0 events=[41002:Tenant transaction cleanup failed (rollback, InvalidOperationException); the outcome stands] notices=[] same-scope=ok(count=0) next-scope=ok(value=7 rows=1)
DIAG-REPORT TC-03 value=none error=InvalidOperationException(inner=PostgresException(severity=ERROR sqlstate=25P02 batchCommand=null)) refusal=confirmed-rollback EndedByServer=False Committed=False Failed=True rows=0 events=[] notices=[] same-scope=ok(count=0) next-scope=ok(value=7 rows=1)
DIAG-REPORT TC-04 harness=ok terminated=True backend-gone-before-release=True value=none error=PostgresException(severity=FATAL sqlstate=57P01 batchCommand=null) EndedByServer=False Committed=False Failed=False rows=0 events=[41002:Tenant transaction cleanup failed (rollback, ObjectDisposedException); the outcome stands] notices=[] same-scope=ok(count=0) next-scope=ok(value=7 rows=1)
DIAG-REPORT TC-05 harness=ok committed-on-server-before-reset=1 discarded-server-bytes=106 value=none error=NpgsqlException(inner=EndOfStreamException(inner=none)) EndedByServer=False Committed=False Failed=False rows-after=1 events=[41002:Tenant transaction cleanup failed (rollback, ObjectDisposedException); the outcome stands] next-scope=ok(value=7 rows=1)
DIAG-REPORT TC-06 harness=ok value=none error=NpgsqlException(inner=TimeoutException(inner=none)) EndedByServer=False Committed=False Failed=False rows-after-release=0 events=[41002:Tenant transaction cleanup failed (rollback, InvalidOperationException); the outcome stands] notices=[] same-scope=ok(count=0) next-scope=ok(value=7 rows=1)
```

**Reviews of this result:** `code-reviewer` (Opus) found no Blocker or Major (5 Minors, 5 Nits); `security-reviewer`
found **1 Major** (M-1, the command timeout) and Minors m-1 to m-5. All are addressed in this section and in the in-scope
corrections. M-1 was listed for the owner's acceptance, which was given for development only (§12.1).
- **Code review RR-1 to RR-3** (read-only `git` and `gh`):
  - PR #28's cumulative diff touches only control-plane, test and documentation files;
  - the diagnostic commit is not an ancestor of PR #28;
  - the diagnostic source is identical to what was reviewed;
  - the run was `workflow_dispatch` on `407e2514`, with 0 SAFETY-VIOLATION lines.

## 12. Owner risk decision and final closeout (2026-12-04)

### 12.1 M-1: conditional, development-only risk acceptance

**M-1:** `CancellationToken.None` prevents cancellation by the request token, not the provider's command timeout. A
started commit can therefore end with a provider failure whose outcome is ambiguous (§11.3 item 5).

**Decision (owner):** M-1 is accepted as a **temporary, development-only limitation** for merging P1-D.1. It keeps its
Major classification and is **not resolved**.

**Conditions (all part of the decision):**
- this is not production risk acceptance;
- production readiness stays blocked until the limitation is resolved, or separately reconsidered through an explicit
  owner decision supported by sufficient evidence;
- a timed-out or disconnected COMMIT may already have been applied;
- an ambiguous commit is never classified as a confirmed rollback;
- no blind retries are introduced;
- the Major classification and all existing characterization evidence are preserved;
- observed outcomes are kept apart from inferred ones;
- the production implementation in PR #28 is not changed to address M-1.

**Amendment to the approved invariant I3 (narrowly scoped):**
- **Intended invariant (unchanged; a production-readiness obligation):** a started commit is never cancelled or
  abandoned.
- **Implemented guarantee, accepted for development:** the request token never cancels a started commit (T8). The
  provider's command timeout still applies to the commit step.

**What the evidence shows, and what it does not:**

| Statement | Status |
|---|---|
| Tenant executor, TC-06's shape only (a COMMIT blocked inside a deferred trigger, before its commit record): a timeout failure was reported and nothing was committed | Observed (TC-06). That the server honoured the cancel is inferred. **It does not generalize** (§11.3 item 5) |
| A timeout while the server is delayed after the commit record was written reports a failure for a committed transaction | From PostgreSQL's documented behaviour; **not executed** |
| A timeout after the COMMIT was applied (a transport delay or a lost response) reports a failure for a committed transaction | Inferred; **not reproduced** |
| The control plane under a command timeout | **Not executed**; by code reading (the same batch API) |
| Whether P1-D.1 introduced this behaviour on the control plane | **Not established:** no baseline comparison was run, and no regression is claimed |

### 12.2 Tenant COMMIT attribution: classification B, limited to the tested cases

**Decision (owner):** classification B is accepted for the tested cases only: TC-01 to TC-06 on the merged tenant
executor, with Npgsql 10.0.4 and PostgreSQL 17.8 (run 47370249725), calibrated by TC-00 (raw Npgsql on the admin
connection). The raw observations are preserved in §11.7.

**Boundaries of the claims:**
- **`EndedByServer`:** it was not reached in the tested scenarios. This is not a claim that the branch is dead code in
  general.
- **Misleading cleanup events (41002):** they were observed in the specific failure cases TC-02, TC-04, TC-05 and TC-06.
- **Control-plane event 41001:** its behaviour is inferred by code reading; it was not executed.
- **Client-side rollback refusal:** it is supported by the TC-00 calibration (the exception message says "completed",
  no notice) and by the exception types in TC-02 and TC-06. What reached the network was not measured directly.
- **TC-05:** it did not verify same-scope recovery; only the next scope was checked.
- **The diagnostic CI run failed by design** (7 intentionally failing tests). It is never a passing CI run; its
  evidence is the report lines.

### 12.3 P1-D.2: sequencing and proposed scope

**Sequence (owner decision):** P1-D.1 closeout and merge, then the P1-D.2 **design**, then P1-C readiness is
reconsidered.

**P1-D.2 — Transaction Ownership Integrity** is a separate HIGH-risk work package with four **design workstreams**
(not approved implementation tasks):
- **A.** transaction ownership integrity in both executors;
- **B.** accurate COMMIT and rollback outcome classification, and operational logging;
- **C.** a bounded command, cancellation and server-side timeout policy;
- **D.** ambiguous-commit handling and retry safety, including tenant idempotency coverage and the control-plane
  identity operations.

**Conditions:**
- the design compares the relevant baseline with the current behaviour, considers alternatives and proposes the
  smallest justified solution;
- nothing is pre-approved: not disabling `CommandTimeout`, not a transaction marker, not a new result type, not
  control-plane idempotency;
- no change to API contracts, schemas, grants, RLS, dependencies or the existing architecture without the required
  explicit design approval;
- the existing P1-D production-readiness requirements and I01-T03 stay open;
- P1-D.2 does not begin until PR #28 is merged, main CI is green and the owner explicitly authorizes the next task.
  Its implementation needs a separate HIGH-risk design approval.

The canonical record is `docs/development/P1_FOUNDATION_REMEDIATION_PLAN.md` ("P1-D.2 (proposed)").

### 12.4 Historical errata

The corrections outside PR #28's scope are recorded as **P1-D.2 closeout obligations** (§11.5; the list is in the P1
plan):
- the P1-D, P1-E and I01-T01 evidence notes;
- the "ended behind the executor is refused" statement in P1-D §4, inventory row RS-21 and the tenant comment;
- the tenant executor's commit comments;
- the evidence pointers that cite §11 only.

The plan also tracks them as a production-readiness line of their own, so they keep a trigger if P1-D.2 is not
authorized. That line was added on the final security review's finding and is subject to the owner's confirmation. No historical test outcome is rewritten, and PR #28 is not
expanded into tenant production or unrelated documentation changes.

### 12.5 Diagnostic branch preservation

| Item | Where |
|---|---|
| Branch | `diagnostic/p1-d-tenant-commit-attribution` (remote), kept for owner review and the P1-D.2 design |
| Tested commit | `407e2514cdad8a9880f9405849a91c6137afac54` |
| Diagnostic source | `tests/DocRelay.IntegrationTests/Messaging/TenantCommitAttributionDiagnosticTests.cs` at that commit |
| CI run | [47370249725](https://github.com/ersngn/docrelay/actions/runs/47370249725): failed by design |
| Report lines (unedited; type names, SQLSTATEs and counts only) | §11.7 |
| Review findings | §11.1 (matrix review), §11.7 (result reviews) |
| Limitations | §11.6, §12.2 |

**Rules:**
- the branch holds intentionally failing tests, so it is **never merged**, and its commit is never cherry-picked into
  PR #28 or main;
- it is not deleted without separate owner authorization;
- any reusable regression test is deliberately redesigned as a normal passing test under the appropriate approved
  work package.

### 12.6 Status summary

**Implemented and tested in PR #28:**
- the verified commit refuses a transaction PostgreSQL aborted, in one round trip (T1, T1s, T3, T16);
- the command guard's refusal still works on its own (T4, T5);
- the request token cancels until the commit starts, and never a started commit (T7, T8);
- a COMMIT failing at the server, or losing its connection, is reported as that provider failure (T9, T10, T11);
- cleanup, including a throwing logger, never changes an outcome (T12, T13, the throwing-logger test);
- 9 of 9 negative controls killed (§5.4).

**Accepted development-only limitation:**
- M-1, the command-timeout bound on the commit step (§12.1). It blocks production readiness.

**Accepted verification limitation (owner closeout decision, §9.3):**
- the batch-disposal protection is verified by code review only. The owner accepted this for this work package; it
  was not given a development-only scope and is not a production-readiness item.

**Open production-readiness requirements:**
- the P1-D.2 workstreams A to D, which include `KnownRisk-ControlPlaneReplacedTransaction` and M-1;
- the P1-D requirements: a server-side transaction timeout policy, abandoned-connection recovery and a pool
  exhaustion assessment;
- I01-T03 (registration timing).

**Superseded historical statements:**
- P1-D evidence §16.4, "`EndedByServer`; no rollback" (§11.5);
- "a started commit is never abandoned", in its absolute form (§11.5);
- in this file: the classification D of §9.4 and its user-scoped attribution inference (§11.5); and the design note's
  F16 expectation that the batch fails after a transaction was ended behind the executor, which does not hold for
  ROLLBACK followed by BEGIN (§7.1).

**Proposed future design work:** P1-D.2 (§12.3). It is not authorized.

### 12.7 Final verification

**Cumulative diff against the latest main (`bdd83a8`), checked with `git diff --name-status`:**
- **Production code:** `ControlPlaneTransaction.cs`, and `IControlPlaneTransaction.cs` (documentation comment only).
- **Tests:** `ControlPlaneVerifiedCommitTests.cs` (added), `ControlPlaneMidStreamCharacterizationTests.cs` (removed; it
  became the regression test), `ControlPlaneFaultTests.cs`.
- **Documents:** ADR-015 (A4.6 clarification and amendment), `BACKEND_ENGINEERING_STANDARDS.md`,
  `RAW_SQL_INVENTORY.md`, `P1_FOUNDATION_REMEDIATION_PLAN.md`, and this file.
- **Not in the diff:** any tenant persistence file, the diagnostic test, migrations, project or lock files, API or
  database documents, backlog or `progress.json`, workflows and scripts.
- **The diagnostic commit** `407e2514` is not an ancestor of this branch.

**No behaviour change since the reviewed implementation:** between `fa7536d` (the head both post-implementation
reviewers examined) and the final head, the only changes under `src/` are comments.

**Independent review of the final closeout delta** (`d88165d..e3fa227`, documentation only; separate read-only
contexts):
- **`code-reviewer` (Opus):** no Blocker or Major; 4 Minors and 6 Nits. Its three read-only reproduction requests were
  run: the delta is the four documents; the cumulative scope is as listed above; `src/` changed only in comments since
  `fa7536d`; the diagnostic commit is not an ancestor. One of them corrected a statement of this file (§10: which
  commits changed tests).
- **`security-reviewer`:** no Blocker and no new Major; M-1 is recorded as Major, unresolved and development-only in
  every primary location; 6 Minors and 9 Nits.
- **Fixed after these reviews** (documentation only):
  - TC-06's observation scoped to its shape, with the counter-case;
  - the plan's workstream rows A and B restored to full detail;
  - the errata list completed (RS-21, P1-D §4) and given a production-readiness trigger;
  - M-1 counted in the metrics;
  - the batch-disposal limitation relabelled;
  - labels and wording.
- **Listed for the owner, not changed:**
  - "blind retry" is the owner's term and is not defined further here;
  - ADR-015's header still calls Amendment A4 unmerged (outside this work package).

**The commit that records these results is documentation only.** A focused confirmation of it, and the CI runs on the
final head, are recorded in the PR description, so that no further commit follows the reviewed text.
