---
name: implement-task
description: Implement one specified DocRelay backlog story or owner-authorized work package, following the risk-based workflow, with tests and a reviewable pull request.
argument-hint: "[story-id or work-package-id]"
disable-model-invocation: true
---
Target: $ARGUMENTS. Read CLAUDE.md and `docs/development/DEVELOPMENT_WORKFLOW.md`; that workflow is canonical.

1. **Identify the work item** (workflow §1).
   - **Backlog story or amendment item:** `git fetch origin main`; confirm that `refs/remotes/origin/main` equals the
     remote head (`git ls-remote origin refs/heads/main`) and that its automatic push `CI gate` succeeded exactly as
     `/next-task` step 1 specifies (no pull-request, manual, in-progress or other-commit run); then run
     `python3 scripts/backlog.py show <id>` and confirm `source.kind` is `default-branch` with that commit. It
     must report `plan.selectable: true` (the same item `next` selects). Otherwise proceed only if every reason is
     `overridable` (only `order`) **and** the owner's instruction explicitly overrides the plan order; record the
     instruction and reason in the evidence. Never proceed past a hard dependency, scheduling constraint, gate,
     authorization or blocker reason. For a requested subtask, use its parent's criteria and do not mark the parent
     complete early. An amendment item uses its registered scope and decision document.
   - **Owner-authorized work package:** proceed only if an explicit owner instruction names it. Its scope and
     acceptance criteria are that instruction. Do not use `backlog.py` to select it, and never record it in
     `progress.json`. A work package never carries the scope of a plan entry or amendment item (for example B01, K01,
     W03, a G-series story or D01-T04): that work goes through `show` and its checks. Two explicit exceptions, each
     needing its own owner authorization by name:
     - a **gate-resolution work package**, only for a `CHECKPOINT` of kind `owner_gate` (for example the ADR-019
       design for `GATE-OD6`, ADR-018 §10). Its only scope is the decision record: the design, the mandatory
       independent architect review and the owner's acceptance of the exact reviewed text. It never implements a
       gated story; never edits `dependency_amendments.csv`, the plan, its gate policy or any status; and never
       records the gate approval except on the owner's explicit instruction. The queue stays stopped until that
       approval is merged with green `main` CI. `human_gate` (G04–G06) and `authorization` checkpoints have no work
       package: only the owner's own record or status change resolves them;
     - the D01 remote-validation phases, which are owner-authorized work packages outside the plan.
2. **Branch first** (workflow §1): create a fresh feature branch from the latest main, or verify the authorized
   existing branch (current branch, clean working tree, base). Never write task artifacts on main.
3. **Ready check** (workflow §5): classify the risk level by actual impact (§2), confirm the acceptance criteria, scope
   and non-goals, and record them in `docs/evidence/<id>.md`.
   - **HIGH:** write the design note (§4), run `architect-reviewer` with its fixed template, add its test matrix and
     findings to the note, then **stop and request owner design approval**. Do not implement before that approval.
   - **HIGH, resuming after approval:** check the resume conditions of §3: the design note is unchanged since the
     approved commit, and so are the scope, the invariants and the relevant baseline. If they hold, continue without
     a new gate; otherwise stop for a delta review and renewed approval.
4. Read the targeted sources. Implement as the only writer. HIGH: work test-first from the approved test matrix. If a
   change to the approved design, an invariant or the scope becomes necessary, stop and ask the owner (§7).
5. Run the relevant tests and checks. Record the commands and actual results in the evidence file.
6. **Review by level** (§3): LOW needs no reviewer agent. MEDIUM and HIGH: run the `/review-task` procedure. Fix the
   findings per §6. Stop on the escalation conditions of §7.
7. **Acceptance verification and final diff review** (`git diff <base>...<head>`) for every level.
8. Record a candidate completion only for a backlog story whose criteria all pass, after the implementation merge, in a
   documentation PR whose `progress.json` record cites the merged commit (`mergedCommit`, ADR-018 §12) (amendment
   items: likewise in `amendment_progress.json`; work packages: no record). Follow the CLAUDE.md push and PR
   rules: never merge or continue to another task. Return a concise handoff with the task ID, risk level, changed
   files, tests (passed, failed, not run), review findings and their resolution, risks, SHA, branch and PR.
