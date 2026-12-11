---
name: next-task
description: Select the next item of the approved DocRelay execution plan and execute only that item when explicitly invoked.
disable-model-invocation: true
---
Read CLAUDE.md. Start with git status. If the working tree is dirty or an open PR covers the item, stop and report.

1. **Freshness.** `git fetch origin main`. Confirm that `git rev-parse refs/remotes/origin/main` equals the remote head
   (`git ls-remote origin refs/heads/main`), and that the newest automatic `push` run of the `CI` workflow on `main` whose `headSha` is exactly that commit
   (`gh run list --workflow CI --branch main --event push --commit <sha> --json databaseId,status,conclusion,headSha,createdAt`)
   has `status` `completed` and `conclusion` `success`, and in it (`gh run view <databaseId> --json jobs`) the job named
   exactly `CI gate` succeeded. A pull-request run, a manual `CI gate (manual <scope>)` run, a run in progress or a run for
   another commit never counts. A cached
   `origin/main` alone does not prove freshness. If GitHub is unavailable, ask. The selector itself runs from that
   verified `main` checkout (the latest merged tooling), never from a feature branch.
2. **Select.** Run `python3 scripts/backlog.py next` (never with `DEFAULT_BRANCH_REF` set). It reads every record from
   that one default-branch commit and follows the approved execution plan (`docs/backlog/EXECUTION_PLAN.md`, ADR-018).
   Confirm that its `selection.source.kind` is `default-branch` and `selection.source.commit` equals the remote head
   from step 1; otherwise stop.
   - `NEXT`: the item to work on (a backlog story or an `Approved` amendment item).
   - `CHECKPOINT`: an owner action is required. Report it and stop; never start the gated item. Kind `owner_gate`
     (for example `GATE-OD6`) is resolved only through an owner-authorized gate-resolution work package (ADR-018 §10);
     kind `human_gate` only by the owner's `ownerApprovedGates` record; kind `authorization` only by the owner's
     change of the amendment status.
   - `BLOCKED`: report the reasons and `pendingOwnerActions`, then stop. Never pick another item yourself.
   - Exit 2 (`BACKLOG INVALID`): report the cause and its remedy, then stop. There is no fallback.
3. Read the `show` output and the affected requirements, architecture and contracts. Follow the implement-task workflow
   for exactly one item, including its risk classification (`docs/development/DEVELOPMENT_WORKFLOW.md` §2); for a HIGH
   item, stop at the owner design-approval gate before implementing.
4. If the user has authorized push and PR, request any necessary permission; never merge. A new item never starts from
   an unmerged completion record (the selector ignores them by construction).

An owner instruction may override only plan **order** (`show` lists it as an `order` reason, overridable). Record the
instruction and reason in the evidence. Dependencies, scheduling constraints, gates, authorization and non-bypassable
blockers are never overridden. Owner-authorized work packages are not selected here; use `/implement-task <id>` with the
owner's instruction. Stop after the PR, the design-approval request, the checkpoint or the blocker report.
