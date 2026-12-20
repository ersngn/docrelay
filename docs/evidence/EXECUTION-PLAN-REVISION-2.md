# Execution plan revision 2 — ADR019-T01 (ADR-019 module-cycle enforcement)

- **Work package:** the execution-plan change from ADR-019 §6 step 3 (OD-19-2). The owner authorized preparing it on
  2026-12-20 as a change separate from the GATE-OD6 gate-resolution package (PR #85) and from the ADR-012/SAD
  alignment. It is not a baseline story, so it has no `progress.json` or `amendment_progress.json` entry.
- **Change control (EXECUTION_PLAN.md):**
  - the reason is a demonstrated dependency correction: ADR-019 §6 step 3 and OD-19-2, accepted by the owner on 2026-12-20;
  - `architect-reviewer` reviews it, because it changes dependencies;
  - the owner approves it;
  - it takes effect only when merged with green `main` CI.
- **Status:** **candidate, not approved.** The plan reads `"status": "proposed"`.
- **Approval commit (after the owner approves):** it may change only:
  - the plan's `status` (to `approved`) and `approval` (`approvedOn`, `record` = this file, `designCommit` = the final
    reviewed candidate commit);
  - the change-log Approval cell;
  - §6 of this file.

  Any other change needs a focused re-review.
- **Approval semantics of the CSV:** the new rows already read `Approved`. That status becomes true with the owner's
  approval of this revision, and it takes effect only on merge. For `ADR019-T01` it means "selectable in plan order"
  (BACKLOG-REPLAN-01 OR-7). Implementation still needs the owner's instruction and the HIGH design-approval gate.
- **Merge order and deadline:**
  - after PR #85 (ADR-019), because the new rows cite it as their decision;
  - before the queue can select K01, in practice before N01's completion lands. If revision 1 were still active then, it
    would select K01 without the enforcement. Every module cycle would still fail (ADR-019 §4), but OD-19-2 would be
    violated.
- **Rebase rule:** if this branch is rebased onto `main` after #85 merges:
  - `git diff <reviewed> <rebased>` over the changed files must be empty;
  - both SHAs are recorded in §6;
  - `designCommit` names the rebased commit that carries the reviewed content.

## 1. Changes

| File | Change |
|---|---|
| `dependency_amendments.csv` | adds `ADR019-T01`, a `new_item` with status `Approved`. It depends on `GATE-OD6`, cites ADR-019 as its decision, and is HIGH risk: tests only, with an empty registry |
| `dependency_amendments.csv` | adds seven `added_dependency` rows → `ADR019-T01`, one for each consumer of the entitlement port `IEntitlementQuery`: W03, K01, K02, K04, K05, D02 and B03 (ENT-00 evidence §20, the gated stories) |
| `execution_plan.json` | sets `revision` 2; places `ADR019-T01` first in M3, immediately before K01; 50 entries. The candidate also sets `status` `proposed`, with the approval fields of revision 1 removed until approval |
| `EXECUTION_PLAN.md` | adds change-log row 2 |
| `scripts/tests/test_backlog_selection.py` | updates the pinned plan facts and adds tests (§3) |

No gate, constraint, gate policy, blocker, selection rule, ADR or status of another item changes. No component is
registered: the module-cycle registry stays empty until a specific cycle is approved in the HIGH design of the story
that first creates it (ADR-019 §2.2, OD-19-1).

## 2. Placement and invariants

- **B01 does not depend on ADR019-T01.** B01 alone creates no module cycle, because Workspaces does not reference Billing
  before W03 (ADR-019 §6 step 2, which is the operative text; the header's "future registering stories" list also names
  B01). After GATE-OD6 is resolved, the queue selects B01 first.
- **ADR019-T01 comes before K01**, the first entitlement-port consumer in plan order. The other consumers (K02, W03, D02,
  K04, K05, B03) are later in the plan and depend on it too. If ADR019-T01 is held, none of them is selected (§3).
- **ADR019-T01 depends on GATE-OD6.** The enforcement cannot start before the gate is resolved.
- **Carried-forward obligation.** B01, I04, U01 and N01 run before ADR019-T01, so its must-pass positive controls
  (ADR-019 §2.4 "today's Contracts", §2.5.4 port implementations, §2.5.5 module DbContexts) may change in the meantime. B01
  replaces `NoEntitlementQuery`.
  - Each of those stories' reviews checks its new code against ADR-019 §2.4 (new Contracts types), §2.5.1 (owner-only
    implementation) and §2.5.5 (no SaveChanges override).
  - ADR019-T01's design re-runs the §3.1 compiled-code probe on its own base and re-derives the positive controls.
  - Alternative for the owner: place ADR019-T01 directly after B01. It would still come after the gate and would still
    not be a prerequisite of B01. This candidate keeps it before K01.

Selection sequence after this change (test T09, full queue):
`… D01-T04 [GATE-OD6] B01 B02 I04 U01 N01 ADR019-T01 K01 A01 …`

## 3. Tests (none weakened)

| Test | Change | Reason |
|---|---|---|
| T24 and OV15/OV16 | 49 → 50 entries; `ADR019-T01` added to the expected amendment entries | one new plan entry |
| `the plan revision 2 order` (renamed) and T09 | `ADR019-T01` inserted after N01 | the new order |
| T11 | the expected prerequisites of W03 are `['ADR019-T01', 'GATE-OD6']` | the new edge (exact list) |
| OV05 | without the B01 → GATE-OD6 edge, B03 still reaches the gate through ADR019-T01; removing the B03 → ADR019-T01 edge as well still yields "B03 must depend (transitively) on GATE-OD6" | keeps the original negative case |
| H03 | when the fixture removes GATE-OD6, it also removes ADR019-T01 and its edges, so the expected "must stay registered" error is still the one raised | the fixture removes the new dependants too |
| H01, H02 | `ADR019-T01` added to the items that must never offer an override past the open gate | the new entry |
| T22 | the "approved plan needs" case also sets `status` `approved` | the test no longer depends on the repository plan's status |
| new T33b | with ADR-018 Accepted and the plan `proposed`, `next` and `show` refuse ("not approved") and `validate` stays OK | the inactive-until-approved invariant this process relies on |
| new: precedes every entitlement-port consumer and not B01 | the seven consumers reach ADR019-T01; B01 does not; ADR019-T01 reaches GATE-OD6 | the owner's instruction for B01 |
| new: held defers every entitlement-port consumer | completes the queue up to ADR019-T01, then holds it with a plan blocker that allows independent progress. No consumer is ever selected, none is selectable, and W03 and K01 are held by `ADR019-T01`. **Negative control:** without its edge, W03 (or K01) is selected | the edges change selection exactly when ADR019-T01 is held |

## 4. Verification (local, 2026-12-20)

| Check | Result |
|---|---|
| `python3 scripts/backlog.py validate` (candidate) | OK: 71 stories; 168 technical tasks; 13 completion records; plan revision 2 (proposed), 50 entries |
| `python3 scripts/check_dependency_plan.py` | OK: the amended plan is acyclic |
| Script tests with the approval state simulated locally (status `approved` and the approval fields, reverted afterwards) | 305 tests OK |
| Script tests on the candidate as committed | the tests that run active selection on the repository plan refuse the proposed plan, as designed. They pass once the approval commit sets `approved` |
| Mutation: W03 → ADR019-T01 row deleted | the two new tests and T11 fail |
| Mutation: B01 → ADR019-T01 row added | `validate`: "B01 is ordered before its hard prerequisite ADR019-T01" |
| Mutation: ADR019-T01 moved after K01 | `validate`: "K01 is ordered before its hard prerequisite ADR019-T01" |

CI runs only after the approval commit, when the PR is opened.

## 5. Not in this change

- the `approvedGates` record of GATE-OD6 (the owner's explicit approval);
- the ADR-012 §2, SAD §03 and `docs/decisions/README.md` alignment (a separate documentation change);
- any ADR019-T01 implementation, and any registry entry.

## 6. Review and approval

| Step | Result |
|---|---|
| Architect review of `cc68292` | no Blocker or Major; 7 Minors (A-m1 to A-m7) and 3 Nits. Applied: A-m1 to A-m7, n1 and n2. n3 (a comment in `check_dependency_plan.py`) is not applied, because this change does not touch the script |
| Focused check of the fixes (`b8c85b9`) | all dispositions confirmed; no new Blocker, Major or Minor; ready for owner approval. Three optional Nits (N-A1 test ID `T33b` reused, N-A2 OR-7 cited narrowly, N-A3 designCommit worded twice) are not applied, on the owner's decision |
| Owner approval | **approved by the owner on 2026-12-20 as reviewed** (`b8c85b9`), with ADR019-T01 kept in its M3 position; no further review round |
| Rebase | onto `main` `a9fa9f6` (PR #85 merged): `git diff b8c85b9 a12a6ec` is empty; `designCommit` = `a12a6ec` |
