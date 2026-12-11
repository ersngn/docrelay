# ADR-018: Execution-plan selection governance

- **Status:** Proposed (2026-12-11). This is the final text for the owner's acceptance. The owner accepts it before the
  BACKLOG-REPLAN-01 implementation PR is merged (OR-11). Until it is Accepted on the default branch, `backlog.py next` and
  `show` fail closed. Acceptance replaces this whole Status paragraph with exactly one line,
  `- **Status:** **Accepted** by the owner on YYYY-MM-DD.`, and changes nothing else in the text; any other wording
  (a qualifier, a condition, a continuation line) leaves the plan inactive. Only the Status bullet in a record's header
  counts (before the first `##` section, not inside a comment or code block).
- **Work package:** BACKLOG-REPLAN-01. Design approved by the owner on 2026-12-11 (design commit `5626449`, baseline
  `a6789f7`). Evidence: `docs/evidence/BACKLOG-REPLAN-01.md`.
- **Amends:**
  - ADR-015 §11 ("`backlog.py` and `progress.json` are unchanged");
  - `DEVELOPMENT_WORKFLOW.md` §1 ("Backlog selection is unchanged");
  - `CLAUDE.md` ("`scripts/backlog.py next` unchanged");
  - the completion-record rule of `CLAUDE.md` and `implement-task`: a baseline completion now cites its merged
    implementation commit and is recorded by a documentation PR after the merge (§12). This codifies the practice of
    every record since F04; a candidate record inside an unmerged implementation PR is no longer possible.
- **Supersedes for scheduling only:** the implementation sequences in ADR-014 (F04 amendment ordering) and ADR-015
  ("Implementation sequence"). Their dependency rules stay in force.

## Context

`backlog.py next` selected the first eligible MVP story in CSV order:
- from baseline dependencies and `progress.json` only;
- reading the working tree.

It ignored amendment dependencies, amendment completions and any agreed priority. On 2026-12-11 it returned D01, a story
whose closeout is externally blocked. Story order was being chosen anew after every completed task.

## Decision

1. **One scheduling authority.** `docs/backlog/execution_plan.json`, an owner-approved plan with milestones, entries,
   scheduling constraints, a gate policy and blockers, decides the order of work. It holds references only: no story
   text, criteria, estimates or dependency lists. Completion stays in `progress.json` and `amendment_progress.json`.
2. **One dependency semantics.** Selection and validation use the same resolver, `check_dependency_plan.resolve_state`.
   It covers:
   - baseline dependencies;
   - amendment items, gates and edges (`added_dependency` edges are enforced whatever their status);
   - verified completions: merged commits reachable from the default branch.
3. **Active selection reads one default-branch commit.** `next` and `show` resolve the default branch by its full name
   (`refs/remotes/origin/main`, never shadowed by a local branch or tag) to one commit and read every input from it: the
   records, the plan, the specification, ADRs and evidence. Only regular files count (no symbolic link or directory).
   - An unmerged plan or completion never counts.
   - A missing ref, a shallow history, a missing file or any validation error fails closed (exit 2), with no fallback.
   - The selection workflow fetches and checks the remote default branch and its CI first; a cached ref alone does not
     prove freshness.
4. **Candidate validation reads the candidate tree.** `validate`, CI and PRs check the working tree, so a plan or
   completion PR is validated before it becomes active. A candidate is never active.
5. **Strict, deterministic order.** The selection is the first plan entry that is not complete and not deferred. A
   later entry is reached only through an explicit independent-progress rule (a plan blocker, the gate policy, or the
   historical `progress.json` `blocked` channel). Every such deferral also defers every hard and scheduling-constraint
   dependant. Hard-stop gates (`GATE-OD6`, `G06`) are never bypassed: plan validation rejects any gate policy that
   would let work continue past them (and G06 must stay the last entry), a blocked record or blocker never hides them,
   and a `GATE-OD6` approval is valid only when its ADR carries the exact acceptance line above. A hold that does not allow
   independent progress stops the queue when its item is reached, even if the item also waits behind a deferral.
6. **Results.** `NEXT`, `CHECKPOINT` (an owner action is required), `BLOCKED` (with reasons and pending owner actions) or
   `COMPLETE`. Selection never authorizes, approves, merges or deploys anything.
7. **Three work-item kinds:**
   - **Baseline stories:** completion in `progress.json`.
   - **Amendment items:** status `Approved`; completion through a post-merge record in `amendment_progress.json`.
   - **Owner-authorized work packages:** never selected, never recorded as completed.
8. **Overrides.** An owner instruction may override only plan **order**, and only when it is recorded in the evidence.
   It may never override a hard dependency, scheduling constraint, gate, authorization or non-bypassable blocker, never
   move an item past an open hard-stop gate or a stopping hold on an earlier entry, never bring forward an item the
   selector would not select at its own turn (its own blocker, hold, gate or authorization), and never apply while the
   queue is stopped (`show` reports these as non-overridable reasons).
9. **Change control.** Plan changes need a reason, a `revision` increment, validation, the applicable independent review
   and owner approval, and they take effect only when merged with a green `main` CI. The plan is not reordered after
   each completed story.
10. **Resolving an owner-gate checkpoint.** This applies only to a `CHECKPOINT` of kind `owner_gate` (a gate with a
    decision record, such as `GATE-OD6`). In this order: the active queue returns the checkpoint; the owner separately
    authorizes, by name, a **gate-resolution work package** whose only scope is the gate's decision record (for
    `GATE-OD6`: the ADR-019 design, the decision pinned in code); the design receives the mandatory independent
    architect review; the owner accepts the exact reviewed decision text; the approval is recorded with the canonical
    mechanism (`amendment_progress.json` `approvedGates`, citing that decision), by or on the explicit instruction of
    the owner; that record is merged and `main` CI passes; only then does the ordinary queue advance (for `GATE-OD6`:
    to B01). A gate-resolution work package never implements a gated story (B01, K01, W03 or any later entry), never
    edits `dependency_amendments.csv`, the plan, its gate policy or any status, and never records the approval on its
    own initiative; until the approval is merged with green `main` CI the queue stays stopped and no gated story
    starts. A `human_gate` checkpoint (G04–G06) is resolved only by the owner's own `ownerApprovedGates` record, and an
    `authorization` checkpoint only by the owner's change of the amendment status; neither has a work package.
11. **G06 completion invariant.** G06, the final gate, is selectable only when every remaining MVP story and every
    open `Approved` amendment item is complete; the selector enforces this independently of the plan's constraints,
    and a G06 completion recorded while any of them is incomplete is invalid (`validate`, `next` and `show` refuse
    it). Completing the queue does not prove production readiness, which keeps its own release gates and obligations.
    Once G06 is complete the MVP plan is closed: an amendment item registered as `Approved` afterwards makes
    `validate` fail closed until the owner approves a plan change for it (a new revision or scope). An `Approved`
    amendment item that the owner later sets to another status leaves this invariant; that status change is itself an
    owner-reviewed record change.
12. **Verified baseline completions.** A `progress.json` completion counts only with a `mergedCommit` (a 7–40
    character lowercase hex string) reachable from the default branch (the resolved commit for `next`/`show`;
    `refs/remotes/origin/main` for candidate validation). Only the legacy records F01, F02 and F03 have none; no
    historical identifier is invented and no record is rewritten. Baseline completions are recorded by a documentation
    PR after the implementation merge, as for every record since F04 (verified from the history of `progress.json`);
    that PR is validated as a candidate before its own merge. Reachability proves the commit is on the default
    branch, not that it implemented the story: binding a record to its story's PR stays an owner-review control.

## Consequences

- `next` now follows the plan. The first selection after activation is T01.
- OD-6 becomes the owner gate `GATE-OD6`, with hard edges from B01, K01 and W03. Every plan-gated story reaches it.
  ADR-019 (the OD-6 decision itself) is a separate owner-authorized work item and is not created here.
- If this ADR is not Accepted on the default branch, active selection is unavailable. That is safe, because no work is
  selected. The plan can name no other decision: `approval.decision` must be this ADR.
- Conventions, not enforced by the tools (`DEVELOPMENT_WORKFLOW.md` §9): owner-only writes to `approvedGates` and
  `ownerApprovedGates`; owner-only plan, gate-policy and blocker-policy changes; the freshness and green-`main`-CI checks
  before acting on a selection; the owner's merge. The selector reads the local ref; it cannot see CI.
