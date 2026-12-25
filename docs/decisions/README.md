# Architecture decisions
Approved ADRs are authoritative; a **Proposed** ADR may be filed here for review but does not override any spec until accepted. Use `ADR-XXX-title.md` with Status (Proposed / Accepted / Superseded), date, context, options, decision, consequences, owner and impacted specs/tests. Proposed changes do not override v0.1. API/database gaps, payment/provider, storage region, retention, legal and production release gates require owner review.

ADR-011 records the owner's Paddle-first design and free founding-interest strategy. Status is **sandbox implementation accepted, live money gated**; do not interpret it as accountant or vendor approval.

ADR-012 (§2 amended by ADR-019) records the owner-accepted F01 foundation decisions (2026-11-28): separate `apps/portal` and `apps/marketing`, BuildingBlocks.Endpoints boundaries, xUnit v3 + in-repo architecture tests, .NET 10.0.404 / Node 26 pins, and health endpoints outside the business contract. Its open decisions (D-01, D-02, D-08, licence sign-off) remain open.

ADR-013 records the owner-accepted F02 tenant-persistence decisions (2026-11-29). It covers the
`docrelay_migrator` / `docrelay_app` roles and the Migrator job, the transaction-local workspace scope,
mandatory RLS with the EF filter and write guards, and disabled provider retries. **`WorkspaceScope.Enter()`
may only be called after application-level authorization; RLS does not replace authentication or
authorization.** Its W01 onboarding/bootstrap-authorization design is a mandatory dependency, and its
deferred decisions table names an owner for every open item.

ADR-014 records F03's API pipeline. It is **Accepted** by the owner (2026-11-29). It covers:
- D-08, resolved as a custom dispatcher, with FluentValidation confined to Infrastructure;
- RFC 9457 Problem Details with TR/EN resources, and 401/403 without redirects;
- CSRF, If-Match/ETag and signed cursors;
- an idempotency **port** that fails closed with 503 until F04-T04;
- openapi-typescript and oasdiff contract tooling;
- the amended F03 scope: the idempotency contract is verified with a test double only.

ADR-015 (**Accepted** by the owner 2026-11-29, revision 5; gate `GATE-ADR015` recorded in
`docs/backlog/amendment_progress.json`; its 40 PostgreSQL tests are pending for W00, I01-T04 and W01) is the mandatory
workspace-bootstrap design required by ADR-013. It covers:
- the registry prerequisite **W00**;
- the `docrelay_control` and `docrelay_mailer` roles, with exact policies and grants. On the registry and
  memberships only, `tenant_scope` is restricted to `docrelay_app`, so PERMISSIVE OR-combination cannot
  give the control role tenant-scoped rows. This is a narrow amendment to ADR-013's catalog rule;
- the complete `CreateWorkspace` replay flow on `workspace.creation_requests`;
- cross-module transaction ownership;
- moving trial provisioning to B01, with a fail-closed entitlement port (ENT-00);
- control-plane delivery of Identity email;
- validated amendment tracking in `docs/backlog/amendment_progress.json`;
- amendments A1 to A13 at the end of the ADR. The latest, **Amendment A13** (2026-12-23, N01): an email sender says what was definitely
  not accepted, and suppression, bounce webhooks and sender identity move from N01 to N03 and V05. Its implementation extension (A13.4) and three
  mandatory gates before production or any real recipient (A13.5) are the owner's decisions on PR #110.

ADR-016 (**Accepted** by the owner 2026-11-29, revision 3) defines the global
`messaging.dispatch_queue` and the dedicated `docrelay_scheduler` role. It covers:
- exact role attributes, column grants and single-role policies, with no `TO PUBLIC`;
- the runtime role enqueuing pointers only for its own scope;
- a composite `(workspace_hint_id, job_id)` FK to `messaging.jobs (workspace_id, id)`, `ON DELETE RESTRICT`;
- separate scheduler and runtime connections;
- fenced claim, renewal and completion with the job `version` as tenant-side fence;
- worker authorization through the normal pipeline before a scope is entered;
- the dedicated `messaging.jobs.attempt_fence` (monotonic, separate from `version`) and fenced
  `FinalizeDeadJob`;
- the reviewed catalog exception, and 33 real-role PostgreSQL tests (Q1–Q33);
- **Amendment A1** (2026-12-21, U01): consumer catch-up. **Amendment A2** (2026-12-23, N01): the external provider step
  (durable attempt marker, one provider call per marker, recording-only retries) and queue lanes. **Amendment A3**
  (2026-12-23, N01-R1): a lease renewal never shortens a lease.

ADR-014's **F04 amendment** (**Accepted** 2026-11-29, revision 3) adds `TransactionBehavior` (authorization → validation →
transaction/unit of work → idempotency → handler) for scoped commands. It defines the transactional
semantics of the durable idempotency store and 15 transaction-boundary tests.

ADR-017 (**Proposed**, 2026-12-01, D01-T03) proposes the production object storage (Amazon S3 eu-central-1,
conditional), the checksum-bound PUT upload mechanism, an isolated ClamAV scanner and a single EU region.
It is **not accepted**: no provider, region, DPA, transfer, dependency or spend is approved, and remote
verification is pending (`docs/architecture/storage-provider-verification-plan.md`).

ADR-020 (**Proposed**, 2026-12-11, T01) records five clarifications of the version 1 requirement-field configuration
contract (`FieldInput`): a 15-digit envelope for number bounds, integer-valued properties written as `1.0`, year 0000
in date bounds, carriage returns in help texts, and the maximum number of reported validation errors. It is **not
accepted**: the owner decides each clarification individually.

ADR-019 (**Accepted** by the owner 2026-12-20, OD-6, gate `GATE-OD6`) allows a module-graph cycle only as a registered
component: its edges go through dependency-free Contracts with exact per-edge type allow-lists, event types are used
only by their handler and its single registration, port implementations inside it obey the leaf rule, and it declares a
lock order. Project and assembly cycles stay forbidden. Some rules bind every module, even with an empty registry:
Contracts types are implemented only by their owning module; every implementation of a Contracts interface, with its
closure, names only BuildingBlocks and SharedKernel types of an allow-list, no service location, none of the listed
invoking members and no forbidden static holder; every Contracts assembly follows the Contracts rule; module DbContexts
do not override SaveChanges. A component is added or widened only through an owner-approved HIGH design with an
independent architect review; no component is registered, so every module cycle still fails. The enforcement (ARCH-C1..C9) is merged (ADR019-T01, PR #113, 2026-12-25). It checks
the structure of compiled code; it proves neither that an operation is authorized nor that no deadlock can occur. The
ADR amends ADR-012 §2 and SAD §03. **Amendment A1** (2026-12-23, N01) lets a port implementation schedule its own
module's job through the insert-only `IJobScheduler`; `IOutbox` stays prohibited there. **Amendment A2** (2026-12-24,
three additions 2026-12-25, ADR019-T01) makes the rules precise for their enforcement; its A2.7 lists what every
registering story has to prove itself. The checks do not enforce A2.4 completely: three gaps (FU-ADR019-1 to
FU-ADR019-3) are resolved before the first registration is accepted (owner, 2026-12-25).

ADR-022 (**Accepted** by the owner 2026-12-18, T03) records the publish-only template metadata precondition
(`X-Template-If-Match`) required by owner decision OD-T03-1, its idempotency binding and the compatibility exception
CR-T03-01, accepted with the T03 design revision 5 (`docs/evidence/T03.md` §14); implemented in T03-T01.

ADR-023 (**Accepted** by the owner 2026-12-19, W02) records the workspace settings decisions: `retentionDays` nullable
(CR-W02-01; D-03 stays open), the default reminder policy column (only null before N02), the narrowed column grants, the
binding lock order registry → membership → settings, the workspace tag with the membership id (supersedes ADR-015 A9
D-23) and the K01 obligation to materialize defaults at collection creation; implemented in W02-T01.
