---
paths:
  - "src/**/*.cs"
  - "tests/**/*.cs"
  - "**/*.csproj"
---
# Backend
Domain remains independent of EF/ASP.NET; Contracts-only cross-module dependencies; scoped DbContext transaction, no raw tenant ID trust. Validate tenant filters and RLS; no generic repository everywhere. Use .NET SDK pin, async cancellation, deterministic UTC clock abstractions, typed Result and resource-backed error codes. Verify package licenses. Tests for cross-tenant and concurrency regressions, use synthetic data.

**Mandatory standard:** `docs/development/BACKEND_ENGINEERING_STANDARDS.md` (owner decision Q7, ADR-015 Amendment A4).
- Use-case handlers live in the module Application layer behind narrow ports. Domain policies are pure. Framework, EF
  Core, Npgsql and cryptography stay in Infrastructure.
- Persistence is EF Core-first and honours the grants (no RETURNING without SELECT, ungranted columns never written).
  Restricted writes get a generated-SQL test that runs as the real role.
- Raw SQL is an exception, listed in `docs/development/RAW_SQL_INVENTORY.md` (IL-checked). Migration DDL lives in
  frozen, hash-pinned scripts; migrations never call C# SQL helpers.
- Transactions go through the data plane's executor with explicit commit or rollback outcomes. Handlers never call
  Begin, Commit or Rollback.
- Merged debt (P1 plan) is not a precedent.

**CI:** change-aware (`docs/development/CI_EXECUTION_POLICY.md`). The selected checks and `CI gate` must pass. When code
starts reading a repository file, give it a classifier rule and a test in `scripts/ci_scope.py` in the same PR.
