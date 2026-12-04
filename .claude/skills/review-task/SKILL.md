---
name: review-task
description: Run the independent DocRelay review for a story, work package or pull request, routed by risk level, without approving or merging it.
argument-hint: "[story-id, work-package-id or PR reference]"
disable-model-invocation: true
---
Read CLAUDE.md and `docs/development/DEVELOPMENT_WORKFLOW.md` §3 and §6. This is the only review path for DocRelay
changes. Do not use Superpowers or ad-hoc review workflows instead.

1. Establish the task ID, risk level and approved acceptance criteria, plus for HIGH the approved design note and test
   matrix. Determine the base SHA (latest main) and the head SHA.
2. Write the diff outside the repository:
   - `git diff <base>...<head> > <scratch>/<id>-<head>.diff`;
   - put the SHAs and `git diff --name-status <base>...<head>` at its top;
   - check that no uncommitted or untracked change belongs to the task.
3. Choose the reviewers by level:
   - **LOW:** none. The main session does the final diff review.
   - **MEDIUM:** `code-reviewer` (Sonnet).
   - **HIGH:** `code-reviewer` with `model: opus`.
   - **Also `security-reviewer`** for the security-relevant paths listed in workflow §3 (always for HIGH).
   The HIGH design review (`architect-reviewer`) is not part of this command: it runs from `/implement-task` before
   implementation.
4. Invoke each reviewer with the fixed input in its agent file: IDs, SHAs, the diff path, the source paths and the
   design path. Add no summary of the implementation.
5. Vet each reproduction request before running it (workflow §6): scope and authorization, permissions, security and
   data boundaries. Run a request that passes exactly as written and return the raw output to the same reviewer;
   never paraphrase a result. Never run an unsafe or unauthorized request: report it instead.
6. Report the findings ordered by severity, with file:line evidence, separating actual results from recommendations.
   Apply the merge criteria and stop rules of §6–§7. Make no modifications unless the owner asked for fixes. Never
   approve or merge on the owner's behalf.
