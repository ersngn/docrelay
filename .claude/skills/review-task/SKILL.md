---
name: review-task
description: Independently review a DocRelay story or pull request without merging it.
argument-hint: "[story-id or PR reference]"
disable-model-invocation: true
---
Read CLAUDE.md and story criteria. Inspect actual diff and tests, identify security/tenant/auth/contract/regression findings ordered by severity with file/line evidence. Run suitable checks if authorized. No modifications unless explicitly requested. Never approve or merge on behalf of the owner. Distinguish actual test results from recommendations.
