# BACKLOG-REPLAN-01 — Dependency-driven hybrid execution plan: design note

- **Work package:** BACKLOG-REPLAN-01. It is owner-authorized (directive "BACKLOG-REPLAN-01: Dependency-Driven Hybrid
  Execution Plan", 2026-12-11) and is not a baseline story: no `progress.json` or `amendment_progress.json` entry.
- **Risk level:** HIGH (§13).
- **Branch / baseline:** `task/BACKLOG-REPLAN-01`, from `main` `a6789f7` (the merge of PR #54).
- **Status:** design **revision 3** (`5626449`), approved by the owner on 2026-12-11 (OR-1..OR-11). It applies
  architect round 1, the focused confirmation and the final check (§17). Revision 1 was `1855fb2`; revision 2 was
  `bfc80ad`. **Implemented** on this branch (§18). The plan is **not active**: it becomes active only after ADR-018 is
  Accepted by the owner, the PR is merged by the owner and `main` CI is green.

## 1. Prerequisites (verified 2026-12-11)

| Check | Result |
|---|---|
| PR #53 (ENT-00 implementation) | merged as `f49aacc3d1a84525acec20a17893270a2dabbc39`; reviewed head `2d14227816509bc64d732fa1a7b2af8a553980cc`; `main` run 48734758533 green |
| PR #54 (ENT-00 completion) | merged by the owner as `a6789f7`; its tree equals the reviewed head `62de09caaaef237eb24a9a9d5c0f71e61c4b7d85`; `main` push run 48738839056 green |
| ENT-00 | `amendment_progress.json` `completed.ENT-00` on `main`; `check_dependency_plan.py` verifies it |
| Repository and PRs | clean; `main` = `a6789f7`; only the dependabot PRs #31 and #35 are open (not touched) |
| Worktrees | the existing worktrees are not touched; this work uses `/Users/eg/docrelay-c01` only |
| Current selector defect (reproduced) | `python3 scripts/backlog.py next` returns **D01**, the first eligible story in CSV order, even though D01's closeout is externally blocked (§6) |

## 2. Project-state inventory (computed on `main` with the validator's own graph functions)

**Baseline counts.** These match the owner's independent inventory. The architect independently recomputed them.

| Measure | Value |
|---|---|
| Baseline stories | 71: 56 MVP, 3 Conditional (Z01–Z03), 7 V2 (V01–V07), 5 V3 (V08–V12) |
| Completed baseline MVP (`progress.json`) | 9: F01, F02, F03, F04, F05, I01, I02, W01, C01 (57 points, 220 original hours) |
| Remaining baseline MVP | 47 stories, 298 points, 1,162 original hours |
| `progress.json` `blocked` | empty |

**Amendment items:**
- **Approved gate:** GATE-ADR015.
- **Completed and verified:** W00, F04-T04, I01-T04, ENT-00.
- **Open, CSV status `Approved` ("approved and registered", owner, 2026-12-10):**
  - D01-T04 (no parent);
  - G01-T04 (parent G01, so it blocks G01's completion).

**Categories:**
- **Partially completed:** D01. D01-T01 to D01-T03, the remote-validation preparation, the remote harness and the
  reliability work are merged (#17–#22). D01 is **not complete**: ADR-017 is Proposed, the remote validation has not run,
  and the legal gates are open.
- **Human gates:**
  - G04, G05 and G06 (`ownerApprovedGates`; none approved);
  - the ADR-017 D1–D8 decisions;
  - the commercial gates (0 of 13 live-payment approvals, 0 of 2 lead-collection approvals, from
    `check_commercial_readiness.py status`).
- **Owner decision pending:** OD-6, required before the first of W03, K01, D02 or B01 (ENT-00 evidence §19).
- **Separate tracks, never plan entries:**
  - the commercial workstream (PAY-*, COM-*, MKT-05/06);
  - the marketing track (MKT-*);
  - work packages (P1-*, CI-OPT-01, BACKLOG-REPLAN-01, …);
  - the P1 P2 deferrals.
- **Non-MVP:** Conditional, V2 and V3 are excluded.

**Effort figures** are original estimates (§12). D01's full 5 points and 20 hours are counted, although D01-T01 to D01-T03
are merged.

## 3. Amended dependency graph (summary)

**Semantics** come from `check_dependency_plan.py`:
- the baseline `deps`;
- amendment `new_item` and `owner_gate` nodes, plus a parent edge for a `new_item` with a target;
- `added_dependency` edges. **Every `added_dependency` row is enforced whatever its CSV status**, which is the conservative
  reading.

**Completion:**
- `progress.json`;
- or an approved gate citing an Accepted ADR;
- or a verified amendment completion: a merged commit reachable from the default branch, with its prerequisites complete.

**Open direct prerequisites** (completed ones omitted; an empty cell means technically eligible now; the table was
recomputed independently by the architect):

| Item | Open direct prerequisites | Item | Open direct prerequisites |
|---|---|---|---|
| T01 | — | D02 | A02, B01, D01, R00 |
| T02 | T01 | D03 | D02 |
| T03 | T02 | R01 | A03, D03 |
| W02 | — | D04 | D03, R01, W04 |
| B01 | — (+ GATE-OD6 under OR-1 (c)) | R03 | D04, K03, R01, R02 |
| B02 | B01 | K04 | K02, R03 |
| I04 | — | N02 | K02, N01, W02 |
| U01 | — | N03 | N02, R03 |
| N01 | — | H01 | K03, R03, U01 |
| K01 | T03, W02 (+ GATE-OD6) | I03 | — |
| A01 | K01 | C02 | — |
| K02 | A01, B01, K01, N01 | C03 | D01 |
| K03 | K01 | K05 | C02, K02 |
| A02 | A01, I04, K02 | X01 | D04, K03 |
| A03 | A02, K03 | B03 | B02, I04 |
| R00 | A03 | P01 | D03, I04, U01 |
| R02 | A03, T01 | P02 | P01, W04 |
| W03 | — (+ GATE-OD6) | H03 | I04 |
| W04 | I04, W03 | H04 | B03, H03, U01 |
| D01-T04 | — | H05 | H03, P02 |
| D01 | — (closeout externally blocked, §6) | H02 | — |
| G04 | B02, D01 | G01-T04 | — |
| G01 | A02, D01-T04, D04, G01-T04, H03, R03, W04 | G02 | D03, P01 |
| G05 | G01, G02, G04, H01, N03, R03 | G03 | B03, C03, H01, H04, H05, K05, N03, X01 |
| G06 | B03, G03, G05, H02 | | |

**Notable facts:**
- **Plan-gated stories:** B03, D02, K01, K02, K04, K05 and W03. All of them reach ENT-00, which is complete.
- **B01 → K01** is a scheduling preference, not a hard edge.
- **D01-T04** has no parent; only G01 depends on it.

## 4. Proposed MVP execution order

**The owner's draft is valid.** The architect's reproduction R-1 confirms it mechanically:
- it contains every one of the 47 remaining MVP stories, plus D01-T04 and G01-T04, exactly once (49 entries);
- no entry precedes a hard prerequisite;
- no non-MVP, commercial or work-package id is present.

**Proposed plan:** the plan entries are **items only**. Gates are not entries; they act through the graph and the gate
policy (§8.3).

| Milestone | Entries in priority order |
|---|---|
| M0 Governance | BACKLOG-REPLAN-01 (work package; never an entry) |
| M1 Templates and workspace | T01 → T02 → T03 → W02 → **D01-T04** (D-2) |
| M2 Commercial and security foundation | B01 → B02 → I04 → U01 → N01 (GATE-OD6 before B01: §8.3) |
| M3 First Collection workflow | K01 → A01 → K02 → K03 → A02 → A03 |
| M4 Scalar submission and team management | R00 → R02 → W03 → W04 |
| M5 Secure document pipeline and review | D01 (closeout) → D02 → D03 → R01 → D04 → R03 |
| M6 Product operations and automation | K04 → N02 → N03 → H01 → I03 → C02 → C03 → K05 → X01 |
| M7 Commercial and platform operations | B03 → P01 → P02 → H03 → H04 → H05 → H02 |
| M8 Production readiness and launch | G04 → G01-T04 → G01 → G02 → G05 → G03 → G06 |

### 4.1 Differences from the owner's draft

| # | Change | Rationale |
|---|---|---|
| D-1 | **OD-6 is a hard prerequisite, `GATE-OD6`** (recommended OR-1 (c)), not a plan entry. The G04–G06 human gates stay story gates. Neither is a plan entry | ENT-00 §19 states it as **required before** the first of W03, K01, D02 or B01, which is a precondition, not a preference. As plan entries, checkpoints became global barriers that could ask for a gate whose story is itself deferred (architect M-1, M-6) |
| D-2 | **D01-T04 moves from the start of M5 to the end of M1** (OR-2) | it is a small, approved harness fix that the owner prefers "before further remote storage verification". The remote verification is external and owner-paced, and should not wait for M1–M4 to finish. It is a hard prerequisite only of G01 |
| D-3 | **An explicit gate and blocker policy, not a reorder** (OR-4) | the owner's policy: D01, B02 and G04 preparation must not delay independent development |

### 4.2 Scheduling constraints

Every scheduling constraint is plan data, not a canonical edge. A constraint marked `traceOnly` must be implied by hard
edges or other constraints, and the validator checks that.

| ID | Constraint | Type |
|---|---|---|
| SC-2 | B01 before K01 | enforced (owner: "genuine manual Collection testing") |
| SC-3 | U01 and N01 before K01 | enforced (owner: "before the first Collection milestone") |
| SC-6 | R02 before D02 | enforced (owner: "R02 before the storage-dependent submission workflow") |
| SC-8 | D01-T04 before D01 | enforced (owner: "D01-T04 before further remote storage verification") |
| SC-11 | every other entry before G06 | enforced (owner: "all required MVP and release gates before G06"); `"*"` is allowed only in `before`, and its `after` must be the last entry |
| SC-1 | GATE-OD6 before B01, K01, W03, D02 | **not a plan constraint** under OR-1 (c): the hard edges carry it. Under (a) it would need gate ids in `before`, which the schema then allows only for `owner_gate` ids |
| SC-4, SC-5, SC-7, SC-9, SC-10 | T01–T03 and W02 before K01; I04 before A02, W04 and H03; W03 and W04 before D04; D01 before D02, C03 and G04; G01-T04 before G01 | `traceOnly`: already hard |

## 5. Milestone outcomes

A test listed here becomes closable when all of its stories are complete; its closing stories own running it. The
architect verified all 40 placements.

| Milestone | Demonstration outcome | Acceptance tests closable |
|---|---|---|
| M1 | A Member defines the six requirement types and publishes an immutable template version; workspace settings exist; the D01 harness race is fixed | — |
| M2 | OD-6 is decided. B01 (sandbox only) replaces the fail-closed default and passes the ENT-00 contract cases (e)–(h). B02 feasibility is recorded. MFA and step-up work; the audit history works; invitation email is delivered | — |
| M3 | **The first end-to-end manual Collection:** an owner creates one from a template and sends it; a recipient opens it through a link with OTP and sees the checklist and summary | AT-01, API-04..08, API-23 |
| M4 | Scalar submission; team invitations and role and resource permissions | API-24 |
| M5 | Upload, scan and quarantine, versions, preview and download, review | AT-03, AT-06, AT-10, AT-14, API-02, API-03, API-09..14, API-25 |
| M6 | Lifecycle, reminders, dashboard, password recovery, groups, CSV import, batches, ZIP export | AT-02, AT-07, AT-08, AT-09, AT-11, API-15..17, API-20 |
| M7 | Sandbox checkout and webhooks, retention and privacy, platform admin, job and privacy operations, help centre | AT-12, API-01, API-18, API-19, API-21, API-22, API-26 |
| M8 | Legal and pricing decision, hardening, observability and restore, pilot, performance, launch (each human-gated) | AT-04, AT-05, AT-13 |

## 6. External blockers and human gates

**Rule:** a blocker's release condition names an **external precondition**. It is never the item's own completion, and
never the record that resolves the same item's gate (architect M-1, M-5).

| Item | Category | Evidence | Required owner or external action | Release (structured) | Independent progress |
|---|---|---|---|---|---|
| D01 (closeout) | external validation, legal | `D01-REMOTE-VALIDATION-PREPARATION.md` §12–§13; `D01-REMOTE-TEST-HARNESS.md`; ADR-017 (Proposed) | sandbox account and phase authorizations; spending ceilings; image and test-dependency approvals; ADR-017 D1–D8; region, transfers, DPA, the KVKK standard contract; a ClamAV production line; a security review | `manual`: an owner-approved plan change, made after the remote validation is **recorded** and D1–D8 are **decided**. The remote-validation phases run as **owner-authorized work packages outside the plan**, as the D01 preparation did (#20–#22), and require D01-T04 first (§8.7). ADR-017's top Status line is **not** a release condition: ADR-017 accepts D1–D8 separately, and D1, D2, D4 and D8 only after the remote verification passes (ADR-017 §"Required human approvals"), so that would be circular | **yes** |
| B02 | external feasibility | `docs/billing/PAY-01.md`, `PADDLE_SANDBOX_PLAN.md`; ADR-011 | Paddle sandbox access available to the project | `manual`: an owner-approved plan change that releases the blocker | **yes** |
| G04 | human gate (legal, trademark, pricing, tax) | `docs/compliance/*` | the owner's approval of the G04 gate (`ownerApprovedGates`) | the gate itself (§8.3), with no separate blocker | **yes** (gate policy) |
| G05 | human gate (pilot) | `ownerApprovedGates` | the owner's pilot approval | the gate | **yes** (gate policy; G03 does not depend on G05) |
| G06 | human gate (launch) | `ownerApprovedGates` | the owner's launch approval | the gate | no (last entry) |
| GATE-OD6 | owner decision (ADR) | ENT-00 §19; `amendment_progress.json` ENT-00 laterNote | an Accepted, dedicated ADR on module-graph cycles, recorded in `approvedGates` | the gate | **owner choice OR-6** |

**Transitive cost of independent progress** (architect Mi-4):
- **B02 blocked:** B03, H04, G03, G04, G05 and G06 are deferred.
- **D01 blocked after M4:** only N02, I03, C02, K05, B03 (if B02 is clear), H03, H04 (if B02 is clear), H02 and G01-T04
  remain selectable.
  Every other remaining item depends on D01, or on items that depend on it.

**Readiness levels:**
- **Implementation readiness:** the selector.
- **Completion readiness:** merged evidence.
- **Production readiness:** the G-series and the commercial and legal gates.

Nothing here authorizes cloud resources, spending, remote tests, legal approvals or payments.

## 7. Deferred obligations and deadlines

| Obligation | Where | Deadline |
|---|---|---|
| OD-6 module-cycle decision | GATE-OD6 | before B01 (M2), and before K01, W03 and D02 |
| B01 provider replacement; ENT-00 contract cases (e)–(h); a joinable-transaction guarantee; no cache | B01 | B01 completion |
| Each gated story's transaction-bound entitlement and replay verification (OD-2 boundary) | W03, K01, K02, K04, K05, D02, B03 | each story's completion |
| K01 behavioural recipient-snapshot test | K01 | K01 completion |
| W04 and H04 lifecycle serialization | W04, H04 | their completion |
| AT-01 and every acceptance test | §5 | the closing milestone |
| D01-T04 | D01-T04 | M1 (D-2), else M5; always before D01 (SC-8) and G01 |
| G01-T04 and its proposed source-integrity check | G01-T04 | before G01 |
| P1 production-readiness items and P2 deferrals | G01, G02, G06 | before G06 |
| Ops-surface accessible distinction | Ops surface (H03, H05) | when the Ops surface is designed |
| `?search=` deployment redaction | G01, G06 | before production |
| Storage verification and legal gates | D01, G04 | D01 closeout; G04 |
| Billing sandbox / live separation (ADR-011) | B01–B03, commercial track | throughout |
| Human approvals G04, G05, G06 | `ownerApprovedGates` | M8 |

None of these is marked complete or implicitly authorized.

## 8. Design

### 8.1 Invariants

| ID | Invariant |
|---|---|
| I-1 | `next` never selects an item with an open hard prerequisite, an unapproved gate, an unauthorized amendment item, an open enforced constraint, or a non-bypassable blocker |
| I-2 | Every input of `next` and `show` comes from **one** tree-ish, the default branch. A record that exists only in a working tree or an unmerged branch never counts |
| I-3 | Fail closed: any validation error, a missing ref, file or history, or malformed data gives exit 2 with no selection and no fallback to CSV order |
| I-4 | Determinism: the output depends only on the committed records and the ref (no clock, randomness, hash order or network) |
| I-5 | Strict order: the result is the first plan entry that is not complete and not deferred. A bypass happens only through an explicit independent-progress plan blocker, the gate policy, or the historical `progress.json` `blocked` channel (OR-9). Each bypass defers every transitive hard **and** enforced-constraint dependant |
| I-6 | Work packages, commercial items and non-MVP stories are never selected |
| I-7 | Completion state stays in `progress.json` and `amendment_progress.json`. The plan never records completion or resolves a gate |
| I-8 | The validator's existing behaviour is unchanged. Its output is unchanged for unchanged data. Under OR-1 (c) the repo's "Order to K01" line gains GATE-OD6, which is a data change, not a code change |

### 8.2 Plan representation (`docs/backlog/execution_plan.json`, schema version 1)

```json
{
  "schemaVersion": 1,
  "id": "BACKLOG-REPLAN-01",
  "revision": 1,
  "status": "approved",
  "approval": { "approvedOn": "YYYY-MM-DD", "record": "docs/evidence/BACKLOG-REPLAN-01.md", "decision": "docs/decisions/ADR-018-execution-plan-selection.md" },
  "scope": "MVP",
  "milestones": [
    { "id": "M1", "title": "Templates and workspace", "entries": ["T01", "T02", "T03", "W02", "D01-T04"] },
    { "id": "M2", "title": "Commercial and security foundation", "entries": ["B01", "B02", "I04", "U01", "N01"] },
    { "id": "M3", "title": "First Collection workflow", "entries": ["K01", "A01", "K02", "K03", "A02", "A03"] },
    { "id": "M4", "title": "Scalar submission and team management", "entries": ["R00", "R02", "W03", "W04"] },
    { "id": "M5", "title": "Secure document pipeline and review", "entries": ["D01", "D02", "D03", "R01", "D04", "R03"] },
    { "id": "M6", "title": "Product operations and automation",
      "entries": ["K04", "N02", "N03", "H01", "I03", "C02", "C03", "K05", "X01"] },
    { "id": "M7", "title": "Commercial and platform operations", "entries": ["B03", "P01", "P02", "H03", "H04", "H05", "H02"] },
    { "id": "M8", "title": "Production readiness and launch", "entries": ["G04", "G01-T04", "G01", "G02", "G05", "G03", "G06"] }
  ],
  "constraints": [
    { "id": "SC-2", "before": ["B01"], "after": ["K01"] },
    { "id": "SC-3", "before": ["U01", "N01"], "after": ["K01"] },
    { "id": "SC-6", "before": ["R02"], "after": ["D02"] },
    { "id": "SC-8", "before": ["D01-T04"], "after": ["D01"] },
    { "id": "SC-11", "before": ["*"], "after": ["G06"] },
    { "id": "SC-4", "before": ["T03", "W02"], "after": ["K01"], "traceOnly": true }
  ],
  "gatePolicy": {
    "GATE-OD6": { "independentProgress": false },
    "G04": { "independentProgress": true },
    "G05": { "independentProgress": true },
    "G06": { "independentProgress": false }
  },
  "blockers": [
    { "item": "D01", "category": "external", "evidence": "docs/evidence/D01-REMOTE-VALIDATION-PREPARATION.md",
      "requiredAction": "ADR-017 decisions, sandbox authorization, legal gates",
      "release": { "type": "manual" },
      "independentProgress": true },
    { "item": "B02", "category": "external", "evidence": "docs/billing/PAY-01.md",
      "requiredAction": "Paddle sandbox access available to the project",
      "release": { "type": "manual" }, "independentProgress": true }
  ]
}
```

**Validation rules (fail closed; every rule has a test, T-22):**
- `schemaVersion` is 1, and unknown keys are rejected at every level.
- `revision` is an integer; `status` is `approved` or `proposed`. `next` and `show` require `approved` **and** that the
  `approval.decision` ADR (ADR-018) has Status Accepted on the same source. `validate` accepts both statuses, so a proposed
  plan can be reviewed in its PR.
- `approval` has every field when the status is `approved`.
- Milestone ids are unique; entry lists are non-empty; every entry appears exactly once.
- Every entry is a baseline **MVP** story or an amendment `new_item`. Gates, Conditional, V2, V3, commercial, marketing
  and work-package ids are rejected.
- The plan contains every remaining MVP story and every open, authorized `new_item`. A completed item may stay; it is
  skipped.
- No entry precedes a hard prerequisite that is itself an entry. A prerequisite outside the plan must be a gate, or
  complete.
- **Constraints:**
  - ids are unique, and every referenced id is an entry;
  - `"*"` appears only in `before`, and the `after` of a `"*"` constraint is the last entry;
  - an enforced constraint must hold in the order, and must not be implied by hard edges or other constraints. If it is
    implied, it must be `traceOnly`, and a `traceOnly` constraint must be implied.
- **Gate ids in constraints** (OR-1 (a) only): `before` may then name an `owner_gate` id; under (c) a gate id in a
  constraint is rejected.
- **`gatePolicy` keys** are gates: an `owner_gate` in the CSV, or G04, G05 or G06.
- **Blockers:**
  - the required fields are present, and `category` is from an enumeration;
  - the `release.type` is `adr_accepted` (with an existing decision path; the **top** Status line must read Accepted, and a
    partial or per-decision acceptance does not release), `gate_approved` (an approved gate in `approvedGates`) or
    `manual` (released only by a plan change);
  - a release never names the item's own completion or its own gate;
  - an item is never both in `progress.json` `blocked` and a plan blocker;
  - **paths** taken from the records (evidence, decisions) are normalized: absolute paths, `..` segments and a leading `-`
    are rejected before any read, and evidence must stay under `docs/evidence/` (the `resolve().is_relative_to` rule);
  - **a blocker on an item that has become complete is retired**: `validate` reports a notice, not an error. A completion
    PR therefore never has to edit the plan.

### 8.3 Gates and OD-6

**OR-1 (c), recommended:**
- `GATE-OD6` becomes an `owner_gate` row in `dependency_amendments.csv`, with `added_dependency` rows B01 → GATE-OD6,
  K01 → GATE-OD6 and W03 → GATE-OD6. D02 follows through B01.
- Its `decision` is a **dedicated new ADR file**, named in this PR: `docs/decisions/ADR-019-module-graph-contracts-cycles.md`.
  The file is created only by the separate OD-6 decision work, never here. The `owner_gate` row's CSV `status` is
  `Proposed`; like GATE-ADR015, it is approved only through `approvedGates`. It is not an existing Accepted ADR:
  the validator reads only the top Status line, so an amendment inside an already-accepted ADR would make the gate
  approvable too early.
- The validator then rejects a B01, K01 or W03 completion recorded without the approved gate (T-11).
- `show` reports the gate as a `gate` prerequisite.
- **Owner-only approval** stays a convention (ADR-015 §11; WORKFLOW §9). It is listed as such in §8.7.

The alternatives are (a), a gate with no edges, enforced only by the plan constraint SC-1, and (b), a plan-local decision
field. Neither is recommended: they leave B01 "technically eligible" and the completion records unchecked.

**Gate evaluation in the selector:** an unapproved gate prerequisite (GATE-OD6) and an unapproved human-gated story (G04,
G05, G06) are evaluated **after** the deferral and blocker checks (architect M-1). So a gate whose story is deferred is
never requested. An unapproved gate:
- with `independentProgress: false` → `CHECKPOINT` (a stop);
- with `independentProgress: true` → the item and its dependants are deferred, and the result lists the gate as a pending
  owner action.

**OD-6 scope, owner choice OR-6:**
- **(i)** `GATE-OD6` with `independentProgress: false` stops the queue when B01 is reached. I04, U01 and N01 wait.
- **(ii)** `true`: B01 and everything depending on it are deferred, while I04, U01, N01 and later independent items can
  proceed.

The recommendation is **(i)**, which is closest to the owner's "OD-6 before B01" and keeps the plan strictly ordered.

### 8.4 Shared resolver and the record source

- **The graph semantics have one home, `check_dependency_plan.py`.**
- **A record-source abstraction** (`RecordSource`: `read_text(path)`) replaces the module-level file reads for **every**
  input of the resolver and the plan loader. That covers `stories.csv`, `dependency_amendments.csv`, `progress.json`,
  `amendment_progress.json`, `API_Specification.md` (the gated set), the decision ADRs (Accepted status), the evidence
  files (security-test and phrase checks) and `execution_plan.json` (architect M-3).
- **Two implementations:**
  - `FileSource(root)`, the default. It is used by `validate` and by every existing test, so the validator's behaviour
    and output are unchanged (I-8).
  - `GitRefSource(ref)`. It reads through `git show <sha>:<path>`.
    - **Shallow-history check:** it first runs `git rev-parse --is-shallow-repository` and fails closed with the
      `git fetch --unshallow` remedy.
    - **One commit:** it resolves the ref to a commit SHA **once**. Every read, and every merged-commit ancestry check
      (`is_merged` is bound to that SHA, not to the env ref), uses that SHA.
    - **Interface:** `read_text`, `exists`.
    - **Paths:** the CLI argument never reaches git (N-2). Paths from the records pass the §8.2 normalization first.
- **`resolve_state(source, is_merged)`** returns the amended graph, the verified complete set, the approved gates and
  **all** of `check()`'s errors (graph premises, progress, scope; Mi-3). `next` fails closed if there is any error.
- **`scripts/execution_plan.py`** (new) validates the plan against that state and implements `select()`. It is pure.
- **`backlog.py`** keeps its CSV integrity assertions and CLI, and replaces its private graph and `eligible()` with these
  modules.
- **The `progress.json` `blocked` channel is kept with its historical meaning.** ADR-014 records that, during the F04
  hold, `next` "selects F05, not F04". So a `blocked` item is **deferred with independent progress**, its dependants are
  deferred, and the result names it as blocked.

### 8.5 Selection algorithm (deterministic, read-only)

```
src      = GitRefSource($DEFAULT_BRANCH_REF or "origin/main")     # resolved once to a commit SHA
state    = resolve_state(src)                 # any error -> exit 2
plan     = validate_plan(src, state)          # any error or status != approved -> exit 2
deferred = ordered map entry -> reasons       # insertion order = plan order
for entry in plan.order:
    if entry in state.complete: continue
    waits = open hard prerequisites ∪ open predecessors of enforced constraints   (sorted)
    if waits and all(w in deferred for w in waits):                             # non-empty guard (M-2)
        deferred[entry] = {"class": "behind", "items": waits}; continue
    if entry in progress.blocked:             deferred[entry] = {"class": "blocked"}; continue   # F04-hold semantics
    if entry has a plan blocker:
        if blocker.independentProgress:       deferred[entry] = {"class": "blocker", ...}; continue
        else:                                 return BLOCKED(entry, class=blocker, overridable=False)
    R = sorted(w for w in waits if w not in deferred)          # prerequisites outside the deferral set (N-1)
    if R:
        if any(r is not an unapproved gate for r in R): return BLOCKED(entry, R)   # e.g. an unauthorized item outside the plan
        stop = [g for g in R if not policy(g).independentProgress]
        if stop:                              return CHECKPOINT(gate stop[0], action)   # first in sorted order
        deferred[entry] = {"class": "gate", "gates": R}; continue
    if entry is G04/G05/G06 and not approved:
        if policy(entry).independentProgress: deferred[entry] = {"class": "gate", "gate": entry}; continue
        else:                                 return CHECKPOINT(gate entry)
    if entry is a new_item and status != "Approved": return CHECKPOINT(authorization, entry)
    return NEXT(entry, milestone, priority, deferred)
if every entry is complete:                   return COMPLETE
return BLOCKED(all remaining deferred, with reasons, pendingOwnerActions = every gate, manual release and progress.json `blocked` item in deferred)
```

**Notes:**
- Every collection is iterated in plan order or sorted order (I-4).
- `deferred` is reported in full, with reasons.

### 8.6 Amendment-item authorization (no reinterpretation; architect M-7)

| State | Meaning |
|---|---|
| `new_item` with a verified record in `amendment_progress.json` `completed` | complete |
| `new_item` with CSV status `Approved` and no record | authorized and selectable. The owner is asked to confirm that "approved and registered" means authorized to implement (OR-7) |
| `new_item` with CSV status `Completed` but **no** verified record | **not** complete, and not selectable: an authorization CHECKPOINT asks for the completion record |
| any other `new_item` status, including `Proposed` | not authorized: an authorization CHECKPOINT. There is no inference from ADR text |
| `owner_gate` | complete only when it is in `approvedGates` with an Accepted, cited ADR (the existing validator) |
| `added_dependency` | enforced whatever its status |

**Workflow category.** An amendment item is a third work-item kind, next to backlog stories and work packages. It is
selected by the plan. Its completion is recorded **after the merge** in `amendment_progress.json`, through a separate
documentation PR, as for ENT-00 (#54). WORKFLOW §1 and implement-task step 8 are amended to say so (§9).

### 8.7 Enforced versus convention

| Rule | Enforced by | Convention |
|---|---|---|
| hard prerequisites, gates, authorization, enforced constraints, non-bypassable plan blockers | the selector (T-03, T-10, T-12, T-13, T-20) | — |
| `progress.json` `blocked` skip-and-continue with dependants deferred | the selector (T-18) | — |
| default-branch-only inputs | `GitRefSource` (T-05) | the `DEFAULT_BRANCH_REF` override is **test-only**. Setting it to `HEAD` would count unmerged records; the skills never set it |
| the plan is approved | `status` and `approval` fields (T-22); ADR-018 Accepted on the default branch (T-33); the default-branch reading (an unmerged plan is invisible) | any PR can write `"status":"approved"`. The **owner's merge** of that PR and the ADR-018 acceptance are the approval act |
| owner-only gate approvals (`approvedGates`, `ownerApprovedGates`) | the validator checks form and the Accepted ADR | that only the owner writes them (ADR-015 §11) |
| plan changes reviewed and approved | — | §10; the owner merges |
| owner overrides recorded | — | implement-task records the override and its reason in the evidence |
| a dependent story never starts from an unmerged completion | `GitRefSource` plus the merged-commit check | — |
| fetching before selection | — | the next-task skill runs `git fetch origin main` first |
| remote D01 validation | — | it runs as owner-authorized work packages outside the plan, and only after D01-T04 is complete (the owner's SC-8 preference). Each package names D01-T04's completion as a precondition |

### 8.8 Failure modes

| Failure | Outcome |
|---|---|
| `origin/main` missing, a file absent on the ref, shallow history, or git missing | exit 2: `BACKLOG INVALID: <cause>`, with the remedy (`git fetch origin main`, `git fetch --unshallow`); no JSON, no fallback (T-06) |
| stale `origin/main` | `next` prints `source: {ref, commit}` (T-07), so staleness is visible; the skill fetches first |
| two PRs, a completion and a plan change, each valid alone but invalid together on `main` | `next` and `validate` on `main` fail closed for everyone. Recovery: a plan-change PR that restores validity (§10); `main` CI's hygiene job reports it immediately |
| the plan changes while an item is in progress | the in-progress PR is unaffected. After its merge, the next `next` uses the new plan |
| `next` repeats an item that has an open PR | the selector does not read GitHub; the next-task skill's existing open-PR check stops it |
| malformed JSON or CSV | exit 2 |
| the implementation PR is merged with ADR-018 still Proposed (OR-11 not followed) | `next` and `show` exit 2 on `main` for everyone (T-33), and the old selector is gone. Recovery: a documentation PR in which the owner accepts ADR-018. `validate` and CI are unaffected. No work is selected in between, which is the safe direction |
| `resolve_state` errors (for example a broken amendment record) | exit 2 with every validator error listed |
| subtask granularity | the selector is story-level. While a story's subtasks (for example C01-T01 to T03) are being delivered, `next` returns the parent; subtask order belongs in the story's evidence (Mi-7) |

### 8.9 CLI (compatible fields; one retired status)

**Result vocabulary for `next`:**
- `NEXT`: the **existing story JSON fields**, plus `selection` (milestone, priority, `source`, `deferred`).
- `{"status":"CHECKPOINT", …}`.
- `{"status":"BLOCKED", …}`, which keeps the `remaining` key of today's `NO_READY_MVP`.
- `{"status":"COMPLETE"}`.

`NO_READY_MVP` is retired. Today it means "nothing eligible", which the new statuses split into CHECKPOINT and BLOCKED
(Mi-2).

**`NEXT` for an amendment item** has `id`, `title`, `kind: "amendment_item"`, `parent`, `decision`, `notes`, and empty
`criteria` and `tasks`. The skill reads the parent's criteria and the decision document.

**`eligibleMvp` and `missingDependencies`** keep their names and now use the amended graph and the default-branch records
(documented).

**`show <id>`** accepts a story, an amendment item or a gate. It reports:
- `technical`: open prerequisites, each with its class and state;
- `plan`: milestone, priority and `selectable`. **`selectable` is true if and only if the id equals `next`'s selection**
  (M-10);
- `reasons[]`: each with a `class` (hard, gate, authorization, constraint, order, blocker, blocked, behind-hard,
  behind-constraint) and `overridable: bool`. Only `order`, `constraint`, `behind-constraint` and independent-progress
  `blocker` reasons are overridable by an owner instruction.

**`validate`:** today's checks, plus plan validation on the working tree. Output: `OK: … ; plan revision N, M entries`.

## 9. Agent-instruction and governance changes

| File | Change |
|---|---|
| **ADR-018 (new, short): "Execution-plan selection governance"** | **Decision:** selection follows the approved `execution_plan.json`, read from the default branch. The ADR-014 and ADR-015 implementation sequences are historical and superseded for scheduling. The ADR-015 §11 statement "`backlog.py` … unchanged" is amended. Amendment items become a third work-item kind. **Status:** Proposed in the implementation PR; the owner accepts it (architect M-8) |
| `CLAUDE.md` | §"Task execution": `next` follows the approved plan, and records come from the default branch. **Line 54's "`scripts/backlog.py next` unchanged" is amended narrowly (OR-3)**; the MVP IDs stay intact |
| `docs/development/DEVELOPMENT_WORKFLOW.md` | §1: three work-item kinds; selection by the plan; plan changes per §10; line 21 "Backlog selection is unchanged" replaced |
| `.claude/skills/next-task/SKILL.md` | `git fetch origin main` first. Follow the selector: on `CHECKPOINT` or `BLOCKED`, report and stop; never pick another item. An owner override must be named in the owner's instruction and recorded |
| `.claude/skills/implement-task/SKILL.md` | **Step 1:** `show <id>` must report `selectable: true`, or the owner's instruction must override only overridable reasons (recorded). Hard prerequisites, gates, authorization and non-bypassable blockers are never overridable. **Step 8:** amendment items are completed by a post-merge `amendment_progress.json` record; work packages have no record |
| `README_SETUP.md`, `FIRST_DAY_START.md`, `START_HERE_v0.4.md` | onboarding references to `backlog.py next` ("expected F01") updated to the plan-driven selection |
| `.claude/rules/marketing.md`, ADR-011 l.36 | reviewed: still true (the marketing and commercial tracks are not selected). No change |
| `MANIFEST_v0.4.json` | its sha256 for `scripts/backlog.py` becomes stale. It is a historical v0.4 manifest that no check reads; this is recorded, with no change |

**Unchanged:**
- HIGH design approval;
- reviews and CI;
- merge boundaries and gate approvals;
- no auto-merge and no automatic authorization.

## 10. Plan change control (`docs/backlog/EXECUTION_PLAN.md`)

**When the plan may change:**
- a demonstrated dependency correction;
- an external blocker, or its release;
- a material risk;
- a critical defect;
- an explicit owner reprioritization.

**Mandatory integration:** a new, authorized amendment item must be added, and the validator rejects a plan that misses one.

**Every change:**
- increments `revision`;
- states its reason and the affected items in `EXECUTION_PLAN.md`'s change log;
- preserves the canonical scope;
- passes `validate`.

**Reviews and approval:**
- **Architect review** for changes to dependencies, gates, constraints, gate policy or selection rules.
- **Owner approval** for every change, including adding or releasing a blocker (Mi-8).
- **Merged and verified** on `main` before `next` sees it. This is structural: I-2.

The plan is **not** reordered after each completed story.

## 11. Verification matrix (implemented test-first after approval; adopted from the architect review)

| # | Invariant | Setup | Expected | Negative control |
|---|---|---|---|---|
| T-01 | graph parity | repo + fixtures | `resolve_state` graph = `amended_graph`; backlog CSV parsing = `split()` | parse `deps` with `;` only; drop `added_dependency` |
| T-02 | resolver errors = validator errors | fixture: invalid F03 scope amendment; a broken premise | `next` exits 2 | `resolve_state` omits `check_scope` or `check_graph` |
| T-03 | amendment prerequisites | fixtures without ENT-00 or I01-T04, where **no** dependant is recorded complete (a completed dependant would make the validator exit 2) | B01, K01, W03 or I01 never selected; `show` gives `hard` | ignore `added_dependency` |
| T-04 | unmerged amendment completion | `is_merged` → False | `next` exits 2 with the validator error (fail closed, I-3) | skip `is_merged` |
| T-05 | default-branch-only inputs (I-2) | temp git repo: `origin/main` = P0; the working tree changes progress, plan, `stories.csv` deps, ADR Status, evidence (one parametrized case per file) | the selection follows P0 for every file | read one of the files from the working tree |
| T-06 | fail closed on the ref (I-3) | no `origin/main`; file absent on the ref; shallow history | exit 2, `BACKLOG INVALID`, the remedy text, no JSON | working-tree fallback |
| T-07 | truthful source | normal run | the output carries the ref and commit SHA | field omitted |
| T-08 | a ready entry is not deferred | fixture with no blockers | the first incomplete entry is `NEXT` | `waits ⊆ deferred` without the non-empty guard |
| T-09 | strict order (I-5) | repo plan, blockers and gate policy stripped; complete entries one by one, approving gates (citing Accepted fixture ADRs) when they are reached | the sequence equals the plan order | CSV-order selection |
| T-10 | GATE-OD6 resolution | unapproved; approved citing a Proposed ADR; approved citing the dedicated Accepted ADR | CHECKPOINT; **exit 2** (validator error); B01 | gate treated as complete; Accepted check skipped |
| T-11 | OD-6 on completion records (OR-1 (c)) | `progress.json` marks B01 complete without GATE-OD6 | `check_dependency_plan` error | edge removed |
| T-12 | SC-2 | B01 open, K01 technically eligible | K01 not selected; `show K01` gives `constraint`, overridable | constraints ignored |
| T-13 | non-bypassable blocker | plan blocker on N01 with `independentProgress: false` | BLOCKED(N01); no later item | every blocker treated as bypassable |
| T-14 | hard-dependant deferral | M1–M4 **and D01-T04** complete (independent of OR-2), GATE-OD6 approved citing an Accepted fixture ADR; D01 blocker with independent progress | `NEXT` = N02; `deferred` is exactly D01, D02, D03, R01, D04, R03 and K04, in order, with reasons | dependants not deferred |
| T-15 | constraint-dependant deferral | fixture constraint X before Y, no hard edge; X blocked with independent progress | Y deferred | deferral through hard edges only |
| T-16 | a gate behind a deferral (M-1) | D01 deferred; every independent item up to H02 complete | G01-T04 selected; no G04 approval request | gate evaluated before deferral |
| T-17 | gate and blocker coherence | G04 gate unapproved with gate policy independent progress | G01-T04 selectable; G04 listed as a pending owner action | a release equal to the gate record is accepted |
| T-18 | `progress.json` `blocked` honoured (historical semantics) | X in `blocked` | X and its dependants deferred with reason `blocked`; the next independent entry is `NEXT` | `blocked` ignored |
| T-19 | blocker lifecycle | blocked item completed; self-referential release; `adr_accepted` with the ADR's top Status Accepted | retired with a notice; rejected; released | — |
| T-20 | amendment authorization | statuses `Approved`, `Proposed` (with ADR text), CSV `Completed` without a record | `Approved` → `NEXT`; the others → authorization CHECKPOINT | `Proposed` or CSV `Completed` accepted |
| T-21 | foreign ids rejected | the plan contains BACKLOG-REPLAN-01, P1-D, PAY-01, MKT-01, Z01, V01 or GATE-OD6 | `validate` fails, naming the id | unknown ids allowed |
| T-22 | schema rules (§8.2) | one fixture per rule | each fails with the item named | each rule removed |
| T-23 | determinism (I-4) | subprocesses with `PYTHONHASHSEED` 0, 1, 2 and random | byte-identical output | set iteration over `deferred` |
| T-24 | CLI compatibility | `next`, `show F01`, `show` unknown, `show D01-T04`, `show GATE-OD6`, `validate` | existing fields kept; exit codes 0 and 2; documented statuses | a field removed |
| T-25 | `show` selectability | an item that is technically eligible but not first | `selectable: false`, class `order`, overridable | selectable = eligible |
| T-26 | `validate` uses the working tree | a branch whose `origin/main` lacks `execution_plan.json` | `validate` and the repo tests pass | `validate` reads `origin/main` |
| T-27 | validator unchanged (I-8) | the 26 existing tests; `check_dependency_plan.py` stdout old code vs new code on the **pre-change CSV** | identical; on the new CSV the only difference is GATE-OD6 in "Order to K01" | output differs |
| T-28 | D01-T04 completion (corrected V-03) | complete D01-T04 | only G01's open set and D01's SC-8 selectability change | SC-8 ignored |
| T-29 | the current-state simulation | a **frozen snapshot** of today's records **after** the implementation change (GATE-OD6 rows, ADR-018 Accepted) as a fixture, plus the plan | `next` = T01; the simulation reaches B01 → CHECKPOINT(GATE-OD6) (OR-6 (i)) | — |
| T-17b | gate-branch precision | non-deferred open prerequisites = an independent-progress gate plus a non-gate; and two gates with different policies | BLOCKED; CHECKPOINT on the gate with independent progress false | defer on any gate |
| T-19b | partial acceptance does not release | an `adr_accepted` release whose ADR is "Accepted in part" or per-decision; a `gate_approved` release with an invalid approval | not released | top-Status check skipped |
| T-30 | truthful final result | only gate-deferred items remain (G04 and G05 pending); and a variant with a `progress.json` `blocked` item | BLOCKED with `pendingOwnerActions` naming G04 and G05, and the blocked item | the field omitted |
| T-31 | one commit | `is_merged` bound to the resolved SHA; the ref moved between reads | the result is unchanged | the ref re-read per check |
| T-32 | path safety | an evidence or decision path with `..`, absolute, or a leading `-` | rejected, with no git call | normalization removed |
| T-33 | plan decision accepted | ADR-018 not Accepted on the source | `next` exits 2 | the decision check skipped |

**Fixture rule** (applies to every test): any fixture that records B01, K01 or W03 complete also records GATE-OD6
approved, citing an Accepted fixture ADR. Every fixture that runs `next` also contains an Accepted fixture ADR-018.
Otherwise the validator, or the plan-decision check, makes `next` exit 2 (I-3) before the behaviour under test is
reached. T-14, T-16 and T-17 use this setup.

**Repo-state tests** use `FileSource`, because on the implementing PR `origin/main` has no plan yet. Only T-05 and T-06
use temporary git repositories.

## 12. Effort: original estimates versus actual remaining work

**Original estimates** (`stories.csv`; preserved):

| Milestone | Entries | Points | Original hours |
|---|---|---|---|
| M1 | T01, T02, T03, W02 + D01-T04 | 21 | 80 |
| M2 | B01, B02, I04, U01, N01 (+ the OD-6 ADR) | 31 | 118 |
| M3 | 6 | 39 | 154 |
| M4 | 4 | 21 | 80 |
| M5 | 6 | 42 | 164 |
| M6 | 9 | 60 | 230 |
| M7 | 7 | 45 | 178 |
| M8 | 6 + G01-T04 | 39 | 158 |
| **Total** | 47 + 2 | **298** | **1,162** |

**Measured history** (merged PRs #1–#54, 2026-11-28 → 2026-12-11):
- **Baseline delivered:** 9 MVP stories (57 points; 220 original hours) in 14 calendar days.
- **Non-baseline work alongside:** the P1 remediation, D01 preparation and harness, CI and workflow optimisation, the CVE
  hotfix and .NET servicing, ENT-00, the marketing preview and completion records.
- **Effort hours are not recorded,** so actual effort per point is **unmeasured**. The recent HIGH stories took several
  review rounds each (the C01 and ENT-00 evidence).

**Forecast position:**
- **Original estimate:** 1,162 hours. **Actual remaining effort: unmeasured** (Mi-6).
- **Not estimated in the backlog:**
  - D01-T04;
  - G01-T04;
  - the OD-6 ADR;
  - the ADR-018 and BACKLOG-REPLAN-01 implementation;
  - D01 closeout's external validation;
  - owner and external durations.
- **No throughput or calendar forecast is given.** One can be computed after M1 from its measured elapsed time, if the
  owner asks.

## 13. Risk: HIGH

**Why HIGH:** this changes **repository approval gates** and **selection governance**, the mechanism that decides which
work starts. It also adds an ADR, amends three governance statements, and a selector error could start work before its
prerequisites.

**CI classification** (architect-verified):
- `docs/backlog/*`, `scripts/*`, `.claude/*`, `*.md` and `docs/decisions/*.md` are executed **always-on** by the hygiene
  job (`backlog.py validate`, `check_dependency_plan.py`, the script tests, with full git history).
- **No classifier change.** The conservative CI-orchestration rule is untouched.

## 14. Files proposed for the implementation PR

| File | Change |
|---|---|
| `scripts/check_dependency_plan.py` | `RecordSource` injection (default `FileSource`); a public `resolve_state`; behaviour and output unchanged |
| `scripts/execution_plan.py` | new: `GitRefSource`, plan validation, selection |
| `scripts/backlog.py` | the shared resolver and plan; default-branch source for `next` and `show`; compatible CLI; `blocked` kept |
| `scripts/tests/test_backlog_selection.py`, `scripts/tests/fixtures/backlog/*` | new: T-01..T-33, T-17b, T-19b |
| `docs/backlog/execution_plan.json` | new (status `approved`; active only after the owner's merge) |
| `docs/backlog/EXECUTION_PLAN.md` | new (policy and change log) |
| `docs/backlog/dependency_amendments.csv` | under OR-1 (c): the `GATE-OD6` `owner_gate` row (status `Proposed`, decision `docs/decisions/ADR-019-module-graph-contracts-cycles.md`, **not** created here) and three `added_dependency` rows |
| `docs/decisions/ADR-018-execution-plan-selection.md` | new (Proposed; the owner accepts) |
| `CLAUDE.md`, `docs/development/DEVELOPMENT_WORKFLOW.md`, the two skills, `README_SETUP.md`, `FIRST_DAY_START.md`, `START_HERE_v0.4.md` | narrow edits (§9) |
| `docs/evidence/BACKLOG-REPLAN-01.md` | implementation evidence |

**Not changed:**
- `stories.csv`, `technical_tasks.csv`, `acceptance_test_matrix.csv`;
- `progress.json`, `amendment_progress.json`;
- the CI workflow and classifier;
- application code;
- packages.

## 15. Owner decisions

| ID | Decision | Recommendation |
|---|---|---|
| OR-1 | How OD-6 is enforced | **(c)** `GATE-OD6` as an `owner_gate` plus hard edges from B01, K01 and W03, with a dedicated new ADR. (a) a gate with no edges plus constraint SC-1; (b) a plan-local field |
| OR-2 | D01-T04 position | **end of M1 (D-2)**; the alternative is the start of M5 |
| OR-3 | `CLAUDE.md` line 54 | amend it narrowly: `next` follows the approved execution plan |
| OR-4 | Blocker and gate policy | D01 and B02 blockers with independent progress; G04 and G05 gates with independent progress; GATE-OD6 per OR-6; G06 stops |
| OR-5 | `next` and `show` read only the default branch | yes |
| OR-6 | GATE-OD6 scope | **(i) a stop at B01** (strict order); (ii) independent progress for I04, U01, N01 and later independent items |
| OR-7 | "Approved and registered" amendment items (D01-T04, G01-T04) | confirm they are authorized to implement when the plan selects them |
| OR-8 | ADR-018 | accept a short governance ADR superseding the ADR-014 and ADR-015 implementation sequences for scheduling |
| OR-9 | `progress.json` `blocked` semantics | **keep the historical meaning** (skip the item and its dependants, continue independently: the F04-hold behaviour). The alternative is a hard stop |
| OR-11 | ADR-018 acceptance and the transition | **the owner sets ADR-018's Status to Accepted in the implementation PR before merging it.** The acceptance is part of the merge act (§8.7), so `next` works on `main` from the merge on. Otherwise the outage window below applies |
| OR-10 | D01 release | **`manual`**, after the remote validation is recorded and D1–D8 are decided. The remote-validation phases are separate owner-authorized work packages that require D01-T04 first |

## 16. Non-goals

The following are not part of this work package:
- T01 or any product implementation;
- OD-6's decision or its ADR content;
- any change to completion records or baseline CSVs;
- automatic authorization, GitHub writes, background orchestration or parallel execution;
- application dependencies;
- cloud, spending, remote tests, legal approvals or payments.

## 17. Architect review record

**Round 1, on revision 1 (`1855fb2`).**
- **Result:** no Blocker; 11 Major, 8 Minor, 2 Nit. Verdict: approve after corrections.
- **Verified first:**
  - R-1 printed `[]` and `49 49 []`;
  - R-2: 0 of 13 and 0 of 2;
  - R-3: both validators OK, and `next` = D01;
  - the cited lines: ADR-015 l.596, WORKFLOW l.21, ADR-014 l.202–206, `CLAUDE.md` l.54, START_HERE/FIRST_DAY references,
    and "approved and registered".

| Finding | Disposition in revision 2 |
|---|---|
| M-1 checkpoint versus independent progress (G04–G06) | gates are not plan entries; gate evaluation comes after deferral; gate policy; a release never equals a gate record (§6, §8.3, §8.5; T-16, T-17) |
| M-2 empty `waits` deferred | non-empty guard (§8.5; T-08) |
| M-3 mixed trees | `RecordSource` for every input (§8.4; T-05) |
| M-4 stale or absent ref | source reporting, fail closed with a remedy, skill fetch, test-only override, temp-repo tests (§8.7, §8.8; T-06, T-07) |
| M-5 blocker lifecycle and the `blocked` channel | structured external releases; completion retires a blocker; overlaps rejected (§6, §8.2, §8.4; T-18, T-19). The `blocked` semantics were later set to the historical skip-and-continue meaning (revision 3, OR-9) |
| M-6 OD-6 as a precondition | OR-1 (c) hard edges; a dedicated ADR; scope OR-6 (§8.3; T-10, T-11) |
| M-7 authorization reinterpretation | only `Approved`; CSV `Completed` without a record not complete; a third work-item kind; OR-7 (§8.6; T-20) |
| M-8 ADR and workflow statements | ADR-018; WORKFLOW, `CLAUDE.md` and onboarding edits (§9; OR-8) |
| M-9 HIGH note contents | invariants §8.1, enforced vs convention §8.7, failure modes §8.8 |
| M-10 `show` selectability | `selectable` iff equal to `next`; classed, overridable reasons (§8.9; T-25) |
| M-11 matrix | the architect's T-01..T-28 adopted, plus T-29 (§11) |
| Mi-1..Mi-8, N-1, N-2 | §8.2 rules; §8.9 vocabulary; §8.4 resolve_state errors; §6 transitive impact; §9 inventory; §12 wording; §8.8 subtasks; §10 blocker review; §8.5; §8.4 constant paths |

**Focused confirmation, on revision 2 (`bfc80ad`): 1 Major, 9 Minor, 3 Nit.**
- **Confirmed:** M-1's resolution (no global barrier, no untruthful request, no selector deadlock), the M-2 guard, the
  T-14 set and the M-6/M-7 semantics against the validator.
- **Verified first:** ADR-017 "Required human approvals" (D1–D8 separately; D1, D2, D4 and D8 conditional on remote
  verification) and ADR-014 l.207–209 (the F04 hold skipped to F05).

| Finding | Disposition in revision 3 |
|---|---|
| Major-1 circular D01 release | `manual` release after the recorded validation and decided D1–D8; validation phases are work packages outside the plan; D01-T04 precondition in §8.7; OR-10; T-19b |
| Minor-1 gate-branch mixing | the R-set rule in §8.5; T-17b |
| Minor-2 final result | `pendingOwnerActions`; T-30 |
| Minor-3 record source | one SHA for reads and `is_merged`; `exists`; path normalization; shallow check; T-31, T-32 |
| Minor-4 `blocked` semantics | the historical skip-and-continue meaning kept (OR-9); T-18 updated |
| Minor-5 fail-closed expectations | T-03, T-04 and T-10 corrected; gate-approved fixtures in T-09 and T-14 |
| Minor-6 I-8 and T-27 | data-driven output difference stated; code parity on the pre-change CSV |
| Minor-7 T-29 | frozen snapshot fixture |
| Minor-8 unchecked governance records | ADR-018 Accepted required by `next` (T-33); ADR-019 named, created only by the OD-6 work; GATE-OD6 CSV status `Proposed` |
| Minor-9 T-14 and OR-2 | D01-T04 complete in the setup |
| Nits | SC-1 is not a constraint under (c); T-22 reference; the CLI heading; behind-hard and behind-constraint classes; H04 condition |

**Final check, on revision 3 (`41688c8`):** verdict **ready for owner design approval**. Major-1 and all nine earlier
Minors are resolved. Four small Minors and three Nits were fixed in the same revision, with no further review round
required:
- I-5 and §8.7 now cover the `blocked` channel;
- the general fixture rule covers GATE-OD6 and ADR-018;
- the ADR-018 transition is OR-11, with the outage-window failure mode;
- `pendingOwnerActions` includes `blocked` items;
- the Nits: the (a)-only gate-id rule, the §14 test list, and the M-5 pointer.

## 18. Implementation (2026-12-11)

### 18.1 What changed

| File | Change |
|---|---|
| `scripts/check_dependency_plan.py` | One record source for every read (`FileSource`, default: the candidate tree; symlinks refused); `safe_path`; public `resolve_state` (every `check()` error); the derived OD-6 assertion (B01 and every plan-gated story reach `GATE-OD6`); `is_accepted` reads the **first** Status paragraph only. Output unchanged on unchanged data (T-27) |
| `scripts/execution_plan.py` (new) | `GitRefSource` (one resolved commit of `refs/remotes/origin/main`; regular files only; UTF-8; shallow, missing ref and missing file fail closed); `validate_plan`; the selector |
| `scripts/backlog.py` | `next`/`show` read the default branch; `validate` reads the candidate tree; original story fields kept; `show` separates technical eligibility from selectability; integrity checks raise `ValueError` (hold under `python3 -O`) |
| `docs/backlog/execution_plan.json`, `EXECUTION_PLAN.md` | Plan revision 1 (49 entries, M1–M8 as approved); policy and change log |
| `docs/backlog/dependency_amendments.csv` | `GATE-OD6` owner gate (status Proposed, decision ADR-019 — not created) and the B01, K01, W03 edges |
| `docs/decisions/ADR-018-execution-plan-selection.md` | **Proposed**; final text for the owner's acceptance |
| `CLAUDE.md`, `DEVELOPMENT_WORKFLOW.md` §1/§9, `next-task` and `implement-task` skills, `README_SETUP.md`, `FIRST_DAY_START.md`, `START_HERE_v0.4.md` | Narrow updates; the "`next` unchanged" statements are removed |
| `scripts/tests/test_backlog_selection.py` (new) | 63 tests |

Unchanged (verified with `git diff a6789f7 --stat`): `stories.csv`, `technical_tasks.csv`, `acceptance_test_matrix.csv`,
`progress.json`, `amendment_progress.json`, ADR-012, the SAD, application code, contracts, migrations, packages and CI
workflows. No completion record is added for this work package.

### 18.2 Deviations from design revision 3 (for the owner's confirmation)

1. **Overrides: `order` only** (owner tightening in the approval), and never while the queue is stopped or past an open
   hard-stop gate guarding an earlier entry (`queue-stopped`, `gate-ahead` reasons; review fix). Consequence: until
   `GATE-OD6` is approved, no order override can start I04, U01, N01 or any later entry (consistent with OR-6).
2. **`progressBlocked` plan key** (`{"independentProgress": true}`): the explicit policy that OR-9 requires for the
   historical `blocked` semantics. Without it a `blocked` record stops the queue.
3. **Strict acceptance for activation and `adr_accepted` releases:** the first Status paragraph must be exactly
   `- **Status:** **Accepted** by the owner on YYYY-MM-DD.` (an allowlist; review fix — a blocklist missed ADR-011 and
   ADR-017 style qualifiers). ADR-018's acceptance must use this form.
4. **The plan's decision is pinned** to ADR-018 (review fix): `approval.decision` cannot name another Accepted ADR.
5. **`GATE-OD6` and `G06` are enforced as non-bypassable** by `validate` (review fix); before, this was plan data.
6. **Precedence (design §8.5 differed):** prerequisites that nothing defers are evaluated first (a non-gate blocks; a
   hard-stop gate is a checkpoint), then a hold that does not allow independent progress (it stops the queue when its
   item is reached, even if the item is also behind a deferral), then deferral. This is the conservative reading of
   OR-9 ("a blocked record never overrides … hard-stop checkpoints"). It changes no result on today's data.
7. **`is_accepted` (validator) reads the first Status paragraph only** (review fix: a later Status line in an appendix
   could fake an approval). This tightens the validator; T-27 proves identical output on the pre-change data, and every
   current gate decision (ADR-015) passes.
8. **Default ref by full name** `refs/remotes/origin/main` (review fix: a local branch or tag `origin/main` shadowed it).
   A symbolic ref is refused; git runs with `--no-replace-objects`, without grafts and without inherited `GIT_*`
   variables.
   `DEFAULT_BRANCH_REF` accepts only `refs/remotes/...` names without `@{`, is refused unless `BACKLOG_SELECTOR_TEST=1`,
   and is labelled `override-ref`. The validate path's merge check uses the full name too.
9. **`GATE-OD6` approval needs the exact acceptance line** in ADR-019 (second review round: a conditional ADR-019 such
   as "Accepted, with conditions" opened the hard stop). Other gates (ADR-015) keep the validator's rule.
10. **Only the header Status bullet counts**: before the first `##` section and not after an HTML comment or code
    fence (second round: a commented-out Accepted line activated the plan).
11. **`show` derives overridability from the selector itself** (second round: `show D01` at B01 offered an order
    override although D01's own manual blocker was active). Non-overridable reasons now include the item's own
    blocker, a stopping hold on an earlier entry (`hold-ahead`) and `when-reached` (the selector's result for the item
    if every earlier entry were complete: anything but selecting it is non-overridable).
12. **G06 must stay the last plan entry** (second round: its hard stop depended on SC-11, which validation did not
    require).

### 18.3 Verification (commands run locally on the branch head; results)

| Command | Result |
|---|---|
| `python3 -m unittest discover -s scripts/tests -p 'test_*.py'` | **283 tests, OK** (220 existing, unchanged, plus 63 new) |
| `python3 scripts/backlog.py validate` | OK: 71 stories; 168 technical tasks; 9 completion records; plan revision 1 (approved), 49 entries |
| `python3 scripts/check_dependency_plan.py` | OK; order to K01 now includes `ENT-00 -> GATE-OD6 -> T01` (data-driven) |
| `python3 scripts/check_repo_hygiene.py` | passed |
| `python3 scripts/backlog.py next` on the current `main` | exit 2: the plan is not on `main` (expected before merge) |

The CI `hygiene` job (always on, `fetch-depth: 0`, required by `CI gate`) runs `unittest discover` over `scripts/tests`,
so it runs every new test. T-27 and T-01 read the design baseline `a6789f7` from history.

**Owner verification items** (tests): 1 unmerged plan inactive — T-05 (plan case), T-26; 2 unmerged completion does not
unlock — T-05; 3 candidate validation before merge — T-26; 4 invalid default-branch evidence fails closed — T-06; 5 gated
stories reach `GATE-OD6` — OV05, T-11; 6 OD-6 stops at B01 — T-10, T-29; 7 a blocked record cannot bypass a checkpoint —
T-18; 8 deferral propagates through constraints — T-15; 9 D01 release not circular — T-19 (self-release rejected),
OV09; 10 D01 dependants wait for completion — OV10; 11 D01-T04 and G01-T04 selected — T-20, T-09; 12 work packages never
selectable — OV12, T-21; 13 full-queue simulation — T-09; 14 no validator invariant weakened — T-27, T-01; 15 49 items
once — OV15; 16 Conditional, V2, V3 excluded — OV16, T-21; 17 deterministic across hash seeds — T-23; 18 `next` selects
T01 after activation — OV18, T-08.

**Full-queue simulation (T-09, blockers removed, both independent gates set to stop):** T01 T02 T03 W02 D01-T04
[GATE-OD6] B01 B02 I04 U01 N01 K01 A01 K02 K03 A02 A03 R00 R02 W03 W04 D01 D02 D03 R01 D04 R03 K04 N02 N03 H01 I03 C02
C03 K05 X01 B03 P01 P02 H03 H04 H05 H02 [G04] G04 G01-T04 G01 G02 [G05] G05 G03 [G06] G06 COMPLETE. No selection ever
had an open prerequisite.

**CLI examples (temporary repository whose `refs/remotes/origin/main` holds today's records with ADR-018 accepted):**
- `next` → `NEXT` T01 (M1, priority 1, nothing deferred, source `default-branch` with the resolved commit).
- `show W02` → technically eligible, not selectable; one reason `order`, overridable.
- `show B01` → open prerequisite `GATE-OD6` (gate, not overridable).
- After M1 is recorded → `CHECKPOINT` `GATE-OD6` at B01, action "owner approval of GATE-OD6 (amendment_progress.json
  approvedGates, citing its Accepted ADR)".

### 18.4 Negative controls

59 single-mutation controls (each applied to a clean tree, the selection and validator suites run, then reverted):
**59 killed**, each by its intended test (NC-R58 grafts honoured and NC-R59 an unauthorized entry ahead ignored were
added after the security re-check). (In the final run NC-R34, an any-line `is_accepted`, first survived: the new
strict `GATE-OD6` rule also rejected the spoof. A direct `is_accepted` assertion was added to H08, and NC-R34 was re-run
and killed.) They cover the resolver (edges, scope check, merged-commit check), the
source (working-tree reads, missing-ref fallback, ancestry against a moved ref, path normalization, symlinks,
directories, short refs), selection order, gates and checkpoints, deferral through hard and constraint edges,
precedence, blockers, blocked records, authorization, `show` overridability, plan validation (foreign ids, non-MVP,
missing stories, order, shapes), acceptance (any-line, blocklist, partial), the pinned decision, the hard-stop policy,
`pendingOwnerActions`/`remaining`, determinism (NC-R24 is probabilistic: set iteration with hash seeds), the
`python3 -O` integrity checks, and the second-round fixes (own blocker, `when-reached`, `hold-ahead`, strict `GATE-OD6`
acceptance, hidden Status lines, replace objects, symbolic refs, `GIT_*` variables, G06 last, the test-only override).
In addition, T-05 was checked against a leak of each single input file (9 cases): every one is detected; each T-05
case now asserts its specific working-tree effect.

### 18.5 Independent reviews of the implementation

| Review | Blocker | Major | Resolution |
|---|---|---|---|
| `code-reviewer` (commit `85df76e`) | 0 | 5 | M-1 acceptance read any Status line → §18.2-3/7; M-2 decision not pinned → §18.2-4; M-3 `show` overridable while stopped → §18.2-1; M-4 OD-6/G06 bypassable through plan data → §18.2-5; M-5 T-05 vacuous for `stories.csv` → every case now proves it is effective, plus per-file leak controls. Minors fixed: pending actions behind a deferral, directory evidence, UTF-8 decoding, malformed shapes exit 2, release fields, T-01 and T-27 made independent, missing evidence (this section), nits |
| `security-reviewer` (commit `85df76e`) | 0 | 2 | M-1 = code M-3; M-2 = code M-1 (+ allowlist). Minors fixed: Mi-1 = code M-4; Mi-2 = code M-2; Mi-3 ref shadowing → §18.2-8; Mi-4 symlinks → `FileSource` and `GitRefSource` refuse them; Mi-5 precedence → §18.2-6; Mi-6 conventions labelled (`EXECUTION_PLAN.md`, ADR-018, workflow §9); Mi-7 work packages never carry plan-entry scope (implement-task); Mi-8 asserts → `ValueError`; Mi-9 this section. HIGH confirmed |
| `code-reviewer` focused confirmation (`7d7b955`) | 0 | 0 | All earlier findings resolved (m-1 recorded as deviation 6). Minors fixed: `GATE-OD6` strict acceptance (deviation 9), full ref in the validate path, T-05 effects asserted per case plus blocker evidence, test that independent gates add no `gate-ahead` (H11); nits fixed (`at` never null, `@{` refused, unhashable values rejected, shallow-clone note) |
| `security-reviewer` focused confirmation (`7d7b955`) | 0 | 1 | N-1 `show D01` overridable despite its own blocker → deviation 11 (H09, H10). Minors fixed: N-2 conditional ADR-019 → deviation 9 (H12); N-3 hidden Status → deviation 10 (H12); N-4 symbolic refs, replace objects, `GIT_*`, override flag, skills check `source.commit` → deviation 8 (T-05d); N-5 G06 last → deviation 12 (H13); workflow §9 wording (overridability reported, acting is convention); approval field formats. HIGH confirmed |
| `security-reviewer` re-check (`9fff5f3`) | 0 | 0 | N-1..N-5 and §9 resolved. NEW-1 (latent) an unauthorized amendment entry ahead did not block an order override → now a `hold-ahead` reason (H10). NEW-2 a local `.git/info/grafts` made an unmerged `mergedCommit` count as merged (reproduced) → git runs with `GIT_GRAFT_FILE` set to the null device (T-05d). NEW-3 this table's layout |

Not changed (recorded): main CI does not run `next` (an activation outage is visible only to the selection workflow);
blocker evidence may live outside `docs/evidence` (the approved plan cites `docs/billing/PAY-01.md`); a qualifier in a
separate header bullet (for example a hypothetical `- **Acceptance scope:**`) is not parsed — the exact Status line is
the acceptance, and who writes it is a convention; an `adr_accepted` release may name an already-Accepted ADR (a no-op
blocker); on a case-insensitive local filesystem `validate` may accept a path variant that fails on the default branch
(fail-closed for selection).

### 18.6 Owner checkpoint

ADR-018 stays **Proposed**. Before merge the owner (1) reviews the final ADR-018 text and the plan in the PR, (2)
accepts ADR-018 by replacing its Status paragraph with the exact line above (or instructs that edit), and (3) merges.
The plan is active only on the default branch with green `main` CI; the first selection is then T01. Nothing here
starts T01, accepts ADR-019, resolves OD-6 or authorizes any external activity.


## 19. Owner final-review corrections (2026-12-11)

The owner reviewed PR #55 at `411a6f3` (CI run 48770329094), accepted the §18.2 dispositions and requested three
focused corrections, a real Gitleaks scan and an activation verification. The 49 entries and the M1–M8 order are
unchanged (`execution_plan.json` is not modified by this section). §18's counts are historical; §19.5 holds the final
ones.

### 19.1 Correction A — G06 completion invariant

- **Reproduced before the change** (fixture: SC-11 removed, which still passed `validate`; I03 held by a `blocked`
  record with independent progress; every other item complete; G04–G06 approved): `next` returned `NEXT` G06 while I03
  was incomplete. G06's own prerequisites (B03, G03, G05, H02) never reach I03; only SC-11 did.
- **Change:** the selector makes G06 wait on every remaining MVP story, every open `Approved` amendment item and every
  other plan entry (`final_gate_requirements`), independently of the constraints. `validate` requires an enforced
  constraint with `before ['*']` and `after ['G06']` (by shape, not id) and G06 as the last entry. A G06 completion
  recorded while any required item is open is rejected by `validate`, `next` and `show` (security review M-1, below).
- **Tests:** A1 (SC-11 missing), A2 (SC-11 `traceOnly`), A3 (deferred independent story with the approved plan), A4
  (an incomplete `Approved` amendment item outside the plan: `BLOCKED` at G06), A5 (G06 selected, then `COMPLETE`, when
  everything is satisfied), A6 (a premature G06 completion record). Queue completion is not production readiness
  (ADR-018 §11).

### 19.2 Correction B — baseline completion ancestry

- **Reproduced before the change** (temporary repository, the unfixed scripts of `411a6f3`): a `progress.json` T01
  record citing an unmerged commit was counted complete and `next` returned T02.
- **Records inspected** (no record changed): F01, F02, F03 have no `mergedCommit`. F04 (`88de633`), F05 (`4d6ce37`),
  I01 (`9a09d9f`), I02 (`a6a117f`), W01 (`7bbc684`), C01 (`15a66b6`) each cite a commit that is an ancestor of
  `main`, and each record was added by a separate `docs(backlog): record … completion` commit after that merge
  (`git merge-base --is-ancestor <mergedCommit> <recording commit>^` is true for all six).
- **Change:** every `mergedCommit` present (a 7–40 character lowercase hex string) must be reachable from the default
  branch, the resolved commit for `next`/`show` and `refs/remotes/origin/main` for `validate`; every record other than
  exactly F01, F02 and F03 needs one. Amendment ancestry is unchanged.
- **Governance (for the owner's confirmation):** this codifies the practice of every record since F04 (a documentation
  PR after the implementation merge, validated as a candidate before its own merge). It closes the older
  F01/F02-style candidate record inside an unmerged implementation PR; ADR-018 lists it under "Amends", and
  `CLAUDE.md`, `implement-task` step 8 and `DEVELOPMENT_WORKFLOW.md` §1 say so. Reachability proves the commit is on
  `main`, not that it implemented the story; that binding stays an owner-review control (ADR-018 §12).
- **Tests:** B1 (a merged record counts), B2 (unreachable or invalid claims fail closed), B3 (a future record without
  merge information fails in active selection and candidate validation), B4 (exactly the legacy three; a non-legacy
  record losing its commit fails; a legacy record with a false claim fails), B5 (the real records verify, against this
  checkout's history), B6 (`null`, integer, list, boolean, trailing newline, uppercase), B7 (the validate path's ref
  override needs the test flag and uses the source's own repository).

### 19.3 Correction C — resolving the OD-6 checkpoint

ADR-018 §10, `EXECUTION_PLAN.md` ("Resolving a checkpoint"), the `implement-task` and `next-task` skills and
`DEVELOPMENT_WORKFLOW.md` §1 now describe one workflow, only for a `CHECKPOINT` of kind `owner_gate`:
1. the queue returns the checkpoint;
2. the owner separately authorizes, by name, a gate-resolution work package (for `GATE-OD6`: the ADR-019 design);
3. the mandatory independent architect review;
4. the owner accepts the exact reviewed text (`- **Status:** **Accepted** by the owner on YYYY-MM-DD.`);
5. the canonical `approvedGates` record, by or on the explicit instruction of the owner;
6. merged with green `main` CI;
7. only then the queue advances to B01.

The package never implements B01, K01, W03 or a later entry and never edits `dependency_amendments.csv`, the plan, its
gate policy or a status. `GATE-OD6`'s decision is pinned in code to ADR-019, for both the CSV row and the approval
(security review m-1: a CSV edit could otherwise point the gate at the Accepted ADR-018). `human_gate` and
`authorization` checkpoints have no work package. ADR-019 is not created and `GATE-OD6` is not approved.

### 19.4 Activation verification and CI-gate check

- **Disposable full clone of the candidate head** (`e9aa67d`, its `refs/remotes/origin/main` set to that commit; the
  real CLI): ADR-018 **Proposed** → `next` and `show W02` exit 2 ("not Accepted … required first Status paragraph").
  ADR-018 changed to exactly `- **Status:** **Accepted** by the owner on 2026-12-12.` in the clone only (one file,
  +1/−6) → `next` returns `NEXT` T01 (M1, priority 1, plan revision 1, source `default-branch` at the resolved commit,
  nothing deferred); `show B01` is not selectable (gate `GATE-OD6`); `show W02` has only the overridable `order`
  reason. The clone was deleted; ADR-018 stays Proposed on the branch.
- **CI-gate recipe** (`next-task` step 1, `implement-task` step 1, `EXECUTION_PLAN.md`): the newest automatic `push`
  run of workflow `CI` on `main` for exactly the commit, `completed`/`success`, with the job named exactly `CI gate`
  green; pull-request, manual, in-progress or other-commit runs never count. Exercised on the real `main` `a6789f7`:
  run 48738839056, `CI gate` success.
- **Post-merge activation smoke check** (`EXECUTION_PLAN.md`) is a mandatory prerequisite to T01.

### 19.5 Verification (final)

| Check | Result |
|---|---|
| Script tests (`python3 -m unittest discover -s scripts/tests -p 'test_*.py'`) | **297 tests, OK**: 220 existing (unchanged, including the 26 of `test_dependency_plan.py`), 77 selector tests (the original 63 plus A1–A6, B1–B7, C1) |
| `backlog.py validate`, `check_dependency_plan.py`, `check_repo_hygiene.py` | OK, OK, passed |
| Candidate plan validation and full-queue simulation (T-09) | unchanged order, no dependency violation |
| Targeted negative controls (new only; the 59 earlier controls were not repeated) | **11 of 11 killed**: NC-R60 (invariant removed: A1, A2, A4; A3 keeps passing because SC-11 holds G06 there), NC-R61 (shape check: A1), NC-R62 (ancestry not verified: B2, B4), NC-R63 (merge information optional: B3, B4), NC-R64 (legacy set widened: B4), NC-R65 (premature G06 record: A6), NC-R66/NC-R67 (GATE-OD6 decision not pinned: C1), NC-R68 (loose commit matching: B6), NC-R69 (unflagged override: B7), NC-R70 (wrong repository: B7). Total across the work package: 70 controls, 70 killed |
| `stories.csv`, `technical_tasks.csv`, `progress.json`, `amendment_progress.json`, `execution_plan.json` vs `411a6f3` | unchanged |

### 19.6 Reviews of the corrections

| Review | Blocker | Major | Resolution |
|---|---|---|---|
| `code-reviewer` (`e9aa67d`) | 0 | 0 | Minor 1 (B tightens the written candidate rule) → "Amends" entry and §19.2 governance note; history check done (six of six records post-merge). Minor 2/3 → checkpoint kinds and one CI recipe. Minor 4 → A3 docstring. Minor 5 → B5 deterministic. Nits fixed (function placement, A2 pinned to its error, ADR list formatting) |
| `security-reviewer` (`e9aa67d`) | 0 | 1 | M-1 premature G06 completion → rejected (A6). m-1 → pinned decision (C1). m-2 → documented owner-review control (ADR-018 §12). m-3 → `owner_gate` only. m-4 → one precise CI recipe. m-5 → test-flag guard and source root (B7). m-6 → B5, B6. n-1 → `full_sha`. n-4 → workflow §9 row. n-5 not changed: the existing validator tests use evidence-less records by design, and `backlog.check_integrity` rejects them for `validate`, `next` and `show` |
| `security-reviewer` confirmation (WIP after `e9aa67d`) | 0 | 0 | M-1 and m-1..m-6 resolved. N-2 amendment `mergedCommit` now typed like baseline records (B6 amendment cases). N-4 comment placement, N-5 B7 isolates its environment (`mock.patch.dict`), a sentence fragment in `EXECUTION_PLAN.md`: fixed. N-1 (after G06, a newly `Approved` amendment item makes `validate` fail closed until a plan change) and N-3 (an `Approved` item the owner sets to another status leaves the G06 invariant) are documented in ADR-018 §11 for the owner |

### 19.7 Limitations and owner decisions

- **For the owner's confirmation:** the codified completion-record rule (§19.2), and the two G06 notes in ADR-018 §11.
- **Gitleaks:** 8.30.1 (official release archive, SHA-256 verified against the release's checksum file) over the whole
  branch history relative to the base `a6789f7`; result in the PR and the final report.
- **Unchanged limitations** (§18.5 "Not changed"): main CI does not run `next`; the owner-only nature of approval
  records and plan changes is a convention; the selector cannot see CI (the selection workflow checks it).

