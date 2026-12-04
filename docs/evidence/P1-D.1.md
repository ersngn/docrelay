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
- **I2:** a transaction aborted for any reason (seen by the guard or not) never reports success. The caller gets an
  exception, and nothing of the transaction is committed.
- **I3:** P1-E holds. Cancellation applies until the commit starts. The commit step, now the probe plus the COMMIT, is
  never cancelled or abandoned once started.
- **I4:** a confirmed commit stays a success whatever cleanup does; a failure stays the original exception whatever
  cleanup does.
- **I5:** a COMMIT whose outcome is unknown (the connection was lost during it) is reported as a failure, never as
  success, and never as a confirmed rollback.
- **I6:** least privilege is unchanged. The probe needs no privilege and runs as `docrelay_control` in the same
  transaction.

### 2.3 Chosen design: a probe before the commit (smallest change)

In the commit branch of `RunAsync`, after the existing `_commandFailed` refusal and the final cancellation check, and
immediately before `CommitAsync`:

```
cancellationToken.ThrowIfCancellationRequested();     // unchanged: last cancellation point
await VerifyNotAbortedAsync();                         // new: SELECT 1 on the executor's connection and transaction, CancellationToken.None
await _transaction!.CommitAsync(CancellationToken.None); // unchanged
```

- **Inside the probe:** `VerifyNotAbortedAsync` runs `SELECT 1` as a raw `NpgsqlCommand` on `_connection` and
  `_transaction`, the same way `BeginAsync` runs `set_config`.
  - On PostgreSQL 25P02 (`in_failed_sql_transaction`) it throws
    `InvalidOperationException("A command of this control-plane transaction failed, so PostgreSQL aborted it; it cannot commit (fail closed).", inner)`.
    That is the existing refusal message and exception type, now with the 25P02 as the inner exception.
  - Any other exception propagates unchanged.
  - The command is disposed inside the method, before COMMIT, so no dispose runs after a confirmed commit.
- **After the probe:** the existing catch handles the exception: protected rollback, then a rethrow. Nothing else
  changes: flush, guard, rollback, cleanup, logging, the `CommitAsync` call and its failure handling.
- **Raw SQL:** one new raw-SQL inventory row (`SELECT 1` in `ControlPlaneTransaction.VerifyNotAbortedAsync`,
  `new Npgsql.NpgsqlCommand`, 1 site), as required by the IL-checked inventory.

**Why the probe works:** on a single connection used sequentially (the executor's atomic claim; structured awaiting),
nothing runs between the probe and the COMMIT. If the transaction is aborted, the probe fails with 25P02 and the
COMMIT is never sent. If it is not aborted, the COMMIT is a normal COMMIT whose result Npgsql reports. A deferred
constraint failing at COMMIT is reported as before.

### 2.4 Options considered

| Option | Effect | Verdict |
|---|---|---|
| A. Probe, then `CommitAsync` (chosen) | Closes I2 with about 15 lines; keeps Npgsql's own commit handling and the existing COMMIT-failure path untouched; one extra round trip per control-plane commit (registration and verification flows, low volume) | **Chosen:** the smallest change with the full guarantee |
| B. The tenant executor's pipelined batch (`SELECT 1; COMMIT` in one `NpgsqlBatch`) | One round trip, but the executor must attribute a failure to the probe or to the COMMIT, track "ended by server" and "committed" states, and protect the batch disposal after a confirmed commit | Rejected: copies the tenant executor's complexity for one saved round trip (the owner's brief) |
| C. Detect mid-stream failures (`DataReaderClosing`/`Disposing` hooks, wrapping readers) | Must catch every reader path, including raw ADO; fragile, and still blind to failures outside EF | Rejected: incomplete by construction |
| D. Share the tenant executor | Combines the two executors | Excluded by the brief |

### 2.5 Failure-mode table

| # | Situation | Today | After (design) | Test |
|---|---|---|---|---|
| F1 | A reader fails mid-stream, the work swallows it and returns Commit | **Reports success**, nothing committed | Probe 25P02, refused (InvalidOperationException, 25P02 inner), nothing committed | Inverted characterization test |
| F2 | A failed command the guard saw, swallowed | Refused by `_commandFailed` | Unchanged (refused before the probe) | `A_commit_after_a_caught_database_error_is_refused_and_nothing_is_committed` |
| F3 | A cancelled command, swallowed | Refused (`CommandCanceled`) | Unchanged | Existing guard path |
| F4 | A raw ADO command on the shared connection fails, swallowed (bypasses the guard) | Reports success, nothing committed | Probe 25P02, refused | New test (architect to confirm) |
| F5 | The flush at commit fails | Rollback, original exception | Unchanged (the probe is never reached) | `A_failing_flush_at_commit_rolls_back_everything_and_clears_the_tracker` |
| F6 | Cancellation before the commit starts | OperationCanceledException, rollback | Unchanged (checked before the probe) | `Cancellation_before_commit_rolls_back`, `Cancellation_after_immediate_writes_only_rolls_back_before_the_commit` |
| F7 | Cancellation requested during the probe or the COMMIT | The commit is not cancelled | Unchanged: both use `CancellationToken.None` | Design review (not deterministically observable) |
| F8 | The connection is lost before or at the probe | The COMMIT throws, the failure is reported | The probe throws, the failure is reported; the COMMIT is never sent (the server aborts) | `A_failing_commit_is_reported_as_a_failure_never_as_success` (now fails at the probe) |
| F9 | The connection is lost during the COMMIT | Provider exception (ambiguous), never success | Unchanged | Existing semantics; not deterministically injectable between the probe and the COMMIT |
| F10 | The COMMIT itself fails at the server (deferred constraint, serialization) | Provider exception; the server ended the transaction | Unchanged | No deferred constraint exists in the control-plane schema; not testable without a schema change (non-goal) |
| F11 | Cleanup fails after a confirmed commit | Success stands | Unchanged; the probe command is disposed before COMMIT | `A_cleanup_failure_after_a_commit_never_reports_the_commit_as_failed` |
| F12 | Cleanup fails after a failure | The original exception stands | Unchanged | `A_cleanup_failure_after_an_error_keeps_the_original_exception_and_rolls_back` |
| F13 | The work left a reader open and returns Commit | The COMMIT fails (operation in progress), failure reported | The probe fails the same way; failure reported, nothing committed | Programming error; fail closed (no new test) |
| F14 | Rollback outcome, or the work throws | No COMMIT | Unchanged (no probe) | Existing tests |
| F15 | Unawaited or parallel work inside the transaction | Prohibited by contract (P1-D §19); the atomic claim prevents concurrent executor use | Unchanged; not addressed (non-goal) | None |

### 2.6 Programming contract

- **Enforced (and tested):**
  - I2: probe plus refusal;
  - I3: the cancellation check before the probe, and `CancellationToken.None` for the probe and the COMMIT;
  - I4: the protected cleanup steps;
  - no nesting or concurrent use: the atomic claim.
- **Convention:**
  - work awaits every database operation (structured awaiting, P1-D §19);
  - work that catches a database exception returns a rollback outcome;
  - the probe makes a violation of the second rule fail closed, but the caller still sees an exception rather than the
    rollback value it might expect.

### 2.7 Planned changes (after approval only)

- **`ControlPlaneTransaction.cs`:** `VerifyNotAbortedAsync`, the call before `CommitAsync`, and the XML documentation
  of the commit step.
- **Tests:**
  - `ControlPlaneMidStreamCharacterizationTests` becomes a regression test: renamed, the `KnownRisk` trait removed,
    and the assertion inverted to "refused with 25P02 inner, nothing committed";
  - the positive control is kept;
  - new tests per the approved test matrix (§3).
- **Docs:**
  - `RAW_SQL_INVENTORY.md`: a new row;
  - `BACKEND_ENGINEERING_STANDARDS.md`: both executors verify the commit;
  - the P1 plan: row 2b status;
  - this evidence file.

  Historical P1-D evidence stays unchanged.
- **Negative controls:** remove the probe call; probe with the request token; swallow the probe's 25P02. Each must be
  caught on a fresh build.

## 3. Independent design review (`architect-reviewer`)

ARCHITECT_REVIEW_PLACEHOLDER

## 4. Owner design approval

**Pending.** Implementation does not start before it. To be recorded here: the approval date, the approved design
commit SHA and the reviewed main baseline (`bdd83a8`).

## 5. Implementation evidence

Not started.

## 6. Pilot metrics (DEV-OPT-01 §9)

| Metric | Value so far |
|---|---|
| Owner interactions | 1 (design-phase authorization) |
| Owner rounds with a Blocker or Major | 0 |
| Blockers and Majors found before implementation (architect review) | see §3 |
| Blockers and Majors found after implementation | n/a (not implemented) |
| Authorization → design ready for approval | AUTH_TO_DESIGN_PLACEHOLDER |
| Commits after the first "complete" claim | n/a |
| CI job minutes | 0 (no CI run yet; the design phase is local, and the branch is not pushed) |
