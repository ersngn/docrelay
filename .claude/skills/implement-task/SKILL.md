---
name: implement-task
description: Implement one specified DocRelay story with tests and a reviewable pull request.
argument-hint: "[story-id]"
disable-model-invocation: true
---
Target: $ARGUMENTS. Read CLAUDE.md, run `python3 scripts/backlog.py show <story-id>`, and compare eligibility against `next` output / merged progress. Do not proceed with missing dependencies or unapproved human gates. If a specific subtask is requested, use its parent criteria and do not mark parent completed prematurely. Read targeted source sections, create a fresh feature branch or use the cloud-assigned branch, implement and test. Run relevant tests, inspect changes for security, record commands/results in `docs/evidence/<story-id>.md`. Record candidate completion only for full criteria pass. Follow CLAUDE.md push/PR rules and return concise handoff; do not merge or continue to another story.
