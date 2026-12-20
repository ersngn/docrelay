# Execution plan: policy and change control

The machine-readable plan is `docs/backlog/execution_plan.json`. **It is the scheduling authority** (ADR-018,
BACKLOG-REPLAN-01). This document holds the policy and the change log. The order itself lives only in the JSON, so it
cannot drift from it.

## Candidate validation versus active selection

| | Reads | Purpose |
|---|---|---|
| `python3 scripts/backlog.py validate` | the **candidate tree** (the working tree; CI, PRs) | checks a proposed plan or completion before it is merged. A candidate is never active |
| `python3 scripts/backlog.py next` / `show <id>` | **one resolved commit of the default branch** (`origin/main`) for every input: records, plan, specification, ADRs, evidence | the active selection. An unmerged plan or completion never counts |

**Activation.** The plan is active only after all of the following:
- it is merged to `main`;
- `main` CI is green;
- its decision record, ADR-018, reads exactly `- **Status:** **Accepted** by the owner on YYYY-MM-DD.` on `main`.

`next` and `show` enforce the first and third conditions: until ADR-018 is Accepted on the default branch they fail
closed (exit 2). The green-CI condition is a **convention**: the selector cannot see CI, so the selection workflow checks
it.

**Freshness (convention).** The selector reads the local `refs/remotes/origin/main`, which is only as fresh as the last
fetch. The selection workflow (`/next-task`) runs `git fetch origin main`, compares the ref with the remote head and
checks that commit's `main` CI before using the result, and confirms the output's `source.commit` equals the remote
head. `DEFAULT_BRANCH_REF` exists for tests only: it is refused unless `BACKLOG_SELECTOR_TEST=1`, and its output is
labelled `override-ref`.

## Selection rules (summary; ADR-018 and evidence §8.5)

- **Order.** Strict plan order: the first entry that is not complete and not deferred.
- **Hard prerequisites.** These are the baseline dependencies, amendment edges and gates of the shared resolver
  (`check_dependency_plan.py`). They are never bypassed.
- **Scheduling constraints.** These are enforced like prerequisites. They are plan data, not canonical edges.
- **Independent progress.** Only these may defer an item and let independent work continue:
  - a plan blocker with `independentProgress: true`;
  - a gate whose policy allows it;
  - a `progress.json` `blocked` record, when the plan's `progressBlocked` allows it.

  The deferral propagates through every hard prerequisite **and** every enforced constraint.
- **Hard-stop gates.** `GATE-OD6` and `G06`. They produce `CHECKPOINT`, and a blocked record or a blocker never
  bypasses them. `validate` rejects a plan whose gate policy would let work continue past them (enforced).
- **Amendment items.** Only those with status `Approved` are selected.
- **Work packages.** They are never selected.
- **Overrides.** An owner instruction may override only plan **order**, and it is recorded in the evidence. Never while
  the queue is stopped, and never past an open hard-stop gate that guards an earlier entry.

## Resolving a checkpoint (ADR-018 §10)

This applies when `next` returns a `CHECKPOINT` of kind `owner_gate` (for example `GATE-OD6` at B01). A `human_gate` checkpoint
(G04–G06) is resolved only by the owner's `ownerApprovedGates` record, and an `authorization` checkpoint only by the
owner's change of the amendment status; neither has a work package.
1. The active queue reports the checkpoint and stops.
2. The owner separately authorizes, by name, a gate-resolution work package. Its only scope is the gate's decision
   record (for `GATE-OD6`: the ADR-019 design; the decision path is pinned in code). It never edits
   `dependency_amendments.csv`, the plan, its gate policy or any status.
3. The design receives the mandatory independent architect review.
4. The owner accepts the exact reviewed decision text (for `GATE-OD6`: `- **Status:** **Accepted** by the owner on
   YYYY-MM-DD.` in ADR-019).
5. The approval is recorded with the canonical mechanism, `amendment_progress.json` `approvedGates` citing the Accepted
   decision, by or on the explicit instruction of the owner.
6. That record is merged and `main` CI passes.
7. Only then does the ordinary queue advance (to B01).

The gate-resolution package never implements B01, K01, W03 or any later entry. During an unresolved checkpoint no gated
story starts (enforced by the selector; the skills forbid working around it).

## Activation smoke check (mandatory before T01)

After the owner merges the plan PR with ADR-018 Accepted:
1. `git fetch origin main`; the local `refs/remotes/origin/main` equals `git ls-remote origin refs/heads/main`.
2. the newest automatic `push` run of the `CI` workflow on `main` whose `headSha` is exactly that commit
   (`gh run list --workflow CI --branch main --event push --commit <sha> --json databaseId,status,conclusion,headSha,createdAt`)
   has `status` `completed` and `conclusion` `success`, and in it (`gh run view <databaseId> --json jobs`) the job named
   exactly `CI gate` succeeded. A pull-request run, a manual `CI gate (manual <scope>)` run, a run in progress or a run for
   another commit never counts.
3. From that `main` checkout, `python3 scripts/backlog.py next` returns `NEXT` T01 with `selection.source.kind`
   `default-branch`, `selection.source.commit` equal to that commit and `planRevision` 1.

T01 starts only after this check passes and only on the owner's instruction. A failure is reported, not worked around.

## Blocker policy (approved 2026-12-11, OR-4)

| Item | Independent progress | Release |
|---|---|---|
| D01 (closeout) | yes | **manual**. An owner-approved plan change, made after the remote validation is recorded (owner-authorized work packages outside the plan, run only after D01-T04 is complete) and ADR-017 D1–D8 are decided. D01's completion is a separate step; its dependants wait for it |
| B02 | yes | **manual**. An owner-approved plan change, made once Paddle sandbox access is available |
| G04, G05 (human gates) | yes | the owner's approval in `progress.json` `ownerApprovedGates` |
| GATE-OD6, G06 | **no** (hard stop) | the owner's approval: `amendment_progress.json` `approvedGates` citing ADR-019 whose Status is exactly `- **Status:** **Accepted** by the owner on YYYY-MM-DD.` (GATE-OD6), or `ownerApprovedGates` (G06, which stays the last entry) |

Only the owner authorizes blocker-policy changes (a convention: the tools validate the policy's shape, not who wrote it).

## Change control

**When the plan may change:**
- a demonstrated dependency correction;
- an external blocker, or its release;
- a material risk;
- a critical defect;
- an explicit owner reprioritization.

A new authorized amendment item must be integrated: `validate` rejects a plan that misses one.

**Every change:**
- states its reason and the affected items in the change log below;
- increments `revision`;
- preserves the canonical scope;
- passes `validate`.

**Review and approval (conventions, verified by owner review):**
- `architect-reviewer` reviews changes to dependencies, gates, constraints, gate policy or selection rules.
- **The owner approves every change**, including adding or releasing a blocker.
- A change takes effect only when merged with green `main` CI.

**Not allowed:**
- The plan is **not** reordered after each completed story.
- An override never changes the plan.

## Change log

| Revision | Date | Change | Reason | Approval |
|---|---|---|---|---|
| 1 | 2026-12-11 | The initial dependency-driven hybrid plan: 49 entries (47 remaining MVP stories, D01-T04, G01-T04) in M1–M8; GATE-OD6; constraints SC-2, SC-3, SC-6, SC-8, SC-11 (and the traceOnly SC-4, SC-5, SC-7, SC-9, SC-10); gate policy; D01 and B02 blockers | BACKLOG-REPLAN-01 | owner design approval 2026-12-11 (design `5626449`); ADR-018 (activation on acceptance) |
| 2 | 2026-12-20 | Adds ADR019-T01 (ADR-019 module-cycle enforcement, HIGH; depends on GATE-OD6) as the first entry of M3, before K01; `added_dependency` edges from W03, K01, K02, K04, K05, D02 and B03 to ADR019-T01; B01 does not depend on it; 50 entries | a demonstrated dependency correction: ADR-019 §6 step 3 and OD-19-2 (owner-accepted 2026-12-20; preparation authorized 2026-12-20); evidence `docs/evidence/EXECUTION-PLAN-REVISION-2.md` | owner approval 2026-12-20 as reviewed (design `b8c85b9`, rebased `a12a6ec`, content identical); architect review and focused check |
