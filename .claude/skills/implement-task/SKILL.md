---
name: implement-task
description: Implement one specified DocRelay backlog story or owner-authorized work package, following the risk-based workflow, with tests and a reviewable pull request.
argument-hint: "[story-id or work-package-id]"
disable-model-invocation: true
---
Target: $ARGUMENTS. Read CLAUDE.md and `docs/development/DEVELOPMENT_WORKFLOW.md`; that workflow is canonical.

1. **Identify the work item** (workflow §1).
   - **Backlog story:** run `python3 scripts/backlog.py show <story-id>` and compare eligibility with the `next`
     output and the merged progress. Do not proceed if a dependency is missing or a human gate is unapproved. For a
     requested subtask, use its parent's criteria and do not mark the parent complete early.
   - **Owner-authorized work package:** proceed only if an explicit owner instruction names it. Its scope and
     acceptance criteria are that instruction. Do not use `backlog.py` to select it, and never record it in
     `progress.json`.
2. **Ready check** (workflow §5): classify the risk level by actual impact (§2), confirm the acceptance criteria, scope
   and non-goals, and record them in `docs/evidence/<id>.md`.
   - **HIGH:** write the design note (§4), run `architect-reviewer` with its fixed template, add its test matrix and
     findings to the note, then **stop and request owner design approval**. Do not implement before that approval.
3. Create a fresh feature branch from the latest main (or use the cloud-assigned branch). Read the targeted sources.
   Implement as the only writer. HIGH: work test-first from the approved test matrix. If a change to the approved
   design, an invariant or the scope becomes necessary, stop and ask the owner (§7).
4. Run the relevant tests and checks. Record the commands and actual results in the evidence file.
5. **Review by level** (§3): LOW needs no reviewer agent. MEDIUM and HIGH: run the `/review-task` procedure. Fix the
   findings per §6. Stop on the escalation conditions of §7.
6. **Acceptance verification and final diff review** (`git diff <base>...<head>`) for every level.
7. Record a candidate completion only for a backlog story whose criteria all pass. Follow the CLAUDE.md push and PR
   rules: never merge or continue to another task. Return a concise handoff with the task ID, risk level, changed
   files, tests (passed, failed, not run), review findings and their resolution, risks, SHA, branch and PR.
