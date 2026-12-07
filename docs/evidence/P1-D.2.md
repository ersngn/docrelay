# P1-D.2 — Transaction Ownership Integrity (design phase)

- **Type:** owner-authorized work package (not a backlog story; no `progress.json` or `amendment_progress.json`
  entry).
- **Authorization of the design phase (2026-12-04; historical):** investigation, architecture, design documentation,
  bounded diagnostic experiments and independent architectural review only. Production implementation was not
  authorized then; the owner authorized it later (§8, §9.6 and the directive of 2026-12-07).
- **Status:** **implemented in full and merged** (PR #36, merge commit `31b35944a08ac3defaa910db16973d916f49c401`,
  2026-12-07; owner acceptance and post-merge CI: `docs/evidence/P1-FINAL.md` §9). Accepted for continued MVP
  development, not for production. §10 is the record of the first part (outcome
  classification, logging, timeout policy; PR #30), §11 of the rest (ownership, repeat safety, errata, the negative
  controls on PostgreSQL and the in-flight check).
- **Risk level: HIGH.** It concerns both transaction executors' ownership, commit outcome and timeout behaviour
  (workflow §2).
- **Branch of the design phase (historical):** `task/P1-D.2-transaction-ownership-integrity`, created from main
  `e15d0dcf6a94220fc5717c4831706955cea8ed9c` before any file was written; later pushed as PR #30.
- **Approval:** §1 to §7 are the design as it was proposed; when they were written nothing in them was approved. What
  the owner approved is recorded in §8 and §9.6.

**Evidence labels used throughout.** Every assertion carries one:

| Label | Meaning |
|---|---|
| **[E]** | Executed: a test or experiment that ran, with its run cited |
| **[S]** | Repository source inspection at `e15d0dc` (not executed here) |
| **[P]** | Provider source inspection: Npgsql tag `v10.0.4` (commit `a445c040bf90b22e8921c4a079549c6ce154c9e3`), the published source of the pinned package; line numbers are that tag's. Not executed |
| **[R]** | Reflection over the pinned assembly `Npgsql.dll` 10.0.4, run locally on 2026-12-04 |
| **[D]** | PostgreSQL 17 documentation, fetched 2026-12-04 |
| **[G]** | PostgreSQL source inspection: tag `REL_17_8` (`postgres.c`, `xact.c`). Not executed |
| **[H]** | Hypothesis or inference. Not executed, and not directly stated by a source above |

## 1. Ready check

### 1.1 Objective and acceptance criteria (the owner's brief)

Design the smallest coherent solution that strengthens transaction correctness, ownership integrity, operational
reliability and the safe handling of ambiguous outcomes, across four workstreams:

- **A.** transaction ownership integrity in both executors;
- **B.** outcome classification and operational logging;
- **C.** timeout and resource protection (includes **M-1**);
- **D.** ambiguous commits and retry safety.

**Acceptance criteria for this design phase:** the 17 deliverables of the brief (§14 there), an independent
`architect-reviewer` review, and a stop at the owner design-approval gate.

**Non-goals:**
- no production implementation, and no change to API contracts, schemas, grants, RLS, dependencies, CI workflows or
  runtime infrastructure;
- no merge of the two executors into a generic persistence framework, and no Identity redesign;
- M-1, `KnownRisk-ControlPlaneReplacedTransaction`, the P1-D production-readiness requirements and I01-T03 are **not
  closed** by this note;
- P1-C does not start. The diagnostic branch is not merged, cherry-picked or deleted.

### 1.2 Verified baseline

| Check | Result |
|---|---|
| `origin/main` | `e15d0dcf6a94220fc5717c4831706955cea8ed9c` [E] |
| That commit | the merge of PR #28, parents `bdd83a8` and `7287830` (the approved head `72878307…`); PR state MERGED, 2026-12-04T17:27:04Z [E] |
| Merged tree | `c38a6016dcff93be723e7a6aec202a14688e87ce`, identical to the tree CI tested on the PR (`b6fe3af`) [E] |
| Post-merge main CI | run [47387138285](https://github.com/ersngn/docrelay/actions/runs/47387138285): success. Jobs: hygiene, classification, backend, `CI gate`: success [E] |
| Backend test count on that run | 1678 passed, 0 failed, 0 skipped: **owner-reported**; I verified the job conclusions, not the count |
| Open PRs | only #4 (Dependabot). No PR or claim covers P1-D.2 [E] |
| Backlog records | `docs/backlog/` is identical to main; `backlog.py validate`: 71 stories, 168 tasks, 5 completion records [E] |
| Diagnostic branch | `diagnostic/p1-d-tenant-commit-attribution` still exists on the remote; untouched [E] |
| Baseline delta since the brief | none: main is the SHA the brief names |

### 1.3 Environment

- **Local Docker is unavailable.** `docker version` gave no answer within 20 s (the Docker backend processes exist but
  do not respond). The host volume has 1.9 GiB free of 228 GiB. No PostgreSQL binaries are installed outside Docker.
- **Consequence:** no integration test or database experiment could run locally. Nothing was deleted to change that.
- **What did run locally:** `git`, `gh`, and reflection over the pinned Npgsql assembly [R].
- **Therefore:** every new behavioural claim in this note is [S], [P], [D] or [H]. The only [E] items are earlier
  runs (main CI, and the preserved diagnostic run 47370249725, which **failed by design** and is not a passing run).
- The missing executions are specified as a bounded remote plan (§2.14). It needs explicit authorization before
  anything is pushed or dispatched.

### 1.4 Sources read

CLAUDE.md; `DEVELOPMENT_WORKFLOW.md`; `BACKEND_ENGINEERING_STANDARDS.md` §10–§12; `RAW_SQL_INVENTORY.md`;
`P1_FOUNDATION_REMEDIATION_PLAN.md`; `CI_EXECUTION_POLICY.md`; ADR-013, ADR-014 (F04 amendments), ADR-015 (A3, A4.5,
A4.6, A4.13), ADR-016; evidence `P1-E.md`, `P1-D.md` (§2, §16–§19), `P1-D.1.md` (§7, §9, §11, §12), `F04.md`,
`I01-T01.md`, `DEV-OPT-01.md`; both executors, both command interceptors, the three data sources, the idempotency
store and behaviour, the job runtime, the Identity handlers and stores, the API and Worker hosts, and the existing
tests for all of them.

## 2. Design

### 2.1 Current architecture (main `e15d0dc`) [S]

| | Tenant executor | Control-plane executor |
|---|---|---|
| Type | `TenantUnitOfWork` (`Persistence/TenantUnitOfWorkImpl.cs`) | `ControlPlaneTransaction` (`ControlPlane/ControlPlaneTransaction.cs`) |
| Role | `docrelay_app` | `docrelay_control` |
| Begin | `OpenConnectionAsync`, `BeginTransactionAsync`. The provider defers `BEGIN` to the next command | the same |
| First statement of its own | **none**. The scope statement `set_config('app.workspace_id', $1, true)` is sent by `TenantScopeInterceptor` each time a context adopts the transaction | `ForUser`: `set_config('app.user_id', $1, true)`. `Unscoped`: **none** |
| Ownership controls | atomic claim; a generation object; scope-marker admission; AsyncLocal flow ownership; operation leases; `Quiesce` before the outcome | atomic claim; `ControlPlaneCommandGuard` (`ReferenceEquals(command.Transaction, Current)`); structured awaiting is a convention |
| Commit | one pipelined batch `SELECT 1; COMMIT`, `CancellationToken.None` | the same (P1-D.1) |
| After a failed commit | explicit `RollbackAsync` through a protected step (event 41002 on failure) | explicit `RollbackAsync` (event 41001 on failure) |
| Attribution | `EndedByServer` is set only when `PostgresException.BatchCommand` is the COMMIT command | the 25P02 refusal excludes an error attributed to the COMMIT command |

Development-time controls that both rely on [S]:
- `BackendStandardsTests.Only_the_transaction_executors_control_transaction_lifecycles`: transaction lifecycle API
  calls (`Commit`, `Rollback`, `BeginTransaction`, `UseTransaction`, `EnlistTransaction`, EF's
  `CommitTransaction`/`RollbackTransaction`) exist only in three owner types;
- the IL-checked raw-SQL inventory: every raw-SQL **call site** is pinned and reviewed. It pins call sites, not SQL
  text.

### 2.2 Findings

Each finding states what kind of item it is: a **correction** (a defect in current behaviour), **hardening**
(preventive), **operational** (a production-readiness requirement), a **mitigation** that already exists, or
**research** (unresolved).

**Provider facts (Npgsql 10.0.4)**

| # | Finding | Label |
|---|---|---|
| F-1 | A provider transaction counts as completed when the connector's status is idle: `IsCompleted => _connector is null \|\| _connector.TransactionStatus == TransactionStatus.Idle` (`NpgsqlTransaction.cs:45`). The status comes from each round trip's ReadyForQuery (`NpgsqlConnector.cs:1985`). So a raw `ROLLBACK` followed by a raw `BEGIN` makes the **same object live again** | [P] |
| F-2 | Assigning a completed transaction to a command throws `InvalidOperationException("Transaction is already completed")` (`NpgsqlCommand.cs:1670-1671`). The `NpgsqlBatch(connection, transaction)` constructor assigns it (`NpgsqlBatch.cs:107`). This is the refusal P1-D experiment E5 observed, and it happens **before anything is sent** | [P]; E5 [E] |
| F-3 | One transaction object per connector, reused: `connector.Transaction ??= new NpgsqlTransaction(connector)` (`NpgsqlConnection.cs:644`). Reference equality never identifies a transaction | [P] |
| F-4 | `PostgresException.BatchCommand` is set only when the connection setting `IncludeFailedBatchedCommand` is true (`NpgsqlDataReader.cs:545, 736`). Its default is false, and no data source sets it. **This explains the null `BatchCommand` in the diagnostic run** | [P], [R] |
| F-5 | The pre-P1-D.1 commit path, `NpgsqlTransaction.CommitAsync`, runs under `StartUserAction` with no command, so its read and write timeout is `Settings.CommandTimeout` (`NpgsqlTransaction.cs:126-137`, `NpgsqlConnector.cs:2920-2921`), and a provider cancel is attempted on timeout. **The command timeout bounded the commit before P1-D.1 as well** | [P] |
| F-6 | On a read timeout the provider sends one cancel request, then waits `CancellationTimeout` more (0 means no limit, a negative value skips the wait). If that wait also expires it **breaks the connection** (`NpgsqlReadBuffer.cs:150-178, 333-362`) | [P] |
| F-7 | A `57014` that arrives after the provider's own cancel is converted to `NpgsqlException(inner TimeoutException)` and the connection is **not** broken (`NpgsqlConnector.cs:1809-1819`) | [P] |
| F-8 | A server error breaks the connection immediately only for SQLSTATE classes 53, 58, F0, XX and 57P01, 57P02, 57P03 (`PostgresErrorCodes.cs:468-477`). Any other error is thrown after ReadyForQuery was read. An error not followed by ReadyForQuery (the server closed the socket) surfaces after the I/O failure broke the connection (`NpgsqlConnector.cs:1772-1786, 1826-1831`). A broken connection's `FullState` is `Broken` (`:2551`) | [P] |
| F-9 | `NpgsqlBatch.Timeout` is the batch's own command timeout (`NpgsqlBatch.cs:24-28`), so the commit batch can carry its own bound | [P], [R] |
| F-10 | Disposing a provider transaction rolls it back if it is still open, does nothing if it is completed, and **swallows** a rollback failure (`NpgsqlTransaction.cs:336-366`). When a connection returns to the pool, the provider rolls back a transaction that is still open or failed, then resets the session with `DISCARD ALL`, or with a sequence that includes `RESET ALL` (`NpgsqlConnector.cs:2689-2722, 2755-2784`) | [P] |
| F-11 | Defaults: `CommandTimeout` 30 s, `CancellationTimeout` 2000 ms, `Timeout` 15 s, `KeepAlive` 0, `TcpKeepAlive` false, `MaxPoolSize` 100, `IncludeFailedBatchedCommand` false. `InternalCommandTimeout` is obsolete ("no longer needed and does nothing") | [R] |
| F-12 | `NpgsqlTransaction.IsCompleted`, `NpgsqlConnection.Connector` and the connector's transaction status are internal. **No public API exposes the transaction state** | [R], [P] |
| F-42 | **A broken connection takes its pool with it.** When a connection breaks on an I/O or timeout failure, or on a critical server error, the provider marks the database offline and clears the data source's pool (`NpgsqlConnector.cs:2519-2526`) | [P] |
| F-43 | A failure or timeout while **writing** always breaks the connection (`NpgsqlWriteBuffer.cs:175-183, 230, 268`) | [P] |
| F-44 | `Options` is sent as the startup `options` parameter. When the connection string has none, the provider uses the `PGOPTIONS` environment variable (`NpgsqlConnector.cs:902-904`). Today an environment variable can therefore set session parameters for every data source | [P] |
| F-45 | `PostgresException.InvariantSeverity` is the severity "not localized"; `Severity` can be localized (`PostgresException.cs:242-252`) | [P] |
| F-46 | `NpgsqlOperationInProgressException` derives from `NpgsqlException`: a client-side refusal at execute is a provider exception, not a server error | [P] |

**Workstream A**

| # | Finding | Kind | Label |
|---|---|---|---|
| F-13 | Control plane, raw `ROLLBACK` then `BEGIN`: reported as committed, the write is lost. The test uses an `Unscoped` transaction | open risk (`KnownRisk-ControlPlaneReplacedTransaction`) | [E] main CI |
| F-14 | Both executors, raw `ROLLBACK` alone: the commit step fails, nothing is committed | mitigation (by the provider, F-2) | [E] `ControlPlaneVerifiedCommitTests` T18, `TenantAbortedTransactionTests` |
| F-15 | The tenant executor has the same exposure as F-13, by F-1 to F-3. The transaction-local scope is gone in the replacement transaction, so later tenant writes fail RLS and disqualify the transaction. A replacement that is the last thing the work does still reports success with the work lost | hardening | [H] |
| F-16 | A raw `COMMIT` alone makes the commit step fail (F-2) although the earlier work **is durable**: a false failure. A raw `COMMIT` then `BEGIN` commits the earlier work prematurely; the reported outcome then describes only the later part | hardening | [H] |
| F-17 | A later tenant adoption re-applies the scope in whatever transaction is current. After a replacement it would therefore scope the replacement transaction, and that context's writes could commit while the earlier work was lost | hardening (a design constraint for any marker) | [S] |
| F-18 | No production code path issues transaction control behind an executor. This rests on the two development-time controls of §2.1 | mitigation (development time only) | [S] |
| F-19 | Server-side code cannot end the executor's transaction: "If CALL is executed in a transaction block, then the called procedure cannot execute transaction control statements", and the same for `DO` | mitigation | [D] |
| F-20 | No deferrable constraint or constraint trigger exists in the production schema. Today a COMMIT has no user-level work before its commit record | fact | [S] |
| F-47 | **Savepoints are outside every control.** The lifecycle-owner test does not match EF's `CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint` or the provider's `Save` and `Release` (`BackendStandardsTests.cs:139-152`). `TenantScopeInterceptor` overrides no savepoint hook, and the control plane has no transaction interceptor. Work could roll back part of an executor's transaction, including another joined operation's writes, or make an aborted transaction usable again, and the commit would report success. No production code uses savepoints | hardening (a gap that predates this work; found by the architect review) | the gap [S]; the outcome [H] |
| F-48 | The tenant pipeline commits every successful result, also when no context ever adopted the transaction (`TenantUnitOfWork.cs:76-80`). Such a transaction never sends a scope statement | design constraint for the marker (found by the architect review) | [S] |
| F-49 | In an aborted transaction PostgreSQL runs nothing but transaction control (25P02). **No setting can be read there, so ownership cannot be verified in an aborted transaction** | limit of any marker | [E] for 25P02 (existing refusal tests); the conclusion follows |
| F-50 | The executors verify nothing on a rollback outcome or an exception: they call the provider's rollback (`TenantUnitOfWorkImpl.cs:211-227`, `ControlPlaneTransaction.cs:127-138`). A refused commit on the tenant plane says "it was rolled back, not committed" (`TenantUnitOfWorkImpl.cs:61`) | constraint: see I-5 (found by the architect review) | [S] |

**Workstream B**

| # | Finding | Kind | Label |
|---|---|---|---|
| F-21 | After a COMMIT that failed at the server, both executors call the provider's rollback on a transaction the server already ended. It throws, and an **error-level** cleanup event is logged for an expected situation (41002 observed; 41001 by code reading) | correction (misleading operational signal) | [E] run 47370249725 TC-02, TC-04, TC-05, TC-06; control plane [S] |
| F-22 | The tenant `EndedByServer` branch depends on F-4's attribution, which is off. It was not reached in the tested cases | correction (attribution-dependent code) | [E] same run; cause [P] |
| F-23 | The cleanup event has the same signature whether the server ended the transaction, the connection died, or the transaction was ended behind the executor. An operator cannot tell them apart | correction | [E]/[S] |
| F-24 | No false success in any tested failure case | fact | [E] same run |

**Workstream C**

| # | Finding | Kind | Label |
|---|---|---|---|
| F-25 | No timeout, pool size, keepalive or host shutdown setting is pinned in production code, except a 5 s `CommandTimeout` on the lease verifier and a transaction-local 5 s `lock_timeout` for idempotency reservations. No server-side timeout exists anywhere | operational | [S] |
| F-26 | **M-1 is not shown to be a P1-D.1 regression.** By F-5 the same command timeout governed the commit before P1-D.1. No baseline run exists, so this is source inspection, not an executed comparison | fact for the M-1 record | [P] |
| F-27 | The bootstrap script and two tests forbid role-level settings (`pg_db_role_setting` must be empty). `ALTER ROLE … SET statement_timeout` is therefore not available without changing them | constraint | [S] |
| F-28 | Settings given at session start "constitute defaults for the life of the session, but do not affect other sessions". `RESET` restores "the value that the parameter would have had, if no SET had ever been issued". The provider's pool reset is `DISCARD ALL` or a sequence with `RESET ALL` (F-10), and it sends `Options` as the startup options (F-44). Session defaults given there should therefore survive the pool reset. Which value wins when an option is given twice is not documented | executed: DX-06a (§6) | [D], [P]; the end-to-end result and the precedence [E] run 47415408153 |
| F-29 | **Corrected by DX-06b: `statement_timeout` does not act on the commit step.** Executed for one shape: a COMMIT held in a deferred trigger for 15 s under a 1.5 s `statement_timeout` was not ended, and it committed when released. In general, by PostgreSQL's source: `finish_xact_command()` disables the statement timeout before it calls `CommitTransactionCommand()`, which runs the deferred triggers and writes the commit record. With F-20, a production COMMIT is bounded only by the client-side commit bound and by `transaction_timeout` | constraint | the shape [E] run 47415408153; the general statement [G] |
| F-30 | Two data sources in the API process and three in the Worker, each with the provider's default pool of 100, against a server default of 100 connections | operational | [S], [R]; server default [H] |
| F-31 | ADR-014 says the lease verifier "is bounded by `statement_timeout`". The code uses a client-side `CommandTimeout = 5` and no `statement_timeout` | out of scope, reported (§4.3) | [S] |

**Workstream D**

| # | Finding | Kind | Label |
|---|---|---|---|
| F-32 | Tenant idempotency: the reservation, the effect, the outbox rows and the receipt are written in **one** transaction with one commit. An applied COMMIT whose acknowledgement is lost therefore leaves a completed row; the same key with the same payload within 24 h replays | mitigation | [S] |
| F-33 | That path has never been executed. ADR-014's acceptance line "A commit followed by an exception never runs the effect twice" has no test that produces it | research (DX-07) | [S] |
| F-34 | Not covered by design: a different key, a retry after the 24 h window, and the same key with a different payload (409 `IDEMPOTENCY_CONFLICT`, without saying the first attempt applied) | documented limit | [S] |
| F-35 | **No production command or endpoint uses idempotency yet**, and no module has a tenant command handler yet | fact | [S] |
| F-36 | Worker jobs are fenced. A `CompleteJob` commit that applied but reported a failure is reconciled as `AlreadyTerminal`; the inbox and the job key absorb redelivery | mitigation | [S]; redelivery [E] `JobRuntimeTests` |
| F-37 | Identity `Register`: a repeat after an applied commit finds the pending account and keeps its valid token. No second account, token or message; the same 200 | mitigation | [S] |
| F-38 | Identity `Resend`: a repeat within the 60 s cooldown changes nothing. A repeat after it is a new resend, bounded by the cap of 3 per 15 min | mitigation (bounded) | [S] |
| F-39 | Identity `VerifyEmail`: the data is safe (one activation; conditional update, trigger). The **answer** to a repeat after an applied activation is 400 `token/INVALID`, although the account is active with the first request's password | owner decision (§4.1 OD-8) | [S] |
| F-40 | An ambiguous commit reaches an HTTP caller as 500 `INTERNAL_ERROR`. On registration and resend only the issuing paths commit, so such a 500 can occur only there: a fault-dependent enumeration signal | input to I01-T03, not solved here | [S]; the signal is [H] |
| F-41 | No automatic retry exists in `src/` around a tenant or control-plane transaction; provider retries are banned by tests | mitigation | [S] |

### 2.3 Invariants

The design preserves or establishes these. "Conflict" names where a candidate cannot satisfy one; such conflicts are
owner decisions (§4.1), not silent changes.

| # | Invariant | Source |
|---|---|---|
| I-1 | No false success for aborted or uncommitted work | ADR-015 A4.6; standards §10; P1-D, P1-D.1 |
| I-2 | No cross-tenant data access; scope stays transaction-local and fail closed | ADR-013; Database Design §02 |
| I-3 | Default-deny authorization; nothing here changes an authorization decision | CLAUDE.md invariants |
| I-4 | Only the executor begins, commits or rolls back its transaction | standards §10; lifecycle-owner test |
| I-5 | A transaction ended or replaced behind an executor, or committed prematurely, is never reported as a normal outcome. **The recommended design meets this on the commit path of a transaction that is not aborted (I-5a). It does not meet it on rollback, exception and aborted paths, or for savepoints (I-5b): see the conflicts below** | the owner's invariant 5; I-5a would close `KnownRisk-ControlPlaneReplacedTransaction` |
| I-6 | ADR-015 A4.6, owner amendment: "The intended invariant stands: a started commit is never cancelled or abandoned." **Implemented today, and preserved here, is the narrower form:** request cancellation never cancels a started commit. The wider form is the subject of OD-5 | P1-E; ADR-015 A4.6 |
| I-7 | An ambiguous commit is never reported or classified as a confirmed rollback, or as "not applied" | ADR-015 A4.6 owner amendment |
| I-8 | No blind retry of a potentially applied effect (definition in §2.7.1) | ADR-015 A4.6 owner amendment; ADR-013 |
| I-9 | Cleanup never replaces the original failure or a confirmed success | standards §10 |
| I-10 | A context or connection that may be poisoned is never reused | P1-D §17–§18 |
| I-11 | Structured awaiting and the existing concurrency guarantees (leases, admission, flow ownership) are unchanged | P1-D §19 |
| I-12 | Least-privilege roles and RLS: no new grant, role setting, function or policy | ADR-016; bootstrap script |
| I-13 | The existing round-trip guarantees stay: one round trip at commit; no executor round trip of its own at begin | ADR-015 A4.6; P1-D.1 |
| I-14 | No timing-equalization operation (delay, jitter, dummy work) | ADR-015 A4.13 |
| I-15 | I01-T03 stays open | ADR-015 A4.13 |
| I-16 | No SQL text, parameter, token, email address, PII or customer data in logs | CLAUDE.md; data boundaries |
| I-17 | No unapproved schema, API, grant, RLS or dependency change | the brief; CLAUDE.md |
| I-18 | Outcome claims are exact: "committed", "not committed" and "unknown" are distinct, and a claim is made only when the server's answer proves it | new (workstream B) |
| I-19 | A started commit is bounded: it cannot hold a request, a connection or a pool slot without limit | new (workstream C); it conflicts with the wider form of I-6 |

**Conflicts found:**
- **I-5 against I-13**, for `Unscoped` control-plane transactions only. Detecting a replacement needs a server-side
  reference set **before** the replacement. An `Unscoped` transaction has no statement of its own at begin, so the
  reference costs one round trip there. Decision OD-4.
- **I-19 against the wider form of I-6** ("never cancelled or abandoned"). Every bound either cancels a started
  commit that is still before its commit record, or abandons one that may apply later. Transport loss abandons one
  whatever is configured. §2.6.4 item 5 lists each way. Decision OD-5.
- **I-5 on paths that do not commit.** The ownership check runs in the commit batch. After a premature `COMMIT`
  behind the executor, a later rollback outcome, exception or aborted transaction is still reported as a rollback or
  a refusal, while the earlier work is durable. On an aborted transaction no check is possible at all (F-49).
  Decision OD-11.
- **I-5 and I-1 for savepoints** (F-47): a partial rollback behind the executor is not detected by any candidate. The
  design adds development-time prevention only. Listed for the owner under OD-11.

### 2.4 Workstream A: transaction ownership integrity

#### 2.4.1 Lifecycle paths today

| Path | Tenant | Control plane | Reported outcome is |
|---|---|---|---|
| Raw `ROLLBACK` | commit step fails; nothing committed [E] | the same [E] | true, but unclassified: a generic provider failure plus a cleanup event |
| Raw `COMMIT` | commit step fails; earlier work durable [H] | the same [H] | **false failure** |
| `ROLLBACK`, then `BEGIN` | later writes fail RLS; a trailing replacement reports success with the work lost [H] | reported committed, work lost [E] | **false success** |
| `COMMIT`, then `BEGIN` | earlier work durable; the outcome covers the later part only [H] | the same [H] | **partial commit**; a reported rollback can hide durable effects |
| A premature `COMMIT`, then a rollback outcome, an exception or an aborted transaction | reported as a rollback or a refusal ("rolled back, not committed"); the earlier work is durable (F-50) [H] | the same [H] | **false rollback** |
| Savepoint, then a partial rollback | not detected; reported as committed without the rolled-back part (F-47) [H] | the same [H] | **false success** for the lost part |
| Provider or EF lifecycle API | commit, rollback, begin, adopt and enlist calls are blocked at development time by the lifecycle-owner test [S]; savepoint calls are not (F-47). At runtime the same object returns (F-3), so the outcomes equal the raw paths [H] | the same | as the raw paths |
| Connection closed, or closed and reopened, by the work | the open transaction is rolled back on close (F-10); the provider refuses later EF commands and the commit batch (F-1, F-2) [H] | the same; a raw command on a reopened connection would run outside any transaction [H] | a failure, unclassified; no test exists (TA-23) |
| Stale references | generation marker and flow ownership reject them [E] P1-D | contexts are detached at the end; the guard requires the active transaction [S] | fail closed |
| Nested and joined | leases; the atomic claim [E] P1-D | the atomic claim [E] | fail closed |
| Unawaited work at the outcome | `Quiesce` disqualifies the transaction [E] P1-D | **convention only** (structured awaiting) [S] | tenant: fail closed. Control plane: unchanged, see §2.9 |

**Prevention, detection, containment, recovery.** These are different properties, and no candidate gives all four:
- **prevention** stops the statement from running;
- **detection** notices that it ran;
- **containment** stops further work from committing after it;
- **recovery** would undo a premature COMMIT's effects. **Nothing can.** A premature COMMIT is durable when it
  returns. Detecting it afterwards does not reverse it.

#### 2.4.2 Alternatives

| | A0 status quo | A1 constant screen (dev time) | A2 runtime text screen | A3 ownership marker | A4 PostgreSQL identity | A5 provider state |
|---|---|---|---|---|---|---|
| What it is | the two controls of §2.1 | an architecture test that fails when a SQL string constant in production assemblies starts a statement with transaction control or a session reset | both command interceptors refuse such a command text before it runs | a transaction-local setting holding a per-transaction random value, set once; the commit probe makes PostgreSQL fail, and so skip the COMMIT, when it differs | compare a transaction ID, virtual ID or start timestamp at begin and at commit | check the provider's transaction state before commit |
| Detects replacement | no | no (prevents some) | no (prevents some) | **yes**, every path, raw or API | yes | **no**: the state is identical after `ROLLBACK`+`BEGIN` (F-1), and not public (F-12) |
| Detects a premature COMMIT | no | no (prevents some) | no (prevents some) | yes, at the commit boundary | yes, at the commit boundary | only "ended, not restarted" (already F-2) |
| Is detection too late | n/a | n/a (prevention) | n/a (prevention) | **late for a premature COMMIT** (already durable); in time for the replacement's own commit | the same | the same |
| Where detection applies | n/a | n/a | every EF command | **the commit path of a transaction that is not aborted.** Not a rollback outcome, an exception or an aborted transaction (F-49, F-50), unless the rollback is also probed (§2.4.3 item 5) | the same | n/a |
| Permissions, isolation | none | none | none | a custom `app.*` setting, as today's scope settings: no grant [D]. RLS does not read it | `pg_locks` is readable by default; a transaction ID needs none | none |
| Abort and connection loss | n/a | n/a | n/a | an aborted transaction still fails with 25P02 first; connection loss is unchanged | the same | n/a |
| PostgreSQL and Npgsql | n/a | n/a | relies on EF text reaching the interceptor | plain SQL; one extra bind parameter | `pg_current_xact_id()` forces an ID; `…_if_assigned()` is NULL at begin, so it cannot be a begin reference [D] | needs internals: rejected |
| Extra commands, round trips | 0 | 0 (test time) | 0 (CPU per command) | **0 where the executor already sends a statement at begin**; +1 for `Unscoped` control-plane transactions | a statement at begin and one at commit; +1 at begin as for A3 | 0 |
| Read-only transactions, ID allocation | n/a | n/a | n/a | **no transaction ID is allocated** | a forced ID makes a read-only transaction write a commit record; the virtual ID avoids that but reads `pg_locks` on the hot path | n/a |
| Pool | n/a | n/a | n/a | transaction-local; gone at the end, and reset on return [D] | none | none |
| Testability | exists | simple, with a planted control | needs a statement splitter and false-positive cases (`CASE … END`) | deterministic integration tests per path | deterministic | n/a |
| Complexity | none | low | medium, and heuristic | low to medium | medium | n/a |
| What it leaves | F-13, F-15, F-16 at runtime | dynamic SQL; API calls made by reflection | commands that bypass EF; dynamic splitting errors | a premature COMMIT's effects; **a premature COMMIT followed by a rollback or an abort; savepoint rollbacks (F-47)**; deliberate marker forgery (out of the threat model) | the same, at higher cost | everything |

Also rejected: a savepoint as marker (it forces subtransactions for all later writes) and a transaction-scoped advisory
lock (it needs `pg_locks` to verify).

**Threat model for A.** The subject is a programming error in in-process code: transaction control sent through raw
SQL or a lifecycle API. Code that deliberately copies the marker into a new transaction is not an error, and no
in-session mechanism can stop it: such code can also set the tenant scope.

#### 2.4.3 Recommended for A (not approved)

"Ownership marker" below means the new server-side setting. It is unrelated to the existing in-process `ScopeMarker`.

1. **Detection and containment at the commit: the ownership marker (A3)**, on the tenant executor and on `ForUser`
   control-plane transactions, at **no extra round trip**:
   - **Established once per transaction**, inside the statement the transaction already sends at begin: the tenant's
     first scope statement, and the control plane's `set_config('app.user_id', …)`. The value is a fresh random value
     per transaction, sent as a bind parameter. It is not derived from a tenant, user or request, and it is not a
     secret.
   - **Recorded as established only after that statement succeeded.** A transaction that never established it (a
     tenant transaction no context adopted, F-48) commits with today's probe. No command of the executor ran in it,
     so there is nothing to verify.
   - **Never re-established** by a later adoption (F-17). Later adoptions send today's scope statement unchanged.
   - **Verified by the commit probe**, in the existing pipelined batch: the probe becomes a constant, parameterized
     expression that raises a server error when the setting differs from the expected value. PostgreSQL then discards
     the COMMIT [D]. Reference candidate, to be fixed and negative-controlled at implementation:
     `SELECT 1 / (current_setting('<marker>', true) IS NOT DISTINCT FROM $1)::int`.
   - **Outcome on a mismatch:** the commit is refused as an **ownership violation**. The message says the
     transaction was ended or replaced behind the executor and that **the effects of the earlier work are unknown**.
     It never says "rolled back". Whatever transaction is open is rolled back by disposal (§2.5.3).
   - **A transaction ended and not restarted** (F-2) gets the same classification, from the structural fact that the
     commit batch could not even be constructed while the connection is open (§2.5.2 rule 7).
2. **What the marker covers, and what it does not:**
   - **covered:** every commit outcome of a transaction that is not aborted. A replaced transaction, or one ended
     behind the executor, is never reported as committed;
   - **not covered:** a rollback outcome, an exception, and an aborted transaction (F-49, F-50). After a premature
     `COMMIT`, these still end as a rollback or a refusal while the earlier work is durable;
   - **not covered:** a partial rollback through a savepoint (F-47). The marker is set before any savepoint the work
     could create, so it survives one.
3. **Two zero-cost corrections on the paths that do not commit:**
   - a **rollback that the provider refuses client-side** while the connection is open (the transaction is no longer
     active, F-1) is an ownership violation, not a cleanup failure;
   - **the wording of rollback and refusal claims** describes the executor's own transaction only ("this transaction
     was not committed by the executor"), never "all work was rolled back".
4. **Prevention at development time**, added to the existing two controls:
   - **the constant screen (A1):** transaction control (`BEGIN`, `START TRANSACTION`, `COMMIT`, `END`, `ROLLBACK`,
     `ABORT`, `… AND CHAIN`, `PREPARE TRANSACTION`), savepoints (`SAVEPOINT`, `ROLLBACK TO`, `RELEASE`), session resets
     (`RESET ALL`, `DISCARD`, `SET ROLE`, `SET SESSION AUTHORIZATION`) and a session `SET` of the pinned timeouts. The
     executors' own `COMMIT` is allow-listed; a planted constant is the negative control;
   - **the lifecycle-owner test extended to the savepoint APIs** (F-47), with a planted call as the negative control.
5. **Rollback paths: owner decision OD-11.** The options:
   - **R-a (recommended):** items 2 and 3 as they stand. The limitation is recorded: after a premature `COMMIT`, a
     rollback outcome or an abort is not detected. It stays prevented at development time only.
   - **R-b:** also pipeline the marker probe before `ROLLBACK`, for a transaction the executor does not know to be
     aborted. It is still one round trip there, and it covers rollback outcomes and exceptions. It cannot cover an
     aborted transaction (F-49), where the probe fails first and the rollback then needs a second round trip. It adds
     a raw batch per executor and changes every rollback of a transaction that carries the marker. On Identity that
     is the non-issuing `ForUser` path of registration and resend; the rollback-only `Unscoped` lookups stay as they
     are. For I01-T03 the effect is to make those rollback paths look more like the committing ones, in the same
     round trip. It is an I01-T03 input either way.
   - **Why R-a:** the marker's purpose, no false success, holds either way; R-b changes every marked rollback to
     narrow a case that needs a premature `COMMIT` first; and neither option covers the aborted case.
6. **`Unscoped` control-plane transactions: owner decision OD-4.** The options:
   - **U1:** a marker statement at begin for every `Unscoped` transaction: +1 round trip each, including the
     registration and resend lookups.
   - **U2:** no marker for `Unscoped`. The known risk stays open for them (today: `VerifyEmail`, the activation).
   - **U3 (recommended):** `Unscoped` transactions that the caller declares rollback-only carry no marker, and the
     executor refuses a commit outcome from them. Only `Unscoped` transactions that may commit pay the round trip.
     Today that is `VerifyEmail` only; the lookups of `Register` and `Resend` always roll back [S] and stay unchanged.
   - U1 and U3 add a round trip at begin, which ADR-015 A4.6 does not allow today, so both need its amendment. Neither
     pads or equalizes timing (I-14). U3 leaves the registration path's round trips unchanged; I01-T03 stays open.
7. **Not recommended now: the runtime text screen (A2).** It is the only candidate that could stop a premature COMMIT
   or a raw savepoint before it runs, but it is heuristic and adds per-command parsing. Reconsider it if the marker
   ever fires in operation, or if OD-11's limitation is not acceptable.

**What stays true after A:** a premature COMMIT's effects are not reversed. On a commit path they are detected at the
commit boundary, reported as an ownership violation with unknown effects, and logged for an operator. On the other
paths they are not detected (item 2).

### 2.5 Workstream B: outcome classification and operational logging

#### 2.5.1 Principle

The classification uses only facts that do not depend on which batch command an error is attributed to:

- **Phase:** which step the executor was in. It knows structurally whether the commit batch was constructed, and
  whether its execution was started. **"Execution started" means the executor invoked the batch's execute call.**
  Immediately before that call it checks the connection's state.
- **Kind of failure:** a server error (with its SQLSTATE and severity), a provider I/O or timeout failure, or a
  client-side refusal.
- **Session state after the failure:** whether the connection is still open (public `NpgsqlConnection.FullState`).
- **Severity:** `FATAL` or `PANIC` always counts as a lost session, as a second, independent signal. It is read from
  `InvariantSeverity`, which is not localized (F-45).

**The load-bearing rule:** a failed commit batch proves "this COMMIT did not apply" **only** when the server reported
an error and the session survived. Reasoning: the batch is one pipeline ended by one Sync; after an error the server
"reads and discards messages until a Sync is reached" [D]; the provider throws such an error only after it read
ReadyForQuery (F-8). So either the probe failed and the COMMIT was discarded, or the COMMIT itself failed. That a
failed COMMIT never leaves its transaction committed is [H] (PostgreSQL internals), supported for two shapes by [E]
TC-02 and TC-06. Everything else is **ambiguous**.

**Scope of every claim:** a class describes the executor's own transaction and its **database** effects. It says
nothing about work a premature `COMMIT` made durable earlier (I-5b), and nothing about an external effect performed
inside the transaction, which ADR-016 governs.

#### 2.5.2 Classes and rules

No new public result type and no new exception hierarchy. The class is an **internal** value used for the log event
and for choosing among existing behaviours. Callers observe what they observe today unless stated.

| # | Class | Rule (attribution-free) | COMMIT applied? | Caller observes |
|---|---|---|---|---|
| 1 | Confirmed commit | the commit batch returned | yes | the work's value |
| 2 | Confirmed rollback | a rollback outcome, or a failure before the commit batch; the explicit rollback succeeded | no | the value (rollback outcome) or the original exception |
| 3 | Aborted-transaction refusal | a failed command was recorded, or the batch failed with 25P02 and the session survived | no | `InvalidOperationException`, the existing refusal messages, reworded per §2.4.3 item 3 |
| 4 | Server-rejected commit | execution started and failed with any other server error of severity `ERROR`, or with the provider's timeout failure, **and the session survived** (F-7, F-8) | no | the provider's exception, unchanged |
| 5 | Connection loss before commit | a provider I/O failure, or a connection found not open, **before** execution of the commit batch started | no: the commit was never requested | the provider's exception; the rollback is implicit and unconfirmed |
| 6 | Ambiguous commit outcome | execution started and failed, and the session did **not** survive, or the severity is `FATAL` or `PANIC`. This includes every failure while writing the batch (F-43) | **unknown** | the provider's exception, unchanged. Never a rollback claim |
| 7 | Transaction ownership violation | the marker probe's violation signal with the session intact; or the commit batch could not be constructed while the connection is open; or the provider refused the executor's first rollback client-side, while the connection is open, on a transaction for which no commit batch was started | this batch: no. **Earlier effects: unknown** | `InvalidOperationException` with a distinct message |
| 8 | Cleanup failure after a known outcome | a protected cleanup step failed after the outcome was decided | as decided | nothing: the outcome stands (I-9) |
| 9 | Unknown or unsupported provider state | none of the rules matched. This includes any other failure of the execute call with the session intact, such as the provider's "operation in progress" refusal (F-46) | **unknown**; handled as class 6 if execution started, else as class 5 | the original exception |

Notes:
- **Order of evaluation** for a failed commit step: 7 (the batch could not be constructed), 5, then for a started
  execution 3, 7 (the probe's signal), 4, 6, and 9 for anything left. A rule that proves less never overrides one
  that proves more.
- **A rollback that fails** for any reason other than rule 7's third signal is not a class of its own: with the
  session lost it is class 5, with the session intact class 9. "Not committed" holds in both, because the commit
  was never requested or was refused.
- **Rule 4's timeout case** depends on provider behaviour: a provider timeout with the session intact means the
  server answered the provider's cancel with 57014 (F-7). The other timeout case, where the response never arrives
  and the provider breaks the connection (F-6), is class 6. **Both were executed (DX-02a, DX-02b, §6): the exception
  is identical in the two cases, and only the connection state tells them apart.** Fallback if a later provider
  version behaves differently: every provider timeout is class 6.
- **Rule 7's first signal** is a SQLSTATE produced by the executor's own probe. A deferred trigger could in theory
  raise the same SQLSTATE at COMMIT. Both mean "not committed"; only the label could then be the louder one. No
  production deferred trigger exists (F-20).
- **Rule 7's third signal is provider-dependent**, like rule 4's timeout case. The provider refuses a rollback before
  any I/O when its transaction is no longer active (`NpgsqlTransaction.cs:385-390`) [P].
  - **The exact signal:** the rollback throws `InvalidOperationException` itself, not a provider exception, while
    the connection's `FullState` is open. The type matters: an open connection can also carry the provider's
    "operation in progress" refusal (F-46) or a timeout the server answered, and neither is an ownership signal.
  - The implementation may instead take the signal from a check that does no I/O at all: assigning the transaction
    to a command, which the provider refuses for a completed transaction (F-2). TA-21 pins whichever is used.
  - **Fallback:** any other rollback failure on an open connection is class 9, never class 2.
  - **It applies only to the executor's first rollback call on a transaction for which it started no commit
    batch:** a rollback outcome, an exception from the work, or a refusal decided before the batch. There it takes
    precedence over classes 2 and 3. Example: after the work closed and reopened the connection (M32), EF commands
    fail, the transaction is refused before any batch, and that refusal's rollback is refused client-side: class 7.
  - **Any other refused rollback is class 9.** After a commit batch ran, the same refusal also follows a COMMIT the
    server rejected or cancelled (executed: DX-02a, DX-03a against DX-05d), so it proves nothing there.
  - This is the one place where the design interprets a provider exception type. §2.5.3 avoids the same
    interpretation after a failed commit, because there the call itself can be avoided; on a rollback path it cannot.
- **A contract refusal** (nesting, a second user in one scope, a commit outcome from a rollback-only transaction) is
  a programming error raised by the executor itself. The transaction is rolled back: class 2, with that exception.
- `IncludeFailedBatchedCommand` is **not** needed and stays off: no behaviour depends on attribution, and exceptions
  keep no reference to commands.

#### 2.5.3 Cleanup after a failed commit

- **Today** both executors call the provider's rollback after any failed commit, on a transaction whose state they
  cannot know. On a transaction the server already ended, or on a broken connection, that call throws, and an
  error-level cleanup event follows (F-21).
- **Proposed:** after a failed commit batch the executor does **not** call the provider's rollback API. It disposes
  the transaction and the connection through the existing protected steps. The provider rolls back a transaction that
  is still open and ignores one that already ended (F-10).
- **Kept:** the refusal path (class 3) still rolls back explicitly, because there the transaction is expected to be
  open and aborted, and the refusal message reports the rollback state. If the provider refuses that rollback, it is
  class 7 when no commit batch was started, and class 9 otherwise (§2.5.2).
- **Removed:** the tenant `EndedByServer` flag and its attribution filter (F-22).
- **Alternatives considered:** suppressing the event when the rollback throws `InvalidOperationException` on an open
  connection (it interprets a provider exception type); a state-independent raw `ROLLBACK` command (new inventory
  rows and a round trip). Disposal needs neither.
- **Cost:** a rollback failure inside the provider's disposal is swallowed by the provider (F-10) and does not
  reach the executor's cleanup event. "Not committed" still holds: the server's error already proved it, and the
  transaction ends either with the broken connection or, if the connection returns to the pool, with the provider's
  rollback on return (F-10).

#### 2.5.4 Logging

- **One outcome event per transaction that ended in class 3, 4, 5, 6, 7 or 9.** Classes 1 and 2 log nothing: a
  rollback outcome is normal, and an exception from the work propagates to the host as today. Proposed event IDs
  41004 (control plane) and 41005 (tenant), next to the existing 41001 to 41003.
- **A failed rollback is reported once, by the outcome event** (class 5, 7 or 9, with the rollback state), because
  the rollback is part of deciding the outcome. The cleanup events 41001 and 41002 no longer fire for the rollback
  step; they stay for the steps after the outcome (context reset, disposal).
- **Fields, all non-sensitive:** class; phase; exception type name; SQLSTATE (five characters); severity; session
  state after the failure (open or lost); rollback state where one exists.
- **Never logged:** message text of a server error, SQL text, parameters, the marker value, workspace or user
  identifiers, tokens, email addresses (I-16).
- **Proposed levels:**

  | Class | Level | Operator action |
  |---|---|---|
  | Ownership violation | Critical | a programming defect; effects unknown: reconcile the affected operation |
  | Ambiguous commit | Error | the outcome is unknown; callers repeat only through a repeat-safe path (§2.7) |
  | Unknown provider state | Error | as ambiguous; report the provider state |
  | Aborted-transaction refusal | Warning | work swallowed a database error |
  | Connection loss before commit | Warning | not committed |
  | Server-rejected commit | Information | not committed |
  | Cleanup failure | Error (41001, 41002 unchanged) | now only for genuine failures |

- **Genuine failures are not suppressed.** The change removes an event for a call the executor no longer makes; it
  does not filter an event.

### 2.6 Workstream C: timeout and resource protection

#### 2.6.1 Baseline against current behaviour

| | Before P1-D.1 (control plane), before P1-D (tenant) | Now |
|---|---|---|
| Commit call | `transaction.CommitAsync(CancellationToken.None)` | the batch `SELECT 1; COMMIT` with `CancellationToken.None` |
| Request token | never cancels a started commit | the same |
| Provider command timeout | applies: `Settings.CommandTimeout` (F-5) [P] | applies: the batch's command timeout [P] |
| Provider cancel on timeout | attempted (default) [P] | attempted [P] |
| Executed comparison | **none** | TC-06 only (tenant; a COMMIT held before its commit record) [E] |

**Conclusion:** by provider source inspection the same timeout bounded the commit before P1-D.1. M-1 is therefore not
characterized as a P1-D.1 regression. This is not an executed comparison; DX-01 would be one.

**M-1 stays Major, unresolved, and accepted for development only.** Nothing in this note is production risk
acceptance.

#### 2.6.2 What a timeout can and cannot do

- **Any** transport failure during COMMIT leaves the outcome unknown to the client. No setting removes that.
- A client-side timeout adds a second trigger for the same class: the response did not arrive in time.
- A **server-side** statement timeout ends a statement of the work with a definite answer while the session
  survives. **It does not act on the commit step** (F-29; corrected by DX-06b, §6). The first draft assumed it would
  end a COMMIT's work before its commit record.
- Therefore the design orders the bounds so that **the server answers first for the statements of the work**. The
  commit step is bounded by the client-side commit bound and by the server's transaction limit, and an expiry
  without a definite answer is what it is: an ambiguous outcome (class 6).
- **Every bound acts on a started commit in one of two ways.** It **cancels** a commit that is still before its
  commit record, with a definite answer, or it **abandons** a commit whose outcome then stays unknown. Neither is
  what the wider form of I-6 says. §2.6.4 item 5 lists them for the owner.

#### 2.6.3 Candidates

Symbols: **L** lock, **S** statement, **I** idle in transaction, **X** whole transaction, **C** client command,
**Cc** client commit bound, **K** cancel wait, **W** connect and pool wait, **H** host shutdown.

| Bound | Governs | Clock starts | Cancels the server operation | May the transaction already be committed | Caller observes | Cleanup; connection and pool | Outcome | Owner of the setting | Test |
|---|---|---|---|---|---|---|---|---|---|
| **L** `lock_timeout` | one lock wait | when the wait starts | yes: that statement (55P03) | no | a failed command | transaction aborted, refused, rolled back; connection reusable | confirmed | code (already used by F04) | exists (F04) |
| **S** `statement_timeout` | each statement of the work. **Not the commit step** (DX-06b) | "from the time a command arrives at the server" [D] | yes (57014) | no: it never acts on a commit | a failed command | as L | confirmed | code, as a session default | TC-03; TC-04 characterizes the commit step |
| **I** `idle_in_transaction_session_timeout` | gaps between statements inside a transaction | when the session goes idle in a transaction | terminates the session | no: no commit was requested | the next command fails | the server releases locks and the snapshot; the connection is discarded | confirmed (class 5) | code, as a session default | TC-05 |
| **X** `transaction_timeout` (PostgreSQL 17) | the whole transaction | at the transaction's start | terminates the session. **During the commit batch this abandons a started commit** | if it fires during the commit batch: **treated as unknown** (a `FATAL`) | the running command fails | as I | class 5 before the batch, class 6 during it | code, as a session default | TC-06, TB-16 |
| **C** Npgsql `CommandTimeout` | the client's wait for each read of a command | per read | sends one cancel request (F-6) | n/a for ordinary commands | provider timeout failure | intact if the server answered the cancel, else broken and discarded | confirmed for ordinary commands | code, pinned | TC-01 |
| **Cc** commit batch timeout (F-9) | the client's wait for the commit batch | per read | sends one cancel request. **It cancels a started commit that is still before its commit record** | **yes**, if the response is late or lost | provider timeout failure | as C | class 4 if the session survived, else class 6 | code, pinned; the value is an owner decision | TB-07, TB-08 |
| **K** Npgsql `CancellationTimeout` | the wait for the server's answer after a provider cancel | at the cancel | no. **On expiry a started commit is abandoned** | as Cc | as Cc | on expiry the connection is broken, **and the data source's pool is cleared** (F-42) | as Cc | code, pinned | TB-08 |
| **W** Npgsql `Timeout` | connect, and the wait for a pool slot | at the request | n/a | no: nothing began | a failure before BEGIN | none needed | confirmed | code, pinned | TC-10 |
| TCP keepalive | a dead peer | idle time on the socket | no | as a transport failure | provider I/O failure | broken, discarded | class 5 or 6 by phase | operations | not in CI |
| **H** host shutdown timeout | the graceful shutdown window | at the stop signal | no | a commit in flight completes, or the process ends first | the HTTP client sees a reset | process exit | ambiguous to the remote caller | code, pinned | TC-11 |
| Pool size per data source | concurrent connections per role and process | n/a | n/a | n/a | wait W, then a failure | n/a | confirmed | code default; the budget is operations' | TC-10 |

**`CommandTimeout` of zero for the commit** was considered and is **not recommended**: the client would never give up,
so a frozen server with a live socket pins the request, the connection and the pool slot without limit (against
I-19). It also needs TCP keepalive as a hard requirement, which code cannot guarantee. And it is not enough for the
wider form of I-6: X would also have to be kept off the commit batch, and transport loss abandons a commit
whatever is set (§2.6.4 item 5).

#### 2.6.4 Recommended for C (not approved)

1. **Pin the client-side settings in the three data-source factories**, as the five flags are pinned today, with a
   test for the effective values: `CommandTimeout`, `CancellationTimeout`, `Timeout`, the pool sizes.
2. **Server-side session defaults through the connection's startup options, forced in code:** `statement_timeout`,
   `idle_in_transaction_session_timeout` and `transaction_timeout`.
   - No infrastructure, role-setting or grant change (F-27), and the Migrator is unaffected (it builds no data
     source) [S].
   - **The factory appends its settings after any options the connection string carries.** The existing role check
     and its refusal tests (a preset role, a preset `app.workspace_id` or `app.user_id`) stay as they are. That the
     later value wins was executed (DX-06a); TC-13 keeps it true.
   - Forcing the options also closes the `PGOPTIONS` environment path (F-44).
   - A session-level `SET` of a pinned timeout inside the work would switch it off for that transaction. The constant
     screen covers it at development time, and the pool reset restores the default for the next user (TC-14).
   - That the values survive the pool reset was executed (DX-06a); TC-02 keeps it true.
   - Not compatible with transaction pooling in front of PostgreSQL (deferred, ADR-013); that would need a new
     decision.
3. **A finite commit bound Cc**, set on the commit batch (F-9).
4. **Ordering constraints.** The numbers are owner and operations decisions; the inequalities are the design:
   - `S < C`, with a margin for the server's answer to travel: the server ends a slow statement before the client
     gives up;
   - `Cc ≥ C`;
   - the **worst-case commit wait** stays below the worker's lease margin (`lease / 3`, 40 s by default): a commit
     is not awaited past the margin that ADR-016's accepted narrow risk assumes. The worst case is the larger of
     `Cc + W + K` and `Cc + 2W` (§7.2);
   - `H` is above the worst-case commit wait, with a margin: a graceful shutdown lets a commit in flight end or be
     classified;
   - `I` above the longest legitimate client-side gap inside a transaction; `X` above the longest legitimate
     transaction;
   - the sum of all pools of all processes stays below the server's connection limit minus a reserve.
   - The recommended values are in §7.2.
5. **The commit invariant (owner decision OD-5).** ADR-015 A4.6's intended invariant is "a started commit is never
   cancelled or abandoned". Under the recommended policy a started commit can be:

   | | By | When | Outcome |
   |---|---|---|---|
   | **cancelled** | the provider's cancel at Cc | the commit is still before its commit record (no such work exists in production today, F-20), and the server answers within K | definite: not committed (class 4). Executed: DX-02a |
   | **abandoned** | the provider, at the worst-case commit wait (`Cc + W + K`, or `Cc + 2W` when the cancel cannot be delivered) | no answer arrived | unknown (class 6); the connection is broken and the pool cleared (F-42). Executed with an applied COMMIT: DX-02b |
   | **abandoned** | the server's X | the transaction exceeded X during the commit batch | unknown by rule (class 6). Executed before the commit record: DX-06d, nothing committed |
   | not affected | the server's S | S never acts on the commit step (DX-06b) | n/a |
   | **abandoned** | transport loss | at any time; **no setting prevents it** | unknown (class 6) |
   | **abandoned** | the host, at H | the process stops before the commit answered | unknown to the remote caller |
   | never cancelled | the request token | unchanged | n/a |

   The alternatives:
   - **OD-5a (recommended): restate the invariant to what can be guaranteed.** The request token never cancels a
     started commit. The executor waits for it up to the commit bound and the provider's cancel handling. A commit
     still before its commit record may be ended by the provider's cancel request at that bound, with a definite
     "not committed". Otherwise an expired bound, a session the server ended, or a lost transport gives an
     **ambiguous** outcome: a failure that may have been applied, never a rollback, never retried by the executor.
     *Cost:* the wider wording is given up; a caller can receive a failure for work that applied.
   - **OD-5b: keep "never cancelled".** Cc = 0 (no client timer, so no provider cancel), and X kept off the commit
     batch. *Cost:* nothing bounds a frozen server with a live socket (against I-19); TCP keepalive becomes a hard
     requirement that code cannot guarantee; "never abandoned" still fails on transport loss and at host shutdown.
   - **OD-5c: a middle form.** Keep X off the commit batch but keep the finite Cc. *Cost:* a mechanism that is not
     verified, for little gain: X is longer than the commit bound unless the transaction was already long.
   - **In no alternative is "never abandoned" achievable**, because transport loss abandons a commit by nature.
   - **OD-5b and OD-5c have no verified mechanism** [H]: whether X can be switched off for a transaction already
     running is not verified for PostgreSQL 17. OD-5a does not need one. (S needs no mechanism: it never acts on the
     commit step, DX-06b.)
   - **Owner decision (2026-12-04): OD-5a in principle** (§4.4). The exact ADR wording is proposed in §7.1.
6. **The P1-D requirements:**
   - *server-side transaction timeout policy:* items 2 and 4;
   - *abandoned-connection recovery:* with S and X, a command of an abandoned generation that is blocked ends within
     the bound, and the existing `ReleaseAfterLastCommand` then releases the connection [S]. **Residual:** a reader
     nobody reads leaves its pool slot occupied until the process ends, while the server side is reclaimed after I or
     X [H]. Each such event is already logged (41003);
   - *pool exhaustion assessment:* explicit pool sizes, the budget rule above, and W as the bounded failure before
     BEGIN. The budget itself needs deployment facts this repository does not hold.

### 2.7 Workstream D: ambiguous commits and retry safety

#### 2.7.1 Definitions

- **Ambiguous commit:** the executor started the commit batch and cannot prove from the server's answer whether the
  COMMIT applied (class 6 or 9).
- **Blind retry:** running an operation's effect again after an attempt whose outcome is not confirmed as "not
  applied", **without** a durable server-side mechanism that makes the second run a no-op or an exact replay if the
  first one applied.
- **Blind, in DocRelay:**
  - an executor, behaviour, handler or endpoint that re-runs a transaction after an exception;
  - a provider or EF execution strategy;
  - a client or operator that resubmits a write with a **new** idempotency key, or with none;
  - a worker that re-runs a job's effect outside the fenced `CompleteJob` path.
- **Not blind:**
  - the same idempotency key and payload within the replay window (F-32);
  - a fenced job redelivery (F-36);
  - an operation whose repeat is decided from committed state under a lock (F-37, F-38);
  - a write guarded by `If-Match` (the contract: a repeat after an applied change fails the precondition);
  - a repeat after a **confirmed** not-applied outcome (classes 2 to 5). The executor still never repeats it itself.
    These classes cover the executor's own transaction and database effects only (§2.5.1): they do not hold after
    a premature `COMMIT` behind the executor (I-5b), or for an external effect inside the transaction (ADR-016).

#### 2.7.2 Tenant idempotency (F04) case by case [S]

| Case | Behaviour | Safe |
|---|---|---|
| Effect and receipt commit, acknowledgement lost | the row is committed with its receipt | yes |
| Same key, same payload, within 24 h | `Replay`; the handler's replay path; no second effect | yes; not executed (DX-07) |
| Concurrent duplicate while the first commit is in flight | blocks up to the 5 s lock timeout, then 409 `OPERATION_IN_PROGRESS`, or replays once the first commits | yes [E] U5 for the concurrent case |
| The earlier outcome is unknown and the first attempt rolled back | no row; the retry reserves and runs once | yes [E] U8, U11 |
| Same key, different payload | 409 `IDEMPOTENCY_CONFLICT`; the client is not told the first attempt applied | no duplicate; a documented limit |
| A different key, or after expiry | a new reservation; **the effect runs again** | **no**: this is a blind retry |

#### 2.7.3 Control-plane Identity operations [S]

| Operation | Protection today | Repeat after an applied commit | New mechanism needed |
|---|---|---|---|
| Register, new email | unique normalized email; account and token row locks; issuance policy | finds the pending account, keeps the valid token; 200; nothing new | no |
| Register, pending or confirmed email | the same; these paths roll back unless they issue | the same answer | no |
| Resend | cooldown and cap under the account lock, on the database clock | within 60 s: nothing new. Later: a new resend, bounded by the cap | no |
| Token issuance and rotation | one token row per account; update guarded by the previous value | covered by Register and Resend | no |
| Outbound email staging | in the issuing transaction; one row per issuance; duplicates bounded by the issuance policy only | never separate from its token | no |
| VerifyEmail | account and token locks; single-use consumption; conditional activation; trigger | data unchanged; **answer 400 `token/INVALID`** (F-39) | owner decision OD-8; not a P1-D.2 change |

**A generic control-plane idempotency store is not needed** for these operations. The relay that sends the staged
email is I01-T04 and not on main.

#### 2.7.4 Recommended for D (not approved)

1. **No new mechanism, type or contract.** The existing protections cover the operations that exist.
2. **Write the rule down** in the backend standards: the definitions above, the executor never retries, and every new
   write operation states its repeat behaviour after an applied commit whose acknowledgement was lost.
3. **Prove the two unexecuted claims** as normal passing tests: F04 replay after acknowledgement loss, and the
   control-plane executor's applied-but-failed commit. They are redesigned from the diagnostic's technique, not copied
   from its branch.
4. **Keep 500 for an ambiguous outcome.** A distinct public error code is a contract change and is not proposed.
5. **Considered and not recommended now:** resolving an ambiguous commit inside the executor with `pg_xact_status`
   ("to determine whether their transaction committed or aborted after the application and database server become
   disconnected while a COMMIT is in progress" [D]). It needs the transaction ID captured by the probe and a second
   connection on the failure path. It is the natural next step if ambiguous outcomes prove frequent.

### 2.8 Failure-mode table (recommended design)

| # | Situation | Executor does | Caller is told | Durable state | Class |
|---|---|---|---|---|---|
| M1 | Healthy commit | marker verified, COMMIT in the same round trip | the value | committed | 1 |
| M2 | A command failed; the work swallowed it | refuses; explicit rollback | refusal | none | 3 |
| M3 | A reader failed mid-stream; the work swallowed it | the probe fails with 25P02 | refusal | none | 3 |
| M4 | Raw `ROLLBACK`, then `BEGIN`, then a commit outcome | the probe's violation signal; COMMIT discarded; disposal rolls back | ownership violation | none | 7 |
| M5 | As M4, then another tenant context joins and writes | that context scopes the replacement; the marker is not re-established; the probe fails | ownership violation | none | 7 |
| M6 | Raw `COMMIT`, then `BEGIN`, then more work and a commit outcome | as M4 for the later part | ownership violation, effects unknown | **the earlier part is durable** | 7 |
| M7 | Raw `COMMIT` or `ROLLBACK` alone, then a commit outcome | the batch cannot be constructed; nothing is sent | ownership violation, effects unknown | COMMIT: earlier part durable. ROLLBACK: none | 7 |
| M8 | Lifecycle API replacement | as M4 or M6 | ownership violation | as M4 or M6 | 7 |
| M9 | `RESET ALL` inside the work | the marker and the scope are gone; the probe fails | ownership violation | none from this commit | 7 |
| M10 | COMMIT rejected by the server | no rollback call; disposal | the provider's error | none | 4 |
| M11 | Client timeout; the server answered the cancel | as M10 | provider timeout failure | none | 4 |
| M12 | Client timeout; no answer within K | connection broken; disposal | provider timeout failure | **unknown** | 6 |
| M13 | Acknowledgement lost after an applied COMMIT | connection broken; disposal | provider I/O failure | **committed** | 6 |
| M14 | Backend terminated during the commit batch | connection broken; disposal | provider error (`FATAL`) | unknown to the client | 6 |
| M15 | Connection lost during the work | the failing command is recorded; refusal | refusal or the provider's error | none | 5 or 3 |
| M16 | Pool exhausted | the wait W expires before BEGIN | provider failure | none | 5 |
| M17 | Request cancelled before the commit starts | rollback | cancellation | none | 2 |
| M18 | Request cancelled after the commit started | the commit proceeds | the commit's own outcome | as the outcome | 1, 4 or 6 |
| M19 | A cleanup step fails after the outcome | logged; the outcome stands | the outcome | as the outcome | 8 |
| M20 | The logger throws | swallowed | the outcome | as the outcome | unchanged |
| M21 | Unawaited tenant work at the outcome | disqualified (unchanged) | refusal | none | 3 |
| M22 | A parked transaction exceeds I | the server ends the session; the next command fails | provider error | none | 5 |
| M23 | A statement exceeds S | 57014; the command is recorded as failed | refusal or the error | none | 3 |
| M24 | The marker statement itself fails | the transaction is disqualified | refusal | none | 3 |
| M25 | Same DI scope, next transaction after any of the above | a fresh connection and transaction; contexts were reset or marked unusable (unchanged) | normal | independent | unchanged |
| M26 | Host stops while a commit is in flight | the commit ends or Cc expires within H | the remote caller sees a reset | as the commit | remote: ambiguous |
| M27 | Raw `COMMIT` or `ROLLBACK` alone, then a rollback outcome or an exception | the provider refuses the rollback client-side while the connection is open | ownership violation, effects unknown | COMMIT: earlier part durable. ROLLBACK: none | 7 |
| M28 | Raw `COMMIT`, then `BEGIN`, then a rollback outcome or an exception (under R-a) | rolls back the replacement transaction | the rollback value or the exception; **no violation is reported** | **the earlier part is durable** | 2: a **known limitation** (OD-11); R-b would give class 7 |
| M29 | Raw `COMMIT`, then `BEGIN`, then a failed command | refuses; rolls back the replacement transaction; cannot verify (F-49) | refusal, worded for the executor's own transaction | **the earlier part is durable** | 3: a **known limitation** under both R-a and R-b |
| M30 | A savepoint, then a partial rollback, then a commit outcome | the marker is intact; commits | the value | committed **without** the rolled-back part | 1: a **known limitation** (F-47); prevented at development time only |
| M31 | A tenant transaction no context adopted, commit outcome | today's probe; commits | the value | nothing to commit | 1 |
| M32 | The work closes the shared connection, or closes and reopens it | the batch cannot be constructed, or the connection is found not open | ownership violation, or connection loss | none from the transaction; a raw command on a reopened connection is durable on its own | 7 or 5 |
| M33 | A control-plane command still running at the commit (unawaited) | the provider refuses the execute call | the provider's exception | none | 9, handled as 6 |
| M34 | X fires during the commit batch | the connection is broken | provider error (`FATAL`) | unknown | 6 |
| M35 | Any break of a connection (M12 to M14, M34) | the provider clears the data source's pool (F-42) | later requests open new connections | n/a | operational |

**Resource ownership is unchanged:** the executor opens and disposes its connection and transaction; contexts are
reset or marked unusable; an abandoned generation's connection is released by its last command.

### 2.9 Programming contract

| Rule | Enforced by | Or convention |
|---|---|---|
| Only the executors call transaction lifecycle APIs | the lifecycle-owner test (exists) | |
| Raw-SQL call sites are inventoried | the inventory test (exists) | |
| No SQL constant controls a transaction or resets the session | the constant screen (new, TA-15) | |
| A transaction ended, replaced or committed behind an executor is never reported as **committed** | the marker tests (new, TA-02 to TA-12, TA-19, TA-25) | |
| After a premature `COMMIT`, a rollback outcome or an abort is not reported as a normal outcome | only where the provider refuses the rollback (new, TA-21) | **otherwise convention**: no test can enforce it under R-a (TA-20 characterizes it) |
| No savepoint is created, released or rolled back to in an executor's transaction | API calls: the extended lifecycle-owner test (new, TA-22a). SQL constants: the constant screen | dynamic SQL: convention; **not detected at runtime** |
| Dynamic SQL text that controls a transaction is not written | | convention; the marker detects the result |
| A rollback-only `Unscoped` transaction never commits (if U3) | executor refusal (new, TA-11) | |
| Outcome claims follow §2.5.2 | classifier tests (new, TB-01 to TB-09) | |
| Logs carry only the listed fields | the redaction test (new, TB-11) | |
| Timeouts and pools are the pinned values | the effective-settings tests (new, TC-01, TC-02) | |
| The executor never retries | no retry construct exists; provider retries are banned by tests (exist) | |
| Callers repeat only through a repeat-safe path | | convention, written into the standards |
| Every database operation in a transaction is awaited before the work returns | tenant: `Quiesce` (exists) | **control plane: convention, unchanged** |

The last row is a known asymmetry. It predates this work, and closing it would extend the control-plane executor
beyond this package. It is listed, not changed.

### 2.10 Options for the whole package

| | O-0 document only | O-1 smallest viable | O-2 recommended | O-3 extended |
|---|---|---|---|---|
| Content | record the limits; a runbook | B (classification, cleanup, logging); pin client timeouts; A1 constant screen; D rules and tests | O-1 plus the A3 marker, server-side timeouts, pool and shutdown settings, the restated commit invariant | O-2 plus the runtime text screen, in-executor resolution with `pg_xact_status`, a public "outcome unknown" code, a control-plane idempotency store |
| Correctness guarantees | none new | exact outcome claims (I-18); no misleading events | adds I-5 and I-19 | adds fewer ambiguous answers to callers |
| Remaining failure modes | all of §2.2 | replacement and premature COMMIT at runtime; no server-side bound | a premature COMMIT's effects; a premature COMMIT followed by a rollback or an abort; savepoint rollbacks; transport ambiguity; the unread-reader slot | a premature COMMIT's effects; aborted paths |
| Security and isolation | unchanged | unchanged | a non-sensitive transaction-local setting; session defaults | a new public error code; new tables |
| Overhead, round trips | 0 | 0 | 0 on tenant and `ForUser`; +1 on committing `Unscoped` (U3) | a second connection on failures; parsing per command |
| PostgreSQL and Npgsql | n/a | public API only | public API only; needs PostgreSQL 17 for X (already the minimum) | the same |
| Operational behaviour | manual | clear events | clear events; bounded waits | the same, plus resolution |
| Scope | docs | both executors' failure path; data sources | both executors' begin and commit; interceptor; data sources; hosts | contracts and schema |
| Testing difficulty | none | medium | medium to high (fault injection) | high |
| Maintainability | n/a | simpler than today (attribution code removed) | one small mechanism per executor | several mechanisms |
| Delivery risk | none | low | medium | high |
| Complexity | none | low | medium | high |
| Would allow closing, subject to the owner's decisions and implementation evidence | nothing | F-21 to F-23; F-25 in part | the known risk on commit paths (per OD-4, OD-11); the P1-D requirements; M-1 by decision OD-5 | the same |

All options keep the modular monolith, EF Core first, PostgreSQL, the separate API and Worker hosts and the role
boundaries. Merging the executors was not considered further (the brief).

### 2.11 Recommended minimal design, by kind of item

| Kind | Items |
|---|---|
| **Required corrections** | the misleading cleanup events and the attribution-dependent branch (F-21 to F-23); the historical errata (§2.16) |
| **Preventive hardening** | the ownership marker (A3); the constant screen (A1); the lifecycle-owner test extended to savepoints |
| **Known limitations for explicit owner acceptance** | a premature COMMIT followed by a rollback or an abort (OD-11); savepoint rollbacks at runtime (F-47); a premature COMMIT's effects; transport ambiguity; the unread-reader pool slot |
| **Operational requirements** | pinned client timeouts; server-side session timeouts; the commit bound; pool sizes; host shutdown timeout; the pool budget and runbook |
| **Existing mitigations, kept** | F-14, F-18, F-19, F-32, F-36 to F-38, F-41; RLS fail-closed after a lost scope |
| **Unresolved research** | the hypotheses of §2.14 |
| **Potentially unnecessary, not proposed** | a new public result type or exception hierarchy; a control-plane idempotency store; `CommandTimeout` zero; PostgreSQL transaction identity; `IncludeFailedBatchedCommand`; a runtime text screen; a background cleanup component |

### 2.12 Delivery plan

**One PR is not recommended:** four workstreams on both executors in one HIGH-risk review. Proposed instead: a
sequence of subpackages, **each needing its own explicit owner approval**. None is created or started by this note.

| | P1-D.2a | P1-D.2b | P1-D.2c | P1-D.2d |
|---|---|---|---|---|
| Workstream | B | C | A | D, and the closeout |
| Scope | the internal classifier; the outcome events; cleanup after a failed commit; removal of `EndedByServer`; the reworded rollback and refusal claims | pinned client settings; startup-option session timeouts; the commit bound; pool sizes; host shutdown timeouts; the pool budget and runbook | the marker on both executors; the `Unscoped` decision; the refused-rollback rule; the constant screen; the savepoint API check; the known-risk test converted | the standards text; the F04 and control-plane acknowledgement-loss tests; the Identity repeat table; the historical errata; the final status record |
| Non-goals | no public type; no new exception | no infrastructure or role-setting change; no keepalive policy in code | no runtime text screen; no identity change | no new mechanism or contract |
| Depends on | nothing | P1-D.2a (classes 4 and 6); OD-5, OD-6 | P1-D.2a (class 7); OD-3, OD-4, OD-11 | P1-D.2a |
| Risk | HIGH | HIGH | HIGH | MEDIUM |
| Affected | both executors; their tests | three data sources; both hosts; both executors' commit batch; ADR-015 A4.6 | both executors; `TenantScopeInterceptor`; `ControlPlaneTransactionOptions` (if U3); inventory rows; ADR-015 A4.6 | standards; tests; evidence and comments |
| Acceptance | §2.13 TB | §2.13 TC | §2.13 TA; `KnownRisk-ControlPlaneReplacedTransaction` closed to the extent OD-4 allows | §2.13 TD; every errata item of §2.16 done |
| Owner boundary | design approval | the values; the invariant wording | the mechanism; the `Unscoped` option; the ADR amendment | the standards wording |

**Order proposed:** a, b, c, d. B first because A and C use its classes. C before A because it addresses the only
Major. P1-C readiness is reconsidered after this design review, as the owner decided.

### 2.13 Test matrix (before implementation)

Roles are the real runtime roles: `docrelay_app` (tenant), `docrelay_control` (control plane), `docrelay_scheduler`.
"Recovery" means: the same DI scope and the next scope can run a new transaction, and the pool slot returns. **NC** is
the negative control or mutation that must make the test fail. "Exists" names a test already on main.

**Conventions for every row:**
- **Durable state is read by an independent connection** that row-level security does not restrict (the fixture's
  owner connection), after the tested session ended.
- **A held COMMIT uses the existing advisory-lock gate** of the commit tests, never a sleep.
- Rows from the architect review are marked **(AR)**.

**Invariants without a row of their own** are covered by suites that already exist and must stay green unchanged:

| Invariant | Covered by |
|---|---|
| I-3 default-deny authorization | the pipeline and endpoint authorization tests; no change touches an authorization decision |
| I-12 least privilege, RLS | `DatabaseRoleTests`, `RoleDriftTests` (role settings stay empty), `IdentityDatabaseSecurityTests`, `DispatchQueueSecurityTests`; TC-13 keeps the role refusals |
| I-14 no timing equalization | no delay, jitter or dummy statement is added; TA-01 and TA-09 pin the round trips; the marker statement of OD-4 is the only added statement and needs its own approval |
| I-15 I01-T03 open | a record, not a test: nothing here closes it |

**TB: classification and logging (P1-D.2a)**

| ID | Inv. | Preconditions; role | Fault | Caller | Durable state | Class; log | Cleanup; recovery | NC | Feasibility |
|---|---|---|---|---|---|---|---|---|---|
| TB-01 | I-18 | none (unit) | every rule input of §2.5.2, and an unmatched input | n/a | n/a | the class per rule; unmatched gives class 9 | n/a | swap two rules | new; no database |
| TB-02 | I-1, I-18 | tenant; a test deferred trigger | the trigger raises at COMMIT | the server's error | no row | 4; one outcome event; **no** cleanup event | both scopes recover | restore the explicit rollback after a failed commit: a cleanup event appears | new; shape exists as diagnostic TC-02 |
| TB-03 | I-1, I-18 | control plane; the existing commit hook | as TB-02 | as TB-02 | no row | 4; 41004; no 41001 | recovers | as TB-02 | new; T9 exists for the outcome |
| TB-04 | I-1 | both | a swallowed failed command; a reader failing mid-stream | refusal | no row | 3 | recovers | exists | exists (T1, T3, tenant tests) plus the event assertion |
| TB-05 | I-7 | both; COMMIT held by the test trigger | the backend is terminated | provider error | no row in this shape | **6**, never a rollback claim; no cleanup event | next scope recovers | classify `FATAL` as class 4 | new; shape exists as TC-04 |
| TB-06 | I-7 | both; an in-test TCP relay | the response to an applied COMMIT is dropped | provider I/O failure | **row present** | 6 | next scope recovers | classify a lost session as class 5 | new; shape exists as TC-05 |
| TB-07 | I-18, I-19 | both; a short commit bound; COMMIT held by the trigger | client timeout; the server answers the cancel | provider timeout failure | no row | 4; session intact | both scopes recover | classify by exception type alone | new; shape exists as TC-06 |
| TB-08 | I-7, I-19 | both; relay; short Cc and K | the response to an applied COMMIT is withheld beyond Cc + K | provider timeout failure | **row present** | 6; session lost | next scope recovers | treat every timeout as class 4 | new |
| TB-09 | I-18 | both | the backend is terminated during the work; the next command fails | refusal or provider error | no row | 5 or 3 | next scope recovers | classify as class 6 | new |
| TB-10 | I-9 | both | a cleanup step throws; the logger throws | the outcome | as the outcome | 8; 41001 or 41002 | unusable contexts fail closed | exists | exists (T12, T13, throwing logger) |
| TB-11 | I-16 | both | a failing statement whose parameter, and whose server message, contain a sentinel | failure | none | the sentinel appears in **no** log entry; only the listed fields | n/a | log the exception message | new |
| TB-12 | I-1 | both | positive control: a healthy commit | the value | row present | 1; no outcome event | recovers | n/a | exists |
| TB-13 (AR) | I-7 | both; relay | the relay closes while the batch is being written, or just after | provider I/O failure | as the server decided: read afterwards | 6 | next scope recovers | classify the I/O failure as class 5 | new |
| TB-14 (AR) | I-1, I-18 | control plane | a command of the work is still running at the commit (unawaited) | the provider's refusal | no row | 9, never 1 | next scope recovers | treat the refusal as success | new |
| TB-15 (AR) | I-7 | none (unit) | a server error whose `Severity` text is localized and whose `InvariantSeverity` is `FATAL` | n/a | n/a | a lost session (class 6) | n/a | classify by `Severity` | new; no database |
| TB-16 (AR) | I-7, I-19 | both; COMMIT held | X fires during the commit batch | provider error | unknown: read afterwards | 6; the connection is broken | next scope recovers | classify as class 4 | new |

**TA: ownership (P1-D.2c)**

| ID | Inv. | Preconditions; role | Fault | Caller | Durable state | Class; log | Cleanup; recovery | NC | Feasibility |
|---|---|---|---|---|---|---|---|---|---|
| TA-01 | I-13 | tenant | none | the value | row present | 1 | recovers | n/a | new: asserts no added round trip (the counting method of the existing one-round-trip test) |
| TA-02 | I-5 | tenant | raw `ROLLBACK`, `BEGIN` as the last statements | ownership violation | no row | 7; Critical | recovers | probe reverted to `SELECT 1`: success is reported | new |
| TA-03 | I-5, I-2 | tenant; two contexts | as TA-02, then the second context joins and writes | ownership violation | neither row | 7 | recovers | re-establish the marker on every adoption | new |
| TA-04 | I-5, I-18 | tenant | raw `COMMIT`, `BEGIN`, then a write | ownership violation, effects unknown | **first row present**, second absent | 7 | recovers | message claims a rollback | new |
| TA-05 | I-5, I-18 | tenant | raw `COMMIT` alone | ownership violation, effects unknown | row present | 7 | recovers | classify as class 3 | new |
| TA-06 | I-5 | both | raw `ROLLBACK` alone | ownership violation | no row | 7 | recovers | exists as an outcome test | exists; classification added |
| TA-07 | I-5 | control plane, `ForUser` | raw `ROLLBACK`, `BEGIN` | ownership violation | no row | 7 | recovers | as TA-02 | new |
| TA-08 | I-5 | control plane, `ForUser` | raw `COMMIT`, `BEGIN`, then a write | as TA-04 | as TA-04 | 7 | recovers | as TA-04 | new |
| TA-09 | I-13 | control plane, `ForUser` | none | the value | row present | 1 | recovers | n/a | new: no added round trip |
| TA-10 | I-5 | control plane, `Unscoped`, per OD-4 | raw `ROLLBACK`, `BEGIN` | U1, U3: ownership violation. U2: the known risk stays characterized | no row | 7 | recovers | as TA-02 | the known-risk test, converted |
| TA-11 | I-4 | control plane, rollback-only (U3) | the work returns a commit outcome | a contract refusal | no row | 2, with the contract exception | recovers | allow the commit | new (U3 only) |
| TA-12 | I-5 | both; test code | provider API: roll back, then begin on the shared connection | ownership violation | no row | 7 | recovers | as TA-02 | new |
| TA-13 | I-2, I-10 | both; a pool of one | none; two transactions on one backend | the values | rows present | 1 | the marker is absent at the second begin | make the marker session-level | new |
| TA-14 | I-13 | both | a read-only transaction | the value | none | 1 | no transaction ID was allocated before the commit | force an ID in the probe | new |
| TA-15 | I-4 | none (architecture) | a planted SQL constant with transaction control | n/a | n/a | the test fails for the planted constant only | n/a | the planted constant | new |
| TA-16 | I-1 | both | an aborted transaction | refusal | no row | 3, not 7 | recovers | exists | exists |
| TA-17 | I-5 | both | `RESET ALL` in the work | ownership violation | none from this commit | 7 | recovers | as TA-02 | new |
| TA-18 | I-1 | tenant | the first scope statement fails | refusal | no row | 3 | recovers | exists for the scope statement | exists; marker variant added |
| TA-19 (AR) | I-18, I-1 | tenant; a pool of one; an earlier transaction on the same backend established a marker | the work returns a commit outcome without any context adopting | the value | nothing | 1; no event | recovers | the probe always requires the marker | new |
| TA-20 (AR) | I-5b, I-7, I-18 | both | raw `COMMIT`, `BEGIN`, then (a) a swallowed failure, (b) a rollback outcome, (c) an exception | under R-a: the refusal, the value or the exception, never worded as "all work rolled back". Under R-b: ownership violation for (b) and (c) | **first row present** | R-a: 3, 2, 2 (the recorded limitation). R-b: 3, 7, 7 | recovers | the old wording; or a claim that the earlier part was rolled back | new; under R-a it characterizes a limitation and carries a `KnownRisk-…` trait |
| TA-21 (AR) | I-5 | both | raw `COMMIT` alone, then a rollback outcome | ownership violation | row present | 7, not 8 | recovers | classify as a cleanup failure | new |
| TA-22 (AR) | I-1, I-4 | both; test code | raw `SAVEPOINT` and `ROLLBACK TO`; EF savepoint calls | **today's behaviour, characterized:** the value, without the rolled-back part | the rolled-back row absent | 1 (the recorded limitation, F-47) | recovers | n/a: a characterization | new; carries a `KnownRisk-…` trait like the existing known-risk test, and is converted if OD-11 changes |
| TA-22a (AR) | I-4 | none (architecture) | a planted savepoint API call in a production type | n/a | n/a | the lifecycle-owner test fails for the planted call only | n/a | the planted call | new |
| TA-23 (AR) | I-5 | both; test code | the work closes the shared connection; closes and reopens it; then writes | ownership violation or connection loss, never the value | none from the transaction; a raw write after a reopen is characterized | 7 or 5, never 1 | next scope recovers | classify as class 1 | new |
| TA-24 (AR) | I-2 | tenant; an EF-native transaction outside the executor | none | unchanged | row present | no marker is sent | recovers | send the marker for native transactions | new |
| TA-25 (AR) | I-5 | tenant; the standalone path of `TenantTransactionExtensions` | as TA-02 and TA-04 | ownership violation | as TA-02 and TA-04 | 7 | recovers | as TA-02 | new |

**TC: timeouts and resources (P1-D.2b)**

| ID | Inv. | Preconditions; role | Fault | Caller | Durable state | Class; log | Cleanup; recovery | NC | Feasibility |
|---|---|---|---|---|---|---|---|---|---|
| TC-01 | I-19 | none (unit); three data sources | a connection string that tries to override each pinned value | n/a | n/a | the effective settings equal the pinned ones | n/a | remove one pin | new; pattern exists (`EffectiveSettings`) |
| TC-02 | I-19 | all three roles; a pool of one | none | n/a | n/a | `SHOW` returns the session defaults, also after the connection returned to the pool (same backend) | n/a | set them in the initializer instead | new |
| TC-03 | I-19, I-1 | both; a row lock held by another session | a statement exceeds S | refusal or 57014 | no row | 3; session intact | both scopes recover | no S | new |
| TC-04 | I-19, I-18 | both; COMMIT held by the test trigger; S shorter than the hold | S expires during the commit step | none from S: the commit continues until it is released or the commit bound expires | as the commit decides | **changed after DX-06b:** a characterization that S does not act on the commit step | recovers | a test that expects 57014 from S at commit waits and fails | new; the shape was executed as DX-06b |
| TC-05 | I-19 | both | the work parks longer than I inside the transaction | provider error at the next command | no row | 5 | a second session takes the row lock after I; next scope recovers | no I | new |
| TC-06 | I-19 | both | the transaction exceeds X during the work (during the commit batch: TB-16) | provider error | no row | 5 before the batch | next scope recovers | no X | new |
| TC-07 | I-10, I-19 | tenant; a pool of one; an unawaited command blocked on a lock | S ends the blocked command | refusal (unchanged) | no row | 3; 41003 | the slot returns once the command ends | no S: the next transaction waits W and fails | new; builds on the P1-D abandoned tests |
| TC-08 | I-6 | both; COMMIT held | the request token is cancelled after the commit started | the value | row present | 1 | recovers | pass the token to the batch | exists (T8, tenant tests) |
| TC-09 | I-19 | both | Cc differs from C | n/a | n/a | the commit batch uses Cc | n/a | leave the batch on the default | new (with TB-07) |
| TC-10 | I-19 | both; a saturated pool | one more transaction | provider failure after W | none | 5; nothing began | recovers when a slot frees | no W | new; a pool-timeout observation exists (P1-D) |
| TC-11 | I-6, I-19 | API and Worker hosts; COMMIT held | the host is stopped | the remote caller sees a reset or the result | as the commit | the host stops within H | n/a | H below Cc | new; medium difficulty |
| TC-12 | I-17 | Migrator | none | n/a | n/a | the Migrator's connection carries no forced timeout | n/a | n/a | new (unit) |
| TC-13 (AR) | I-19, I-2 | all three roles | a connection string with `Options=-c statement_timeout=0`; one with a preset role; one with a preset `app.workspace_id` | n/a | n/a | the pinned timeout wins; the role and scope presets are still refused | n/a | replace the options instead of appending; drop the role check | new; the refusal tests exist |
| TC-14 (AR) | I-10, I-19 | both; a pool of one; test code | the work runs a session-level `SET statement_timeout = 0` | the value | row present | 1 | the next user of the backend has S again | `NoResetOnClose` true | new |

**TD: retry safety (P1-D.2d)**

| ID | Inv. | Preconditions; role | Fault | Caller | Durable state | Class; log | Cleanup; recovery | NC | Feasibility |
|---|---|---|---|---|---|---|---|---|---|
| TD-01 | I-8 | tenant; an idempotent test command; relay | the acknowledgement of an applied COMMIT is lost; then the same key and payload | first: provider failure. Second: the replayed result | **one** effect; a completed idempotency row | 6, then 1 | recovers | complete the receipt in a separate transaction | new |
| TD-02 | I-8 | as TD-01 | then the same key with a different payload | 409 `IDEMPOTENCY_CONFLICT` | one effect | 6, then a rollback outcome | recovers | n/a | new |
| TD-03 | I-8 | tenant; COMMIT held | a duplicate arrives while the first commit is in flight | 409 `OPERATION_IN_PROGRESS`, or the replay | one effect | 1 | recovers | exists | exists (U5) plus the in-flight variant |
| TD-04 | I-7 | control plane; relay | the acknowledgement of an applied COMMIT is lost | provider failure | row present | 6; 41004 | next scope recovers | n/a | new (also TB-06) |
| TD-05 | I-8 | Identity, HTTP | Register is repeated after an applied commit | 200 both times | one account, one token, one message | n/a | n/a | exists | exists (`RegistrationTests`, policy tests) |
| TD-06 | I-8 | Identity, HTTP | VerifyEmail is repeated after an applied activation | 204, then 400 `token/INVALID` | one activation, first password | n/a | n/a | exists | exists (`IdentityHttpTests`); it characterizes today's contract |
| TD-07 | I-8 | Identity | Resend is repeated inside the cooldown | 200 both times | one new token, one new message | n/a | n/a | exists | exists (`EmailVerificationTests`) |
| TD-08 | I-8 | Worker | a `CompleteJob` commit applied but its acknowledgement failed | the job is not run again | one effect; the pointer reconciled | n/a | n/a | exists | exists (Q23, Q33, through a seam) |
| TD-09 | I-8 | none (architecture) | none | n/a | n/a | no provider retry is configured | n/a | exists | exists |

The matrix distinguishes the fault kinds on purpose: a server error (TB-02, TB-03), server termination (TB-05,
TB-09), transport interruption (TB-06), a timeout the server answered (TB-07), a timeout it did not (TB-08), and real
acknowledgement loss (TB-06, TD-01, TD-04).

### 2.14 Bounded diagnostic plan (the design-critical set was authorized and executed: see §6)

**Why:** local execution is unavailable (§1.3), and the recommendation rests on hypotheses that an execution can
settle before implementation starts.

**Design-critical: a different result changes the design.**

| ID | Hypothesis | If it fails |
|---|---|---|
| DX-02 | A timeout whose response is withheld after an applied COMMIT gives a failure, a lost session and a present row; one whose response arrives inside K gives success; one the server answers with 57014 leaves the session intact | §2.5.2 rule 4's timeout case falls back to class 6 |
| DX-03 | The session state after each failure kind (server error, 25P02, termination, dropped response, a `FATAL` timeout) is as rules 4 to 6 assume, on **both** executors | the classification rules change |
| DX-05 | The marker: gone after `ROLLBACK`+`BEGIN` and after `COMMIT`; still present after `ROLLBACK TO SAVEPOINT`; the probe's error makes PostgreSQL discard the COMMIT; the session survives; no transaction ID is allocated; on a reused backend an unset marker never equals a new value (it may read as empty rather than NULL) | A3 is not viable as designed |
| DX-06 | Session defaults from startup options survive the pool reset; a forced value appended after a connection-string value wins; S ends a COMMIT held before its commit record with 57014 and an intact session; I and X end a session as §2.6.3 says, and a session ended during the commit batch is reported as lost | the placement in §2.6.4 changes |
| DX-07 | F04: after acknowledgement loss, the same key replays and the effect exists once | a defect in merged code: stop and report |

**Confirmatory: the architect review judged these answerable without a run. They can move into the subpackages.**

| ID | Hypothesis | Status |
|---|---|---|
| DX-01 | The baseline commit call (`CommitAsync` with no token) times out like the batch | answered by provider source (F-5); a run would turn [P] into [E] for the M-1 record |
| DX-04 | Tenant replacement behaves as F-15 and F-16 say; a raw `COMMIT` alone gives a failure with durable work | it does not change the mechanism; the TA rows execute it |
| DX-08 | Control plane: an applied COMMIT whose acknowledgement is lost is reported as a failure | follows from the code (every exception propagates); TD-04 executes it |

**Execution plan, if authorized:**
- **One** new branch `diagnostic/p1-d2-design-hypotheses` from main `e15d0dc`, holding **one** new test file under
  `tests/DocRelay.IntegrationTests`. No production code, workflow, script or configuration change.
- The tests report through intentional failures (`DIAG-REPORT DX-nn …`), as in the preserved diagnostic. **The run
  therefore fails by design and is never a passing run.** The branch is never merged or cherry-picked.
- **One** manual backend run: `gh workflow run ci.yml --ref diagnostic/p1-d2-design-hypotheses -f scope=backend`. One
  repeat only for an infrastructure failure. Expected cost: about 5 to 8 job minutes per run.
- Synthetic data only; the roles and the container of the existing test fixture; no secret, no external service.
- The existing diagnostic branch is not touched. Its relay technique is re-authored, not copied from the branch.
- Results go into this file as raw report lines, labelled [E], and the design is corrected where a hypothesis fails.

**Alternative:** fold each hypothesis into its subpackage as the first test. That saves the diagnostic branch, at the
risk of finding a design-changing fact during implementation, which is then a stop under workflow §7.

### 2.15 Performance and round trips

| Path | Today | O-2 |
|---|---|---|
| Tenant transaction | scope statement per adoption; one commit round trip | **the same**; one more bind parameter on the first scope statement and on the probe |
| Control plane, `ForUser` | one scope statement; one commit round trip | **the same** |
| Control plane, `Unscoped`, rollback-only (U3) | no statement of its own | **the same** |
| Control plane, `Unscoped`, may commit (U3) | no statement of its own | **+1 round trip** at begin (today: `VerifyEmail`) |
| After a failed commit | a rollback attempt | no rollback call; disposal |
| Timeouts | n/a | none: startup options travel with the connection's start; the commit bound is a property |
| Constant screen | n/a | test time only |

No transaction ID is allocated by the marker, and no write is added. The probe stays one statement. Timings were not
measured (no local database); TA-01 and TA-09 assert the round-trip counts.

### 2.16 Required ADR, standards and record changes (drafted only after approval)

- **ADR-015 A4.6:** the restated commit invariant (OD-5); the begin-time round trip for committing `Unscoped`
  transactions (OD-4, U1 or U3); a pointer to the classification.
- **`BACKEND_ENGINEERING_STANDARDS.md` §10:** the ownership rule, the outcome classes, the timeout ordering, the
  repeat-safety rule.
- **`RAW_SQL_INVENTORY.md`:** RS-21 to RS-24 (the probe text); the rows of the two scope statements.
- **`BackendStandardsTests`:** the lifecycle-owner test gains the savepoint APIs; the constant screen is new.
- **No change** to the API contract, OpenAPI, schema, grants, RLS, dependencies, CI workflows or the bootstrap script.
- **Historical errata (closeout obligations from the P1 plan, done in P1-D.2d, never rewritten in place):**
  - errata notes in `docs/evidence/P1-D.md` §16.4, `P1-E.md` and `I01-T01.md`;
  - "a transaction ended behind the executor is refused by Npgsql" in `P1-D.md` §4, inventory RS-21 and the tenant
    `VerifiedCommitAsync` comment;
  - the tenant executor's commit comments (`TenantUnitOfWork.cs`, `TenantTransactionExtensions.cs`,
    `TenantUnitOfWorkImpl.cs`), including the absolute "never abandoned";
  - the evidence pointers that cite P1-D.1 §11 and should also cite §12.
- **Documentation delta made in this design phase:** the P1 plan now records P1-D.1 as merged with green main CI and
  P1-D.2 as authorized for design only. No historical evidence was edited.

### 2.17 Security and operational risk

| Risk | Assessment |
|---|---|
| The marker as a new session setting | transaction-local, random, not secret, not read by any policy, never logged (`LogParameters` is forced off). No grant. It cannot widen access: it only makes a commit fail |
| Marker forgery | out of the threat model (§2.4.2). It gives no access the forger lacks |
| Startup options owned by the factory | they must not weaken the existing role check; the check is unchanged, TC-13 keeps the role and scope refusals, and TC-02 covers the real roles |
| A server log line for a violated probe | contains the statement text with a placeholder. The marker value could appear only if the server logs parameters; it is not sensitive |
| The extra round trip on committing `Unscoped` transactions | not an equalizer; it changes the timing of `VerifyEmail` only (U3). I01-T03 stays open and receives this as an input |
| F-40, the fault-dependent 500 on issuing paths | pre-existing; not changed; an input to I01-T03 |
| Logging | fewer false error events; one Critical event class that should never fire. Fields are fixed (TB-11) |
| A too-short S, I or X | would fail legitimate work. The values are owner decisions; the tests use the real data sources |
| Bounded commit | a caller can receive a failure for work that applied. That is the existing ambiguous outcome, now classified and bounded |
| A broken connection clears its pool (F-42) | existing provider behaviour. Each ambiguous commit that breaks its connection is followed by new connections for that data source. Stated for the pool assessment |
| `PGOPTIONS` today (F-44) | an environment variable can set session parameters on every data source today; the role check still refuses a role or scope preset. Forcing the options closes that path |
| Not addressed | a premature COMMIT's durable effects; a premature COMMIT followed by a rollback or an abort (OD-11); savepoint rollbacks at runtime; a pool slot held by an unread reader; transport ambiguity |

### 2.18 Design-phase scope and acceptance

- **Changed in this phase:** this file, and status lines in `P1_FOUNDATION_REMEDIATION_PLAN.md`. Nothing else.
- **Acceptance of the eventual implementation:** per subpackage, its rows of §2.13 pass with their negative controls
  on the real roles, the applicable CI is green, and the reviews of workflow §6 find no Blocker or Major.

## 3. Independent design review (`architect-reviewer`)

### 3.1 Round 1: review of `879ce03` (Opus, separate read-only context)

**Verdict: revise.** No redesign. The reviewer judged the architecture sound (a commit-boundary ownership marker,
classification without attribution, timeout ordering) and found four Majors that the first draft missed or
overstated. The owner decides; the reviewer approves nothing.

**Confirmed by the reviewer against the sources:** F-1 to F-10 against the provider files; F-13, F-14, F-17, F-20,
F-27 and F-39 against the repository; the premises of U3; and that run 47370249725 is described as failing by design.
It added one supporting observation: in that run TC-06's rollback threw `InvalidOperationException`, not the
`ObjectDisposedException` of TC-04 and TC-05, which is consistent with a session that survived the answered timeout.

| # | Severity | Finding | Resolution in this note |
|---|---|---|---|
| R-1 | Major | I-5 and I-18 were overstated: ownership is verified only on the commit path of a transaction that is not aborted. After a premature `COMMIT`, a rollback outcome, an exception or an abort is still reported as a rollback or a refusal | I-5 now states what is covered (I-5a) and what is not (I-5b); F-49, F-50; §2.4.3 items 2, 3 and 5; the refused-rollback rule (class 7); reworded claims; M27 to M29; TA-20, TA-21; **owner decision OD-11** |
| R-2 | Major | A missing failure mode: partial rollback through savepoints, on both executors, outside every existing control | F-47; §2.4.1; M30; the lifecycle-owner test extended to savepoint APIs (TA-22a); the constant screen extended; TA-22 characterizes the runtime gap, which stays a recorded limitation (OD-11) |
| R-3 | Major | The tenant marker would raise a false ownership violation when no context adopted the transaction | F-48; §2.4.3 item 1 ("recorded as established only after that statement succeeded"); M31; TA-19; DX-05 extended |
| R-4 | Major | OD-5 and the M-1 treatment understated how a started commit can be cancelled or abandoned: the provider's cancel at Cc, S on the commit, X during the batch, and the pool cleared on a break | I-6 quotes ADR-015 A4.6's intended invariant; §2.6.2; §2.6.3 rows; §2.6.4 item 5 lists every way with its class and three alternatives with costs; F-42; M34, M35 |
| m-1 | Minor | Define "execution started" | §2.5.1 (the execute call); classes 5 and 6; F-43; TB-13 |
| m-2 | Minor | Detect `FATAL` and `PANIC` through `InvariantSeverity` | F-45; §2.5.1; TB-15 |
| m-3 | Minor | A client-side refusal at execute needs a rule | F-46; class 9; M33; TB-14 |
| m-4 | Minor | Connection replacement had no test | §2.4.1; M32; TA-23 |
| m-5 | Minor | Startup options: append or replace, the role refusals, `PGOPTIONS`, a session `SET` of a timeout, a stronger citation for F-28 | §2.6.4 item 2; F-28, F-44; TC-13, TC-14 |
| m-6 | Minor | I-3, I-12, I-14, I-15 had no test rows | the mapping table in §2.13 |
| m-7 | Minor | Durable state must be read independently; held commits use the existing gate | the conventions in §2.13 |
| m-8 | Minor | Class 2 logging and TA-11's label | §2.5.2 notes; §2.5.4; TA-11 |
| m-9 | Minor | F-10's "the connection is broken" rested on a debug assertion | F-10; the "Cost" paragraph of §2.5.3 |
| m-10 | Minor | "Not applied" covers database effects only | §2.5.1; §2.7.1 |
| Nits | Nit | "Closes" in §2.10; the marker's name against `ScopeMarker`; F-2's line; `DO` in F-19; the `S + K < C` margin | all applied, except the rename: the term is kept, with a sentence that separates it from `ScopeMarker` |

**Reproduction requests (vetted before running; workflow §6):**

| # | Request | Vetting | Result |
|---|---|---|---|
| RR-1 | Do `InvariantSeverity` and `Severity` exist in 10.0.4, and which is localized | read-only; answered from the provider source | both exist; `InvariantSeverity` is "not localized" (`PostgresException.cs:242-252`). m-2 confirmed [P] |
| RR-2 | A planted savepoint call in a production type, then the lifecycle-owner test | **not run:** it needs an edit under `src/`, which this phase does not authorize, and the test's own name list answers it | the list at `BackendStandardsTests.cs:139-152` matches no savepoint method. R-2 confirmed [S] |
| RR-3 | Does the provider read `PGOPTIONS` | read-only; provider source | yes, when the connection string has no options (`NpgsqlConnector.cs:902-904`). Recorded as F-44 [P] |
| RR-4 | Does an unset custom setting read as empty rather than NULL on a reused backend | needs a database | **not run** (no local database). Folded into DX-05. The design no longer depends on it: a transaction without an established marker omits the marker term |
| RR-5 | The documentation passage on settings given at session start | read-only; documentation fetch | "Settings established in this way constitute defaults for the life of the session, but do not affect other sessions." F-28 updated [D]. Precedence of a repeated option: not documented [H] |

**On the diagnostic plan,** the reviewer judged DX-02, DX-03, DX-05, DX-06 and DX-07 design-critical, and DX-01, DX-04
and DX-08 answerable without a run. §2.14 is split accordingly, and DX-05 and DX-06 gained the cases it asked for.

### 3.2 Test matrix

The reviewer agreed with the rows of §2.13 and added TA-19 to TA-25, TB-13 to TB-16, TC-13 and TC-14, and changes to
TA-11 and TC-06. They are in §2.13, marked **(AR)**. One adaptation: its TA-22 expected a refusal or a detection of
savepoint use; under the recommended design nothing refuses or detects it at runtime, so TA-22 characterizes the
limitation and TA-22a enforces the development-time control. A runtime refusal would be a design addition for the
owner to request (OD-11).

### 3.3 Round 2: confirmation of `4288400` (the same reviewer, continued)

**Verdict: ready for owner approval.** The reviewer checked the mapping of §3.1 place by place against the note and
the sources. All four Majors are resolved, and the revision added no Blocker or Major. It verified F-42 to F-46 and
M32 against the provider source, found no label stronger than its support, and found no limitation understated. It
judged both recommendations under OD-11 defensible as recommendations: R-a, and development-time-only prevention for
savepoints. The owner decides; the reviewer approves nothing.

| # | Severity | Finding | Resolution |
|---|---|---|---|
| N-1 | Minor (touches I-18) | The refused-rollback rule interprets a provider exception type, and its precedence was not stated | §2.5.2 notes: the exact signal, the provider-dependent label, the fallback (class 9, never 2), the precedence over classes 2 and 3, and the difference from §2.5.3 |
| N-2 | Minor | "Rollback not confirmed" had a log level but no class | §2.5.2 note (class 5 or 9); §2.5.4: a failed rollback is reported once, by the outcome event |
| N-3 | Minor (touches the commit invariant) | OD-5b and OD-5c assumed an unspecified, unverified mechanism | §2.6.4 item 5, last bullet: labelled [H], with the DX-06 case if either is chosen |
| N-4 | Minor | TA-22 should carry a known-risk trait | TA-22 and TA-20 |
| Nits | Nit | a citation in §2.17; "known to be" in §2.5.3; a fail-closed alternative for the startup options | applied |

It also corrected one argument: R-b would change only the rollbacks of transactions that carry the marker, in the
same round trip, and would make those paths look more like the committing ones. §2.4.3 item 5 now says so.

**N-1 and N-3 touch stated invariants and are therefore listed for the owner (workflow §6):** the design interprets
one provider exception type on rollback paths, with a fallback; and two of the three OD-5 alternatives have no
verified mechanism. These fixes were applied after round 2 and were not reviewed again.

### 3.4 Round 3: focused confirmation of the diagnostic-driven delta (`0bac055`..`ddf927e`)

**Verdict: revise, for documentation only.** The reviewer checked §6, §7 and the corrected sections against the 19
report lines, the diagnostic source at `fe9a5b0`, the provider source and the repository. It found that every
"confirmed" in §6.2 follows from its line, that the refutation of DX-06b is valid for its shape, that the cleanup
conclusion drawn from DX-02a, DX-03a and DX-05d is sound, and that §7.2's values, §7.3 and §7.7 agree with the
sources. **No design change and no further run were needed.** The owner decides; the reviewer approves nothing.

| # | Severity | Finding | Resolution |
|---|---|---|---|
| A-1 | Major | The proposed ADR wording (§7.1) was stronger than the evidence in item 2 ("at most the commit bound"; the worst case is longer) and narrower than the design in item 3 ("not committed" excluded the cases where COMMIT was never sent, and said nothing on ownership violations) | §7.1 items 2 and 3 rewritten |
| A-2 | Minor | `Cc + W + K` is the common path, not the worst case: the cancel connection is retried once (`Cc + 2W`), which equalled H; name resolution has no timeout; `PGGSSENCMODE` is another environment path | §6.3 item 2; §7.2: the worst case is 30 s, H is recommended as 35 s, two caveats, and pinning the GSS mode is offered to the owner |
| A-3 | Minor | Statements left outdated by DX-06b and by the W correction; F-29's "at all" was wider than one executed shape | §2.6.3, §2.6.4 items 2, 4 and 5, F-28; F-29 now separates the executed shape [E] from the general statement, which PostgreSQL's source supports [G] |
| A-4 | Minor | Rule 7's third signal was not scoped tightly enough | §2.5.2 and §2.5.3: only the executor's first rollback on a transaction for which no commit batch was started; any other refused rollback is class 9 |

**Verified before applying** (read-only): the provider's default GSS mode and its retry; the missing timeout on name
resolution; and, in PostgreSQL's source at `REL_17_8`, that `finish_xact_command()` disables the statement timeout
before `CommitTransactionCommand()`, and that `CommitTransaction` disables the transaction timeout, with interrupts
held, before it writes the commit record.

**The commit invariant drew a Major twice** (R-4 in round 1, A-1 here), both times because its wording claimed more
than the mechanism gives. §7.1 is therefore the part of this note that most needs the owner's own reading.

**Targeted check of the fixes (`ddf927e`..`6a229a7`): ready for final owner design approval.** The reviewer found
A-1 to A-4 resolved and named two leftover sentences about the commit bound: the name-resolution qualifier in
§7.1 item 2, and one `Cc + K` row in §2.6.4 item 5. Both were corrected afterwards and were not reviewed again.

## 4. Owner design-approval gate

### 4.1 Decisions requested (first gate; decided in §4.4)

| # | Decision | Recommendation |
|---|---|---|
| OD-1 | The diagnostic run of §2.14: the design-critical set only (DX-02, 03, 05, 06, 07); all eight; or none, with every hypothesis folded into its subpackage | the design-critical set, before the design is final |
| OD-2 | The package option of §2.10 | O-2 |
| OD-3 | The ownership marker of §2.4.3 as the mechanism for A, with the coverage stated in its item 2 | approve in principle, subject to DX-05 |
| OD-4 | `Unscoped` control-plane transactions: U1, U2 or U3 (I-5 against I-13) | U3 |
| OD-5 | The commit invariant (§2.6.4 item 5): OD-5a restate it to what can be guaranteed; OD-5b keep "never cancelled" with no client bound and no server bound on the commit; OD-5c keep server bounds off the commit only. "Never abandoned" is not achievable in any of them | OD-5a |
| OD-6 | Timeout placement (startup options forced in code) and the values S, I, X, C, Cc, K, H and the pool sizes | the placement, subject to DX-06; the values are yours and operations' |
| OD-7 | The outcome event IDs and levels of §2.5.4 | as proposed |
| OD-8 | Keep 500 for an ambiguous outcome; keep `VerifyEmail`'s repeat answer and record it as an Identity follow-up; no control-plane idempotency store | as stated |
| OD-9 | Delivery as subpackages a, b, c, d, each separately approved | as proposed |
| OD-10 | Push this branch and open a draft PR for the design record | your choice; not done |
| OD-11 | Paths that do not commit (I-5b): R-a accept the recorded limitation (a premature COMMIT followed by a rollback or an abort is not detected; savepoint rollbacks are prevented at development time only); R-b also probe before ROLLBACK; or ask for runtime prevention (the text screen A2, a savepoint refusal in the interceptors) | R-a |

### 4.2 Not closed by this design

M-1 (Major, development-only acceptance); `KnownRisk-ControlPlaneReplacedTransaction`; the P1-D requirements (a
server-side transaction timeout policy, abandoned-connection recovery, a pool exhaustion assessment); the historical
errata; I01-T03. P1-C has not started.

**New open items this design found** (not introduced by it): the savepoint gap (F-47); the rollback-path limit of
any commit-boundary check (F-49, F-50); `PGOPTIONS` reaching every data source (F-44).

### 4.3 Findings outside this package's scope (reported, not changed)

- ADR-014's "bounded by `statement_timeout`" for the lease verifier does not match the code (F-31).
- ADR-014 §4 still says a handler exception leaves the reservation in progress; amendment A3 and the code roll it
  back.
- ADR-016 §8 says a job type without an external-outcome policy fails at startup; no such check exists. No job type
  with an external effect exists yet.
- The idempotency row's expiry is computed on the application clock and judged on the database clock.
- ADR-014's keyed-per-user exception for `CreateWorkspace` is not implemented; such a command would return 500 today.
- ADR-015's header still calls Amendment A4 unmerged.

### 4.4 Owner decisions (consolidated, 2026-12-04; on design `0bac055`, main `e15d0dc`)

| # | Decision | Effect on this note |
|---|---|---|
| OD-1 | Only the five design-critical experiments; one isolated remote backend run; more only for a specific unresolved design-critical question | §6: one run, 47415408153. No further run was needed |
| OD-2 | The recommended minimal design accepted in principle, subject to diagnostic verification | §6.2: verified, with one correction (§6.3) |
| OD-3 | The transaction-local ownership marker accepted in principle; verify mismatch handling, replacement, savepoint effects and fail-closed COMMIT behaviour | §6.2, DX-05a to DX-05f and the control-role case: all four verified |
| OD-4 | Mark unscoped transactions that may commit; enforce that rollback-only transactions cannot commit; verify the caller inventory | U3 stands. Inventory: §7.4 |
| OD-5 | Replace the absolute commit guarantee with an achievable invariant; preserve request-cancellation independence, bounded failure handling, truthful outcomes and no blind retries; present the exact ADR wording | §7.1 |
| OD-6 | The timeout placement accepted in principle; recommend one justified timeout and pool configuration; do not silently select production values | §7.2: a recommendation for approval, nothing selected |
| OD-7 | The logging approach accepted, subject to event-ID uniqueness, appropriate severity, redaction and preservation of genuine ownership and cleanup failures | §7.5 |
| OD-8 | Keep HTTP 500 for ambiguous outcomes and the current VerifyEmail repeat response; track the Identity UX issue separately; no new public contract or generic idempotency store | unchanged design; the Identity item is listed in §7.8 |
| OD-9 | Keep all four workstreams; evaluate three PRs: B+C, A, then D with the historical errata | §7.3 |
| OD-10 | Push the existing design branch; no standalone design PR | pushed; no PR |
| OD-11 | The non-commit-path ownership limitation accepted **for development only**; no claim of runtime prevention of a premature COMMIT; its production disposition stays explicit | R-a stands. Recorded as an open production-readiness item (§7.6, and the P1 plan) |

## 5. Design-phase pilot metrics (DEV-OPT-01 §10)

| Metric | Value |
|---|---|
| Owner interactions in this phase | 2 (the design-phase authorization; the consolidated decisions) |
| Owner rounds that found a Blocker or Major | 0. The owner's round decided OD-1 to OD-11 and found none |
| Blockers found before implementation | 0 |
| Majors found before implementation | 4 (`architect-reviewer`, round 1), all resolved in the note or surfaced as owner decisions (OD-5, OD-11) |
| Review rounds | 2: "revise", then "ready for owner approval" with 4 Minors, fixed and listed |
| Reproduction requests | 5: 3 answered from sources and documentation, 1 not run (it needed an edit under `src/`), 1 folded into DX-05 (it needs a database) |
| Experiments executed | 19 diagnostic tests in one remote run (§6), after the owner's authorization; none locally (Docker unavailable). 18 hypotheses confirmed, 1 refuted (§6.2) |
| CI runs and job minutes | 1 diagnostic run, failed by design: 5.53 job minutes. No run on the design branch (documentation only, no PR) |
| Commits | on the task branch: the draft `879ce03`, the revision `4288400`, the first gate `0bac055`, and the diagnostic and final-proposal commits named in the handoff. On the diagnostic branch: `fe9a5b0` |
| Rework after the first complete draft | documentation only. One design statement was wrong and was corrected by execution (the statement limit at commit) |
| Duration | authorization to the gate within one day (2026-12-04); not timed more finely |
| Agents used | 3 read-only discovery agents, 2 documentation fetches, 1 `architect-reviewer` (two rounds) |

Results from a single task are anecdotal. One observation for the workflow: the four Majors were all cases where the
first draft's claim was wider than its mechanism, which is the kind of gap an independent reader finds and the author
does not.

## 6. Diagnostic run (owner-authorized, OD-1)

### 6.1 Setup

- **Branch:** `diagnostic/p1-d2-design-hypotheses` at `fe9a5b05e0c74a2c5b83e8cf8adf08f425cc101a`, created from main
  `e15d0dc`. It adds one test file, `tests/DocRelay.IntegrationTests/Diagnostics/P1D2DesignHypothesisDiagnosticTests.cs`.
  No production code, workflow, script or configuration changed.
- **Run:** [47415408153](https://github.com/ersngn/docrelay/actions/runs/47415408153), a manual dispatch with
  `scope=backend`. **It failed by design and is not a passing run:** 1697 tests, of which 1678 passed (the suite of
  main) and 19 failed on purpose (the diagnostics, to surface their report lines); 0 skipped.
  `CI gate (manual backend)`: failure. 5.53 job minutes. **One run; no repeat was needed.**
- **Environment:** PostgreSQL 17.8 (the fixture's image), Npgsql 10.0.4, the real roles `docrelay_app` and
  `docrelay_control`, synthetic data, an isolated database per test.
- **Every report line says `harness=ok`:** no experiment was lost to a harness problem.
- **Method:**
  - DX-02, DX-03, DX-05 and DX-06 use the executors' own statement shapes (the scope statement; the batch of a probe
    and `COMMIT`) on a plain connection of the real role. The executors do not expose the connection whose state had
    to be read right after a failure, so these are **provider-level** results.
  - DX-07 runs through the real pipeline: dispatcher, tenant executor, idempotency store.
  - A loopback TCP relay in the test withholds or resets the server's answer. A deferred test trigger holds or fails
    a COMMIT.
- **The branch is never merged or cherry-picked.** It is preserved, and so is the earlier diagnostic branch, which
  was not touched. The relay technique was re-authored, not copied from that branch's commit.

### 6.2 Results

| Hypothesis | Result | Evidence |
|---|---|---|
| A commit timeout that the server answers gives a failure, an **intact** session and nothing committed | **confirmed** | DX-02a: provider timeout failure after 2.0 s, connection `Open`, 0 rows |
| A commit timeout whose answer is withheld after an **applied** COMMIT gives a failure, a **lost** session and a present row | **confirmed.** The exception is the same as in DX-02a | DX-02b: the same provider timeout failure after 4.0 s (bound, then cancellation wait), connection `Broken`, 1 row |
| An answer that arrives inside the cancellation wait gives success | **confirmed** | DX-02c: no error, a result returned, connection `Open`, 1 row |
| Session state by failure kind: a server error leaves it intact; a `FATAL` or a transport failure loses it | **confirmed**, both roles | `Open`: DX-03a and the control-role case (P0001), DX-05f (25P02), DX-05a to DX-05e (the probe's 22012). `Broken`: DX-03b (57P01), DX-06c (25P03), DX-06d and DX-06e (25P04), DX-03c (reset) |
| Marker: a mismatch makes PostgreSQL discard the COMMIT, and the session survives | **confirmed**, both roles | DX-05a, DX-05b, DX-05c, the control-role case: SQLSTATE 22012, severity `ERROR`, connection `Open`, the replacement's row absent |
| Marker: replacement by `ROLLBACK`+`BEGIN` is detected, also after a later scope statement | **confirmed** | DX-05b: 0 and 0 rows |
| Marker: a premature `COMMIT`+`BEGIN` is detected at the commit; the earlier part stays durable | **confirmed** (detection and containment, no reversal) | DX-05c: 1 and 0 rows |
| A transaction ended and not restarted is refused before any I/O, and the provider's rollback refuses with `InvalidOperationException` while the connection is open | **confirmed** | DX-05d, for a raw `COMMIT` and for a raw `ROLLBACK` |
| Marker: no transaction ID is allocated; nothing reaches the next pool user | **confirmed** | DX-05a: no ID before the first write; on the reused backend an unset marker reads as empty and never equals a new value |
| Marker: an aborted transaction still fails with 25P02 first | **confirmed** | DX-05f |
| Marker: a rollback to a savepoint leaves it intact (so it cannot detect one); `RESET ALL` removes it | **confirmed** (the recorded limitation, F-47) | DX-05e: the marker is still set, the commit succeeds without the undone row; after `RESET ALL` the probe fails |
| Startup options are session defaults that survive the pool reset, also after a session-level `SET` | **confirmed** | DX-06a: 1500 ms again on the same backend after the pool return |
| A value appended after another for the same option wins | **confirmed** | DX-06a: `7000` then `1500` gives `1500ms` |
| The real runtime data source accepts timeout options | **confirmed** | DX-06a: opened, role check passed |
| `statement_timeout` ends a COMMIT held before its commit record | **refuted** | DX-06b: with 1.5 s the held COMMIT was still running after 15 s, and it committed once released (1 row) |
| `idle_in_transaction_session_timeout` ends a parked transaction | **confirmed** | DX-06c: the next command gets `FATAL` 25P03, connection `Broken`, 0 rows |
| `transaction_timeout` ends the session, also during the commit batch | **confirmed** | DX-06d: `FATAL` 25P04 after 1.5 s during the held COMMIT, `Broken`, 0 rows. DX-06e: the same during a statement of the work |
| F04: after a lost acknowledgement the same key replays, and the effect exists once | **confirmed** | DX-07: the first attempt reports a provider failure; the row, the outbox row and a completed idempotency row exist; the same key returns the committed resource; another payload gets `IDEMPOTENCY_CONFLICT`; 1 effect row |

**Further observations from the same lines:**
- `BatchCommand` was null in every error, as F-4 predicts. `InvariantSeverity` was set in every server error.
- After a COMMIT that the server rejected or cancelled, a batch can no longer be bound to the transaction; after a
  failed probe it can. The provider's rollback then throws the same `InvalidOperationException` as for a transaction
  ended behind the executor (DX-03a against DX-05d). **This confirms the cleanup rule of §2.5.3:** after a failed
  commit batch the executor must not call rollback, or it could not tell the two apart. Rule 7's third signal stays
  limited to paths on which no commit batch ran.
- A fresh backend reads the unset marker as NULL, a used one as empty. The design does not depend on which.

### 6.3 What changes in the design

1. **`statement_timeout` does not act on the commit step.** F-29, §2.6.2, §2.6.3, §2.6.4 item 5 and TC-04 are
   corrected in place. The commit step is bounded by the client-side commit bound and by `transaction_timeout` only.
   No new mechanism follows from this; the commit invariant's wording does (§7.1).
2. **The worst-case commit wait includes the provider's cancel connection** [P]. The cancel request opens a
   connection with the connect timeout W before the cancellation wait K starts (`NpgsqlConnector.cs:2256-2263`). With
   the provider's default GSS encryption mode ("prefer") a failed cancel connection is retried once with a fresh W
   (`:2268-2281`), and a cancel that could not be delivered breaks the connection without waiting K. The worst case
   is therefore the larger of `Cc + W + K` and `Cc + 2W`, not `Cc + K` (§7.2). The run did not exercise this: in
   DX-02b the cancel connection passed without delay, and the measured 4.0 s is `Cc + K`.
3. **Appending the forced options works.** The fail-closed alternative of §2.6.4 item 2 is not needed.
4. **Nothing else changes:** the marker and its coverage, the classes and rules, the `Unscoped` option U3, the
   recorded limitation R-a, and no new mechanism for workstream D.

### 6.4 Limits of this evidence

- DX-02, DX-03, DX-05 and DX-06 are provider-level. That the **executors** behave accordingly is proven by the
  subpackages' tests (the TB, TA and TC rows), not by this run.
- One run, one PostgreSQL version, one provider version, one execution per case.
- `lock-still-held=True` in the held-commit lines is a constant of the report, true by construction (the lock is
  released only afterwards). It is not a measurement.
- DX-06b proves the statement-limit result for its shape. The general statement rests on PostgreSQL's source (F-29).
- `transaction_timeout` firing after the commit record was not produced. PostgreSQL disables that timer, with
  interrupts held, before it writes the commit record (`xact.c`, `CommitTransaction`) [G]; class 6 still covers a
  session ended during the commit batch, by rule.
- The confirmatory experiments DX-01, DX-04 and DX-08 were not run (not authorized, and not design-critical).
- DX-07 used the test suite's idempotent command; no production command uses idempotency yet (F-35).

### 6.5 Raw report lines (run 47415408153, unedited)

Extracted with `gh run view 47415408153 --log | grep -o 'DIAG-REPORT DX-[0-9a-z/]* .*' | sort -u`.

```
DIAG-REPORT DX-02a harness=ok error=NpgsqlException[while-reading](inner=TimeoutException[-](inner=none)) elapsed-ms=2000 lock-still-held=True state-after-failure=Open bind-batch=System.InvalidOperationException[already-completed] rollback=System.InvalidOperationException[has-completed] state-after-rollback=Open select1=1 after-lock-release=settled rows-after-release=0
DIAG-REPORT DX-02b harness=ok applied-on-server-while-withheld=True withheld-bytes=106 later-connections=1 error=NpgsqlException[while-reading](inner=TimeoutException[-](inner=none)) elapsed-ms=4000 state-after-failure=Broken bind-batch=System.InvalidOperationException[already-completed] rollback=System.ObjectDisposedException[-] state-after-rollback=Broken select1=not-attempted rows-after=1
DIAG-REPORT DX-02c harness=ok applied-on-server-while-withheld=True cancel-connection-seen=True error=none returned=a-result elapsed-ms=2300 state-after=Open select1-after=1 rows-after=1
DIAG-REPORT DX-03a harness=ok error=PostgresException(severity=ERROR invariant=ERROR sqlstate=P0001 batchCommand=null) state-after-failure=Open bind-batch=System.InvalidOperationException[already-completed] rollback=System.InvalidOperationException[has-completed] state-after-rollback=Open select1=1 rows-after=0
DIAG-REPORT DX-03b harness=ok terminated=True error=PostgresException(severity=FATAL invariant=FATAL sqlstate=57P01 batchCommand=null) state-after-failure=Broken bind-batch=System.InvalidOperationException[already-completed] rollback=System.ObjectDisposedException[-] state-after-rollback=Broken select1=not-attempted after-lock-release=settled rows-after-release=0
DIAG-REPORT DX-03c harness=ok applied-on-server-before-reset=True withheld-bytes=106 error=NpgsqlException[while-reading](inner=EndOfStreamException[-](inner=none)) state-after-failure=Broken bind-batch=System.InvalidOperationException[already-completed] rollback=System.ObjectDisposedException[-] state-after-rollback=Broken select1=not-attempted rows-after=1
DIAG-REPORT DX-03k/05k harness=ok [healthy rows-written=1 commit-with-probe=none state=Open] [rejected commit=PostgresException(severity=ERROR invariant=ERROR sqlstate=P0001 batchCommand=null) state-after-failure=Open bind-batch=System.InvalidOperationException[already-completed] rollback=System.InvalidOperationException[has-completed] state-after-rollback=Open select1=1] [replaced marker-in-replacement=EMPTY probe-and-commit=PostgresException(severity=ERROR invariant=ERROR sqlstate=22012 batchCommand=null) state-after-failure=Open bind-batch=none rollback=none state-after-rollback=Open select1=1] stamp-changed-by-healthy=True stamp-unchanged-by-rejected=True stamp-unchanged-by-replaced=True
DIAG-REPORT DX-05a harness=ok fresh-backend-marker=NULL in-transaction-marker=VALUE no-transaction-id-before-first-write=True healthy-commit-error=none same-session-after-commit-marker=EMPTY same-backend=True reused-backend-marker=EMPTY unset-in-new-transaction=EMPTY probe-with-a-new-value=PostgresException(severity=ERROR invariant=ERROR sqlstate=22012 batchCommand=null) state-after-failure=Open bind-batch=none rollback=none state-after-rollback=Open select1=1 rows-first=1 rows-second=0
DIAG-REPORT DX-05b harness=ok bind-batch-between-rollback-and-begin=System.InvalidOperationException[already-completed] marker-in-replacement=EMPTY probe-and-commit=PostgresException(severity=ERROR invariant=ERROR sqlstate=22012 batchCommand=null) state-after-failure=Open bind-batch=none rollback=none state-after-rollback=Open select1=1 rows-first=0 rows-second=0
DIAG-REPORT DX-05c harness=ok marker-in-replacement=EMPTY probe-and-commit=PostgresException(severity=ERROR invariant=ERROR sqlstate=22012 batchCommand=null) state-after-failure=Open bind-batch=none rollback=none state-after-rollback=Open select1=1 rows-first=1 rows-second=0
DIAG-REPORT DX-05d harness=ok [COMMIT-alone state=Open bind-commit-batch=System.InvalidOperationException[already-completed] assign-to-command=System.InvalidOperationException[already-completed] rollback=System.InvalidOperationException[has-completed] state-after-rollback-attempt=Open probe-without-a-transaction=PostgresException(severity=ERROR invariant=ERROR sqlstate=22012 batchCommand=null)] [ROLLBACK-alone state=Open bind-commit-batch=System.InvalidOperationException[already-completed] assign-to-command=System.InvalidOperationException[already-completed] rollback=System.InvalidOperationException[has-completed] state-after-rollback-attempt=Open probe-without-a-transaction=PostgresException(severity=ERROR invariant=ERROR sqlstate=22012 batchCommand=null)] rows-after-raw-commit=1 rows-after-raw-rollback=0
DIAG-REPORT DX-05e harness=ok marker-after-rollback-to-savepoint=VALUE commit-with-probe=none reset-all=none marker-after-reset-all=EMPTY scope-empty-after-reset-all=True probe-and-commit=PostgresException(severity=ERROR invariant=ERROR sqlstate=22012 batchCommand=null) state-after-failure=Open bind-batch=none rollback=none state-after-rollback=Open select1=1 rows-kept=1 rows-undone=0 rows-reset=0
DIAG-REPORT DX-05f harness=ok swallowed=PostgresException(severity=ERROR invariant=ERROR sqlstate=22012 batchCommand=null) probe-and-commit=PostgresException(severity=ERROR invariant=ERROR sqlstate=25P02 batchCommand=null) state-after-failure=Open bind-batch=none rollback=none state-after-rollback=Open select1=1 rows-after=0
DIAG-REPORT DX-06a harness=ok given-twice-7000-then-1500=1500ms idle-in-transaction=9s transaction-timeout=11s after-session-set-0=0 same-backend-after-pool-return=True statement-timeout-after-pool-return=1500ms idle-in-transaction-after-pool-return=9s real-runtime-data-source=opened statement-timeout=1500ms
DIAG-REPORT DX-06b harness=ok error=TimeoutException[-](inner=none) elapsed-ms=15000 lock-still-held=True batch-still-running after-lock-release=settled rows-after-release=1
DIAG-REPORT DX-06c harness=ok state-before-next-command=Open next-command=PostgresException(severity=FATAL invariant=FATAL sqlstate=25P03 batchCommand=null) state-after-failure=Broken bind-batch=System.InvalidOperationException[already-completed] rollback=System.ObjectDisposedException[-] state-after-rollback=Broken select1=not-attempted rows-after=0
DIAG-REPORT DX-06d harness=ok error=PostgresException(severity=FATAL invariant=FATAL sqlstate=25P04 batchCommand=null) elapsed-ms=1500 lock-still-held=True state-after-failure=Broken bind-batch=System.InvalidOperationException[already-completed] rollback=System.ObjectDisposedException[-] state-after-rollback=Broken select1=not-attempted after-lock-release=settled rows-after-release=0
DIAG-REPORT DX-06e harness=ok running-statement=PostgresException(severity=FATAL invariant=FATAL sqlstate=25P04 batchCommand=null) elapsed-ms=1000 state-after-failure=Broken bind-batch=System.InvalidOperationException[already-completed] rollback=System.ObjectDisposedException[-] state-after-rollback=Broken select1=not-attempted rows-after=0
DIAG-REPORT DX-07 harness=ok waited-in-commit=True applied-on-server-before-reset=True first-attempt-error=NpgsqlException[while-reading](inner=EndOfStreamException[-](inner=none)) first-attempt-returned=nothing completed-idempotency-rows-after-first-attempt=1 same-key-same-payload=the-committed-resource same-key-error=none same-key-other-payload=error:IDEMPOTENCY_CONFLICT other-payload-error=none effect-rows=1 other-payload-rows=0 outbox-rows=1 idempotency-rows=1
```

## 7. Final proposals for owner approval

Nothing in this section is applied. Each item needs the owner's approval.

### 7.1 ADR wording (OD-5): ADR-015 A4.6, commit invariant

**Owner decision (2026-12-04):** request-cancellation independence, bounded failure handling, truthful outcomes and
no blind retry are accepted, with eight refinements (§8.1). The wording below is the proposal **refined to those
requirements**. It replaces "The intended invariant stands: a started commit is never cancelled or abandoned" and the
temporary acceptance that follows it. It is applied to ADR-015 in PR 1, where the owner reviews the final text.

> **Commit invariant (owner amendment, P1-D.2).**
>
> 1. **Request-cancellation independence.** Cancellation of the request is honoured until the executor starts the
>    commit step. From then on the request's cancellation token has no effect on the commit.
> 2. **Bounded commit step: a conditional provider-level bound.** The executor sets a commit bound on the commit
>    step, and the server ends a session whose transaction exceeds the transaction limit. With the pinned settings,
>    the provider's wait is **calculated** to end once the commit bound, the provider's cancel connection (one retry
>    included) and its cancellation wait have expired. That figure follows from the inspected provider version under
>    stated conditions, among them that the database host name resolves promptly. **It is not an unconditional
>    wall-clock guarantee.**
> 3. **Truthful outcome.** Every outcome describes the executor's own transaction. It is decided from the failure
>    mode the classification supports, the phase the executor was in, and whether transaction ownership held.
>    - **Committed:** never without the server's confirmation of the executor's own transaction. The confirmation
>      counts only together with the ownership check of the same commit step.
>    - **Not committed:** only when sufficient evidence establishes that the original transaction was not applied.
>      Two situations can provide it, and only while nothing indicates an ownership violation:
>      - the executor never sent the COMMIT;
>      - the commit step failed in a supported failure mode: the server reported a non-fatal error and the session
>        stayed usable.
>
>      Neither is unconditional proof of a rollback. If ownership was violated, earlier work may have been committed
>      although the executor never sent COMMIT, and although the server reported an error on an open connection.
>    - **Ownership violation:** when the executor finds that its transaction was ended or replaced behind it, it
>      reports that, and it reports the effects of the earlier work as **unknown**.
>    - **Ambiguous:** every other case, including every outcome the classification does not recognize or support.
>      It is reported as a failure that may have been applied. It is never reported or classified as a rollback, or
>      as "not applied".
> 4. **No blind retry.** The executor never repeats a commit or a transaction. A caller repeats an operation after an
>    ambiguous outcome only through a repeat-safe path, as the backend standards define it.
> 5. **What is not guaranteed.**
>    - A transport failure, a bound that expires without an answer, or a process that stops during the commit step
>      leaves the outcome unknown to the caller. No configuration removes this. "Never abandoned" is not part of the
>      invariant.
>    - **The ownership check runs on commit paths only.** A premature COMMIT behind the executor that is followed by
>      a rollback outcome, an exception or an aborted transaction, and a partial rollback through a savepoint, are
>      not detected at runtime. This limitation is accepted **for development only**. Its production disposition is
>      open.
>    - A session the server ended is not proof that the client reclaimed its connection.
> 6. **No new public contract.** The outcome classes are internal. No public result type and no API contract is
>    introduced; callers observe the existing exceptions and HTTP answers.
>
> **Evidence:** P1-D.2 evidence §6 (run 47415408153, provider-level). A commit timeout the server answered left the
> session intact and nothing committed; a commit timeout whose answer was withheld after an applied COMMIT produced
> the same exception with a lost session; the server's statement limit did not act on the commit step.
>
> **M-1** stays Major and open until the timeout policy and its tests are merged. This amendment defines what
> "resolved" will mean; it does not resolve it.

### 7.2 Recommended timeout and pool configuration (OD-6)

**Owner decision (2026-12-04): the values below are approved as initial development and test defaults** (§8.2).
They are not production values. Production values remain subject to the deployment topology, connection budgets,
reserved connections, rolling-deployment capacity and load verification. The Migrator stays unaffected.

**Timeouts (identical for the three runtime data sources; the Migrator is not affected):**

| Setting | Recommended | Where it is pinned | Why this value |
|---|---|---|---|
| `statement_timeout` (S) | 15 s | startup option, appended by the factory | far above the API's p95 target of 500 ms and above any statement that exists; above the idempotency reservation's own 5 s lock wait and the lease verifier's 5 s, so those keep their own answers; below C |
| `idle_in_transaction_session_timeout` (I) | 30 s | startup option | a transaction parked by the application (the longest legitimate gap is password hashing or handler CPU work, well under a second) releases its locks and snapshot |
| `transaction_timeout` (X) | 60 s | startup option | bounds a busy transaction; longer than S and I, as PostgreSQL requires for all three to apply [D]; shorter than the worker lease of 120 s |
| `lock_timeout` | not set | n/a | S bounds a lock wait; the idempotency reservation keeps its own value |
| `CommandTimeout` (C) | 20 s | connection setting, forced | S plus 5 s for the answer to travel: the server answers first for statements of the work |
| Commit bound (Cc) | 20 s | the commit batch's own timeout | a production COMMIT has no work before its commit record (F-20); 20 s without an answer means an unhealthy server or network |
| `CancellationTimeout` (K) | 2 s | connection setting, forced | the provider's default, made explicit |
| `Timeout` (W): connect, pool wait, and the cancel connection | 5 s | connection setting, forced | a request fails fast when the pool is exhausted, before any transaction begins; it also bounds each attempt of the provider's cancel connection |
| Host shutdown timeout (H) | 35 s | `HostOptions`, API and Worker | above the worst-case commit wait of 30 s |
| TCP keepalive | not pinned | operations | not needed for the bounds above |

**Ordering that these values satisfy:**
- statements of the work: 5 s (own lock waits) < S 15 s < C 20 s;
- the commit step: the worst-case wait is the larger of `Cc + W + K` (27 s) and `Cc + 2W` (30 s), so 30 s. That is
  below the worker's lease margin (40 s) and below H (35 s);
- I 30 s and X 60 s are above S; X is below the lease (120 s).

**Pools (`MaxPoolSize`, forced; `MinPoolSize` 0):**

| Process | Runtime | Control | Scheduler | Total | Basis |
|---|---|---|---|---|---|
| API | 20 | 10 | n/a | 30 | one connection per request at a time; 20 concurrent tenant transactions per instance is far above what the p95 target needs |
| Worker | 4 | 2 | 4 | 10 | one job at a time [S], plus its heartbeat on the scheduler connection; the control plane has no worker-side user yet |

**Budget rule:** the sum over all processes, plus the Migrator (1) and a reserve for administration and monitoring
(about 15), stays below the server's limit minus its reserved connections. With PostgreSQL's default limit of 100:
one API and one Worker use 40; two APIs and one Worker use 70. A third API instance needs a higher server limit or
smaller pools. **This is the part that must be re-evaluated with real deployment facts.**

**Two caveats on the commit bound [P]:**
- `Cc + 2W` exists because the provider retries a failed cancel connection once when GSS encryption is in its
  default "prefer" mode. Pinning that mode to "disable" would reduce the worst case to 27 s and would also close
  the `PGGSSENCMODE` environment path (the same kind of path as `PGOPTIONS`, F-44). **Owner decision (2026-12-04):
  the GSS encryption mode is not changed or disabled.** The worst case therefore stays 30 s.
- **A session the server ended is not proof that the client reclaimed its connection** (owner decision). The
  server-side limits free the server's locks and snapshot; the client-side pool slot is a separate question
  (§2.6.4 item 6).
- Name resolution in the provider's synchronous connect has no timeout (`NpgsqlConnector.cs:1321`). The bound above
  assumes the database host resolves promptly.

**Effective settings and override protection:**
- every value above is written by the factory after the connection string is parsed, as the five flags are today, so
  a connection string cannot weaken it;
- the startup options are appended after any options the connection string carries (the later value wins: DX-06a);
  the existing role check and its refusals are unchanged, and the `PGOPTIONS` path is closed (F-44);
- one test asserts the effective settings of all three data sources (TC-01), one the server-side values as the real
  roles and after a pool return (TC-02), one the override attempts (TC-13);
- tests reach short values through an internal factory overload, not through configuration.

### 7.3 PR grouping (OD-9) and acceptance criteria

**Owner decision (2026-12-04): the three-PR grouping is approved** (B+C; then A; then D with the historical errata),
with the acceptance matrix and the fallback split for PR 1 preserved (§8.3). The evaluation that led to it:
- **B and C belong together.** B's timeout rows (TB-07, TB-08, TB-16) need the short-timeout seam and the relay that
  C introduces, and C's outcomes are B's classes. Split, the seam would be built twice.
- **It stays reviewable** if the PR is built in two ordered commit groups, B then C, with CI green on the B group
  before the C group is pushed. B touches the two executors; C touches the three data-source factories, the two
  hosts and one line of each executor's commit step.
- **It stays safe** because the provider signals both rest on were executed (§6), and every row keeps its negative
  control.
- **Fallback:** if the B group's review finds a Blocker or Major, the C group moves to its own PR (the earlier
  four-package sequence).

| | PR 1: B + C | PR 2: A | PR 3: D and the closeout |
|---|---|---|---|
| Content | the internal outcome classes and events; cleanup after a failed commit; removal of the attribution branch; reworded claims; pinned client settings; server-side session timeouts; the commit bound; pool sizes; host shutdown timeouts | the ownership marker on both executors; marked committing `Unscoped` transactions and enforced rollback-only ones (U3); the refused-rollback rule; the constant screen; the savepoint API check; the known-risk test converted | the standards text on ambiguous outcomes and repeat safety; the acknowledgement-loss tests; the Identity repeat table; the historical errata; the final status record |
| Risk | HIGH | HIGH | MEDIUM |
| Depends on | this design approved; §7.1 and §7.2 approved | PR 1 merged | PR 1 merged (it reuses the relay) |
| ADR and records | ADR-015 A4.6 (§7.1); standards §10; inventory RS-21 to RS-24 if the cleanup changes them | ADR-015 A4.6 (the begin round trip for committing `Unscoped` transactions); standards §10; inventory rows of the scope statements and probes | standards §10; evidence errata; the P1 plan |
| Acceptance | TB-01 to TB-16 and TC-01 to TC-14 pass with their negative controls on the real roles | TA-01 to TA-25 pass with their negative controls; `KnownRisk-ControlPlaneReplacedTransaction` is converted for commit paths; TA-20 and TA-22 carry a known-risk trait | TD-01 to TD-09 pass; every errata item of §2.16 is done |
| For every PR | the checks change-aware CI selects are green; `code-reviewer` (Opus) and `security-reviewer` find no Blocker or Major; no API, schema, grant, RLS or dependency change; the open items of §7.8 stay recorded as open |||

The 67 rows of §2.13 are reused as they are, with one row changed by the diagnostic (TC-04). Until PR 2 adds the
ownership rule, a refused rollback in PR 1 is class 9, which is safe.

### 7.4 Caller inventory for the `Unscoped` decision (OD-4) [S]

Every production call of the control-plane executor, at `e15d0dc`:

| Call site | Options | Outcome | Under U3 |
|---|---|---|---|
| `VerificationReissue.FindAsync` (`VerificationReissue.cs:23`), used by Register and Resend | `Unscoped` | always a rollback outcome | declared rollback-only: no marker, no added round trip; a commit outcome is refused |
| `VerificationReissue.ReissueAsync` (`:30`) | `ForUser` | commits only when a token is issued | marker in the existing user-scope statement: no added round trip |
| `RegisterHandler` (`RegisterHandler.cs:43`) | `ForUser` | commits only when a token is issued | the same |
| `VerifyEmailHandler` (`VerifyEmailHandler.cs:40`) | `Unscoped` | commits on activation | marked: **one added round trip at begin**. The only one |

No other production code calls the executor. The control-role marker was executed (§6.2).

### 7.5 Logging conditions (OD-7)

- **Event-ID uniqueness:** the production code defines exactly 41001, 41002 and 41003. 41004 and 41005 are free [S].
- **Severity:** as §2.5.4. An ownership violation is Critical; an ambiguous outcome is Error.
- **Redaction:** the fields are the class, the phase, the exception type name, the SQLSTATE, the severity, the
  session state and the rollback state. TB-11 fails if anything else appears.
- **Genuine failures are preserved:** 41001 and 41002 stay for cleanup steps after the outcome. An ownership
  violation always logs. No event is filtered; the one that disappears belonged to a call the executor no longer
  makes (§2.5.3, confirmed by §6.2).

### 7.6 The non-commit-path limitation (OD-11)

- **Accepted by the owner for development only.**
- **What is not claimed:** runtime prevention of a premature `COMMIT`; detection of one that is followed by a
  rollback outcome, an exception or an aborted transaction; runtime detection of a savepoint rollback (executed:
  DX-05e).
- **Production disposition: open.** It is recorded as a production-readiness item of its own in the P1 plan. Closing
  it needs either runtime prevention (the text screen A2, or a savepoint refusal) or an explicit owner risk decision
  for production.

### 7.7 Is P1-C independent enough to proceed?

**Owner decision (2026-12-04): P1-C is authorized as the next work package, and P1-D.2 implementation is paused
until P1-C is merged and this design's data-source delta has been reviewed** (§8.4). The assessment that led to it:

Yes, and it fits best before PR 1.
- P1-C (one role-verification helper for the three data sources) depends on nothing in the production-readiness
  list and on no part of this design [S].
- It changes the same three data-source factories that PR 1's timeout part changes. Done first, the shared builder
  exists, and PR 1 pins the settings and the startup options once instead of three times.
- Done after PR 1, it would have to carry the pinned settings into the shared builder: more rework, same result.
- It does not wait for M-1, the marker, or any other open item. Serial execution applies either way.
- It is carried out on its own branch and recorded in `docs/evidence/P1-C.md`, not here.

### 7.8 Final owner design-approval gate (decided: see §8)

The four requests of this gate (the corrected design, the ADR wording, the configuration, the PR grouping and the
order of P1-C) were decided by the owner on 2026-12-04. The decisions are in §8.

**Open, and staying open:**
- M-1 (Major): development-only acceptance until PR 1 is merged with its tests;
- `KnownRisk-ControlPlaneReplacedTransaction`: until PR 2;
- the non-commit-path ownership limitation: development-only acceptance, production disposition open (§7.6);
- the P1-D requirements (server-side transaction timeout policy, abandoned-connection recovery, pool exhaustion
  assessment): until PR 1, and the pool budget until deployment facts exist;
- the historical errata: until PR 3;
- I01-T03;
- the Identity repeat answer of `VerifyEmail` (OD-8): a separate Identity item, not created by this note;
- the findings outside this package (§4.3).

## 8. Final owner decisions (2026-12-04)

**Approved design:** `822bea42e8e79935d50eed8dbe47b8c8a4d1815c`, reviewed against main `e15d0dc` (workflow §3). The
diagnostic results of §6 are accepted. The commit that records this section changes wording only, to the
requirements below; it adds no design.

### 8.1 ADR invariant

Accepted: request-cancellation independence, bounded failure handling, truthful outcomes and no blind retry.
Refinements required by the owner, and where §7.1 now meets each:

| # | Requirement | In §7.1 |
|---|---|---|
| 1 | Never report committed without confirmation of the executor's own transaction | item 3, "Committed" |
| 2 | Report not committed only when sufficient evidence establishes that the original transaction was not applied | item 3, "Not committed" |
| 3 | The executor not sending COMMIT is insufficient if transaction ownership has been violated | item 3, "only while nothing indicates an ownership violation", and the sentence after the two situations |
| 4 | A server error and an open connection are not unconditional proof of rollback; classification must use the supported failure mode, phase and ownership assumptions | item 3, opening sentence and "Neither is unconditional proof" |
| 5 | Unknown or unsupported outcomes remain ambiguous | item 3, "Ambiguous" |
| 6 | Ownership violations report unknown earlier effects | item 3, "Ownership violation" |
| 7 | The calculated commit wait is a conditional provider-level bound, not an unconditional wall-clock guarantee | item 2 |
| 8 | The development-only non-commit-path limitation and its open production disposition are preserved | item 5 |
| | No new public result type or API contract | item 6 |

**Consequence for the classification (§2.5.2), to be carried into PR 1 and PR 2 without a new design:** classes 2 to
5 ("not committed") hold only under the ownership assumption. Where the executor has evidence of an ownership
violation, class 7 takes precedence and the earlier effects are unknown. Where it has none because the check cannot
run (paths that do not commit), the claim describes the executor's own transaction only, as §2.4.3 item 3 and §7.6
already state.

### 8.2 Configuration

Approved **as initial development and test defaults**:

| Setting | Value |
|---|---|
| `statement_timeout` | 15 s |
| `idle_in_transaction_session_timeout` | 30 s |
| `transaction_timeout` | 60 s |
| `CommandTimeout` | 20 s |
| Commit bound | 20 s |
| `CancellationTimeout` | 2 s |
| Connection and pool wait `Timeout` | 5 s |
| Host shutdown timeout | 35 s |
| API pools | runtime 20, control 10 |
| Worker pools | runtime 4, control 2, scheduler 4 |
| `MinPoolSize` | 0 |

- The Migrator stays unaffected.
- The GSS encryption mode is not changed or disabled.
- Production values remain subject to the deployment topology, connection budgets, reserved connections,
  rolling-deployment capacity and load verification.
- Server-side session termination is not proof of client-side connection reclamation.

### 8.3 Delivery

Approved: three PRs.
1. **B+C:** outcome classification, logging and the timeout policy.
2. **A:** transaction ownership.
3. **D:** retry safety and the historical errata.

The approved acceptance matrix (§2.13, with the changed TC-04) and the fallback split for PR 1 (§7.3) are preserved.
These decisions are recorded on this design branch. No standalone design PR is opened.

### 8.4 Sequencing

- **P1-D.2 implementation is paused** until P1-C is merged and its relevant design delta is reviewed.
- **P1-C is authorized** as the next work package (its own branch and evidence file).
- **After P1-C is merged and main CI is green,** this design is checked against the changed data-source factories.
  Only that delta is reviewed, not the whole design: §2.6.4 items 1 and 2, §7.2 "Effective settings and override
  protection", and the rows TC-01, TC-02, TC-12 and TC-13.
- All open production-readiness requirements and both diagnostic branches are preserved.

**Not done:** no production change, no merge, no deployment, no closed gate, no P1-D.2 implementation, no P1-B.

## 9. Design delta after P1-C (data sources)

### 9.1 What changed under the design

- **Main moved from `e15d0dc` to `cec159e`** (PR #29, P1-C). Post-merge main CI
  [47446751626](https://github.com/ersngn/docrelay/actions/runs/47446751626): success, 1695 tests, 0 failed.
- **The only commit that touches a source this design names is the P1-C refactor** (`dd76f05`): the runtime,
  control-plane and scheduler data sources now build through one internal `RoleVerifyingDataSource.Build`, which forces
  the five connection flags and installs the role check.
- **P1-C also added tests this work must keep green:** only that builder creates a data source, and only the three
  `Create` members call it, one call site each; the forced flags for all three sources; the check statements by
  fingerprint; the credential and preset matrices; fail-closed behaviour.

### 9.2 What does not change

The invariants (§2.3), the outcome classes and rules (§2.5), the ADR wording (§7.1), the approved values (§8.2), the
PR grouping (§8.3), the test matrix and its IDs (§2.13), and every open production-readiness requirement.

### 9.3 What changes: where the settings are applied, not what they are

| Design statement | As approved | After P1-C |
|---|---|---|
| "Pin the client-side settings in the three data-source factories" (§2.6.4 item 1, §7.2) | three places | **once, in the shared builder**, next to the five flags. `Build` takes one more argument: `Build(connectionString, verification, limits)`. No second `Build` overload and no helper that creates a data source is added |
| "The factory appends its settings after any options the connection string carries" (§2.6.4 item 2) | three places | once, in the shared builder, in the `-c name=value` form. The role check and its refusals are untouched |
| The timeouts (§8.2) | forced by each factory | **constants of the limits type, not an input of any host.** Production code never supplies them. The limits type rejects a value that would switch a bound off (zero, negative, or a duration that rounds to zero seconds), so a short test value can never silently remove a bound |
| Pool sizes per host and role (§8.2) | the values, not the route | **code constants per host, not configuration.** Each host states its sizes in one small options value: API runtime 20 and control 10; Worker runtime 4 and control 2. The scheduler source exists only in the Worker and is always 4. The runtime and control registrations read the value and fall back to the API sizes when a host states none; the test below covers both hosts, so a Worker that forgets its sizes fails it |
| "Tests reach short values through an internal factory overload" (§7.2) | one overload per factory | each factory has one internal `Create` overload that takes the pool size and, for tests only, the limits. The public `Create(connectionString)` and the registrations reach the builder through it. The builder keeps exactly three call sites, so P1-C's architecture test holds unchanged |
| The commit bound is "the commit batch's own timeout" (§7.2) | set by the executor | each data-source wrapper carries the limits it was built with (internal). Both executors already hold the wrapper, so they set the batch timeout from it without a new member of their own. A test that builds a source with short limits therefore also shortens the commit bound |
| The role check's own timeout (P1-C left it to this work) | the provider default | the role check runs under the pinned command timeout and the server's statement limit like every statement. A check that exceeds them fails, and the connection is refused |

**What PR 1's timeout part touches, in addition to the list of §7.3:** `RoleVerifyingDataSource.cs`, the three
registrations, and the pool-size options value.

### 9.4 Effect on the test matrix

No row of §2.13 is added or removed.

| Row | Effect |
|---|---|
| TC-01 (effective settings of all three sources) | two parts. **Unit:** new test methods next to P1-C's flag test, which is left as it is (its recorded mutant kills stay valid), for the pinned settings and the rejected limit values. **Per host:** the data sources are resolved from each host's real service registration (API and Worker, no database) and every effective setting is asserted: the five flags, the three client timeouts, the startup options and that host's pool sizes. Negative controls: a registration that passes other timeouts; the Worker without its sizes |
| TC-02 (server-side values as the real roles, also after a pool return) | unchanged |
| TC-12 (the Migrator carries no forced timeout) | unchanged: the Migrator does not use the builder |
| TC-13 (override attempts; role and scope refusals kept) | the refusal half already exists as P1-C's credential and preset matrices and must stay green unchanged. TC-13 adds the override half, including connection-string options that end in a backslash: the open must be refused, or the pinned value must still hold |

**One P1-C test changes, mechanically.** P1-C's fail-closed test passes `Build` as a method group with two parameters.
With the third argument it passes a lambda that supplies the pinned limits. Its statements, assertions and in-suite
negative control are unchanged; nothing is weakened. No other P1-C test changes.

### 9.5 Constraints P1-C adds for this implementation

- `Build` keeps exactly one owner and three callers: no overload that delegates to another, no helper that creates a
  data source, no new caller (P1-C's architecture test).
- The substring `OpenConnection` stays out of any file that names `RuntimeDataSource` or `ControlPlaneDataSource`
  (the source-text guardrails).
- The check statements and refusal messages stay byte-identical (P1-C's fingerprint and message tests).
- A test that builds a source with short limits also shortens the bound of the role check at open. Such tests keep
  their limits long enough for the check, so a timed-out check cannot be mistaken for the outcome under test. A check
  that times out on the client still refuses the connection, as a provider timeout rather than a server error.
- No inventory change follows from the delta: startup options are connection settings, not SQL statements.

### 9.6 Review and approval of the delta

**`architect-reviewer`, focused on §9 (design branch `eb123b0`, main `cec159e`): revise, then see below.** It judged
the direction sound (the settings applied once, in the shared builder) and found no change to risk, scope, the
invariants, the approved values or the three-PR grouping. It approves nothing.

| # | Severity | Finding | Resolution |
|---|---|---|---|
| Major-1 | Major | A limits argument on `Build` breaks P1-C's fail-closed test, which passes `Build` as a two-parameter method group; the obvious workarounds would break P1-C's architecture test | §9.3 names the exact shape; §9.4 lists the one mechanical test change; §9.5 forbids the workarounds |
| Major-2 | Major | The production route for pool sizes went through the overload meant for tests, and no test pinned the timeouts on the route the hosts use | §9.3: timeouts are constants that no host supplies, and only pool sizes are a host input; §9.4: the per-host test asserts every effective setting |
| Minor-1 | Minor | The pool-size value was underspecified (constants or configuration; the scheduler's default; a Worker that forgets its sizes) | §9.3 |
| Minor-2 | Minor | A limit of zero, or one that rounds to zero, switches a bound off | §9.3: rejected at construction |
| Minor-3 | Minor | Keep P1-C's flag test untouched; put the per-host check at host level | §9.4 |
| Minor-4 | Minor | Options ending in a backslash could swallow the first appended setting unless the `-c name=value` form is used | §9.3 fixes the form; §9.4 adds the case to TC-13. The behaviour itself is checked in PR 1's CI, not here |
| Minor-5 | Minor | Short test limits also shorten the role check | §9.5 |

**Reproduction request RR-1 (read-only):** `git log --first-parent e15d0dc..cec159e` shows only the merge of PR #29,
and its changes under `src/` are the builder and the three factories. §9.1 is confirmed.

**Confirmation on `7372d75`: the delta is ready for the owner's approval.** Major-1 and Major-2 are resolved, the
Minors are addressed, and there is no new Blocker or Major. One remark stands: that the limits overload is "for tests
only" is a convention, enforced on the production callers by the per-host test.

**Owner decision (2026-12-05): the delta is approved at `a94dde3bd8d55111018f288ddc9ad47229aee5e3`.** PR 1 proceeds
with the approved scope, invariants, configuration values and test matrix; no further design investigation.

## 10. PR 1: outcome classification, logging and timeout policy (implementation record)

PR [#30](https://github.com/ersngn/docrelay/pull/30), branch `task/P1-D.2-transaction-ownership-integrity`. HIGH.
Built in the two approved commit groups: classification and logging first, CI green on it, then the timeout policy.
No API, schema, grant, RLS, dependency or CI change. Not a backlog story: no progress entry.

### 10.1 What changed

| Area | Change |
|---|---|
| Classifier (new, internal) | `TransactionOutcomeClassifier` decides the class from the step, the kind of failure and whether the session survived. `TransactionOutcomeReport` holds the event's fields |
| Both executors | the commit step is classified; after a failed commit step the provider's rollback is not called; a failed rollback is reported by the outcome event; outcome events 41004 (control plane) and 41005 (tenant) |
| Tenant executor | the attribution flag `EndedByServer` is removed; the three refusal messages describe the executor's own transaction only |
| Shared builder | `RoleVerifyingDataSource.Build(connectionString, verification, limits)` forces the client limits, pooling and the pool size, and appends the server limits to the startup options |
| Limits (new) | `DataSourceLimits` (internal; the pinned values; rejects a value that would switch a bound off) and `HostDatabaseLimits` (public; pool sizes per host, shutdown timeout) |
| Factories and registrations | each factory has one internal `Create(connectionString, limits)`; the public `Create` and the registration reach the builder through it. The registrations pass the pinned limits with the host's pool size |
| Commit bound | each executor sets the commit batch's timeout from the limits its data source was built with |
| Hosts | API and Worker register their pool sizes and set the shutdown timeout |
| Records | ADR-015 A4.6 (the approved wording of §7.1); backend standards §10; the P1 plan's status row |

### 10.2 Decisions taken inside the approved design

| # | Point | What was done | Why |
|---|---|---|---|
| 1 | Ownership violation in this PR | only the structural signal is implemented: a commit batch the provider refuses to construct on an open connection. The caller gets an `InvalidOperationException` that says the effects of the earlier work are unknown | §2.5.2 rule 7 needs no marker for this signal. The marker's signal and the refused-rollback rule are PR 2; until then a refused rollback is the unknown class (§7.3) |
| 2 | Shape of the factory overload | `Create(connectionString, limits)`, where the limits carry the pool size, and `DataSourceLimits.Pinned(poolSize)` for production callers | keeps `Build` at the three arguments §9.3 fixed; no host can supply a time limit |
| 3 | A saturated pool (TC-10) | no outcome event is logged | no transaction began, so there is no transaction outcome; the caller gets the provider's failure after the pool wait |
| 4 | Control-plane refusal message | unchanged ("it cannot commit") | it already claims nothing about a rollback |
| 5 | Test pool sizes | harnesses register the size a test wrote into its connection string as the host value | the data source now forces its pool size, so a connection string can no longer set it |
| 6 | **TB-14's shape** | the approved row is "a command of the work is still running at the commit (unawaited)". The delivered test leaves an unconsumed reader on the same flow instead. The class, the caller's exception and the recovery are the same; a command in flight on a second flow is **not** tested | the original shape used one connection from two flows and is the probable cause of the cancelled CI run (finding F-a). **Needs the owner's acceptance** (§10.9) |
| 7 | Tenant disqualification without a failed command (an overlap, a nested claim, work still running, a failed enlistment) | logged as the aborted-transaction refusal (Warning), like a failed command | the tenant executor keeps one disqualification flag and one refusal for all of them; "not committed" is true for each. §2.5.2 names contract refusals as class 2 for the control plane's exceptions, which are unchanged |
| 8 | Worst-case commit wait | the code calculates the conservative sum, commit bound + two cancel-connection attempts + cancellation wait: **32 s** with the pinned values, not the 30 s of §7.2 | §7.2 took the two provider paths as exclusive. If the first cancel attempt times out and the retry gets through, the cancellation wait follows. 32 s is still below the shutdown timeout (35 s) and the lease margin (40 s), and it is what the ADR wording adds up |
| 9 | Pooling | forced on in the shared builder | found by both reviews: with `Pooling=false` neither the pool size nor the pool wait bounds anything. A multi-host connection string (one pool per host) is recorded, not rejected |
| 10 | The M-1 sentence of the ADR | the approved sentence of §7.1, followed by one sentence that closing M-1 after the merge is the owner's decision | the owner's instruction that M-1 is not closed by this work |

### 10.3 Test matrix

Every row of §2.13's TB and TC tables. "Both" means one test per executor, in `ControlPlaneOutcomeTests` /
`TenantOutcomeTests` (TB) or `ControlPlaneTimeoutPolicyTests` / `TenantTimeoutPolicyTests` (TC and the timeout rows of
TB). All database tests run as the real roles on PostgreSQL 17, and read durable state through the owner connection.

| Row | Test |
|---|---|
| TB-01, TB-15 | `TransactionOutcomeClassifierTests` (unit: 19 commit-failure inputs, the construction and rollback rules, the localized severity) |
| TB-02, TB-03 | both: `A_commit_the_server_rejects_is_logged_once_as_not_committed_without_a_cleanup_event`. Control plane only: the provider fact behind it, `After_a_commit_the_server_rejected_the_provider_refuses_a_rollback_on_an_open_connection`. Tenant: `A_throwing_logger_never_replaces_the_failure_of_a_rejected_commit` |
| TB-04 | both: `A_swallowed_command_failure_is_refused_before_the_commit_…`, `A_reader_failing_mid_stream_is_refused_by_the_probe_…` |
| TB-05 | both: `A_session_terminated_during_the_commit_is_ambiguous_never_a_rollback_claim` |
| TB-06 | both: `A_lost_answer_to_an_applied_commit_is_ambiguous_and_the_row_is_present` (relay) |
| TB-07, TC-09 | both: `A_commit_held_beyond_the_commit_bound_is_cancelled_by_the_provider_and_reported_as_not_committed` (commit bound 1 s, command timeout 20 s) |
| TB-08 | both: `An_answer_withheld_beyond_the_commit_bound_after_an_applied_commit_is_ambiguous` (relay) |
| TB-09 | both: `A_session_terminated_during_the_work_is_a_loss_before_the_commit`, `A_swallowed_failure_on_a_terminated_session_…` |
| TB-10 | unchanged and green: `ControlPlaneFaultTests`, `TenantTransactionFaultTests` (cleanup failures, throwing logger) |
| TB-11 | both: `The_executors_events_never_contain_a_parameter_value_or_a_server_message`; unit: `The_report_carries_no_message_text_and_only_well_formed_codes` |
| TB-12 | both: `A_confirmed_commit_and_a_rollback_outcome_log_no_outcome_event` |
| TB-13 | both: `A_transport_failure_while_the_commit_is_sent_is_ambiguous_not_a_loss_before_the_commit` (relay) |
| TB-14 | control plane: `A_command_still_open_at_the_commit_is_the_unknown_class_never_a_success` (an unconsumed reader: decision 6), and `After_an_unknown_class_failure_the_reused_connection_carries_no_user_and_no_uncommitted_work` (a pool of one) |
| Ownership signal of this PR (decision 1) | both: `A_transaction_ended_behind_the_executor_is_an_ownership_violation_with_unknown_effects` (a raw ROLLBACK: the write is gone; a raw COMMIT: it is durable) |
| TB-16 | both: `The_transaction_limit_firing_during_the_commit_is_ambiguous` |
| TC-01 | unit: `DataSourceLimitsTests`; per host: `HostDatabaseLimitsTests` (the data sources resolved from each host's real registration) |
| TC-02 | `SessionLimitTests.The_session_limits_are_defaults_that_survive_the_pool_reset` (three roles) |
| TC-03 | both: `A_statement_waiting_on_a_row_lock_is_ended_by_the_statement_limit_and_the_session_survives` |
| TC-04 | both: `The_statement_limit_does_not_act_on_the_commit_step` |
| TC-05 | both: `A_transaction_parked_by_the_work_is_ended_by_the_idle_limit…` |
| TC-06 | both: `A_transaction_that_exceeds_the_transaction_limit_during_the_work_is_ended_before_the_commit` |
| TC-07 | tenant: `An_abandoned_command_blocked_on_a_lock_is_ended_by_the_statement_limit_and_its_pool_slot_returns` |
| TC-08 | unchanged and green: the cancellation-during-commit tests of both executors |
| TC-10 | both: `A_saturated_pool_fails_the_next_transaction_after_the_pool_wait_before_anything_begins` (no outcome event: decision 3) |
| TC-11 | `HostShutdownTests` (a generic host, which is the Worker's host type, with the real executor and a held COMMIT); the configured value of both production hosts in `HostDatabaseLimitsTests`. **The API host's handling of a request in flight at shutdown is not executed** (§10.9) |
| TC-12 | `PersistenceGuardrailTests.The_migrator_never_uses_the_role_verified_data_sources_or_their_limits` |
| TC-13 | `SessionLimitTests.Options_in_the_connection_string_cannot_switch_a_limit_off`, `Options_ending_in_a_backslash_never_leave_a_limit_off` (three roles); the refusal half is P1-C's `RoleVerificationTests`, unchanged except for the builder's new argument (§9.4) |
| TC-14 | both: `A_session_level_change_of_a_limit_by_the_work_does_not_reach_the_next_user_of_the_connection` |

### 10.4 Negative controls

| Kind | Result |
|---|---|
| Planted defects, run locally (build, then the unit or architecture tests that must catch them) | **35 of 35 caught.** They cover every classification rule and its matrix control (a FATAL error taken as "not committed", a lost session taken as a loss before the commit, every timeout taken as "not committed", the localized severity, an unknown failure taken as "not committed", the report carrying a message), every pin (each client limit, pooling, the pool sizes, each of the three session limits, options replaced or placed first), the limit validation, the pinned values and their ordering, P1-C's flag test, and the Migrator guardrail |
| In the suite, on the real roles | the host stopped with a shutdown timeout below the commit wait gives up before the commit ends; a composition without host limits fails the Worker assertion; a source built with other time limits fails the effective-settings assertion; the commit held three times longer than the statement limit still commits (so the short commit bound, not another limit, ends TB-07's commit) |
| **Not executed** | a mutation run of the executors themselves on PostgreSQL: the rollback restored after a failed commit, the commit batch left on the default timeout, the session state ignored, the exception passed to the logger. Local Docker is unavailable, and a remote mutation run needs the owner's authorization (§10.9). By reading, the tests would catch each: a restored rollback, for example, now shows as a second outcome event (not as a cleanup event, as the design's matrix said), which the single-event assertion rejects. That is reasoning, not executed evidence. What the local controls do not show is that the executors feed the classifier correctly |

### 10.5 Runs

| Where | Head | Result |
|---|---|---|
| Local (no Docker: unit, architecture and script tests only) | every pushed head | Release build 0 warnings, 0 errors; unit 291; architecture 90; scripts 183; repository hygiene passed |
| PR CI [47498658592](https://github.com/ersngn/docrelay/actions/runs/47498658592) | `acd22d9` (classification group) | **cancelled** at the backend job's 20-minute limit; the integration assembly had not ended (finding F-a) |
| PR CI [47500923519](https://github.com/ersngn/docrelay/actions/runs/47500923519) | `5c6dcd5` (classification group, one test rewritten) | **success**: 1748 tests, 0 failed, 0 skipped; `CI gate` success |
| PR CI [47501873777](https://github.com/ersngn/docrelay/actions/runs/47501873777) | `a79d4fe` (timeout group added) | **success**: 1806 tests, 0 failed, 0 skipped; `CI gate` success |

| PR CI [47502566824](https://github.com/ersngn/docrelay/actions/runs/47502566824) | `66911dd` (records and one provider test; the head both reviews read) | **success**: 1807 tests, 0 failed, 0 skipped; `CI gate` success |

| PR CI [47505595374](https://github.com/ersngn/docrelay/actions/runs/47505595374) | `b1ab6a0` (the review corrections; **the last head that changes code or tests**) | **success**: 1813 tests, 0 failed, 0 skipped; `CI gate` success |

Change-aware CI selected the backend scope for each run (no frontend or contract change). The commit that records the
confirmation results below changes only this file; its own run is in the PR description.

### 10.6 Findings (classified; no task created)

| # | Finding | Class |
|---|---|---|
| F-a | The first CI run of the classification group was cancelled at the job's 20-minute limit with the integration assembly still running; the runner names no test until an assembly ends. The run after one test was rewritten is green. That test left a command of the work in flight on the control-plane connection at the commit, from a second flow. **Probable cause, not confirmed by a run:** the provider's disposal met the in-flight command. By reading, the base ran the same disposal after its refused rollback, so the hazard is probably not introduced here; no run on the base shows it. **The hold may be without limit:** the run was cancelled at 20 minutes, so the bounded-wait invariant (I-19) is not shown for this scenario. The control-plane executor has no runtime protection against an unawaited command. The tenant executor protects against unawaited EF commands and joined operations; by reading, a raw command in flight on the tenant connection would meet the same disposal. The programming contract forbids all of it, and no production path does it. With the smaller pools a request stuck this way holds 1 of 10 (API) or 1 of 2 (Worker) control connections | production-readiness requirement; **the owner's acceptance for development is requested** (§10.9) |
| F-b | EF Core's own command-failure log entries carry the exception object, whose server message can echo a value. The executors' events do not (TB-11, whose assertion covers the executors' log category only). EF's logging is not changed here | production-readiness requirement (log configuration of the hosts, before any real data) |
| F-c | The Worker's scheduler and control pools are small (4 and 2); a deployment with more concurrent jobs per process needs other sizes. A connection string that names several hosts gets one pool per host | part of the open production values (§8.2) |
| F-d | The server-side limits are requested through startup options and verified by tests, not at runtime: a proxy that drops the startup options would remove them silently. A session the server ends for a limit breaks its connection, and the provider then clears that pool | part of the open production values (§8.2) |

### 10.7 Still open after this PR

Unchanged, and not closed by this PR: M-1 (Major; production values and their verification), the three P1-D
production-readiness requirements (server-side timeout policy values, abandoned-connection recovery on the client
side, the pool budget of a real deployment), `KnownRisk-ControlPlaneReplacedTransaction` (PR 2), the non-commit-path
ownership limitation (OD-11), the historical errata (PR 3), I01-T03.

### 10.8 Independent reviews (head `66911dd`, separate read-only contexts)

**`code-reviewer` (Opus): no Blocker; 2 Major; 8 Minor.** It confirmed the classification of every ending path, no
false success, one event per outcome, the values and pins, the unchanged Migrator and P1-C's guarantees.

**`security-reviewer`: no Blocker; 2 Major; 5 Minor; one open acceptance condition.** It found no path that reports a
commit without confirmation or claims a rollback on a lost session, no weakened P1-C guarantee, clean outcome events,
and no way to switch a bound off through the limits type.

| Finding | Severity | Resolution |
|---|---|---|
| `Pooling=false` in a connection string switches the forced pool size and pool wait off (both reviews; confirmed outside the repository: the provider builds an unpooled data source) | Major | **fixed, confirmed by both reviewers:** pooling is forced on; both override strings carry `Pooling=false`; the effective value is asserted; a planted defect is caught |
| The ownership-violation path of this PR had no test that pins it; the two tests that reach it accept any exception (code review) | Major | **fixed, confirmed by the reviewer and by CI on `b1ab6a0`** (the provider refuses the batch at construction, as the tests assert)**:** a test per executor asserts one Critical `OwnershipViolation` event at "commit construction", the caller's message, no cleanup event and no rollback claim, for a raw ROLLBACK and a raw COMMIT |
| TB-14's approved scenario was replaced after it hung, and the account of the hang is unverified (security review) | Major | **owner decision** (§10.9). Recorded: decision 6, finding F-a, the P1 plan's list. A test of the reused connection after an unknown-class failure was added |
| Negative controls of the executors on PostgreSQL not executed (both reviews; an acceptance condition) | Minor / condition | **owner decision** (§10.9) |
| Records claimed slightly more than the code: the rollback exception for the aborted-transaction refusal; the 41003 case; two code comments | Minor | fixed in the ADR, the standards and the comments |
| A pending rollback on a path that does not commit logs 41003, not an outcome event | Minor | recorded in the ADR and the standards; no code change |
| Tenant disqualification without a failed command is labelled as the aborted-transaction refusal | Minor | decision 7; listed for the owner |
| Deviations to confirm: TC-10 logs no event; the ADR's M-1 sentence; TC-11 on a generic host only | Minor | decisions 3 and 10 (the approved sentence is restored); TC-11 stated in §10.3 and §10.9 |
| The raw-SQL inventory rows of the two commit batches and of the role check were stale | Minor | fixed (RS-21, RS-23, RS-25) |
| Record gaps: a reference to a missing section; the head's CI; "both" for a control-plane test; "pre-existing" without a run | Minor | fixed (§10.3, §10.5, §10.6, this section) |
| Test weaknesses: the Migrator guardrail is a source-text check; TC-07's timing margin; the backslash case accepted any refusal | Minor | the guardrail also forbids the registration calls; TC-07's limit is 5 s; a refusal must be the server's FATAL |
| The tenant outcome event with a throwing logger was untested | Minor | fixed: `A_throwing_logger_never_replaces_the_failure_of_a_rejected_commit` |
| Isolation after an unknown-class failure was not asserted | Minor | fixed: the reused-connection test (a pool of one, same backend, no user setting, nothing durable) |
| Notes for the production values: options requested but not verified at runtime; pool clearing after a limit termination; the worst-case wait may be 32 s | Minor | F-d; decision 8 (the code now calculates 32 s) |

**Confirmation round on `b1ab6a0` (both reviewers, the delta only).**
- `code-reviewer`: both of its Majors resolved; no new Blocker or Major; no open Blocker or Major from the code
  review, with CI green on `b1ab6a0` (it is).
- `security-reviewer`: the pooling Major resolved; nothing in the delta weakens a guarantee; no new Blocker or Major.
  **Its Major on TB-14's shape and finding F-a stays open, correctly put to the owner.** The executor-level negative
  controls stay an open acceptance condition, also with the owner. It asked for two additions to F-a's account (the
  hold may be without limit; the tenant executor's protection covers EF commands only), which §10.6 now carries, and
  for explicit confirmation of the decisions of §10.2 instead of silence.

### 10.9 Decisions requested from the owner

1. **Executor-level negative controls on PostgreSQL (acceptance condition of §7.3).** Either authorize **one isolated
   remote backend run** on a never-merged branch, as for P1-C, or accept the evidence of §10.4 as it stands. The run
   would plant the defects both reviews named (the rollback restored after a failed commit; the commit batch left on
   the default timeout; the session state ignored; the exception passed to the logger; pool reset switched off) and
   report which test catches each. The same run can carry the original in-flight shape of TB-14 with a time bound,
   to confirm or refute finding F-a.
2. **Finding F-a and TB-14's shape (security Major, open).** Accept as a development-only limitation, with the
   account of §10.6, that a control-plane command left in flight on a second flow at the commit is forbidden by
   contract only, is not tested, and may hold its request and connection without limit; or decide after the run of
   item 1.
3. **TC-11.** Accept that the API host's handling of a request in flight at shutdown is not executed (its configured
   shutdown timeout is asserted from the real composition).
4. **Decisions 3 and 6 to 10 of §10.2** deviate in detail from the approved text, each in the conservative
   direction. Explicit confirmation is requested; silence is not treated as approval.

## 11. Ownership, repeat safety, errata and the open items of §10.9 (implementation record)

Owner directive of 2026-12-07: the remaining P1 scope is authorized as one consolidated delivery, the bounded
diagnostic execution is authorized, and TB-14 is to be resolved by a focused, time-bounded check. This section
closes §10.9 items 1 and 2 with executed evidence; items 3 and 4 stand as recorded there.

### 11.1 Negative controls on PostgreSQL and the in-flight check (closes §10.9 items 1 and 2)

Two never-merged branches carry a switch that plants one defect at a time; existing tests run under each defect as
the real roles and must fail. Manual backend runs; both fail on purpose so that CI prints the report.

| Run | Branch | Result |
|---|---|---|
| [47765405369](https://github.com/ersngn/docrelay/actions/runs/47765405369) | `mutation/p1-d2-executors` (`0f17576`) | **19 of 19 planted defects caught**; the 3 harness controls without a defect passed |
| [47779240166](https://github.com/ersngn/docrelay/actions/runs/47779240166) | `mutation/p1-d2-ownership` (`1fc0732`) | **20 of 20 caught** by the tests named for them; 4 harness controls passed; one variant is equivalent for three further tests (below) |

| Planted defect | Caught by |
|---|---|
| The provider's rollback restored after a failed commit | TB-02, TB-03 (a second outcome event) |
| The commit batch left on the command timeout | TB-07 on both executors |
| The session state ignored by the classification | TB-06, TB-08, TB-13 on both executors |
| The exception passed to the logger | TB-11 on both executors |
| Pool reset switched off | TC-14 on both executors, TC-02 |
| The limits set in the connection initializer instead of the startup options | TC-02 for all three roles |
| The forced options placed first | TC-13 |
| The ownership probe reverted to the plain probe | TA-02, TA-04, TA-12, TA-17, TA-25 (tenant); TA-07, TA-08, TA-10, TA-12, TA-17 (control plane) |
| The token stored again on every adoption | TA-03 |
| The token stored for the session | TA-04 (tenant), TA-08 (control plane, both scopes). It is **not** caught by TA-02, TA-07 and TA-10, and cannot be: a ROLLBACK undoes the setting, so the variant behaves correctly there. A permanent test now checks the property directly (§11.3) |
| The probe required although no token was stored | TA-19 |
| A refused rollback not treated as an ownership violation | TA-21 on both executors |
| A rollback-only transaction allowed to commit | TA-11 |
| The token sent for an EF-native transaction | TA-24 |
| The probe allocating a transaction id | TA-14 |

**The in-flight shape of TB-14 (finding F-a).** The approved shape (a command of the work running on a second flow at
the control-plane commit) was run with a 120 s bound, on the current order and on the base's order (a rollback call
first, then the same disposal):

| Order | Executor | Abandoned command | Durable | Next scope |
|---|---|---|---|---|
| current | ended after about 33 s with the provider's refusal (`NpgsqlOperationInProgressException`) | failed inside the provider | nothing | recovered |
| base | the same, after about 33 s | the same | nothing | recovered |

- **There is no unbounded hold on this code**, and the behaviour is the same with the base's order, so the first
  part of this work did not introduce it. The cancelled CI run of §10.5 predates the forced limits.
- **The approved test is restored** with a bound: `ControlPlaneOwnershipTests.
  A_command_in_flight_on_a_second_flow_at_the_commit_ends_bounded_and_is_never_a_success`. The deterministic form
  (an unconsumed reader) stays as well.
- **What remains true:** the programming contract forbids unawaited database work; the control-plane executor has no
  runtime protection against it, and such a request holds its connection for about half a minute. That is recorded
  as a production-readiness requirement in the P1 plan, not as a defect of this work.

### 11.2 What changed

| Area | Change |
|---|---|
| Ownership token (new, internal) | `TransactionOwnership`: the transaction-local setting `app.transaction_owner`, the probe, the token |
| Tenant executor | the first scope statement of an executor-owned transaction also stores the token; later adoptions and EF-native transactions send the plain statement; the commit probe checks the token when one was stored |
| Control-plane executor | the begin statement stores the token with the user; an unscoped transaction that may commit sends one statement for it; a rollback-only one sends none |
| `ControlPlaneTransactionOptions` | `CanCommit` and `UnscopedRollbackOnly`; the registration and resend lookups use it; a commit outcome from it is refused |
| Classifier | the probe's SQLSTATE on a surviving session, and a rollback the provider refuses on an open connection before any commit batch, are ownership violations |
| Caller | an ownership violation is an `InvalidOperationException` that says the effects of the earlier work are unknown; a rollback outcome is answered with it instead of its value; an exception of the work is never replaced |
| Architecture tests | SQL text in production is screened for transaction control, savepoints, session resets and changes of a forced limit; the lifecycle-owner test covers the savepoint APIs |
| Records | ADR-015 A4.6 (the check; the amendment for an unscoped transaction that may commit), standards §10 (ownership, repeat safety), the inventory rows, the errata notes |

### 11.3 Test matrix (TA and TD rows of §2.13)

"Both" means one test per executor, in `TenantOwnershipTests` and `ControlPlaneOwnershipTests`.

| Row | Test |
|---|---|
| TA-01, TA-09, TA-13 | both: `The_token_is_stored_…_and_is_gone_afterwards` (stored by the begin statement, kept by later adoptions, a fresh one per transaction, nothing left on the reused backend); unit: `The_ownership_token_is_always_stored_transaction_locally` (one statement, never for the session); on the real role: gone after COMMIT on the same connection. **No extra round trip is asserted structurally** (one statement; the IL-checked inventory pins the call sites), not measured on the wire |
| TA-02, TA-07, TA-10 | both: `A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation` (control plane: user-scoped and unscoped); the converted known-risk test in `ControlPlaneVerifiedCommitTests` |
| TA-03 | tenant: `A_later_adoption_never_gives_a_replacement_transaction_the_token` |
| TA-04, TA-08 | both: `A_transaction_replaced_by_a_raw_commit_and_begin_is_an_ownership_violation_and_the_earlier_write_is_durable` |
| TA-05, TA-06 | both: `A_transaction_ended_behind_the_executor_is_an_ownership_violation_with_unknown_effects` (§10.3) |
| TA-11 | control plane: `A_rollback_only_transaction_refuses_a_commit_outcome` |
| TA-12 | both: `A_transaction_replaced_through_the_provider_api_is_an_ownership_violation` |
| TA-14 | both: `The_token_and_the_probe_allocate_no_transaction_id` |
| TA-15, TA-22a | architecture: `No_production_sql_text_controls_a_transaction_or_resets_a_session`, `The_transaction_control_screen_recognizes_its_statements`, `Only_the_transaction_executors_control_transaction_lifecycles` (with the savepoint APIs) |
| TA-16, TA-18 | unchanged and green: the aborted-transaction and scope-failure tests; unit: an aborted transaction stays the refusal when the probe was sent |
| TA-17 | both: `A_session_reset_in_the_work_is_an_ownership_violation` |
| TA-19 | tenant: `A_transaction_no_context_adopted_commits_without_a_token` |
| TA-20 | both, trait `KnownRisk-NonCommitPathOwnership`: `Known_risk_a_premature_commit_followed_by_a_path_that_does_not_commit_is_not_detected` |
| TA-21 | both: `A_rollback_outcome_after_a_premature_commit_is_an_ownership_violation_not_the_value` |
| TA-22 | both, trait `KnownRisk-SavepointRollback`: `Known_risk_a_savepoint_rollback_behind_the_executor_is_not_detected` |
| TA-23 | both: `Work_that_closes_the_shared_connection_is_never_reported_as_committed` |
| TA-24 | tenant: `An_ef_native_transaction_carries_no_token` |
| TA-25 | tenant: `The_standalone_path_refuses_a_replaced_transaction_too` |
| TD-01, TD-02 | tenant: `After_a_lost_answer_the_same_key_replays_the_committed_result_and_another_payload_conflicts` |
| TD-03 | unchanged (U5), plus `A_duplicate_arriving_while_the_first_commit_is_in_flight_never_runs_the_effect_twice` |
| TD-04 | control plane: TB-06 (§10.3) |
| TD-05 to TD-09 | unchanged and green (Identity repeat behaviour, the fenced job completion, no provider retry) |

### 11.4 Decisions taken inside the approved design

| # | Point | What was done |
|---|---|---|
| 1 | Names | the setting is `app.transaction_owner`; the options are `Unscoped` (may commit) and `UnscopedRollbackOnly`, with `CanCommit` |
| 2 | An ownership violation found while an exception of the work is propagating | logged as Critical; the caller keeps the work's exception (an outcome never replaces it). §2.8 M27 reads as if the caller got the violation in this case too, so this is **a deviation for the owner to confirm** (§11.7). Pinned by a test on each executor since the final review |
| 3 | TD-01's own control (the receipt completed in a separate transaction) | not executed: it needs a restructured idempotency behaviour to plant. The test would then see no replay |
| 4 | TA-01 and TA-09 ("no added round trip") | shown by construction, **not counted on the wire**: the token is a second `set_config` in the statement the transaction already sends (one statement, pinned by unit tests and by the site counts of the raw-SQL inventory). The approved rows name a counting method of an existing test; no such test exists. **A deviation for the owner to confirm** (§11.7) |

### 11.5 Runs

| Where | Head | Result |
|---|---|---|
| PR CI [47772559080](https://github.com/ersngn/docrelay/actions/runs/47772559080) | `364bd8d` (ownership and repeat-safety tests) | **success**: 1872 tests, 0 failed, 0 skipped; `CI gate` success |
| PR CI [47795089470](https://github.com/ersngn/docrelay/actions/runs/47795089470) | `b15da86` (the changes of §11.7 in their first form: the token check at the commit) | success: 1,900 tests, 0 failed, 0 skipped; `CI gate` success |
| PR CI [47799523851](https://github.com/ersngn/docrelay/actions/runs/47799523851) | `fc436bd` (the final form: the token check at the join) | **success**: 1,900 tests, 0 failed, 0 skipped; `CI gate` success |
| Manual [47799610970](https://github.com/ersngn/docrelay/actions/runs/47799610970) | `mutation/p1-final-controls` `84612c0` (`fc436bd` plus a defect switch; never merged) | the planted defects of §11.7's checks are caught on the final code: a context allowed to join without the token; a refused rollback not reported, on both executors (`docs/evidence/P1-FINAL.md` §7.3). Run 47795333404 gave the same for the first form |

Later heads of the consolidated branch are recorded in `docs/evidence/P1-FINAL.md` (§7).

### 11.6 Still open after P1-D.2

Unchanged and not closed: M-1 (Major; production values of the limits and their verification), the P1-D
production-readiness requirements, the non-commit-path ownership limitation (accepted for development; its
production disposition is open), unawaited database work on the control plane (contract only), the hosts' log
configuration, I01-T03. `KnownRisk-ControlPlaneReplacedTransaction` is closed for commit paths.

### 11.7 Changes after the final consolidated review

The three independent reviews of the whole branch (architecture, code, security; `docs/evidence/P1-FINAL.md` §8) found
no Blocker and no Major in this package. What changed because of them:

| Finding | Change |
|---|---|
| A tenant context whose interceptor does not know the executor would join without the token and commit with the plain probe (security; not reachable in the production composition) | **Fail closed, at the join:** a context that would join without the token is refused before its work runs, and the transaction is disqualified (`TenantUnitOfWork.EnlistAsync`); the plain probe stays only for a transaction no context joined. The first form of this fix checked at the commit; the security confirmation showed an ordering it missed (the mis-wired context joins first, replaces the transaction, and a correctly wired context then stores the token in the replacement), so the check moved to the join. Test: `A_context_that_would_join_without_the_ownership_token_is_refused_and_the_transaction_cannot_commit`, which includes that ordering |
| The control-plane commit fell back to the plain probe if the token were ever missing (code review; unreachable today) | **Fail closed:** a commit without a token is refused with a message of its own; the control plane has no plain probe any more |
| The token flag was set after the scope command's admission ended (architecture note) | set inside the admission, on both paths |
| The exception path after a premature commit was not pinned (architecture) | `An_exception_after_a_premature_commit_keeps_the_exception_and_reports_the_violation` on both executors; `A_rollback_only_transaction_committed_behind_the_executor_is_an_ownership_violation` |
| The SQL-text screen missed lower case, leading comments, the `set_config` form of a limit change and any text containing `$$`; nothing pinned who names the token setting (architecture, security) | the screen removes comments and dollar-quoted bodies first, recognizes the plain statements in any letter case and limit changes in every form; a guardrail pins the five files that use `TransactionOwnership`. What the screen still cannot see is stated in ADR-015 A4.6 and the standards |
| Records: the ADR's "every tenant transaction", the threat model, inventory rows RS-21 and RS-23, this file's header, the ports' documentation | corrected |

**For the owner to confirm (nothing here is treated as approved by silence):** decision 2 and decision 4 of §11.4;
items 3 and 4 of §10.9 (TC-11 not executed; decisions 3 and 6 to 10 of §10.2); TD-01's own control not executed.

**Owner decision (2026-12-07):** accepted with the consolidated implementation, as documented deviations and
verification limitations, for continued MVP development. This is not production approval, and §11.6 is unchanged.

Recorded without a change: SQLSTATE 22012 raised by something else inside COMMIT (a deferred trigger) would be
reported as an ownership violation. That is the conservative direction (nothing is reported as committed), and the
product schema has no such trigger.
