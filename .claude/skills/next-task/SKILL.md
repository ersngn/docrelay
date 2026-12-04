---
name: next-task
description: Select the next eligible DocRelay MVP story and execute only that story when explicitly invoked.
disable-model-invocation: true
---
Read CLAUDE.md. Start with git status and confirm latest merged default branch progress. If working tree is dirty or an existing open PR covers the story, stop and report. Run `python3 scripts/backlog.py next`. If no eligible task, report blockers. Read `show` output and affected requirements/architecture/contracts. Follow the implement-task workflow for exactly one story, including its risk classification (`docs/development/DEVELOPMENT_WORKFLOW.md` §2); for a HIGH story, stop at the owner design-approval gate before implementing. If user has authorized push and PR, request any necessary permission; never merge. A new task cannot start from the unmerged candidate progress record. Owner-authorized work packages are not selected here; use `/implement-task <id>` with the owner's instruction. Stop after the PR, the design-approval request or the blocker report.
