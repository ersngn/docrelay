# P1 — Foundation remediation work package (proposal; each item needs its own owner authorization)

- **Status:** **planning only**, except P1-E, which the owner authorized separately (2026-12-03) and merged (PR #24),
  and P1-D, which the owner authorized separately (2026-12-03) and merged (PR #26, merge commit `d49521a`, 2026-12-04),
  and P1-D.1, which the owner authorized separately (2026-12-04) and merged (PR #28, merge commit `e15d0dc`,
  2026-12-04), and P1-C, which the owner authorized separately (2026-12-04) and merged (PR #29, merge commit `cec159e`).
  The P1-D.2 design is approved (2026-12-04); its implementation is stage 1 of the owner's fixed execution queue (below).
  **Every remaining item of the queue (P1-D.2, P1-B, P1-A.1 to A.3, P1-H, P1-F, P1-G) was delivered on the
  consolidated branch `task/P1-final-foundation-remediation` and merged by the owner: PR #36, merge commit
  `31b35944a08ac3defaa910db16973d916f49c401` (2026-12-07); post-merge main CI
  [47810011310](https://github.com/ersngn/docrelay/actions/runs/47810011310) succeeded (1,900 tests, 0 failed,
  0 skipped).** The owner accepted the implementation at `d9fe54a` for continued MVP development, including the
  documented deviations and verification limitations. **That is not production approval:** every production-readiness
  requirement below stays open.
  Owner decision Q8 of the I01-T01 remediation (2026-12-03) approved the preparation of this plan. Each further item
  needs its own owner instruction.
- **Implementation needs a separate owner instruction per item:**
  - merged: P1-E (PR #24), P1-D (PR #26), P1-D.1 (PR #28), P1-C (PR #29) and the remaining items (PR #36; step table
    below). The P1 queue is complete; nothing further is planned under it;
  - nothing here was implemented in PR #23;
  - merged migration behaviour is never rewritten silently.
- **Source:** the backend audit of PR #23 (findings H7 and M9–M12, §M), plus what the I01-T01 remediation learned.
- **Scope:** merged F01/F02/F04/W00 infrastructure only.

## Principles

- **Historical migrations stay as they are.** For an applied migration, "freezing" means:
  1. capture the SQL its helpers render **today** into versioned scripts;
  2. prove byte equivalence (pg_dump schema and a catalog deparse) on a fresh install **and** on the upgrade from the
     previous main;
  3. only then replace the helper calls.

  The applied behaviour must not change. A behaviour change is a **new** migration.
- **One small PR per item**, each independently reviewable and revertible, with:
  - its own evidence;
  - all applicable checks selected by change-aware CI, with `CI gate` green (`docs/development/CI_EXECUTION_POLICY.md`);
    full cross-stack CI when both scopes are affected, when the classification requires it, or when explicitly
    authorized;
  - no unrelated refactor.
- **Each PR shrinks an explicit baseline**, and shows the shrinkage in its diff:
  - `MigrationHelperBaseline`;
  - `HandlerBaseline`;
  - the Baseline rows of `RAW_SQL_INVENTORY.md`.

## Work items

| ID | Item | Scope | Depends on | Risk | Complexity |
|---|---|---|---|---|---|
| P1-A | Freeze merged migration SQL (audit H7) | The 12 `InitialSchema` migrations, `MessagingSchema`, `WorkspaceRegistry`: capture the rendered SQL into `Sql/{id}/*.sql`, pin the hashes, extend `MigrationScriptTests`; `TenantMigrationBuilderExtensions` stays only for **new** migrations, or is retired | P1-B (independent expectations first, so equivalence is checked by an oracle that does not move) | High: touches every module's history. Mitigated by byte-equivalence proof on fresh and upgrade paths, and catalog invariants | L (split per module group: Messaging; Workspaces; the 11 empty module schemas) |
| P1-B | Independent catalog expectations for merged schemas | Replace the canonical scratch copies built from `TenantSql`/`MessagingSql` (`CatalogInvariants.DispatchQueueViolationsAsync`, the tenant policy facts, `ProbeSchema`) with test-owned reviewed expectations, as `IdentityCatalogExpectation` does; add structure, expression and negative mutation controls | — | Medium: test-only, but a wrong snapshot could hide drift. Mitigated by capturing from the merged main and reviewing it line by line against ADR-013/016 | M |
| P1-C | One role-verification helper (audit M9) | `RuntimeDataSource`, `SchedulerDataSource` (`DispatchQueue.cs`) and `ControlPlaneDataSource` share one `RoleVerifyingDataSource` builder with per-role SQL; the inventory rows RS-05/06/09 collapse | — | Medium: connection-open security path. Mitigated by the existing role-drift, preset and superuser tests on all three roles. (Classified **HIGH** under the workflow when it was implemented: P1-C evidence §1) | S |
| P1-D | One tenant transaction mechanism (audit M10) | Fold `ExecuteInTenantTransactionAsync` and `TransactionBehavior` onto one internal executor with explicit commit and rollback outcomes, like `IControlPlaneTransaction`; keep the interceptor scope and the pool-reuse guarantees. **Also (found during P1-E):** refuse to commit after a failed or cancelled command, as the control plane does (P1-E §7, `KnownRisk-P1D` tests, needs a savepoint decision); exception-safe cleanup; reset a context whose enlistment failed | P1-E | High: every tenant write path. Mitigated by the F02 RLS, pool-reuse and pipeline tests, plus new executor tests mirroring `ControlPlaneTransactionTests` | M |
| P1-E | Commit cancellation semantics | Commit with `CancellationToken.None` in `TenantUnitOfWorkImpl.CommitAsync` and `TenantTransactionExtensions` (a started commit is never abandoned by the request token; the provider command timeout still applies, P1-D.1 evidence §11); cancellation still applies before the commit | — | Low to medium: behaviour under cancellation only. Mitigated by cancellation tests before and after the commit | S |
| P1-F | EF Core replacement of justified candidates (audit M12) | RS-13 `PostgresIdempotencyStore.CompleteAsync` → `ExecuteUpdateAsync`; RS-15 `JobRows.SetAsync` → `ExecuteUpdateAsync`, **after** proving the `Math.Max` → `GREATEST` translation and `version + 1` in generated SQL as `docrelay_app` | P1-H (generated-SQL test helper) | Medium: the job fencing invariant. Mitigated by generated-SQL tests and the existing job and lease tests | S |
| P1-G | Analyzer and `.editorconfig` hardening | Evaluate `AnalysisMode=Recommended` and CA1502/CA1506 thresholds (`CodeMetricsConfig.txt`) on a branch; record the warning count; fix in focused batches, or scope to new code with documented suppressions; no package | — | Low risk, high churn. Mitigated by doing it per project | M |
| P1-H | Shared transaction and test infrastructure consistency | Move `CommandCapture`/generated-SQL assertions to shared test infrastructure; document the tenant and control-plane executors side by side; one place that clears the change tracker and connection | P1-D | Low | S |
| P1-I | Regression impact review | For each item, list the affected modules and run that module's suites plus the checks change-aware CI selects (full cross-stack when required); F04 job and lease behaviour and F02 RLS/pool behaviour are the critical regressions | all | — | — |
| P1-J | Required tests (applies to every item) | Architecture: baseline shrinkage asserted. PostgreSQL: schema equivalence (fresh and upgrade), catalog invariants with mutations, the role tests (P1-C), transaction and cancellation tests (P1-D/E), generated SQL as the real role (P1-F) | — | — | — |

## Sequencing (dependency-checked)
**The dependencies from the table above:**
- P1-B before P1-A (the independent expectations are the oracle for freezing);
- P1-E before P1-D;
- P1-D before P1-H;
- P1-H before P1-F.

P1-C and P1-G depend on nothing.

**Owner decisions (2026-12-04):** P1-D.1 follows P1-D and comes before P1-C (P1-D evidence §17.5), after DEV-OPT-01
merges, as its first HIGH-risk pilot. P1-D.1 still needs its own authorization. The order is therefore P1-E → P1-D →
(DEV-OPT-01) → P1-D.1 → P1-C → P1-B → P1-A.1 → P1-A.2 → P1-A.3 → P1-H → P1-F → P1-G.

**Owner sequencing decision (2026-12-04, P1-D.1 closeout; supersedes the "P1-D.1 → P1-C" step above):**
1. P1-D.1 closeout and merge.
2. The P1-D.2 **design** (see "P1-D.2 (proposed)" below).
3. P1-C readiness is then reconsidered.

P1-D.2 does not begin until PR #28 is merged, main CI is green, and the owner explicitly authorizes the next task. Its
implementation needs a separate HIGH-risk design approval.

**Status (2026-12-04):** step 1 is done: the owner merged PR #28 (merge commit
`e15d0dcf6a94220fc5717c4831706955cea8ed9c`), and the post-merge main CI run
[47387138285](https://github.com/ersngn/docrelay/actions/runs/47387138285) succeeded. The owner then authorized step 2,
the P1-D.2 design phase only (`docs/evidence/P1-D.2.md`). No P1-D.2 implementation is authorized.
The owner's consolidated design decisions (OD-1 to OD-11) are recorded there (§4.4), the five design-critical
experiments ran on the preserved branch `diagnostic/p1-d2-design-hypotheses` (run 47415408153, failed by design),
and the owner approved the corrected design on 2026-12-04 at `822bea4` (§8 there), with refinements to the ADR
wording, the configuration as initial development and test defaults, and three PRs (B+C; A; D with the errata).
**P1-D.2 implementation is paused** until P1-C is merged and the design's data-source delta has been reviewed.

**Owner instruction (fixed execution queue for the remaining P1 scope; one package at a time, each with its own
branch, PR and manual owner merge):**
1. **P1-D.2**, three PRs on the approved design;
2. **P1-B**, independent catalog expectations;
3. **P1-A.1, P1-A.2, P1-A.3**, frozen migration SQL (Messaging; Workspaces; the remaining modules);
4. **P1-H**, shared generated-SQL and command-capture test infrastructure;
5. **P1-F**, the two EF Core replacements (RS-13, RS-15);
6. **P1-G**, focused analyzer and `.editorconfig` improvements.

P1-I and P1-J are cross-cutting verification requirements of every package, not packages. The queue is frozen: no P1
extension or new numbered package is created. The next package starts only on the owner's explicit instruction.

**Owner directive (2026-12-07; this operation only):** the whole remaining queue is delivered in one continuous
operation on one integration branch, as sequential commits per package, with the independent reviews and CI kept. A
package that is complete and verified on that branch is enough to start the package that depends on it. The order of
the queue is unchanged. The directive does not change the development workflow for later work, and it authorized no
merge: PR #36 carried everything, and the owner merged it manually on 2026-12-07 (PR #30, the first part of P1-D.2,
is contained in it and shows as merged). Consolidated evidence for P1-B, P1-A, P1-H, P1-F and P1-G: `docs/evidence/P1-FINAL.md`.

**Accepted by the owner for continued MVP development (2026-12-07, at `d9fe54a`; not production approval).** The
items below were listed as awaiting confirmation; the owner accepted the consolidated implementation "including all
explicitly documented implementation deviations and verification limitations". They remain true descriptions of the
code, and none of them closes a production-readiness requirement:
- P1-D.2: the API host's handling of a request in flight at shutdown is not executed (TC-11); decisions 3 and 6 to 10
  of the first part deviate in detail from the approved text, each in the conservative direction (evidence §10.9);
  an ownership violation found while the work's exception propagates is logged, and the caller keeps its exception;
  TA-01 and TA-09 are shown by construction, not counted on the wire; TD-01's own negative control is not executed
  (evidence §11.4, §11.7).
- P1-H: "one place that clears the change tracker and connection" is not done (it would refactor both executors).
- P1-G: tests and spikes keep the default analyzer rule set; three analyzer exceptions are wider than the sites that
  caused them (`docs/evidence/P1-FINAL.md` §5).

**Production-readiness requirements recorded by P1-D.2 PR 1** (PR #30; `docs/evidence/P1-D.2.md` §10.6). They are
recorded, not scheduled: no package or task is created for them.
- **Unawaited database work on the control plane.** A command of the work that is still in flight on another flow
  when the outcome is decided is forbidden by the programming contract only. The control-plane executor has no
  runtime protection (the tenant executor has). Executed on PostgreSQL with the forced limits (run 47765405369,
  `docs/evidence/P1-D.2.md` §11.1): the outcome ends after about 33 s with the provider's refusal, nothing is
  committed and the next transaction works, so the hold is bounded, but such a request keeps its connection for
  about half a minute.
- **Log configuration of the hosts.** EF Core's own failure entries carry the exception object, whose server message
  can echo a value. The executors' events do not.
- **Production values of the limits.** The time limits and pool sizes are development defaults. The connection
  budget, a multi-host topology (one pool per host), a proxy in front of PostgreSQL (the startup options must reach
  the server) and the pool clearing after a server-side termination need deployment facts.

**Open production-readiness requirements from P1-D and P1-D.1, and I01-T03** (owner decisions; P1-D evidence §19,
P1-D.1 evidence §12; not implemented, not closed by any step above unless an owner instruction says so):
- a server-side transaction timeout policy;
- recovery of connections held by abandoned readers or commands (accepted development-stage limitation, §18.4);
- a connection-pool exhaustion assessment.
- **from P1-D.1** (evidence §7.1, §9 and §11–§12; all open, all on both executors unless stated): the four P1-D.2
  workstreams
  below resolved, or each covered by an explicit owner decision supported by sufficient evidence:
  - **A.** transaction ownership integrity (`KnownRisk-ControlPlaneReplacedTransaction`);
  - **B.** accurate COMMIT and rollback outcome classification, and operational logging;
  - **C.** a bounded command, cancellation and server-side timeout policy. This includes **M-1**: the provider's
    command timeout can end a started commit with a failure that may have been applied. M-1 is Major class and was
    accepted by the owner **for development only** (2026-12-04). That is not production risk acceptance;
  - **D.** ambiguous-commit handling and retry safety, including tenant idempotency coverage and the control-plane
    identity operations.
- **from the P1-D.2 design** (owner decision OD-11, 2026-12-04; `docs/evidence/P1-D.2.md` §7.6): the ownership
  check covers commit paths only. A premature COMMIT behind an executor that is followed by a rollback or an abort,
  and a partial rollback through a savepoint, are not detected at runtime. Accepted **for development only**; the
  production disposition is open.
- **the historical errata** listed under "P1-D.2 (proposed)" below are corrected, whether or not P1-D.2 is authorized
  and however its workstreams are closed. (This tracking line was added on the final security review's finding, so
  the errata keep a trigger of their own. It is subject to the owner's confirmation.)
- **I01-T03** (registration timing) stays open.

**Production-readiness requirement recorded by the .NET 10.0.16 servicing** (2026-12-10; ADR-012 servicing note,
`docs/evidence/DOTNET-10.0.16-SERVICING.md`). Recorded, not scheduled:
- **Patched .NET runtime on every deployed host.** The API, Worker and Migrator are framework-dependent, and
  `global.json` does not enforce their runtime. Every deployment must provide `Microsoft.NETCore.App`, plus
  `Microsoft.AspNetCore.App` where the host uses it, at **≥ 10.0.16** (the fix for CVE-2026-128145) or a later
  non-vulnerable .NET 10 servicing release. The same applies to a container base image or a self-contained publish, if
  one is ever adopted. Verify it on the host itself.

**Owner sequencing decision (2026-12-03, with the P1-D authorization):** P1-D moves directly after P1-E. The order is
P1-E (merged) → P1-D → P1-C → P1-B → P1-A.1 → P1-A.2 → P1-A.3 → P1-H → P1-F → P1-G. Every dependency above still holds
in this order (P1-E before P1-D; P1-D before P1-H; P1-B before P1-A; P1-H before P1-F). One small, independently
reviewable PR per step:

| Step | Item | Requires | Status |
|---|---|---|---|
| 1 | P1-E: commit cancellation semantics | — | **Merged** (PR #24, merge commit `c7fd489`, 2026-12-03; evidence `docs/evidence/P1-E.md`) |
| 2 | P1-D: one tenant transaction executor | P1-E | **Merged** (PR #26, merge commit `d49521a963e909d7fc8d2c001d7068b35ace42e4`, 2026-12-04; post-merge main CI [47295028957](https://github.com/ersngn/docrelay/actions/runs/47295028957) success; evidence `docs/evidence/P1-D.md`) |
| 2a | DEV-OPT-01: risk-based development workflow and independent reviewers (not a P1 item; it governs the steps below) | P1-D | **Merged** (PR #27, merge commit `bdd83a8`, 2026-12-04; evidence `docs/evidence/DEV-OPT-01.md`) |
| 2b | P1-D.1: control-plane verified commit (the first HIGH-risk pilot of DEV-OPT-01) | P1-D, DEV-OPT-01 merged | **Merged** (PR #28, merge commit `e15d0dcf6a94220fc5717c4831706955cea8ed9c`, 2026-12-04; post-merge main CI [47387138285](https://github.com/ersngn/docrelay/actions/runs/47387138285) success; design B′ approved 2026-12-04, design commit `0c78219`; evidence `docs/evidence/P1-D.1.md`). Resolves `KnownRisk-ControlPlaneMidStream`. Merged with one owner-accepted **development-only** limitation (M-1, command timeout) and the open `KnownRisk-ControlPlaneReplacedTransaction`. Production readiness stays blocked by the four P1-D.2 workstreams (see above) |
| 2c | **P1-D.2 — Transaction Ownership Integrity** (HIGH risk) | P1-D.1 merged, main CI green, explicit owner authorization | **Merged** (PR #36, merge commit `31b3594`, 2026-12-07). Design approved by the owner (2026-12-04, `822bea4`; decisions in `docs/evidence/P1-D.2.md` §8; data-source delta §9 approved 2026-12-05). Its three parts: (1) outcome classification, logging and timeout policy: PR #30 head `1222ada` (record §10); (2) the commit-time ownership check: `364bd8d`; (3) repeat safety and the historical errata: `70b7d33`, `9bfbafe`, `f30faa7` (record §11, with the negative controls on PostgreSQL: 39 of 39 planted defects caught). The open production-readiness requirements below stay open | |
| 3 | P1-C: one role-verification helper | — | **Merged** (PR #29, merge commit `cec159e8c92204e9bc9f6186e7bf4954db3f24c0`; post-merge main CI [47446751626](https://github.com/ersngn/docrelay/actions/runs/47446751626) success, 1695 tests; classified HIGH; evidence `docs/evidence/P1-C.md`) |
| 4 | P1-B: independent catalog expectations for merged schemas | — | **Merged** (PR #36, merge commit `31b3594`, 2026-12-07): `ef3ce9e`; evidence `docs/evidence/P1-FINAL.md` §1 | |
| 5 | P1-A.1: freeze the Messaging migration SQL | P1-B | **Merged** (PR #36, merge commit `31b3594`, 2026-12-07): `176bba1` (fingerprints pinned first in `76df7fe`); evidence `docs/evidence/P1-FINAL.md` §2 | |
| 6 | P1-A.2: freeze the Workspaces migrations' SQL | P1-B | **Merged** (PR #36, merge commit `31b3594`, 2026-12-07): `2c89d26`; evidence `docs/evidence/P1-FINAL.md` §2 | |
| 7 | P1-A.3: freeze the remaining module migrations' SQL | P1-B | **Merged** (PR #36, merge commit `31b3594`, 2026-12-07): `c2c8b2f`, `2b9d5a2`; the SQL helpers are retired and the helper baseline is empty; evidence `docs/evidence/P1-FINAL.md` §2 | |
| 8 | P1-H: shared transaction and test infrastructure | P1-D | **Merged** (PR #36, merge commit `31b3594`, 2026-12-07): `2509ba9`; evidence `docs/evidence/P1-FINAL.md` §3. The plan's "one place that clears the change tracker and connection" is not done: it would be an executor refactoring (recorded there) | |
| 9 | P1-F: EF Core replacements (RS-13, RS-15) | P1-H (generated-SQL helper) | **Merged** (PR #36, merge commit `31b3594`, 2026-12-07): `b244a57`; inventory rows RS-13 and RS-15 removed; evidence `docs/evidence/P1-FINAL.md` §4 | |
| 10 | P1-G: analyzer and `.editorconfig` hardening | — | **Merged** (PR #36, merge commit `31b3594`, 2026-12-07): `48a6367`; evidence `docs/evidence/P1-FINAL.md` §5 | |

### P1-D.2 (proposed): Transaction Ownership Integrity

A separate HIGH-risk work package (owner decision 2026-12-04; P1-D.1 evidence §12). The text of this section is the
original proposal and is kept as the record: when it was written the workstreams were **proposed only**. **Status
(2026-12-07):** the design was approved, and the package was implemented and merged (step 2c above;
`docs/evidence/P1-D.2.md` §8 to §11).

| Workstream | Scope | What P1-D.1 established |
|---|---|---|
| **A.** Transaction ownership integrity in both executors | A transaction ended or replaced behind an executor (raw ROLLBACK or COMMIT, possibly followed by BEGIN; or API-level replacement) | Control plane: false success with lost writes, executed and characterized (`KnownRisk-ControlPlaneReplacedTransaction`), identical before P1-D.1. Other variants, by code reading: a false failure or rollback with partially committed writes. The tenant executor is presumed affected, by code reading. No known production path; excluded only by development-time controls (IL-checked raw-SQL call sites, lifecycle-owner test), not at runtime |
| **B.** Accurate COMMIT and rollback outcome classification, and operational logging | COMMIT-error attribution; the rollback attempt after a failed COMMIT; the cleanup events | Tenant, tested cases on Npgsql 10.0.4 and PostgreSQL 17.8: `BatchCommand` was null and `EndedByServer` was not reached; an error-level 41002 was logged in the tested failure cases; no false success (classification B). Control plane 41001: inferred by code reading. These events share the signature of the only runtime signal of `KnownRisk-ControlPlaneReplacedTransaction` (inferred by code reading), so this workstream is not only log-noise cleanup |
| **C.** A bounded command, cancellation and server-side timeout policy | The provider command timeout and `CancellationTimeout` (not pinned in code); server-side timeouts; the P1-D requirement for a server-side transaction timeout policy | Tenant, TC-06 only (a COMMIT blocked inside a deferred trigger, before its commit record): a timeout failure was reported and nothing was committed (observed; that the server honoured the cancel is inferred). **This does not generalize:** a timeout after the commit record was written, or after an applied COMMIT, may report a failure for a committed transaction (inferred, not reproduced). Control plane: not executed. This is **M-1** |
| **D.** Ambiguous-commit handling and retry safety | Callers' behaviour after an ambiguous commit; tenant idempotency coverage; control-plane identity operations | Tenant: an applied COMMIT with a lost acknowledgement was reported as a failure (observed). Whether the tenant idempotency store covers it is not verified; the control-plane identity flows have no idempotency cover |

**Conditions for the eventual design:**
- compare the relevant baseline with the current behaviour;
- consider alternatives, and propose the smallest justified solution;
- nothing is pre-approved, in particular not: disabling `CommandTimeout`, adding a transaction marker, introducing a
  new result type, or adding control-plane idempotency;
- no change to API contracts, schemas, grants, RLS, dependencies or the existing architecture without the required
  explicit design approval;
- the existing P1-D production-readiness requirements and I01-T03 stay open.

**Closeout obligations carried by P1-D.2** (historical errata; nothing is rewritten silently, P1-D.1 evidence §11.5).
**Done on the consolidated branch** (`9bfbafe` and the P1-D.2 commits): errata sections appended to the three evidence
files, with the original text left as written; the executor comments and the inventory rows reworded:
- errata notes in `docs/evidence/P1-D.md` §16.4, `docs/evidence/P1-E.md` and `docs/evidence/I01-T01.md`;
- the statement "a transaction ended behind the executor is refused by Npgsql", which does not hold for ROLLBACK
  followed by BEGIN (P1-D.1 evidence §7.1): in `docs/evidence/P1-D.md` §4, in `RAW_SQL_INVENTORY.md` RS-21, and in the
  tenant executor's `VerifiedCommitAsync` comment;
- the tenant executor's comments on the commit (`TenantUnitOfWork.cs`, `TenantTransactionExtensions.cs`,
  `TenantUnitOfWorkImpl.cs`);
- the evidence pointers in the control-plane comments, the `ControlPlaneVerifiedCommitTests` summary and the
  inventory rows RS-21 and RS-23, which cite P1-D.1 evidence §11 and should also cite §12.

**Diagnostic input:** branch `diagnostic/p1-d-tenant-commit-attribution` at `407e2514` (P1-D.1 evidence §11), and
branch `diagnostic/p1-d2-design-hypotheses` at `fe9a5b0` (P1-D.2 evidence §6). Their
tests fail on purpose, so they are never merged or cherry-picked. Any reusable regression test is redesigned as a normal
passing test under the approved work package. Neither branch is deleted without separate owner authorization.

- **Cross-cutting requirements (every applicable PR):**
  - **P1-I:** a regression-impact review across the affected modules.
  - **P1-J:** the required architecture and PostgreSQL tests (schema equivalence on fresh and upgrade paths,
    catalog invariants with mutations, role tests, transaction and cancellation tests, generated SQL as the real role).
- **Merged migrations:** historical merged migrations keep their exact behaviour (byte-equivalent schema). A behaviour
  change needs a new migration and a separate approval.
- **Correction (2026-12-03):** the previous version scheduled P1-H before P1-D, which contradicted the dependency table.

## Acceptance criteria (whole package)

- No applied migration changes its effect. pg_dump `--schema-only` is byte-identical for a fresh install and for the
  upgrade from the pre-P1 main.
- No catalog test derives its expectation from production SQL or a helper, and every rule has a negative control.
- The baselines in `BackendStandardsTests` and the Baseline rows of the inventory shrink to only what is still justified
  (row locks, atomic upserts, settings, catalog checks, `SKIP LOCKED`).
- One tenant executor and one role-verification helper; commits never use the request token.
- All applicable checks selected by change-aware CI pass on every PR (`CI gate` green), with evidence per PR; full
  cross-stack CI where required. No grant, RLS or contract change.

## Deferred (P2, record only)

- Typed token columns or a verification-token table (owner Q4: keep `user_tokens.value`).
- Mapping `messaging.dispatch_queue` for the pointer insert (RS-10).
- The tenant UoW service-locator redesign (audit M11).
- A single-transaction Register (owner Q5: keep two transactions).
- Future authentication flows (I02 and later have their own privilege reviews).
- Additional generic persistence frameworks: not planned.
