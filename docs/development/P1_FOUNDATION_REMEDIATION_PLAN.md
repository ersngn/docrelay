# P1 — Foundation remediation work package (proposal; each item needs its own owner authorization)

- **Status:** **planning only**, except P1-E, which the owner authorized separately (2026-12-03) and merged (PR #24),
  and P1-D, which the owner authorized separately (2026-12-03) and merged (PR #26, merge commit `d49521a`, 2026-12-04).
  Owner decision Q8 of the I01-T01 remediation (2026-12-03) approved the preparation of this plan. Each further item
  needs its own owner instruction.
- **Implementation needs a separate owner instruction per item:**
  - only P1-E (PR #24, merged) and P1-D (PR #26, merged) have been implemented;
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
| P1-C | One role-verification helper (audit M9) | `RuntimeDataSource`, `SchedulerDataSource` (`DispatchQueue.cs`) and `ControlPlaneDataSource` share one `RoleVerifyingDataSource` builder with per-role SQL; the inventory rows RS-05/06/09 collapse | — | Medium: connection-open security path. Mitigated by the existing role-drift, preset and superuser tests on all three roles | S |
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

**Open production-readiness requirements from P1-D** (owner decisions, P1-D evidence §19; not implemented, not closed by
any step above unless an owner instruction says so):
- a server-side transaction timeout policy;
- recovery of connections held by abandoned readers or commands (accepted development-stage limitation, §18.4);
- a connection-pool exhaustion assessment.
- **transaction ownership integrity** (from P1-D.1): P1-D.2 resolved, or explicit evidence-based owner decisions, for
  **all four items of row 2c**, on both executors:
  1. a transaction ended or replaced behind an executor (`KnownRisk-ControlPlaneReplacedTransaction`);
  2. the COMMIT-failure attribution, and the misleading error-level cleanup log (41002 tenant, 41001 control plane)
     whose signature collides with the replaced-transaction signal;
  3. the command-timeout bound on the commit step, under which a reported failure may have been applied (ambiguous),
     with the timeout settings not pinned;
  4. ambiguous-commit retries, with no control-plane idempotency coverage.

**Owner sequencing decision (2026-12-03, with the P1-D authorization):** P1-D moves directly after P1-E. The order is
P1-E (merged) → P1-D → P1-C → P1-B → P1-A.1 → P1-A.2 → P1-A.3 → P1-H → P1-F → P1-G. Every dependency above still holds
in this order (P1-E before P1-D; P1-D before P1-H; P1-B before P1-A; P1-H before P1-F). One small, independently
reviewable PR per step:

| Step | Item | Requires | Status |
|---|---|---|---|
| 1 | P1-E: commit cancellation semantics | — | **Merged** (PR #24, merge commit `c7fd489`, 2026-12-03; evidence `docs/evidence/P1-E.md`) |
| 2 | P1-D: one tenant transaction executor | P1-E | **Merged** (PR #26, merge commit `d49521a963e909d7fc8d2c001d7068b35ace42e4`, 2026-12-04; post-merge main CI [47295028957](https://github.com/ersngn/docrelay/actions/runs/47295028957) success; evidence `docs/evidence/P1-D.md`) |
| 2a | DEV-OPT-01: risk-based development workflow and independent reviewers (not a P1 item; it governs the steps below) | P1-D | Owner-authorized 2026-12-04; draft PR; evidence `docs/evidence/DEV-OPT-01.md` |
| 2b | P1-D.1: control-plane verified commit (the first HIGH-risk pilot of DEV-OPT-01) | P1-D, DEV-OPT-01 merged | **Implemented in a draft PR, not merged** (design approved 2026-12-04, design commit `0c78219`; evidence `docs/evidence/P1-D.1.md`). Resolves `KnownRisk-ControlPlaneMidStream` once merged. Recorded and still open: the pre-existing `KnownRisk-ControlPlaneReplacedTransaction` (no known production path; excluded only by development-time controls, not at runtime; evidence §9.1) |
| 2c | **P1-D.2 — Transaction Ownership Integrity** (proposed; HIGH risk; not started; needs its own owner authorization, priority and design approval) | P1-D, P1-D.1 | **Proposed only** (owner decision 2026-12-04, P1-D.1 evidence §9). Covers **both** executors (control plane and tenant). **(1) Runtime transaction ownership:** a transaction ended or replaced behind an executor (raw ROLLBACK or COMMIT, possibly followed by BEGIN; or API-level replacement) can give a false success with lost writes, or a false failure with partially committed writes (`KnownRisk-ControlPlaneReplacedTransaction`; the tenant executor is presumed affected by code reading). There is no known production path; it is excluded only by development-time controls (the IL-checked raw-SQL inventory of call sites, not SQL text; the lifecycle-owner test of transaction API calls), not at runtime. **(2) The tenant executor's COMMIT-failure attribution (`EndedByServer`) on the pinned Npgsql:** reachable in production on any server-rejected COMMIT; observed on the remote diagnostic (P1-D.1 evidence §11): `BatchCommand` was null and `EndedByServer` was not set in any tested case (Npgsql 10.0.4); the futile rollback changes nothing but logs a misleading error-level 41002 (and 41001 on the control plane, by code reading), whose signature collides with the runtime signal of the replaced-transaction risk; no false success (classification B). **(3) Command timeout (Major class; owner acceptance requested):** "never abandoned" holds only for the request token; the provider's command timeout (default 30 s unless a connection string overrides it; not pinned in code, nor `CancellationTimeout`) still applies to the commit step on both executors, and a timed-out COMMIT is reported as a failure that may have been applied (ambiguous). **(4) Ambiguous-commit retries:** the control-plane (identity) flows have no idempotency coverage for an ambiguous commit. Must be resolved, or covered by an explicit evidence-based production risk decision, **before production readiness** |
| 3 | P1-C: one role-verification helper | — | Not started |
| 4 | P1-B: independent catalog expectations for merged schemas | — | Not started |
| 5 | P1-A.1: freeze the Messaging migration SQL | P1-B | Not started |
| 6 | P1-A.2: freeze the Workspaces migrations' SQL | P1-B | Not started |
| 7 | P1-A.3: freeze the remaining module migrations' SQL | P1-B | Not started |
| 8 | P1-H: shared transaction and test infrastructure | P1-D | Not started |
| 9 | P1-F: EF Core replacements (RS-13, RS-15) | P1-H (generated-SQL helper) | Not started |
| 10 | P1-G: analyzer and `.editorconfig` hardening | — | Not started |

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
