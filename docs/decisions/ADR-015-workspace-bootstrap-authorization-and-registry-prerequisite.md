# ADR-015 — Workspace bootstrap authorization, registry prerequisite (W00) and control-plane access

- **Status:** Proposed, for final owner acceptance (revision 3). This is the **mandatory W01 design**
  required by ADR-013 (owner condition 5).
  - Acceptance is recorded by the owner as gate `GATE-ADR015` in `docs/backlog/amendment_progress.json`
    (§11). The status line here then changes to "Accepted".
  - Nothing in this ADR is implemented by F03.
- **Owner approvals in principle (2026-11-29, PR #7 review):**
  - W00 as a separate registry prerequisite;
  - Option B `workspace.creation_requests`;
  - the `identity.outbound_messages` design;
  - narrow, role-specific SELECT policies for discovery.

  Revision 3 resolves the four issues raised before acceptance:
  - the W01/B01 cycle (§7);
  - the replay flow (§5);
  - completion tracking (§11);
  - exact RLS and grants (§3, §9, §10).
- **Owner:** product/engineering owner. A security review is required before the first production
  environment (ADR-013 deferred decisions).
- **Impacted specs:**
  - ADR-013 decision 3 and its deferred table; ADR-014 §4; ADR-012 §2 (Contracts).
  - Database Design §02, §08 (`workspace.*`, `messaging.*`, `identity.*`, `billing.subscriptions`).
  - API Specification: `CreateWorkspace`, `ListWorkspaces`, `Register`, `InviteMember`,
    `CreateCollectionDraft`.
  - Backlog: F04, I01, W01, W03, K01, B01, N01, plus the new W00, ENT-00, F04-T04 and I01-T04.

## Context: two hidden cycles
Baseline edges (`stories.csv`, "X ← Y" means X depends on Y):
```
F04 ← F03 · I01 ← F04 · I02 ← I01 · W01 ← I02 · B01 ← W01
```
1. **Messaging needs the registry.** Every `messaging.*` tenant table has a registry FK to
   `workspace.workspaces`, which the baseline creates in W01. That makes F04 → W01 → I02 → I01 → F04 a
   cycle. W00 fixes it (§1).
2. **The trial at workspace creation.** Revision 2 had W01 create the trial subscription through Billing,
   but B01 depends on W01, so that was another cycle. W01 now creates **no** subscription. B01 provisions
   trials, and before B01 every plan-gated operation fails closed (§7).

`scripts/check_dependency_plan.py` reproduces both cycles and validates the amended plan, the approvals
and the completion records (§11).

## Decisions

### 1. W00: schema-first registry prerequisite (approved in principle)
- **W00 contains, and is limited to:**
  - `workspace.workspaces` exactly as Database Design §08 defines it, with `CHECK (id <> '00000000-0000-0000-0000-000000000000')`;
  - its migration in the Workspaces module, with explicit snake_case mapping;
  - `AddRegistryTableSecurity` (ENABLE + FORCE RLS, `tenant_scope` on `id`);
  - the runtime grant **SELECT only**;
  - an EF registry entity with a named filter `Id == scope`;
  - the registry FK helper, plus a catalog test that every `workspace_id` table has
    `FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id)`.
- **W00 must not contain** memberships, settings, onboarding, the control-plane role, any API, any seed
  row, or any "system" or synthetic workspace.
- **Tests:**
  - catalog invariants pass;
  - the runtime role cannot INSERT, UPDATE or DELETE;
  - without a scope, a read returns no rows;
  - with scope A, only row A is visible;
  - a probe FK rejects an unknown workspace.
- **Depends on:** F02 and `GATE-ADR015`.

### 2. Database roles and the `app.user_id` context
| Role | Introduced by | Attributes | Used by | May access |
|---|---|---|---|---|
| `docrelay_app` (existing) | F02 | ADR-013 decision 1 | API/Worker tenant work | tenant tables under `tenant_scope` only |
| `docrelay_control` | I01 | LOGIN, NOSUPERUSER, NOBYPASSRLS, NOCREATEROLE, NOCREATEDB, NOINHERIT, no memberships, owns nothing, no TEMP or CREATE | API control-plane commands and queries | identity tables (I01), `identity.outbound_messages` (insert / own status), `workspace.creation_requests`, directory columns (§3) |
| `docrelay_mailer` | I01-T04 | same attributes | Worker control-plane email relay only | `identity.outbound_messages` delivery columns only (§3) |

- **Separate connections:** each role has its own connection string and its own data source, with the
  same login assertions as `RuntimeDataSource` (session_user = current_user = role, no elevated
  attributes, no ownership). The control data source also asserts that **neither** `app.workspace_id`
  nor `app.user_id` is preset. Two roles never share a connection.
- **The context setting:** `app.user_id` is set transaction-locally, only by `ControlPlaneScopeInterceptor`,
  with a bind parameter, at the start of every control-plane transaction. It follows the same rules as
  `TenantScopeInterceptor`: every command must run inside a transaction that set it, and a guardrail test
  restricts the call site.
  - **Its value:** `ControlPlaneScope.Enter(userId)`, the single call site, receives either the verified
    session subject, or the user record a control-plane command has just created or looked up server-side
    (registration, resend, password reset). It never receives a client-supplied id.
- **`app.user_id` is context, not an authentication boundary.** SQL injection or a stolen control
  credential could set it to any user. That would expose that user's directory entries, creation requests
  and outbound status, but **no** tenant data and no email payloads. Mitigations:
  - parameterized SQL only, enforced by the single setter guardrail;
  - separate credentials per role;
  - column-level grants;
  - no DELETE except where listed;
  - audit of control-plane commands.

  Authentication and authorization stay in the application, exactly as ADR-013 decision 3 requires for
  `app.workspace_id`.

### 3. Exact policies and grants
`uid` stands for `NULLIF(current_setting('app.user_id', true), '')::uuid`. Every table below has ENABLE +
FORCE RLS. No policy is `TO PUBLIC` unless noted, and no policy uses `USING (true)`. `PUBLIC` has no grants.

| Table | Policy (PERMISSIVE) | Command / role | Expression | Grant |
|---|---|---|---|---|
| `workspace.workspaces` | `tenant_scope` (W00) | ALL / PUBLIC | `id = scope` (ADR-013) | `docrelay_app`: SELECT (W00); INSERT (W01); UPDATE (W02) |
| | `workspace_member_directory` (W01) | SELECT / `docrelay_control` | `EXISTS (SELECT 1 FROM workspace.memberships m WHERE m.workspace_id = workspaces.id AND m.user_id = uid AND m.status = 'active')` | `docrelay_control`: SELECT (id, name, slug, status, locale) |
| `workspace.memberships` | `tenant_scope` (W01) | ALL / PUBLIC | `workspace_id = scope` | `docrelay_app`: SELECT, INSERT, UPDATE |
| | `membership_self` (W01) | SELECT / `docrelay_control` | `user_id = uid` | `docrelay_control`: SELECT (workspace_id, user_id, role, status) |
| `workspace.creation_requests` (W01) | `creation_request_self_select` | SELECT / `docrelay_control` | `user_id = uid` | `docrelay_control`: SELECT (all columns) |
| | `creation_request_self_insert` | INSERT / `docrelay_control` | WITH CHECK `user_id = uid AND status = 'pending'` | INSERT (id, user_id, idempotency_key, request_hash, created_workspace_id, status, lease_token, lease_until, expires_at) |
| | `creation_request_self_update` | UPDATE / `docrelay_control` | USING `user_id = uid`; WITH CHECK `user_id = uid` | UPDATE (status, status_code, lease_token, lease_until, completed_at) |
| `identity.outbound_messages` (I01-T04) | `outbound_self_insert` | INSERT / `docrelay_control` | WITH CHECK `user_id = uid AND status = 'queued'` | `docrelay_control`: INSERT (all except delivery columns); SELECT (id, user_id, kind, status, created_at) |
| | `outbound_self_select` | SELECT / `docrelay_control` | `user_id = uid` | (above) |
| | `outbound_deliverable` | SELECT, UPDATE / `docrelay_mailer` | USING `status IN ('queued','sending') AND expires_at > now()`; WITH CHECK `status IN ('sending','sent','failed','dead','queued')` | `docrelay_mailer`: SELECT (id, kind, recipient_email, locale, payload, key_version, status, attempt_count, max_attempts, available_at, lease_until, lease_token, expires_at); UPDATE (status, attempt_count, available_at, lease_until, lease_token, last_error_code, sent_at) |

- **No other access.**
  - `docrelay_app` has **no** grant on `creation_requests`, `outbound_messages` or any `identity.*` table.
  - `docrelay_control` and `docrelay_mailer` have **no** grant on any other tenant table, and no
    DELETE anywhere.
  - Purging expired rows belongs to the retention story, through a reviewed job role.
- **Why the control role can't see tenant data:** `tenant_scope` is `TO PUBLIC`, so it also applies to
  the control role. But the control role never has `app.workspace_id`: the interceptor and data source
  refuse it, and `scope` is NULL. So `tenant_scope` never matches, and the only rows it can read are the
  self or directory rows above.
- **Constraints:**
  - `workspace.creation_requests`:
    - `UNIQUE (user_id, idempotency_key)` and `UNIQUE (created_workspace_id)`;
    - `CHECK (status IN ('pending','completed','failed'))`;
    - FK `user_id → identity.users(id)`.
    - `created_workspace_id` has **no** registry FK, because the row exists before the workspace does.
    - The column is deliberately not named `workspace_id`: it is not a tenant key. §9 explains how the
      catalog test treats it.
  - `identity.outbound_messages`:
    - FK `user_id → identity.users(id)`;
    - `CHECK (kind IN ('email_verification','password_reset','email_change'))`;
    - `CHECK (attempt_count >= 0 AND max_attempts > 0)`.
    - There is no `workspace_id` column.

### 4. Membership authorization (unchanged in substance)
- A workspace authorizer calls `IMembershipDirectory`. It runs as `docrelay_control` with `uid` = the
  verified session subject, and reads only `membership_self` and directory rows.
- The authorizer returns `AllowWorkspace(selector)` only for an active membership with the required role
  or assignment. Otherwise it returns `Deny(NotFound)`.
- `AuthorizationBehavior` remains the single `Enter()` call site.
- Handlers re-read their own membership under `tenant_scope` when they need locks (W04).

### 5. Workspace creation: complete idempotent flow
`CreateWorkspaceCommand` implements `IWorkspaceBootstrapRequest`. It is **not** an `IIdempotentCommand`:
the generic, workspace-scoped `IdempotencyBehavior` does not apply, and the request has its own flow:

| Phase | Component | DbContext | Role / connection | Transaction | Policies in effect |
|---|---|---|---|---|---|
| A. Reserve or resolve | `WorkspaceBootstrapAuthorizer` (Workspaces.Infrastructure, behind `IRequestAuthorizer`) | `WorkspaceControlDbContext` (`ModuleDbContext`, **not** a `TenantDbContext`; maps only `creation_requests` and the directory columns; no migrations) | `docrelay_control`, control data source | own control-plane transaction: `uid` = verified actor; commit before phase B | `creation_request_self_*`, `membership_self`, `workspace_member_directory` |
| B. Create | `CreateWorkspaceHandler` | `WorkspacesDbContext` (`TenantDbContext`), plus the F04 `TenantUnitOfWork` for the outbox | `docrelay_app`, `RuntimeDataSource` | one `ExecuteInTenantTransactionAsync`; `app.workspace_id` = the reserved id | `tenant_scope` WITH CHECK on registry, memberships, settings and outbox |
| C. Mark complete | the handler's completion step | `WorkspaceControlDbContext` | `docrelay_control` | a short control-plane transaction | `creation_request_self_update` |

**Phase A, step by step** (the authorizer runs first in the pipeline, after authentication):
1. Require an authenticated business actor whose email is verified, the registration policy and the
   per-user rate limit. Otherwise deny (401 / 403 / 429).
2. Compute `request_hash = IdempotencyFingerprint(operation, "workspaces", canonical body)`.
3. `SELECT … FROM workspace.creation_requests WHERE user_id = uid AND idempotency_key = $key FOR UPDATE`.
   This needs UPDATE rights, which the update policy gives. The lock serializes concurrent requests with
   the same key.
   - **No row:** insert a row in which `created_workspace_id` is a **new server-generated UUIDv7**, plus
     `status = 'pending'`, a fresh `lease_token` and `lease_until = now() + lease`. On a unique violation
     from a concurrent request, roll back and restart step 3 once.
   - **`request_hash` differs:** deny 409 `IDEMPOTENCY_CONFLICT`.
   - **`status = 'completed'`, or the directory shows the actor is an active owner of
     `created_workspace_id`:** this is a replay. Return `AllowWorkspace(created_workspace_id)`, because
     ownership was just verified through `membership_self`. The handler only reads and returns the
     current `WorkspaceView` (201, with the same Location).
   - **`pending` with a live lease held by another request:** deny 409 `OPERATION_IN_PROGRESS`.
   - **`pending` with an expired lease** (the first attempt crashed or rolled back): take over the lease
     with a new `lease_token`. Then continue as a new creation with the **same** `created_workspace_id`.
4. Commit the control-plane transaction. Return `AllowWorkspaceBootstrap(created_workspace_id, lease_token)`.
   - Only an authorizer for an `IWorkspaceBootstrapRequest` may return this decision; a guardrail test
     restricts the call site.
   - `AuthorizationBehavior` checks the request type, then calls `Enter(created_workspace_id)`. That is
     the scope's **only** `Enter`, so the no-switch rule holds.
5. The outcome is passed to the handler through a scoped `WorkspaceBootstrapState`, written only by the
   authorizer. It holds either "replay" or "create", plus the lease token. The handler never re-derives
   it from the request.

This authorizer is the only one that writes, and only to the caller's own `creation_requests` row. That
is deliberate: the reservation must exist before a scope can be chosen.

**Phase B.** One tenant transaction, all rows written through the Workspaces module's own context or the
F04 outbox (§6):
- the registry row with `id = scope`;
- the owner membership, with `user_id` = the verified actor and `role = 'owner'`;
- `workspace.settings` defaults;
- outbox events `WorkspaceCreated` (with the owner user id) and `AuditRequested(workspace.created)`.

Any failure rolls everything back. If the registry PK already exists (a lost race after a lease
takeover), the transaction rolls back and the request is re-resolved through phase A as a replay. Two
workspaces can never be created for one key.

**Phase C.** The step sets `status = 'completed'` and `status_code = 201`, but only
`WHERE lease_token = $token`. If phase C is lost, step 3's directory check still resolves the next retry
as a replay, so correctness does not depend on phase C.

**Properties:**
- **UUIDv7 is kept:** the id is generated once, in phase A, and persisted for replays.
- **Verified actor identity:** `uid` and the owner come from the session, never from the body.
- **Atomic creation:** phase B is a single transaction.
- **Concurrency-safe:** `UNIQUE (user_id, idempotency_key)`, `FOR UPDATE`, the lease token, and the
  registry PK as the final arbiter.
- **No-switch:** exactly one `Enter` per DI scope.
- **No exception to the F02 tenant guard:** every tenant command runs in `WorkspacesDbContext` through
  `TenantScopeInterceptor`. Phase A never touches a tenant context and never sets `app.workspace_id`.
- **The replay window** is 24 h (`expires_at`). Beyond it, the user's existing workspaces are still
  visible in the directory; a new key creates a new workspace, by design.

### 6. Cross-module transaction ownership
- **Atomic in W01:** registry, owner membership and settings are all in the **Workspaces** module, so a
  single `WorkspacesDbContext` writes them atomically.
- **Outbox:** the outbox is the technical `messaging` schema from F04. F04 must provide `TenantUnitOfWork`:
  - it opens **one** connection from `RuntimeDataSource` and **one** transaction;
  - it attaches each participating context with `SetDbConnection` + `UseTransactionAsync`, and the
    interceptor sets `app.workspace_id` on adoption (ADR-013 decision 4);
  - it lets `MessagingDbContext` (BuildingBlocks.Infrastructure) append outbox rows in the same
    transaction.

  This is not cross-module DbContext access: messaging is a building block, not a module.
  - **Feasibility:** the F02 `TenantScopeInterceptor` already handles adopted transactions
    (`TransactionUsed`), and `EfTenantLayerTests` exercises `UseTransactionAsync`.
  - **Not yet tested:** two contexts sharing **one** physical connection. F04's acceptance therefore
    adds a PostgreSQL test with two contexts on one connection and transaction, proving that:
    - the scope is set once and applied on adoption;
    - a rollback removes the rows of both contexts;
    - a context cannot adopt a transaction without a scope;
    - the connection returns to the pool clean, which the pool-reuse suite checks.
- **Audit:** audit records are **not** written by W01 through `AuditDbContext`. W01 emits
  `AuditRequested`, and the Audit module (U01) consumes it through the inbox, deduplicated, and writes its
  own rows. The audit intent is therefore atomic and durable with the creation, and the audit row follows
  at least once.
- **Billing:** see §7.
- **The general rule** for later stories: a module writes only through its own DbContext. Another module
  joins a transaction only through a Contracts port implemented in that module's Infrastructure, attached
  to the same `TenantUnitOfWork`, or through outbox events. No module references another module's
  DbContext or entities. The architecture tests (ADR-012) continue to enforce this.

### 7. Billing separation and fail-closed entitlements
- **W01 creates no subscription or trial.** B01 owns trial provisioning ("14 gün trial seeded price ile
  oluşur", 14-day trial with a seeded price). B01:
  - consumes `WorkspaceCreated` (through the inbox, idempotent per workspace);
  - runs a reconciliation job that provisions trials for workspaces created before B01 was deployed,
    using a seeded immutable trial price and counting existing members as seats;
  - removes the cycle, because W01 never depends on B01. The validator enforces this.
- **ENT-00, the fail-closed entitlement port** (new prerequisite; depends on F03):
  - `IEntitlementQuery` and `EntitlementDecision` in `Billing.Contracts`. These are dependency-free
    types; ADR-012 §2 is clarified so that plain interfaces count as Contracts.
  - Until B01 replaces it, Billing.Infrastructure registers the **default** `NoEntitlementQuery`, which
    answers `None` for every workspace and dimension.
  - Every plan-gated command checks the port inside its transaction. `None` → 409 `PLAN_RESTRICTED`,
    with no side effect.
  - Plan-gated means the API Specification lists `QUOTA_EXCEEDED` or `PLAN_RESTRICTED` for the
    operation: `InviteMember`, `AcceptInvitation`, `CreateCollectionDraft`, `SendCollection`,
    `ReopenCollection`, `CreateBatch`, `RetryBatchItems`, `InitializeUpload`, `CreateCheckout`.
  - The validator derives the list from the specification and requires every owning story to depend on
    ENT-00.
  - **Not gated:** workspace creation, settings, contacts and templates. The owner membership is not
    gated either; B01 counts it as seat 1.

### 8. Pre-workspace Identity email (I01-T04, approved in principle)
- **Table:** `identity.outbound_messages`, with grants and policies as in §3 and no `workspace_id`.
  - Columns: `id` UUIDv7, `user_id`, `kind`, `recipient_email`, `locale`, `payload` (bytea, Data
    Protection-encrypted; it holds the short-lived token material, never stored raw), `key_version`,
    `status` (`queued`, `sending`, `sent`, `failed`, `dead`), `attempt_count`, `max_attempts`,
    `available_at`, `lease_until`, `lease_token`, `last_error_code`, `sent_at`, `expires_at`,
    `created_at`.
- **Writes:** the row is written in the **same control-plane transaction** as the `identity.users` or
  `identity.user_tokens` change. The response stays enumeration-safe.
- **Relay:** the Worker relays through F04's fenced-lease, backoff and DLQ primitives. F04 builds these
  source-agnostic; here they run on the `docrelay_mailer` data source. The worker sends through the
  N01 provider adapter with a separate sender identity.
- **No synthetic workspace.** Audit records use `workspace_id` NULL (SAD §12).

### 9. Catalog invariants (no broad exemption)
`CatalogInvariantTests` is amended (W00 / I01 / W01) as follows:
1. **Exact policy set per table.** Every table any DocRelay role can access must have ENABLE + FORCE RLS
   and **exactly** the policy set listed for it in §3:
   - policy name, PERMISSIVE, command, roles, and the USING / WITH CHECK expressions equal to
     PostgreSQL's deparse of the canonical text.
   - **Tenant tables:** `tenant_scope` only.
   - **The registry:** `tenant_scope` plus `workspace_member_directory`.
   - **`memberships`:** `tenant_scope` plus `membership_self`.

   Any other policy, role, command or expression fails.
2. **No permissive escape hatches:** no `USING (true)`, no `TO PUBLIC` other than `tenant_scope`, and no
   policy on a table outside the allowlist.
3. **Non-tenant tables are listed explicitly:** `workspace.creation_requests` and
   `identity.outbound_messages`. Each is pinned to its exact policies and to exact column-level grants
   (`information_schema.column_privileges`). A new non-tenant table requires an ADR change to the list.
4. **Role isolation:** `docrelay_app` has no privileges on any listed non-tenant table or any
   `identity.*` table; the control roles have no privileges on other tenant tables; and no role has
   TRUNCATE, REFERENCES, TRIGGER or DELETE, except as listed.
5. **Negative fixtures prove each rule fires,** as in ADR-013.

### 10. Required negative security tests
All run on PostgreSQL with synthetic users A and B, as the real roles.

**`creation_requests`:**
- With `uid` = A, B's rows are invisible (0 rows).
- Updating B's row affects 0 rows. Inserting `user_id` = B fails WITH CHECK.
- Without `uid`: 0 rows, and inserts fail.
- Updating `user_id`, `idempotency_key`, `request_hash` or `created_workspace_id` → permission denied.
- DELETE → permission denied.
- `docrelay_app` → permission denied.
- Concurrent same (user, key) → one row. The same key for A and B → independent rows.
- A duplicate `created_workspace_id` is rejected.

**Bootstrap flow (W01):**
- Replay with the same key and payload returns the same workspace and 201.
- A different payload → 409.
- 16 parallel same-key requests → one workspace.
- A crash between phases B and C is still replayed correctly.
- A lease takeover after a rollback reuses the same id and creates one workspace.
- A cannot replay B's key, and cannot become owner of B's reserved id.
- The new workspace is invisible to a non-member: 404 and absent from the directory.
- No second `Enter` happens in the scope.
- No subscription row is written. Plan-gated calls → 409 `PLAN_RESTRICTED` until B01.

**Directory:**
- A sees only A's memberships, and only workspaces with A's **active** membership. Suspended or removed
  memberships hide the workspace.
- Reading `billing_country` or any non-directory column → permission denied.
- The control role reading contacts, collections or messaging tables → permission denied.
- The control data source refuses a preset `app.workspace_id` or `app.user_id`.

**`outbound_messages`:**
- `docrelay_control` inserts only for `uid`, and cannot read `payload`.
- `docrelay_mailer` sees only deliverable rows; cannot insert; cannot change `user_id`, `recipient_email`
  or `payload`; cannot see `sent` or expired rows; and has no access to `identity.users`.
- `docrelay_app` → permission denied.
- Neither a raw token nor an email payload appears in logs.

**Guardrails:**
- the single setter for `app.user_id`;
- the single call site for `AllowWorkspaceBootstrap`;
- control contexts map no `ITenantRow` entity.

### 11. Tracking, approvals and completion evidence for non-baseline items
- **The record:** `docs/backlog/amendment_progress.json` (schemaVersion 1) is the completion record for
  items that are **not** in `stories.csv`. `backlog.py` and `progress.json` are unchanged and keep
  rejecting unknown ids. It holds:
  - `approvedGates`: gate id → `{decision, approvedOn, approvedBy, record}`. It is written **only by the
    owner**; Claude never self-approves. `decision` must point at an ADR whose Status line says Accepted.
  - `completed`: item id → `{evidence, mergedCommit, pr}`.
    - `evidence` must be a file under `docs/evidence/`.
    - `mergedCommit` must be an ancestor of `origin/main`. CI fetches full history.
    - The item's amended dependencies must all be complete: baseline ids in `progress.json`, amendment
      ids in this file, gates approved.
- **What `scripts/check_dependency_plan.py` verifies:**
  - the acyclic graph, and both premise cycles;
  - W00 and ENT-00 ordering;
  - W01 never depending on B01;
  - every plan-gated story depending on ENT-00;
  - gate approvals pointing at an Accepted ADR;
  - completion evidence and merged commits;
  - that `progress.json` does not record F04, W01, I01, K01 or W03 as complete before their amendment
    prerequisites are complete;
  - the **F04 hold**: F04 stays in `progress.json` `blocked` until W00 is verifiably complete in
    `amendment_progress.json`.

## Implementation sequence
1. F03 (PR #7, amended scope) is merged after owner review.
2. The owner accepts this ADR and records `GATE-ADR015`.
3. W00.
4. ENT-00. It is small and can follow W00 in either order.
5. F04 together with F04-T04, including `TenantUnitOfWork` and source-agnostic relay primitives. The owner
   removes the F04 hold after W00 is recorded.
6. F05.
7. I01 together with I01-T04: `docrelay_control`, `docrelay_mailer`, `identity.outbound_messages`.
8. I02.
9. W01: memberships, settings, `creation_requests`, the directory policies and the bootstrap flow; no
   subscription.
10. N01, W02, W03, C01, T01, U01. W03 is gated by ENT-00; U01 consumes `AuditRequested`.
11. B01: trials from `WorkspaceCreated`, plus reconciliation; it replaces `NoEntitlementQuery`.
12. K01 and later stories.

## Consequences
- The amended graph is acyclic, and its approvals and completions are machine-checked in CI.
- Workspaces exist before billing does, and every plan-gated action fails closed until B01.
- **Database Design amendments requested with this acceptance:**
  - `workspace.creation_requests` and `identity.outbound_messages`;
  - the role-specific policies listed in §3;
  - the `docrelay_control` and `docrelay_mailer` roles.
