# Architecture decisions
Approved ADRs only. Use `ADR-XXX-title.md` with Status (Proposed / Accepted / Superseded), date, context, options, decision, consequences, owner and impacted specs/tests. Proposed changes do not override v0.1. API/database gaps, payment/provider, storage region, retention, legal and production release gates require owner review.

ADR-011 records the owner's Paddle-first design and free founding-interest strategy. Status is **sandbox implementation accepted, live money gated**; do not interpret it as accountant or vendor approval.

ADR-012 records the owner-accepted F01 foundation decisions (2026-11-28): separate `apps/portal` and `apps/marketing`, BuildingBlocks.Endpoints boundaries, xUnit v3 + in-repo architecture tests, .NET 10.0.404 / Node 26 pins, and health endpoints outside the business contract. Its open decisions (D-01, D-02, D-08, licence sign-off) remain open.

ADR-013 records the owner-accepted F02 tenant-persistence decisions (2026-11-29). It covers the
`docrelay_migrator` / `docrelay_app` roles and the Migrator job, the transaction-local workspace scope,
mandatory RLS with the EF filter and write guards, and disabled provider retries. **`WorkspaceScope.Enter()`
may only be called after application-level authorization; RLS does not replace authentication or
authorization.** Its W01 onboarding/bootstrap-authorization design is a mandatory dependency, and its
deferred decisions table names an owner for every open item.

ADR-014 records F03's API pipeline. Its technical decisions are **Accepted** by the owner
(2026-11-29): D-08 is resolved as a custom dispatcher, with FluentValidation confined to Infrastructure.
It also covers RFC 9457 Problem Details with TR/EN resources, 401/403 without redirects, CSRF,
If-Match/ETag, an idempotency **port** that fails closed with 503 until a durable store exists, signed
cursors, and the openapi-typescript and oasdiff contract tooling. Its amended F03 acceptance scope, with
idempotency 409 verified on the test double only and durable idempotency as F04-T04, is **Proposed**.

ADR-015 (**Proposed**, owner gate `GATE-ADR015`) is the mandatory workspace-bootstrap authorization
design required by ADR-013. It adds:
- the schema-only registry prerequisite **W00**, which breaks the F04 ↔ W01 dependency cycle;
- the control-plane role and self-scoped membership directory;
- the bootstrap command, which runs under the registry policy with a server-generated UUIDv7;
- control-plane delivery of pre-workspace Identity email, with no synthetic workspaces.

The plan is tracked in `docs/backlog/dependency_amendments.csv` and validated by
`scripts/check_dependency_plan.py`.
