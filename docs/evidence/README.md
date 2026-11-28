# Story evidence
Use `<story-id>.md` for exact commands, outcomes, test coverage, skipped checks/reasons, risks and related contract/ADR changes. No secrets or personal data. When all criteria pass, candidate `progress.json` entry example (not actual completion):
`"F01": {"evidence": "docs/evidence/F01.md"}`
Only a merged, reviewed default-branch record unblocks dependencies. Owners add approved gate IDs with an accompanying decision record. GitHub PR review and passing CI are authoritative release evidence; selector checks dependency/evidence presence, not the truth of test claims.
