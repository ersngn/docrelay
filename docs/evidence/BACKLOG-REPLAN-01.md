# BACKLOG-REPLAN-01 — Dependency-driven hybrid execution plan: design note

- **Work package:** BACKLOG-REPLAN-01. It is owner-authorized (directive "BACKLOG-REPLAN-01: Dependency-Driven Hybrid
  Execution Plan", 2026-12-11) and is not a baseline story: no `progress.json` or `amendment_progress.json` entry.
- **Risk level:** HIGH (§12).
- **Branch / baseline:** `task/BACKLOG-REPLAN-01`, from `main` `a6789f7` (the merge of PR #54).
- **Status:** design revision 1, before the architect review. No script, plan file or instruction is changed. The
  proposed plan is **not active**.

## 1. Prerequisites (verified 2026-12-11)

| Check | Result |
|---|---|
| PR #53 (ENT-00 implementation) | merged as `f49aacc3d1a84525acec20a17893270a2dabbc39`; reviewed head `2d14227816509bc64d732fa1a7b2af8a553980cc`; `main` run 48734758533 green |
| PR #54 (ENT-00 completion) | merged by the owner as `a6789f7`; its tree equals the reviewed head `62de09caaaef237eb24a9a9d5c0f71e61c4b7d85`; `main` push run 48738839056 green |
| ENT-00 | `amendment_progress.json` `completed.ENT-00` on `main`; `check_dependency_plan.py` verifies it |
| Repository | clean; `main` = `a6789f7` |
| Open PRs | only the dependabot PRs #31 and #35 (not touched) |
| Worktrees | the owner's and earlier tasks' worktrees exist and are not touched. This work uses the existing `/Users/eg/docrelay-c01` worktree only |

## 2. Project-state inventory (computed from `main` with the validator's own graph functions)

**Baseline counts.** These match the owner's independent inventory.

| Measure | Value |
|---|---|
| Baseline stories | 71: 56 MVP, 3 Conditional (Z01–Z03), 7 V2 (V01–V07), 5 V3 (V08–V12) |
| Completed baseline MVP (`progress.json`) | 9: F01, F02, F03, F04, F05, I01, I02, W01, C01 (57 points, 220 original hours) |
| Remaining baseline MVP | 47 stories, 298 points, 1,162 original hours |
| `progress.json` `blocked` | empty |

**Amendment items** (`dependency_amendments.csv`, `amendment_progress.json`):

| Item | Kind | State |
|---|---|---|
| GATE-ADR015 | owner_gate | approved |
| W00, F04-T04, I01-T04, ENT-00 | new_item | completed (verified merged) |
| D01-T04 | new_item, no parent | **open**, Approved |
| G01-T04 | new_item, parent G01 | **open**, Approved; it blocks G01's completion |

**Category separation:**
- **Partially completed:** D01. D01-T01, D01-T02 and D01-T03 are merged (#17–#19), as are the remote-validation preparation
  (#20), the remote test harness (#21) and test-infrastructure reliability (#22). D01 is **not complete**: ADR-017 is
  Proposed, the remote validation has not run, and the legal gates are open.
- **Human gates:**
  - G04, G05 and G06 (`progress.json` `ownerApprovedGates`; none approved);
  - the ADR-017 D1–D8 decisions;
  - the commercial gates (0 of 13 live-payment approvals, 0 of 2 lead-collection approvals, from
    `check_commercial_readiness.py status`).
- **Owner decision pending:** OD-6, the module-cycle decision (ENT-00 evidence §19).
- **Separate tracks, not MVP queue items:**
  - the commercial workstream (PAY-01..03, COM-01..02, MKT-05..06);
  - the marketing track (MKT-*);
  - the P1 remediation deferrals (P2).
- **Non-MVP:** Conditional, V2 and V3 stories are excluded.

**Remaining estimate.** The 1,162 hours are original estimates, not a forecast (§11).

## 3. Amended dependency graph (summary)

**Graph semantics** come from `check_dependency_plan.py`: the baseline `deps`, plus amendment `new_item` and `owner_gate`
nodes, `added_dependency` edges, and the parent edge for a `new_item` that has a target.

**Completion** is complete only when:
- the item is recorded in `progress.json`;
- or it is an approved gate citing an Accepted ADR;
- or it is a verified amendment completion whose merged commit is reachable from `origin/main` and whose prerequisites
  are complete.

**Open direct prerequisites of every remaining item.** Items already complete are omitted, so an empty cell means the item
is technically eligible now.

| Item | Open direct prerequisites | Item | Open direct prerequisites |
|---|---|---|---|
| T01 | — | D02 | A02, B01, D01, R00 |
| T02 | T01 | D03 | D02 |
| T03 | T02 | R01 | A03, D03 |
| W02 | — | D04 | D03, R01, W04 |
| B01 | — | R03 | D04, K03, R01, R02 |
| B02 | B01 | K04 | K02, R03 |
| I04 | — | N02 | K02, N01, W02 |
| U01 | — | N03 | N02, R03 |
| N01 | — | H01 | K03, R03, U01 |
| K01 | T03, W02 | I03 | — |
| A01 | K01 | C02 | — |
| K02 | A01, B01, K01, N01 | C03 | D01 |
| K03 | K01 | K05 | C02, K02 |
| A02 | A01, I04, K02 | X01 | D04, K03 |
| A03 | A02, K03 | B03 | B02, I04 |
| R00 | A03 | P01 | D03, I04, U01 |
| R02 | A03, T01 | P02 | P01, W04 |
| W03 | — | H03 | I04 |
| W04 | I04, W03 | H04 | B03, H03, U01 |
| D01-T04 | — | H05 | H03, P02 |
| D01 | — (closeout is externally blocked, §7) | H02 | — |
| G04 | B02, D01 | G01-T04 | — |
| G01 | A02, D01-T04, D04, G01-T04, H03, R03, W04 | G02 | D03, P01 |
| G05 | G01, G02, G04, H01, N03, R03 | G03 | B03, C03, H01, H04, H05, K05, N03, X01 |
| G06 | B03, G03, G05, H02 | | |

**Notable facts:**
- **Plan-gated stories:** B03, D02, K01, K02, K04, K05 and W03. All of them reach ENT-00, which is complete.
- **Direct D01 dependants:** C03, D02, G04. Transitively, most of M5–M8 depends on D01.
- **B01 → K01 is not a hard edge.** K01 does not reach B01; B01 before K01 is a scheduling preference (§5.2).
- **D01-T04 has no parent** on purpose. G01 depends on it, and D01 does not.

## 4. Proposed MVP execution order

**The owner's draft is valid.** It contains every one of the 47 remaining MVP stories and both open amendment items (D01-T04, G01-T04) exactly
once. It has no Conditional, V2 or V3 item, no unknown or duplicate item, and **no item scheduled before a hard
prerequisite**. The draft was checked mechanically against the amended graph.

**The proposed plan** is the owner's draft plus explicit checkpoints and blocker policy. It has one recommended move
(D-2), shown here.

| Milestone | Order (priority within the plan is left to right, milestone by milestone) |
|---|---|
| M0 Governance | BACKLOG-REPLAN-01 (this work package; not a plan entry) |
| M1 Templates and workspace | T01 → T02 → T03 → W02 → **D01-T04** (D-2) |
| M2 Commercial and security foundation | **CP-OD6** (checkpoint) → B01 → B02 → I04 → U01 → N01 |
| M3 First Collection workflow | K01 → A01 → K02 → K03 → A02 → A03 |
| M4 Scalar submission and team management | R00 → R02 → W03 → W04 |
| M5 Secure document pipeline and review | D01 (closeout) → D02 → D03 → R01 → D04 → R03 |
| M6 Product operations and automation | K04 → N02 → N03 → H01 → I03 → C02 → C03 → K05 → X01 |
| M7 Commercial and platform operations | B03 → P01 → P02 → H03 → H04 → H05 → H02 |
| M8 Production readiness and launch | **CP-G04** → G04 → G01-T04 → G01 → G02 → **CP-G05** → G05 → G03 → **CP-G06** → G06 |

### 4.1 Differences from the owner's draft

| # | Change | Rationale |
|---|---|---|
| D-1 | **Checkpoints become explicit plan entries:** CP-OD6 (before B01, and constrained before K01, W03, D02), CP-G04, CP-G05 and CP-G06 | the owner's policy "OD-6 before B01 and any other applicable gated story"; the existing human gates G04–G06. A checkpoint is never a story and never skippable (§8) |
| D-2 | **D01-T04 moves from M5 to the end of M1** (recommended; owner decision OR-2) | it is a small, approved harness defect fix (`FileRunStore.TryClaim`) that the owner prefers "before further remote storage verification". D01's remote validation is an external, long-lead activity that can be prepared on the owner's timeline without concurrent application implementation, but only with a fixed harness. Done in M5, it would delay that preparation until the whole M1–M4 path finishes. It is not a hard dependency of anything except G01 |
| D-3 | **Blocker policy per item, not a reorder.** B02, D01 and G04 are marked `independentProgress: true` while externally blocked. All other items stop the queue when blocked | the owner's policy: D01, B02 and G04 preparation must not delay independent application development. Their hard dependants stay deferred (§8.3) |

If the owner rejects D-2, D01-T04 stays first in M5. Nothing else in the selection design changes.

### 4.2 Scheduling constraints that are not hard dependencies

These are recorded in the plan. They are **not** canonical dependency edges; no `dependency_amendments.csv` row is added.

| ID | Constraint | Owner preference |
|---|---|---|
| SC-1 | CP-OD6 before B01, K01, W03 and D02 (and so before every later gated story) | "OD-6 before B01 and before any other applicable gated story" |
| SC-2 | B01 before K01 | "B01 before K01, to enable genuine manual Collection testing" |
| SC-3 | U01 and N01 before K01 | "U01 and N01 before the first Collection milestone" |
| SC-4 | T01, T02, T03 and W02 before K01 | already hard (K01 → T03, W02 → T02 → T01); recorded only for traceability |
| SC-5 | I04 before A02, W04 and H03 | already hard |
| SC-6 | R02 before D02 | "R02 before the storage-dependent submission workflow" |
| SC-7 | W03 and W04 before D04 | already hard (D04 → W04 → W03) |
| SC-8 | D01-T04 before D01 (closeout) | "prefer D01-T04 remediation before further remote storage verification" |
| SC-9 | D01 before D02, C03 and G04 | already hard |
| SC-10 | G01-T04 before G01 | already hard (parent edge) |
| SC-11 | every other plan entry before G06 | "all required MVP and release gates before G06" |

The validator rejects a constraint that contradicts the order, or one that is already implied by a hard edge, unless it is
marked `traceOnly`.

## 5. Milestone outcomes

The acceptance tests are those of `acceptance_test_matrix.csv` that become closable when all their stories are complete. A
closable test is not automatically run: each closing story owns it.

| Milestone | Demonstration outcome | Acceptance tests closable |
|---|---|---|
| M1 | A Member defines the six requirement types and publishes an immutable template version; workspace settings exist; the D01 harness race is fixed | — |
| M2 | OD-6 is decided. Trials and entitlements (sandbox only) replace the fail-closed default, with the ENT-00 contract cases (e)–(h) passing. Provider feasibility is recorded. MFA and step-up work; an audit history is visible; invitation email is delivered by the Worker | — |
| M3 | An owner creates a Collection from a template and sends it; a recipient opens it through a link with OTP and sees the checklist and summary. **The first end-to-end manual Collection** | AT-01, API-04..08, API-23 |
| M4 | Recipients submit scalar answers; team invitations and role and resource permissions work | API-24 |
| M5 | Files are uploaded, scanned, quarantined or promoted, versioned, previewed, downloaded and reviewed | AT-03, AT-06, AT-10, AT-14, API-02, API-03, API-09..14, API-25 |
| M6 | Lifecycle, reminders, dashboard, password recovery, groups, CSV import, batches and ZIP export | AT-02, AT-07, AT-08, AT-09, AT-11, API-15..17, API-20 |
| M7 | Sandbox checkout and webhooks, retention and privacy requests, platform admin, job and privacy operations, help centre | AT-12, API-01, API-18, API-19, API-21, API-22, API-26 |
| M8 | Legal, trademark and pricing decisions; hardening; observability and restore; pilot; performance; production launch (each gated by a human) | AT-04, AT-05, AT-13 |

## 6. External blockers and human gates

| Item | Category | Evidence | Required owner or external action | Release condition | Independent progress |
|---|---|---|---|---|---|
| D01 (closeout) | external validation, legal, owner decision | `D01-REMOTE-VALIDATION-PREPARATION.md` §12–§13; `D01-REMOTE-TEST-HARNESS.md`; ADR-017 (Proposed) | sandbox account and phase authorizations; spending ceilings; image and test-dependency approvals; ADR-017 D1–D8; region, transfers, DPA and the KVKK standard contract (counsel); a production ClamAV line; a security review | ADR-017 Accepted, the remote validation recorded, the legal gates approved, and D01 closeout evidence merged | **yes**: items that do not depend on D01 proceed |
| B02 | external feasibility | `docs/billing/PAY-01.md`, `PADDLE_SANDBOX_PLAN.md`; ADR-011 (sandbox only); `commercial_gates.json` | Paddle feasibility and acceptance as a provider; the fiscal review (COM-01 belongs to the commercial track) | a feasibility record merged with the owner's acceptance | **yes**: only B03 and G04 depend on it |
| G04 | human gate, legal | `docs/compliance/*`; `progress.json` `ownerApprovedGates` | legal, trademark, domain, pricing and tax decisions | `G04` in `ownerApprovedGates` | **yes**: G01-T04, G01 and G02 do not depend on it |
| G05, G06 | human gate | `progress.json` `ownerApprovedGates` | pilot and launch approval | listed in `ownerApprovedGates` | no: these are the last steps |
| CP-OD6 | owner decision | ENT-00 evidence §19 | an architecture decision record (Accepted ADR) on module-graph cycles | the checkpoint is resolved (§8.2) | no: mandatory before B01, K01, W03 and D02 |
| Live payments, lead collection | commercial gates | `check_commercial_readiness.py` | not part of the MVP queue (commercial track) | — | not applicable |

**Readiness levels:**
- **Implementation readiness:** the selector's eligibility.
- **Completion readiness:** merged evidence that satisfies the criteria.
- **Production readiness:** the G-series and the commercial and legal gates.

Nothing in this work package authorizes cloud resources, spending, remote tests, legal approvals or payments.

## 7. Deferred obligations and deadlines

| Obligation | Owner item | Deadline (plan position) |
|---|---|---|
| OD-6 module-cycle decision | CP-OD6 | before B01 (M2), and before K01, W03 and D02 |
| B01 provider replacement; ENT-00 contract cases (e)–(h); joinable-transaction guarantee; no cache | B01 | B01 completion |
| Each gated story's transaction-bound entitlement and replay verification (OD-2 boundary) | W03, K01, K02, K04, K05, D02, B03 | each story's completion |
| K01 behavioural recipient-snapshot test (C01 criterion 2) | K01 | K01 completion |
| W04 and H04 lifecycle serialization (C01 amendment) | W04, H04 | their completion |
| AT-01 and every acceptance test | §5 | the milestone where it becomes closable |
| D01-T04 | D01-T04 | M1 (D-2), or M5 if D-2 is rejected; always before D01 closeout and G01 |
| G01-T04 and its proposed source-integrity check | G01-T04 | before G01 |
| P1 foundation-remediation production items and P2 deferrals | G01, G02, G06 | before G06 |
| Ops-surface accessible distinction (C01 §20.2) | H03 / H05 (Ops surface) | when the Ops surface is designed |
| Deployment-level `?search=` redaction | G01 / G06 | before production |
| Storage verification and legal gates | D01, G04 | D01 closeout; G04 |
| Billing sandbox / live separation (ADR-011) | B01, B02, B03, commercial track | throughout; live only after the commercial gates |
| Human approvals G04, G05, G06 | CP-G04, CP-G05, CP-G06 | M8 |

None of these is marked complete or implicitly authorized by this work package.

## 8. Execution-plan representation and selection

### 8.1 Files

- **`docs/backlog/execution_plan.json`:** the machine-readable scheduling authority. It holds references and policy only,
  with no story text, criteria, estimates or dependency lists.
- **`docs/backlog/EXECUTION_PLAN.md`:** the human-readable policy (milestone purpose, change control, blocker policy). It
  does not repeat the order; it points to the JSON.

Completion state stays in `progress.json` and `amendment_progress.json`. Neither file is changed by this design.

### 8.2 Schema (version 1)

```json
{
  "schemaVersion": 1,
  "id": "BACKLOG-REPLAN-01",
  "status": "approved",
  "approval": { "approvedOn": "YYYY-MM-DD", "record": "docs/evidence/BACKLOG-REPLAN-01.md", "designCommit": "<sha>" },
  "scope": "MVP",
  "milestones": [
    { "id": "M1", "title": "Templates and workspace", "entries": ["T01", "T02", "T03", "W02", "D01-T04"] },
    { "id": "M2", "title": "Commercial and security foundation", "entries": ["CP-OD6", "B01", "B02", "I04", "U01", "N01"] },
    { "id": "M3", "title": "First Collection workflow", "entries": ["K01", "A01", "K02", "K03", "A02", "A03"] },
    { "id": "M4", "title": "Scalar submission and team management", "entries": ["R00", "R02", "W03", "W04"] },
    { "id": "M5", "title": "Secure document pipeline and review", "entries": ["D01", "D02", "D03", "R01", "D04", "R03"] },
    { "id": "M6", "title": "Product operations and automation",
      "entries": ["K04", "N02", "N03", "H01", "I03", "C02", "C03", "K05", "X01"] },
    { "id": "M7", "title": "Commercial and platform operations", "entries": ["B03", "P01", "P02", "H03", "H04", "H05", "H02"] },
    { "id": "M8", "title": "Production readiness and launch",
      "entries": ["CP-G04", "G04", "G01-T04", "G01", "G02", "CP-G05", "G05", "G03", "CP-G06", "G06"] }
  ],
  "checkpoints": {
    "CP-OD6": { "kind": "owner_decision", "title": "OD-6 module-cycle architecture decision",
                "resolution": { "type": "owner_gate", "gate": "GATE-OD6" } },
    "CP-G04": { "kind": "human_gate", "resolution": { "type": "baseline_gate", "story": "G04" } },
    "CP-G05": { "kind": "human_gate", "resolution": { "type": "baseline_gate", "story": "G05" } },
    "CP-G06": { "kind": "human_gate", "resolution": { "type": "baseline_gate", "story": "G06" } }
  },
  "constraints": [
    { "id": "SC-1", "before": ["CP-OD6"], "after": ["B01", "K01", "W03", "D02"] },
    { "id": "SC-2", "before": ["B01"], "after": ["K01"] },
    { "id": "SC-3", "before": ["U01", "N01"], "after": ["K01"] },
    { "id": "SC-6", "before": ["R02"], "after": ["D02"] },
    { "id": "SC-8", "before": ["D01-T04"], "after": ["D01"] },
    { "id": "SC-11", "before": ["*"], "after": ["G06"] }
  ],
  "blockers": [
    { "item": "D01", "category": "external", "evidence": "docs/evidence/D01-REMOTE-VALIDATION-PREPARATION.md",
      "requiredAction": "ADR-017 decisions, sandbox authorization, legal gates", "release": "D01 closeout merged",
      "independentProgress": true },
    { "item": "B02", "category": "external", "evidence": "docs/billing/PAY-01.md",
      "requiredAction": "provider feasibility and acceptance", "release": "feasibility record merged",
      "independentProgress": true },
    { "item": "G04", "category": "human_gate", "evidence": "docs/compliance/APPROVALS.md",
      "requiredAction": "legal, trademark, pricing and tax decisions", "release": "G04 owner-approved",
      "independentProgress": true }
  ]
}
```

**How checkpoints resolve.** A checkpoint is resolved only through an **existing** owner-only approval record. Nothing in
the plan file itself resolves it.
- **CP-OD6** → an owner gate `GATE-OD6`, a new `owner_gate` row in `dependency_amendments.csv` with **no** dependency
  edges. It is approved only when the owner records it in `amendment_progress.json` `approvedGates`, citing an Accepted ADR.
  The validator already enforces this (OR-1).
- **CP-G04, CP-G05, CP-G06** → `progress.json` `ownerApprovedGates`, as `backlog.py` already does.

**How blockers release.** A blocker entry is plan data. Releasing it is a plan change (§10). A blocker on an item that is
already complete is invalid.

### 8.3 Shared resolver (no duplicated graph logic)

- **One home for the graph semantics:** `check_dependency_plan.py`. The `check_progress` computation that today builds
  the verified completion set internally becomes a public function, `resolve_state(...)`. It returns the amended graph,
  the **verified complete set** (baseline completions, approved gates, verified amendment completions) and the errors.
- **Validator behaviour and output are unchanged.** Its 26 existing tests stay as they are; new tests pin
  `resolve_state`.
- **New module `scripts/execution_plan.py`** loads and validates the plan against that state, and implements
  `select(...)`. It is pure: it takes the loaded data and does no I/O of its own beyond the loader.
- **`backlog.py` consumes both.** Its private baseline-only graph and `eligible()` are replaced. Its CSV integrity
  assertions stay.

### 8.4 Read-only sources and fail-closed loading

| Command | Records read | On failure |
|---|---|---|
| `next`, `show` | the **default branch** (`git show $DEFAULT_BRANCH_REF:<path>`, default `origin/main`) for `progress.json`, `amendment_progress.json`, `dependency_amendments.csv` and `execution_plan.json` | exit 2 with `BACKLOG INVALID: …`; no fallback to the working tree or to CSV order |
| `validate` | the working tree (CI validates the PR's own files) | exit 2 |

Reading the default branch is what makes "an unmerged completion record never unlocks a dependent story" and "an unmerged
plan is never active" true **by construction**. The amendment-completion check of merged-commit ancestry also stays.

### 8.5 Selection algorithm (deterministic; read-only)

```
state  = resolve_state(default branch)                   # errors -> fail closed
plan   = validate_plan(load(default branch), state)      # errors -> fail closed; status must be "approved"
deferred = {}                                            # entries skipped behind an independent-progress blocker
for entry in plan.order:                                 # milestones in order, entries in order
    if entry is complete (state) or a resolved checkpoint: continue
    if entry is a checkpoint (unresolved):               return CHECKPOINT(entry, action, deferred)
    waits = open hard prerequisites (graph) ∪ open constraint predecessors (plan)
    if waits ⊆ deferred:                                 deferred[entry] = "behind " + waits; continue
    if waits:                                            return BLOCKED(entry, waits)   # unreachable when the plan is valid
    if entry has an active blocker:
        if blocker.independentProgress:                  deferred[entry] = blocker; continue
        else:                                            return BLOCKED(entry, blocker)
    if entry is a human-gated story and the gate is not approved: return CHECKPOINT(entry gate)
    if entry is an amendment item that is not authorized (§8.6): return CHECKPOINT(authorization)
    return NEXT(entry, milestone, priority, deferred)
return COMPLETE (every MVP entry done) or BLOCKED(all remaining deferred, with blockers)
```

**Properties:**
- strict plan order;
- no skipping of checkpoints, constraints or non-bypassable blockers;
- a bypass only through an explicit `independentProgress` blocker, which **also defers every hard or constraint
  dependant** of the blocked item;
- the result lists every deferred item and its reason;
- the output depends only on the committed records: no clock, randomness or network.

### 8.6 Amendment-item authorization (no reinterpretation of `Proposed`)

| State | Meaning |
|---|---|
| owner_gate in `approvedGates` (Accepted ADR) | an approved gate (complete) |
| new_item in `completed` (merged, verified) | a completed amendment |
| new_item, status `Approved` | authorized work (D01-T04, G01-T04) |
| new_item, status `Proposed`, citing an ADR whose Status is Accepted and whose gate is approved | authorized under that ADR (the W00, F04-T04, I01-T04 and ENT-00 precedent) |
| any other `Proposed` new_item | **not authorized**: the selector returns an authorization checkpoint, never the item |

**Work packages** (for example BACKLOG-REPLAN-01 or P1-*) are never plan entries and are never selected; they keep their
separate owner-authorization rule.

## 9. CLI compatibility and instruction changes

**`backlog.py next`:**
- **Output when an item is ready:** the same story JSON fields as today, plus a `selection` object (milestone, priority,
  `deferred` with reasons).
- **New result types:** `{"status":"CHECKPOINT",…}` and `{"status":"BLOCKED",…}`, each with actionable reasons.
- **`NO_READY_MVP`:** kept when everything is complete.
- **Exit codes:** unchanged (0, or 2 when invalid).

**`backlog.py show <id>`:**
- It accepts a baseline story, an amendment item or a checkpoint.
- **New fields:** `technical` (eligible, open prerequisites, with each one's state) and `plan` (milestone, priority,
  constraints, blockers, selectable now: yes or no, and why).

**`backlog.py validate`:** the baseline integrity checks as today, plus plan validation. The output line gains the number of
plan entries.

**Instruction changes (narrow):**

| File | Change |
|---|---|
| `CLAUDE.md` | §"Task execution": `next` follows the approved execution plan; records are read from the default branch. **Line 54's "`scripts/backlog.py next` unchanged" conflicts with this work package and needs the owner's explicit amendment (OR-3)** |
| `.claude/skills/next-task/SKILL.md` | follow the selector's result. For CHECKPOINT or BLOCKED, report and stop; never pick another story. An owner override must be named in the owner's instruction and recorded in the evidence |
| `.claude/skills/implement-task/SKILL.md` | step 1 adds: `show <id>` must report `plan.selectable: yes`, or the owner's instruction must explicitly override the plan order (recorded). Hard dependencies, checkpoints and human gates are never overridable there |
| `docs/development/DEVELOPMENT_WORKFLOW.md` | §1: selection follows the approved plan; plan changes follow §10 |
| `README_SETUP.md` | no change needed (no selector reference) |

**Unchanged:** HIGH design approval, reviews, CI, merge boundaries, the no-auto-merge rule and gate approvals.

## 10. Plan change control (`EXECUTION_PLAN.md`)

**When the plan may change:**
- a demonstrated dependency correction;
- a new external blocker or a blocker release;
- a material risk;
- a critical defect;
- an explicit owner reprioritization.

A new mandatory amendment must be integrated into the plan (the validator rejects an open, authorized amendment item that
the plan does not contain).

**Every change must:**
- state its reason and the affected items;
- preserve the canonical scope;
- pass `validate`;
- be reviewed (architect review if it touches dependencies, checkpoints or the selection rules);
- be approved by the owner;
- be merged and verified on `main` **before** `next` uses it, which §8.4 guarantees.

The plan is **not** reordered after each completed story.

## 11. Effort: baseline estimates versus a remaining-work forecast

**Original estimates** (`stories.csv`; preserved, not replaced):

| Milestone | Stories | Points | Original hours |
|---|---|---|---|
| M1 | 4 + D01-T04 | 21 | 80 |
| M2 | 5 + CP-OD6 | 31 | 118 |
| M3 | 6 | 39 | 154 |
| M4 | 4 | 21 | 80 |
| M5 | 6 | 42 | 164 |
| M6 | 9 | 60 | 230 |
| M7 | 7 | 45 | 178 |
| M8 | 6 + G01-T04 + 3 gates | 39 | 158 |
| **Total** | 47 + 2 items | **298** | **1,162** |

**Measured history** (merged PRs #1–#54, 2026-11-28 → 2026-12-11):
- **Baseline delivered:** 9 MVP stories (57 points; 220 original hours) in 14 calendar days.
- **Non-baseline work delivered alongside:** the P1 foundation remediation (#24–#30, #36), D01 preparation and harness
  (#17–#22), CI and workflow optimisation (#25, #27), the CVE hotfix and .NET servicing (#48, #49), ENT-00 (#53, #54), the
  marketing preview, and completion records.
- **Not available:** effort hours are not recorded in the repository, so an actual hours-per-point figure cannot be
  measured. The recent HIGH stories took 2–4 review rounds each (C01, ENT-00 evidence).

**Forecast position.**
- **What is not given:** no throughput or calendar forecast is given.
- **What is known:** the remaining 298 points carry at least the original 1,162 hours, plus:
  - D01-T04 and G01-T04 (no estimate in the backlog);
  - the OD-6 ADR;
  - D01 closeout and its external validation (separate, owner-paced, unestimated);
  - the per-story verification overhead observed so far, measured qualitatively from the evidence: architect and
    security reviews, negative controls and evidence.
- **Not estimated:** owner and external durations (legal, Paddle, AWS sandbox, counsel).
- **If wanted:** the owner may ask for a forecast after M1 completes, using M1's measured elapsed time.

## 12. Risk: HIGH

Under `DEVELOPMENT_WORKFLOW.md` §2 this work package changes **repository approval gates** and **selection governance**,
the mechanism that decides which work starts. It also changes agent instructions, and a selector error could start work
before its prerequisites.

**CI classification:**
- `docs/backlog/*` and `scripts/*` are classified as documentation or scripts. They are executed **always-on** by the
  hygiene job (`backlog.py validate`, `check_dependency_plan.py`, the script tests), so the plan and the scripts are
  validated on every PR.
- **No classifier change is needed.** The conservative CI-orchestration rule is untouched.

## 13. Verification matrix (design; implemented test-first after approval)

All tests use fixtures (synthetic CSV and JSON) unless they are marked "repo".

| ID | Scenario | Expected |
|---|---|---|
| V-01 | the baseline graph (repo) | identical to `stories.csv` `deps`; no file changed |
| V-02 | amended prerequisites (repo) | `resolve_state` returns the same graph as `check_dependency_plan.amended_graph` |
| V-03 | an amendment completion unlocks only its intended dependants | completing D01-T04 (fixture) changes the eligibility of D01 and G01 only |
| V-04 | I01 with I01-T04 incomplete (fixture) | I01 not eligible; I01-T04 reported as missing |
| V-05 | F04 without W00 or F04-T04 (fixture) | not eligible |
| V-06 | B01 and every gated story without ENT-00 (fixture) | not eligible |
| V-07 | a completion record present only in the working tree, or with an unmerged commit | does not unlock (§8.4; the commit check) |
| V-08 | an unresolved CP-OD6 | `next` returns CHECKPOINT; B01, K01, W03 and D02 are never returned |
| V-09 | D01 blocked with `independentProgress` | items independent of D01 are selected; D02, C03 and G04 (and their dependants) are reported as deferred |
| V-10 | D01 incomplete without a blocker entry | the queue stops at D01 (no bypass) |
| V-11 | B01 incomplete, K01 technically eligible (fixture) | K01 not selected (SC-2) |
| V-12 | G01 with D01-T04 or G01-T04 incomplete | not selectable |
| V-13 | the plan contains a Conditional, V2 or V3 item | validation fails |
| V-14 | determinism | the same input gives byte-identical output on repeated runs |
| V-15 | the plan has an unknown, duplicate or missing remaining MVP item, a missing open amendment item, or an entry ordered before a hard prerequisite | validation fails with the item named |
| V-16 | the plan is missing, or its `status` is not `approved` | `next` exits 2; no CSV-order fallback |
| V-17 | a full simulation (repo state) | completing entries one by one in plan order selects exactly the plan order, with checkpoints at CP-OD6, CP-G04, CP-G05 and CP-G06, and no deferral when there are no blockers |
| V-18 | a constraint that contradicts the order, or a blocker on a completed item | validation fails |
| V-19 | a `Proposed` amendment item without an Accepted ADR or approved gate | an authorization checkpoint, never selected |
| V-20 | the existing `check_dependency_plan.py` tests | all 26 unchanged and passing |
| V-21 | CLI compatibility | the `next` story JSON keeps every existing field; `show F01` still works; exit codes unchanged |

**Negative controls (planned):**

| NC | Mutation | Must be killed by |
|---|---|---|
| NC-R01 | the resolver ignores `added_dependency` | V-02, V-04, V-06 |
| NC-R02 | a checkpoint is treated as complete | V-08, V-17 |
| NC-R03 | the working-tree progress is read in `next` | V-07 |
| NC-R04 | constraints are ignored | V-11, V-17 |
| NC-R05 | a blocker is bypassed without `independentProgress` | V-10 |
| NC-R06 | dependants of a deferred item are not deferred | V-09 |
| NC-R07 | the plan's `approved` status is not checked | V-16 |
| NC-R08 | a `Proposed` item is treated as authorized | V-19 |
| NC-R09 | missing remaining MVP items are accepted | V-15 |
| NC-R10 | ordering is not deterministic (for example, set iteration) | V-14 |

## 14. Files proposed for the implementation PR

| File | Change |
|---|---|
| `scripts/check_dependency_plan.py` | expose `resolve_state` (refactor; no change in behaviour or output) |
| `scripts/execution_plan.py` | new: plan loading, validation and selection |
| `scripts/backlog.py` | use the shared resolver and the plan; read the default branch for `next` and `show`; keep the CLI |
| `scripts/tests/test_backlog_selection.py` + fixtures | new: V-01..V-21 |
| `docs/backlog/execution_plan.json` | new (approved plan) |
| `docs/backlog/EXECUTION_PLAN.md` | new (policy) |
| `docs/backlog/dependency_amendments.csv` | **only if OR-1 = (a):** one `owner_gate` row `GATE-OD6` with no edges |
| `CLAUDE.md`, `.claude/skills/next-task/SKILL.md`, `.claude/skills/implement-task/SKILL.md`, `docs/development/DEVELOPMENT_WORKFLOW.md` | narrow edits (§9) |
| `docs/evidence/BACKLOG-REPLAN-01.md` | implementation evidence |

**Not changed:**
- `stories.csv`, `technical_tasks.csv`, `acceptance_test_matrix.csv`;
- `progress.json`, `amendment_progress.json`;
- any canonical dependency edge;
- the CI workflow and classifier;
- application code.

## 15. Owner decisions

| ID | Decision | Recommendation |
|---|---|---|
| OR-1 | How CP-OD6 resolves | **(a)** register `GATE-OD6` as an `owner_gate` row with no edges, approved through `amendment_progress.json` `approvedGates` (an Accepted ADR, owner-only; the existing validator rules). (b) a plan-local decision field (new mechanism; not recommended) |
| OR-2 | D01-T04 position | **end of M1 (D-2)**; the alternative is the start of M5 (owner draft) |
| OR-3 | `CLAUDE.md` line 54 "`backlog.py next` unchanged" | amend it narrowly: "`next` follows the approved execution plan (BACKLOG-REPLAN-01)". The MVP IDs stay intact |
| OR-4 | Blocker policy | B02, D01 and G04 with `independentProgress: true`; every other blocker stops the queue |
| OR-5 | `next` and `show` read the records from the default branch | yes (§8.4) |

## 16. Non-goals

The following are not part of this work package:
- T01 or any product implementation;
- OD-6's decision itself;
- any change to completion records or canonical dependencies;
- automatic authorization, GitHub writes, background orchestration or parallel execution;
- a new application dependency;
- cloud, spending, remote tests, legal approvals or payments.
