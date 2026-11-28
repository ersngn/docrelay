---
paths:
  - "src/**/*.cs"
  - "tests/**/*.cs"
  - "**/*.csproj"
---
# Backend
Domain remains independent of EF/ASP.NET; Contracts-only cross-module dependencies; scoped DbContext transaction, no raw tenant ID trust. Validate tenant filters and RLS; no generic repository everywhere. Use .NET SDK pin, async cancellation, deterministic UTC clock abstractions, typed Result and resource-backed error codes. Verify package licenses. Tests for cross-tenant and concurrency regressions, use synthetic data.
