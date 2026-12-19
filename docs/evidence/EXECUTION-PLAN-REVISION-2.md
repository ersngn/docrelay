# Execution plan revision 2 — ADR019-T01 (ADR-019 module-cycle enforcement)

- **Work package:** the execution-plan change from ADR-019 §6 step 3 (OD-19-2). The owner authorized preparing it on
  2026-12-20 as a change separate from the GATE-OD6 gate-resolution package (PR #85) and from the ADR-012/SAD
  alignment. It is not a baseline story, so it has no `progress.json` or `amendment_progress.json` entry.
- **Change control (EXECUTION_PLAN.md):**
  - the reason is an owner-approved architecture decision that adds a dependency;
  - `architect-reviewer` reviews it, because it changes dependencies;
  - the owner approves it;
  - it takes effect only when merged with green `main` CI.
- **Status:** **candidate, not approved.** The plan reads `"status": "proposed"`. After owner approval, one approval
  commit:
  - sets `"status": "approved"`;
  - sets `approval.approvedOn` to the approval date, `approval.record` to this file and `approval.designCommit` to the
    reviewed candidate commit;
  - fills the change-log Approval cell.
- **Prerequisite:** ADR-019 must be on `main` (PR #85) before this change is merged. The new rows cite it as their
  decision.

## 1. Changes

| File | Change |
|---|---|
| `dependency_amendments.csv` | adds `ADR019-T01`, a `new_item` with status `Approved`. It depends on `GATE-OD6`, cites ADR-019 as its decision, and is HIGH risk: tests only, with an empty registry |
| `dependency_amendments.csv` | adds seven `added_dependency` rows → `ADR019-T01`, one each for W03, K01, K02, K04, K05, D02 and B03 (ENT-00 evidence §20, "every gated story") |
| `execution_plan.json` | sets `revision` 2; places `ADR019-T01` first in M3, immediately before K01; 50 entries. The candidate also sets `status` `proposed`, with the approval fields of revision 1 removed until approval |
| `EXECUTION_PLAN.md` | adds change-log row 2 |
| `scripts/tests/test_backlog_selection.py` | updates the pinned plan facts (see §3) and adds one check of the new dependencies |

No gate, constraint, gate policy, blocker, selection rule, ADR or status of another item changes. No component is
registered: the module-cycle registry stays empty until a specific cycle is approved in the HIGH design of the story
that first creates it (ADR-019 §2.2, OD-19-1).

## 2. Placement and invariants

- **B01 does not depend on ADR019-T01.** B01 alone creates no module cycle, because Workspaces does not reference Billing
  before W03 (ADR-019 §6 step 2). After GATE-OD6 is resolved, the queue selects B01 first.
- **ADR019-T01 comes before K01**, the first port consumer in plan order. Every other consumer (K02, W03, D02, K04, K05,
  B03) is later in the plan and also depends on it, so no consumer can be selected before the enforcement is complete.
- **ADR019-T01 depends on GATE-OD6.** The enforcement cannot start before the gate is resolved.
- **Status `Approved` only makes the item selectable in plan order.** Implementation still needs the owner's instruction
  and the HIGH design-approval gate (DEVELOPMENT_WORKFLOW.md).

Selection sequence after this change (test T09, full queue):
`… D01-T04 [GATE-OD6] B01 B02 I04 U01 N01 ADR019-T01 K01 A01 …`

## 3. Test updates (none weakened)

| Test | Update | Reason |
|---|---|---|
| T24 and OV15/OV16 | 49 → 50 entries; `ADR019-T01` added to the expected amendment entries | one new plan entry |
| `the approved plan revision 2 order` and T09 | `ADR019-T01` inserted after N01 | the new order |
| T11 | the expected prerequisites of W03 are `['ADR019-T01', 'GATE-OD6']` | the new edge |
| OV05 | without the B01 → GATE-OD6 edge, B03 still reaches the gate through ADR019-T01; removing the B03 → ADR019-T01 edge as well still yields "B03 must depend (transitively) on GATE-OD6" | the original negative case is kept, one step further |
| H03 | when the fixture removes GATE-OD6, it also removes ADR019-T01 and its edges, so the expected "must stay registered" error is still the one raised | the fixture removes the new dependants too |
| new: `ADR019-T01 precedes every port consumer and not B01` | the seven consumers reach ADR019-T01; B01 does not; ADR019-T01 reaches GATE-OD6 | the owner's instruction for B01 |

## 4. Verification (local, 2026-12-20)

| Check | Result |
|---|---|
| `python3 scripts/backlog.py validate` (candidate) | OK: 71 stories; 168 technical tasks; 13 completion records; plan revision 2 (proposed), 50 entries |
| `python3 scripts/check_dependency_plan.py` | OK: the amended plan is acyclic |
| Script tests with the approval state simulated locally (status `approved` and placeholder approval fields, reverted afterwards) | 303 tests OK |
| Script tests on the candidate as committed | tests that run active selection refuse the proposed plan, as designed; they pass once the approval commit sets `approved` |

CI runs only after the approval commit, when the PR is opened.

## 5. Not in this change

- the `approvedGates` record of GATE-OD6 (the owner's explicit approval);
- the ADR-012 §2, SAD §03 and `docs/decisions/README.md` alignment (a separate documentation change);
- any ADR019-T01 implementation, and any registry entry.

## 6. Review and approval

| Step | Result |
|---|---|
| Architect review | pending |
| Owner approval | pending |
