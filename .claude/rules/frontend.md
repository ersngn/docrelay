---
paths:
  - "apps/**/*"
  - "packages/**/*"
---
# Frontend
Use existing Next.js/TypeScript stack and design tokens, typed API contract, TR/EN, responsive layout, keyboard/focus and loading/empty/error states. Never embed private service credentials or raw recipient token in logs. Recipient and admin sessions isolated. Do not change API contracts without approved decision.

**CI:** change-aware (`docs/development/CI_EXECUTION_POLICY.md`). The selected checks and `CI gate` must pass. When code
starts reading a repository file, give it a classifier rule and a test in `scripts/ci_scope.py` in the same PR.
