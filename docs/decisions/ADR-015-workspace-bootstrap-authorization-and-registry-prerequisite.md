# ADR-015 — Workspace bootstrap authorization, registry prerequisite (W00) and control-plane access

- **Status:** Proposed. This is the **mandatory W01 design** required by ADR-013 ("Mandatory W01
  design dependency", owner condition 5). Owner approval is an explicit gate (`GATE-ADR015` in
  `docs/backlog/dependency_amendments.csv`). Nothing in this ADR is implemented yet.
- **Date:** 2026-11-29
- **Owner:** product/engineering owner. Security review is required before the first production
  environment (ADR-013 deferred-decisions table).
- **Impacted specs:**
  - ADR-013 decision 3 and its deferred-decisions table; ADR-014 §4.
  - Database Design §02 "Bootstrap" and the `workspace.*`, `messaging.*` and `identity.*` tables.
  - API Specification: `CreateWorkspace`, `ListWorkspaces`, `Register` and verification-email operations.
  - Backlog: F04, I01, W01, N01, and the new `W00`, `F04-T04` and `I01-T04`.

## Context: the cycle
Baseline backlog edges (`docs/backlog/stories.csv`), with "X ← Y" meaning X depends on Y:
```
F04 ← F03      I01 ← F04      I02 ← I01      W01 ← I02
```
Every tenant table in `messaging.*` (outbox, inbox, jobs, idempotency requests and the dispatch queue's
`workspace_hint_id`) has a **registry FK** to `workspace.workspaces(id)` (Database Design §08). In the
baseline, that table is created by **W01**. So F04 implicitly needs W01, and W01 transitively needs F04:
a cycle. `scripts/check_dependency_plan.py` proves this mechanically.

ADR-013 also blocks W01 until this design is approved. The design must cover workspace creation by a
user who is not yet a member, for an id that does not exist yet, plus discovery, which runs before any
workspace scope exists.

## Decisions

### 1. W00 — schema-first workspace registry prerequisite (breaks the cycle)
- **What W00 is:** a **technical prerequisite**, tracked separately from W01's completion. It depends
  only on F02 and on approval of this ADR. It contains, and is limited to:
  - The `workspace.workspaces` table exactly as Database Design §08 defines it: columns, `UNIQUE(slug)`,
    `CHECK(version > 0)`, status `CHECK`, and an id `CHECK` that excludes `Guid.Empty`.
  - The migration in the Workspaces module (`WorkspacesDbContext`), with explicit snake_case mapping
    (ADR-013).
  - Registry RLS through `AddRegistryTableSecurity`: ENABLE + FORCE, `tenant_scope` on
    `id = app.workspace_id`. `CatalogInvariantTests` must pass with **no** new exceptions.
  - The runtime grant **SELECT only**. INSERT and UPDATE belong to W01, with the bootstrap command.
  - An EF registry entity with a **named** registry filter `Id == scope` (defense in depth; it is not an
    `ITenantRow`).
  - The FK infrastructure: the migration helper or convention that later tenant tables use to declare
    `FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT`, with a catalog
    test that every `workspace_id` table has this FK. That test is enabled once the registry exists.
- **W00 must not contain:**
  - memberships, invitations or settings;
  - onboarding, membership authorization or the control-plane role;
  - any API endpoint, any seed or default workspace, or any "system" or synthetic workspace row.
- **Tests (W00):**
  - The migration applies and the catalog invariants pass.
  - The runtime role cannot INSERT, UPDATE or DELETE.
  - Without a scope, a SELECT returns zero rows.
  - With scope A, SELECT shows only row A.
  - An FK from a probe tenant table to the registry rejects an unknown workspace.
  - Rows are seeded only through the migrator role in test fixtures.

### 2. Control-plane database role and user-scoped access
Introduced by **I01**, the first story with global tables (ADR-013 assigns control-plane roles to I01/W01).
- **Role `docrelay_control`:** LOGIN, NOSUPERUSER, NOBYPASSRLS, NOCREATEROLE, NOCREATEDB, NOINHERIT, no
  memberships, owns nothing.
  - It is created by `infra/db/bootstrap-roles.sql`, with the same drift handling as ADR-013 decision 1.
  - It has its own connection string and its own data source, with the same login assertions as
    `RuntimeDataSource`.
  - It never shares a connection with the tenant runtime role.
- **User-scoped setting `app.user_id`:**
  - It is set transaction-locally, only by a `ControlPlaneScopeInterceptor`, from the **verified** session
    subject (`ICurrentActor`), never from request data.
  - A guardrail like the one for `app.workspace_id` restricts the call site.
- **Allowed access:** only the identity tables, the control-plane outbox (decision 6), and self-scoped
  reads:
  - `workspace.memberships`: an additional PERMISSIVE policy `membership_self`,
    `FOR SELECT TO docrelay_control USING (user_id = app.user_id)`.
  - `workspace.workspaces`: policy `workspace_member_directory`,
    `FOR SELECT TO docrelay_control USING (EXISTS (SELECT 1 FROM workspace.memberships m WHERE m.workspace_id = id AND m.user_id = app.user_id AND m.status = 'active'))`.
  - Column-level `GRANT SELECT` on the registry is limited to the directory fields: id, name, slug,
    status, locale.
- **No write access to tenant data.** Without `app.workspace_id`, `tenant_scope` matches nothing, so the
  control role cannot read any other tenant data.
- **CatalogInvariantTests amendment:** besides `tenant_scope`, a table may carry reviewed,
  **SELECT-only**, **role-specific** policies from an allowlist (`membership_self`,
  `workspace_member_directory`). Anything else still fails.

### 3. Membership authorization (how authorizers satisfy ADR-013 decision 3)
- **The check:** a workspace authorizer calls an `IMembershipDirectory` port, implemented on the control
  plane under decision 2, for **(verified user, selector workspace)**. It returns
  `AllowWorkspace(selector)` only for a live, active membership with the required role or assignment.
  Otherwise it returns `Deny(NotFound)`.
- **The scope is entered only afterwards,** by `AuthorizationBehavior` (ADR-014), which stays the only
  call site.
- **Re-check in the transaction:** inside the scoped transaction, the handler re-reads its own
  membership row under `tenant_scope` when it needs locks or role-sensitive decisions (W04).
- **What this rules out:** entering a scope "just to check membership". Discovery (`ListWorkspaces`)
  uses the same directory and never enters any scope.

### 4. Workspace creation (bootstrap command)
- **Control-plane command:** `CreateWorkspaceCommand` is a dedicated, audited control-plane command. It
  is never a generic tenant endpoint. Its authorizer requires all of the following:
  - an authenticated business actor whose email is **verified** (I01/I02);
  - the approved registration policy and a per-user creation rate limit (configurable);
  - no client-supplied id: `WorkspaceCreate` has no id member, and unknown members are rejected.
- **Server-generated id:** the authorizer returns a new decision, `AllowWorkspaceCreation()`.
  `AuthorizationBehavior` then generates a **UUIDv7** server-side, enters the scope for it (still the
  single call site), and exposes it through `IWorkspaceScope`. The decision type cannot carry a
  caller-chosen id.
- **Database role and policy (ADR-013 point 4):** the **runtime role** runs under the registry policy.
  W01 grants INSERT on `workspace.workspaces` and `workspace.memberships`.
  - `WITH CHECK id = scope` means the transaction can create **only** the row for its own new id. It
    cannot read or modify any other workspace.
  - No new privileged role is needed.
- **One atomic transaction** on the new scope:
  - the registry row;
  - the owner membership, with `user_id` taken from the verified actor;
  - default settings;
  - the trial subscription, through the Billing Contracts coordinator on the shared connection;
  - audit and outbox records.

  This needs F04. Any failure rolls everything back.
- **Idempotency for creation:**
  - **The problem:** `CreateWorkspace` requires an `Idempotency-Key`, but no workspace scope exists
    before the command runs.
  - **Proposed (Option B, recommended):** a user-scoped table
    `workspace.creation_requests(id, user_id, idempotency_key, request_hash, workspace_id, status_code, expires_at, created_at)`
    with `UNIQUE(user_id, idempotency_key)`.
    - Its RLS policy is `user_id = app.user_id`, for the runtime role, set by the same interceptor
      within the bootstrap transaction.
    - The reservation is in the **same** transaction as the creation.
    - A replay returns the existing workspace after the caller is re-authorized as its owner.
    - A different payload → 409 `IDEMPOTENCY_CONFLICT`.
    - This needs a Database Design amendment, which this ADR asks the owner to approve.
  - **Alternative (Option A):** derive the new id as HMAC(server key, user id ‖ key). It needs no table,
    but it departs from the UUIDv7 id policy. **Not recommended.**
- **No scope reuse:** the DI scope ends with the command. A later request reaches the new workspace only
  through decision 3.

### 5. Negative tests required by ADR-013 (W01 acceptance additions)
1. A second command in the same DI scope cannot switch to another workspace (`WorkspaceScope` rejects it).
2. A user cannot create a workspace for another user; the owner is always the verified actor.
3. Replay with the same key and payload returns the same workspace. A different payload → 409.
   Concurrent creations with one key produce one workspace.
4. A non-member cannot enter the new id: `GetWorkspace` returns 404, and directory listings omit it.
5. The control role cannot read other users' memberships or any tenant table.
6. No synthetic or "system" workspace exists anywhere (catalog and data assertion).

### 6. Pre-workspace Identity email: control-plane delivery path (I01-T04)
Verification and password-reset emails are sent **before** any workspace exists. They must not use a
synthetic workspace, and tenant `automation.notifications` / `messaging.*` cannot hold them.
- **Table:** an identity-owned table `identity.outbound_messages`, with **no** `workspace_id`.
  - Columns: `id` UUIDv7, `user_id`, `kind` (`email_verification` | `password_reset` | `email_change`),
    the recipient email snapshot, `locale`, an **encrypted short-lived payload** (Data Protection, with
    `key_version`), `status`, `available_at`, `attempt_count` / `max_attempts`, `lease_until` /
    `lease_token`, `expires_at`, `created_at`.
  - The raw token is never stored or logged (Database Design §02).
- **Writes:** the row is written in the **same control-plane transaction** as the `identity.users`
  change. The response stays enumeration-safe (API Specification `Register`).
- **Grants:** only `docrelay_control` (API) and a control-plane worker connection (Worker host) have
  grants. The tenant runtime role has none.
- **Relay and delivery:**
  - The Worker relays through F04's fenced-lease, backoff and DLQ primitives. F04 builds these
    **source-agnostic**, parameterized by data source, rather than hard-wired to tenant scope.
  - The worker sends through the same email provider adapter as N01, with a separate sender identity.
  - Bounces and complaints feed the suppression list.
- **Audit:** records have `workspace_id` NULL, which the SAD §12 audit model allows for control-plane
  events.
- **This needs a Database Design amendment** (a new table), which this ADR asks the owner to approve.

## Consequences
- The amended graph is acyclic:
  - `F03 → W00 → F04 (incl. F04-T04) → I01 (incl. I01-T04) → I02 → W01 → N01`.
  - `GATE-ADR015` precedes W00, I01-T04 and W01.
  - `scripts/check_dependency_plan.py` validates it in CI.
- F04 builds its messaging schema and the durable idempotency store against the W00 registry, without
  waiting for W01's user-facing work.
- Until approval, W00 and W01 cannot start. F04 is held by a `blocked` entry in `progress.json`, so
  `backlog.py next` does not select it before W00.
- **Owner approvals requested:**
  - this ADR;
  - Option B (`workspace.creation_requests`);
  - the `identity.outbound_messages` table;
  - the additional role-specific SELECT policies and the amendment to `CatalogInvariantTests`.
