# ADR-015 — Workspace bootstrap authorization, registry prerequisite (W00) and control-plane access

- **Status:** **Accepted** by the owner on 2026-11-29 (final review of PR #7: "After these changes,
  ADR-015 is approved for acceptance"). Recorded as gate `GATE-ADR015` in
  `docs/backlog/amendment_progress.json`. This is the **mandatory W01 design** required by ADR-013 (owner
  condition 5).
  - The decisions are accepted. **Nothing is implemented by F03.**
  - The 40 PostgreSQL tests in §10 remain **pending** for W00, I01-T04 and W01.
- **Revision history:**
  - **Revision 3:** the W01/B01 split, ENT-00, the replay flow, amendment tracking, exact grants.
  - **Revision 4:** RLS policy-combination correction (`tenant_scope TO docrelay_app` on the registry and
    memberships), separate mailer policies, 38 PostgreSQL tests.
  - **Revision 5:**
    - I01-T04 owns the reusable email-sender abstraction and a provider-neutral integration; no vendor is
      chosen.
    - Corrected claim SQL: the attempt cap is in the candidate SELECT, plus a bounded dead-letter sweep.
    - Mailer tests 39–40.
  - **Amendment A1 (I01-T01, 2026-12-02):** the owner-authorized implementation decisions D1–D9 for the identity
    account grants, the T01/T04 split of `identity.outbound_messages`, and the verification-token lifecycle. See the
    section at the end of this ADR. It adds no new role, privilege class or bypass beyond §2–§3.
  - **Amendment A2 (I01-T01 security review, 2026-12-03):** email-first account activation; the database-enforced
    initial-activation transition; the database time authority; outbound payload binding. It supersedes named parts of
    A1, which stays as the historical record.
  - **Amendment A3 (I01-T01 final readiness, 2026-12-03):** verification reissue abuse resistance (registration never
    replaces a valid token; persistent per-account issuance cap), the scoped OpenAPI compatibility exception CR-I01-05,
    the timing review, and the T04 and consent handoffs. It supersedes named statements of A2.
  - **Amendment A4 (I01-T01 architecture remediation, 2026-12-03; unmerged):** owner decisions Q1–Q7. Use cases move
    to Application behind narrow ports. Explicit activation replaces inferred activation (refines D8). A dedicated
    verification service replaces the token provider (refines D6); the policy re-check moves to the persistence
    boundary. A control-plane transaction executor is added; persistence becomes EF Core-first; the migration SQL is
    frozen. There is no schema, grant, contract or behaviour change. It supersedes the named A1/A3.2 statements.
  - **Amendment A5 (I01-T02, 2026-12-07):** terms acceptance and optional marketing consent at account completion:
    the `VerifyEmailRequest` consent fields, the append-only `identity.consent_records` table with an INSERT-only
    grant, and default-closed published document versions. It resolves the A2.6/A3.6 consent handoff as a mechanism;
    the legal texts and decisions stay open.
  - **Amendment A9 (W01, owner-approved 2026-12-09):** the W01 implementation decisions D-1…D-23 (design revision 2,
    commit `f0b7745`, base `a6a117f`): the directory list contract (CR-W01-01), unconfigured settings, the bootstrap
    refinements R1–R8, the bootstrap request's own transaction boundaries (an ADR-014 A1 exception), the split of
    §10.37, the pre-U01 audit fate and the portal decisions. See the section at the end of this ADR.
  - **Amendment A10 (B01, owner-approved 2026-12-20):** reconciliation of pre-B01 workspaces moves from B01 to a gate
    before the first deployment outside development (`RECON-01`). It supersedes §7's reconciliation-job bullet and, in
    part, A9.6's "stays mandatory" sentence. See the section at the end of this ADR.
  - **Superseded in part by ADR-023 (W02, owner-accepted 2026-12-19):** §3's W02 grant row (narrowed: no billing country,
    verification or currency), A9.2 D-3's `SettingsView.retentionDays` (now nullable, CR-W02-01) and A9 **D-23**'s "W02
    must keep this composition" (the workspace tag now binds the membership id as well).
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
  - `AddRegistryTableSecurity` (ENABLE + FORCE RLS, `tenant_scope` on `id`), with the policy
    **`TO docrelay_app`**, not `TO PUBLIC` (§3). The helper gets an explicit role argument, used only for
    the two shared tables. Every other tenant table keeps ADR-013's `TO PUBLIC` form unchanged;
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
  - a probe FK rejects an unknown workspace;
  - the policy's `polroles` is exactly `{docrelay_app}`.

  Registry rows for tests are seeded only through the test container's administrator connection (test
  fixtures only). With `tenant_scope TO docrelay_app` and FORCE RLS, no other role, including the
  migrator owner, can read or write registry rows.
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
**Notation:**
- `scope` = `NULLIF(current_setting('app.workspace_id', true), '')::uuid`
- `uid` = `NULLIF(current_setting('app.user_id', true), '')::uuid`

Every table below has ENABLE + FORCE RLS. All policies are PERMISSIVE. No policy uses `USING (true)`.
`PUBLIC` has no grants anywhere.

#### Why `tenant_scope` is role-restricted on two tables
- **The flaw (owner review):** PostgreSQL combines every PERMISSIVE policy that applies to the current
  role, for the command being run, with OR. A `tenant_scope … TO PUBLIC` policy applies to *every* role,
  including `docrelay_control`. If a control connection set `app.workspace_id` (through SQL injection, a
  bug, or a stolen credential), `tenant_scope` would match. The control role would then see the whole
  workspace row and all memberships of that workspace, bypassing `membership_self` and
  `workspace_member_directory`. Column grants would still limit columns, but not rows.
- **Why application behavior is not enough:** "the interceptor never sets it" is application behavior,
  not a database boundary.
- **Correction:** on `workspace.workspaces` and `workspace.memberships`, the only tables where a non-tenant
  role holds privileges, `tenant_scope` is created **`TO docrelay_app`**. The control role is then
  subject **only** to its own user-scoped SELECT policies, whatever settings it sets.
- **Every other tenant table is unchanged:** ADR-013 `tenant_scope … TO PUBLIC`. This is safe because
  no role other than `docrelay_app` holds any privilege on them, which the catalog test asserts (§9
  rule 4). Without a privilege, the policy is never reached.

| Table | Policy | Command | Roles | USING | WITH CHECK |
|---|---|---|---|---|---|
| `workspace.workspaces` | `tenant_scope` (W00) | ALL | `docrelay_app` | `id = scope` | `id = scope` |
| | `workspace_member_directory` (W01) | SELECT | `docrelay_control` | `EXISTS (SELECT 1 FROM workspace.memberships m WHERE m.workspace_id = workspaces.id AND m.user_id = uid AND m.status = 'active')` | n/a |
| `workspace.memberships` | `tenant_scope` (W01) | ALL | `docrelay_app` | `workspace_id = scope` | `workspace_id = scope` |
| | `membership_self` (W01) | SELECT | `docrelay_control` | `user_id = uid` | n/a |
| `workspace.creation_requests` (W01) | `creation_request_self_select` | SELECT | `docrelay_control` | `user_id = uid` | n/a |
| | `creation_request_self_insert` | INSERT | `docrelay_control` | n/a | `user_id = uid AND status = 'pending'` |
| | `creation_request_self_update` | UPDATE | `docrelay_control` | `user_id = uid` | `user_id = uid AND status IN ('pending','completed','failed')` |
| `identity.outbound_messages` (I01-T04) | `outbound_self_insert` | INSERT | `docrelay_control` | n/a | `user_id = uid AND status = 'queued' AND attempt_count = 0` |
| | `outbound_self_select` | SELECT | `docrelay_control` | `user_id = uid` | n/a |
| | `outbound_mailer_select` | SELECT | `docrelay_mailer` | `status IN ('queued','sending') AND expires_at > now()` | n/a |
| | `outbound_mailer_update` | UPDATE | `docrelay_mailer` | `status IN ('queued','sending') AND expires_at > now()` | `status IN ('queued','sending','sent','dead')` |
| | `outbound_mailer_terminal_select` (A7.6) | SELECT | `docrelay_mailer` | `status IN ('sent','dead') AND expires_at > now()` | n/a |

**Notes on the policies:**
- **The directory subquery** on `workspace.memberships` runs with the invoking role's own policies, so for
  `docrelay_control` it sees only `membership_self` rows. There is no policy recursion: the membership
  policies do not reference the registry.
- **UPDATE also needs SELECT visibility.** UPDATE statements with a WHERE clause read rows under the
  role's SELECT policies as well, so each UPDATE policy is paired with a SELECT policy that has the same
  USING.
- **Mailer completion statements have no RETURNING.** A row updated to `sent` or `dead` intentionally
  falls outside `outbound_mailer_select`.
  **Superseded by Amendment A7.6:** that is not sufficient. A WHERE clause makes PostgreSQL check the new row
  against the mailer's SELECT policies, so `outbound_mailer_terminal_select` admits unexpired terminal rows.

**Grants** (column-level where shown; nothing else):

| Role | Object | Privileges |
|---|---|---|
| `docrelay_app` | `workspace.workspaces` | SELECT (W00); INSERT (W01); UPDATE (name, locale, time_zone, billing_country, country_verified_at, currency, version, updated_at) (W02) |
| `docrelay_app` | `workspace.memberships` | SELECT, INSERT, UPDATE (role, status, can_download, version, updated_at) |
| `docrelay_control` | `workspace.workspaces` | SELECT (id, name, slug, status, locale) |
| `docrelay_control` | `workspace.memberships` | SELECT (workspace_id, user_id, role, status) |
| `docrelay_control` | `workspace.creation_requests` | SELECT (all); INSERT (id, user_id, idempotency_key, request_hash, created_workspace_id, status, lease_token, lease_until, expires_at); UPDATE (status, status_code, lease_token, lease_until, completed_at) |
| `docrelay_control` | `identity.outbound_messages` | INSERT (id, user_id, kind, recipient_email, locale, payload, key_version, status, attempt_count, max_attempts, available_at, expires_at); SELECT (id, user_id, kind, status, created_at) |
| `docrelay_mailer` | `identity.outbound_messages` | SELECT (id, kind, recipient_email, locale, payload, key_version, status, attempt_count, max_attempts, available_at, lease_until, lease_token, expires_at); UPDATE (status, attempt_count, available_at, lease_until, lease_token, last_error_code, sent_at) |

- `docrelay_app` has **no** privilege on `creation_requests`, `outbound_messages` or any `identity.*`
  table.
- `docrelay_control` and `docrelay_mailer` have **no** privilege on any other table, and no DELETE,
  TRUNCATE, REFERENCES or TRIGGER anywhere.
- Purging expired rows belongs to the retention story, through a reviewed job role.
- **No role** has BYPASSRLS, and no new role does either (ADR-013 attributes).

**Constraints:**
- `workspace.creation_requests`:
  - `UNIQUE (user_id, idempotency_key)` and `UNIQUE (created_workspace_id)`;
  - `CHECK (status IN ('pending','completed','failed'))`;
  - FK `user_id → identity.users(id)`.
  - `created_workspace_id` has **no** registry FK, because the row exists before the workspace does. It
    is deliberately not named `workspace_id`, because it is not a tenant key (§9).
- `identity.outbound_messages`:
  - FK `user_id → identity.users(id)`;
  - `CHECK (kind IN ('email_verification','password_reset','email_change'))`;
  - `CHECK (status IN ('queued','sending','sent','dead'))`;
  - `CHECK (attempt_count >= 0 AND max_attempts > 0 AND attempt_count <= max_attempts)`;
  - `CHECK (status <> 'sending' OR (lease_token IS NOT NULL AND lease_until IS NOT NULL))`;
  - `CHECK (status <> 'queued' OR attempt_count < max_attempts)`.
  - There is no `workspace_id` column.

#### Mailer lease protocol (`docrelay_mailer`; every statement is parameterized)
**Invariant (CHECK):** `status <> 'queued' OR attempt_count < max_attempts`. A queued message always has an
attempt left. Only a `sending` row whose lease expired on its last attempt can be exhausted, so only those
rows need a dead-letter sweep.

1. **Dead-letter sweep**, which runs first in each relay cycle and is bounded:
   ```sql
   UPDATE identity.outbound_messages
   SET status = 'dead', lease_token = NULL, lease_until = NULL, last_error_code = 'attempts_exhausted'
   WHERE id IN (
     SELECT id FROM identity.outbound_messages
     WHERE status = 'sending' AND lease_until < now() AND attempt_count >= max_attempts
     ORDER BY lease_until, id
     LIMIT $sweep_batch
     FOR UPDATE SKIP LOCKED);
   ```
2. **Claim.** The attempt cap is part of the **candidate SELECT**, so an exhausted row is never a candidate
   and can never occupy the `LIMIT 1` slot ahead of an eligible message:
   ```sql
   UPDATE identity.outbound_messages
   SET status = 'sending', lease_token = $token, lease_until = now() + $lease,
       attempt_count = attempt_count + 1
   WHERE id = (
     SELECT id FROM identity.outbound_messages
     WHERE attempt_count < max_attempts
       AND ((status = 'queued' AND available_at <= now())
         OR (status = 'sending' AND lease_until < now()))
     ORDER BY available_at, id
     LIMIT 1
     FOR UPDATE SKIP LOCKED)
   RETURNING id, kind, recipient_email, locale, payload, key_version, attempt_count;
   ```
   - The returned row is `sending` and unexpired, so `outbound_mailer_select` can see it.
   - **No starvation:**
     - exhausted rows are excluded by the candidate predicate, not filtered after locking;
     - the sweep is bounded and uses `SKIP LOCKED`, so it never blocks claims;
     - partial indexes `(available_at, id) WHERE status = 'queued'` and
       `(lease_until, id) WHERE status = 'sending'` keep both scans selective.
3. **Completion:**
   ```sql
   UPDATE … SET status = 'sent', sent_at = now(), lease_token = NULL, lease_until = NULL
   WHERE id = $id AND lease_token = $token AND status = 'sending';
   ```
   - One affected row means it is fenced and done.
   - Zero rows means the lease was lost (re-claimed or swept) or the message expired. The worker records
     this and does not resend.
   - There is no RETURNING, because the completed row is intentionally invisible afterwards. **Amended by A7.6:** the
     completed row stays readable by the mailer until it expires (the fenced WHERE needs it) and cannot be updated.
4. **Retry** (a transient failure with an attempt left):
   ```sql
   UPDATE … SET status = 'queued', available_at = now() + $backoff, lease_token = NULL, lease_until = NULL,
               last_error_code = $code
   WHERE id = $id AND lease_token = $token AND status = 'sending' AND attempt_count < max_attempts;
   ```
5. **Dead letter on the worker's own lease** (a permanent failure, or a transient failure on the last
   attempt):
   ```sql
   UPDATE … SET status = 'dead', lease_token = NULL, lease_until = NULL, last_error_code = $code
   WHERE id = $id AND lease_token = $token AND status = 'sending';
   ```
6. **Expiry:** once `expires_at <= now()`, a row is invisible to the mailer and cannot be updated by it,
   so an expired verification token can never be sent. The retention story purges such rows.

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
    `status` (`queued`, `sending`, `sent`, `dead`; retries go back to `queued`), `attempt_count`, `max_attempts`,
    `available_at`, `lease_until`, `lease_token`, `last_error_code`, `sent_at`, `expires_at`,
    `created_at`.
- **Writes:** the row is written in the **same control-plane transaction** as the `identity.users` or
  `identity.user_tokens` change. The response stays enumeration-safe.
- **Relay:** the Worker relays through F04's fenced-lease, backoff and DLQ primitives. F04 builds these
  source-agnostic; here they run on the `docrelay_mailer` data source, using the lease protocol in §3.
- **Email sending is owned by I01-T04, not N01** (revision 5). I01-T04 builds the **initial reusable
  email-sender abstraction**: an `IEmailSender` port plus `EmailMessage` / `SendOutcome` types in
  BuildingBlocks.Infrastructure, and its testable provider integration:
  - **A provider-neutral transport:** an SMTP submission adapter with implicit TLS or STARTTLS on 465 /
    587, configured from settings and a secret store, with a timeout and a bounded message size. It has
    three distinct outcomes: `Accepted`, `TransientFailure` and `PermanentFailure`. An ambiguous timeout
    counts as transient, and the lease and attempt cap bound resends.
  - **The adapter contract test suite** (`EmailSenderContractTests`) runs against a disposable local SMTP
    test server in Testcontainers. Every future adapter must pass it.
  - **No vendor is chosen here.** The SMTP library (the BCL client or a reviewed package) and the test
    SMTP image are dependency choices for I01-T04's own review, under the ADR-012 rule against silent
    dependencies. The production provider account and sender domain (SPF/DKIM/DMARC) are an owner and
    deployment decision with D-01.
  - **Fail-closed default:** until a provider is configured, the Worker registers `DisabledEmailSender`.
    Messages stay `queued` and nothing is sent or logged.
  - **N01 reuses and extends** the same port, for tenant notifications, sender identity, suppression and
    bounce webhooks (**amended by A13:** sender identity belongs to V05, suppression and bounce webhooks to N03).
    N01 already depends on I01-T04 through W01 → I02 → I01, so there is no new edge and no
    cycle. The validator asserts N01 → I01-T04 and that I01-T04 never depends on N01.
- **No synthetic workspace.** Audit records use `workspace_id` NULL (SAD §12).

### 9. Catalog invariants: the narrowly scoped ADR-013 amendment
ADR-013 decision 2 requires that every RLS table has exactly one policy, `tenant_scope`, PERMISSIVE,
FOR ALL, TO PUBLIC. This ADR amends that rule for **exactly** the tables below, and nothing else. W00,
W01 and I01-T04 extend `CatalogInvariantTests` accordingly.

1. **Tenant tables (unchanged):** exactly `tenant_scope`, PERMISSIVE, ALL, `TO PUBLIC`, with ADR-013's
   canonical deparse.
2. **The shared tables** `workspace.workspaces` and `workspace.memberships`: exactly two policies.
   - `tenant_scope`: PERMISSIVE, ALL, `polroles = {docrelay_app}`, the canonical expression.
   - The table's one control policy from §3: PERMISSIVE, SELECT, `polroles = {docrelay_control}`, with the
     exact deparse.
   - `TO PUBLIC` on these tables **fails** the test.
3. **The listed non-tenant tables** `workspace.creation_requests` and `identity.outbound_messages`:
   exactly the policy set in §3 (name, command, roles, USING and WITH CHECK deparse).
4. **Role-reachability rule** (this rule catches the class of bug fixed in revision 4):
   - For every role R other than the owner, and every table where R holds any privilege, each policy
     that applies to R (`polroles` contains R or PUBLIC) must be on the §3 allowlist for R.
   - In particular, no `TO PUBLIC` policy may exist on a table where a non-tenant role (`docrelay_control`,
     `docrelay_mailer`) holds a privilege.
   - Grants are compared with `information_schema.role_table_grants` and `column_privileges` against §3
     exactly.
5. **General rules:** no `USING (true)`; no RESTRICTIVE policies unless listed; no policy on an unlisted
   table; no role with BYPASSRLS, SUPERUSER or CREATEROLE among DocRelay roles; PUBLIC has no privileges.
6. **Negative fixtures** prove that each rule fires. Among them:
   - a probe table with `tenant_scope TO PUBLIC` **plus** a control-role grant must fail rule 4;
   - a mailer policy that combines SELECT and UPDATE in one `FOR ALL` must fail rule 3.

ADR-013's F02 suites (`CatalogInvariantTests`, `TenantIsolationTests`, `FailClosedTests`,
`ConnectionPoolReuseTests`, `RoleDriftTests`) stay unchanged and must keep passing. Their probe schema
keeps `TO PUBLIC`.

### 10. Required PostgreSQL security tests (mandatory acceptance; all 40 PENDING)
**Status:** all 40 tests are **pending**. They are acceptance requirements of their owning stories (table
below) and are not implemented or run by F03. An owning item cannot be recorded as complete unless its
evidence cites each test it owns.

**How they run:**
- On real PostgreSQL (Testcontainers), connecting with the **real role credentials** that
  `bootstrap-roles.sql` creates (`docrelay_app`, `docrelay_control`, `docrelay_mailer`). There is no
  superuser and no `SET ROLE`.
- With synthetic users A and B and workspaces WA and WB, where A is an active member of WA only and B of
  WB only.
- **Settings are set directly with `set_config`** in raw SQL, bypassing the interceptors, to simulate SQL
  injection or a stolen credential.
- Each item is a separate named test.
- **Ownership:** each test belongs to the first item that can run it, because the control and mailer
  roles only exist after I01:

  | Item | Tests |
  |---|---|
  | **W00** | 5 (registry part), 11, 12, 14 (registry part) |
  | **I01-T04** | 20–28 and 39–40 |
  | **W01** | 1–19 and 29–38, including the membership parts of 5 and 14 |

- **Enforcement:** an item's completion evidence must cite each owned test as `§10.N`.
  `scripts/check_dependency_plan.py` rejects a completion record whose evidence does not.

**W00 / W01: the control role cannot use `app.workspace_id`**
1. As `docrelay_control` with `app.workspace_id = WB` and `app.user_id = A`:
   - registry SELECT returns only WA;
   - membership SELECT returns only A's rows;
   - no WB row appears.
2. As `docrelay_control` with `app.workspace_id = WB` and no `app.user_id`: registry and membership
   SELECT return 0 rows.
3. As `docrelay_control`:
   - INSERT, UPDATE or DELETE on the registry or memberships → permission denied, with or without
     `app.workspace_id`;
   - reading a non-directory column (`billing_country`, `can_download`) → permission denied.
4. As `docrelay_control` with `app.workspace_id = WA`, for each tenant table (contacts, collections,
   messaging and the rest, as created): permission denied, because the role holds no grant.
5. `pg_policies` shows `tenant_scope` on registry and memberships with roles exactly `{docrelay_app}`.

**User-scoped discovery**
6. As control with `uid = A`: the directory lists WA only.
7. After A's membership is set to `suspended` or `removed` (by `docrelay_app` in WA's scope), WA
   disappears from A's directory.
8. As control with `uid = B`: A's memberships and WA are invisible.
9. As control with no `uid`: 0 rows.
10. As control with `uid = A`: the directory subquery cannot reveal WB's existence (`count(*)` is 1).

**Normal tenant runtime behavior (F02 preserved)**
11. As `docrelay_app` with scope WA: only WA's registry row and WA's memberships are visible; INSERT
    with `workspace_id = WB` fails WITH CHECK.
    - **W00 (merged, PR #8)** covered the visibility half and the privilege denial: with SELECT only, a
      registry INSERT fails with 42501.
    - **The INSERT / WITH CHECK half is a mandatory W01 acceptance requirement.** W01 grants runtime INSERT
      on the registry and memberships. Its evidence must cite this test as `§10.11 WITH CHECK`, which the
      validator enforces.
12. As `docrelay_app` without a scope: 0 rows.
13. As `docrelay_app` with `app.user_id = A` and no scope: 0 rows. The control policies do not apply to
    the runtime role.
14. The pooled connection reuse sequence (A → B → no scope) is repeated on the registry and memberships,
    following `ConnectionPoolReuseTests`.

**`creation_requests` (W01)**
15. As control with `uid = A`:
    - B's rows are invisible;
    - an UPDATE of B's row affects 0 rows;
    - an INSERT with `user_id = B` fails WITH CHECK;
    - an INSERT with `status = 'completed'` fails WITH CHECK.
16. As control with `uid = A` and `app.workspace_id = WB`: the same results as test 15 (no effect).
17. Updating `user_id`, `idempotency_key`, `request_hash` or `created_workspace_id` → permission denied.
    DELETE → permission denied.
18. As `docrelay_app` and as `docrelay_mailer`: any access → permission denied.
19. Concurrent same (user, key) inserts → one row. The same key for A and B → independent rows. A
    duplicate `created_workspace_id` → rejected.

**`outbound_messages` and the mailer (I01-T04)**
20. **Claim:** two concurrent mailer connections running the claim statement get **different** rows
    (`SKIP LOCKED`). Each claimed row has `status = 'sending'`, its own `lease_token`, and
    `attempt_count` incremented.
21. **Completion** (**amended by A7.7**)**:** with the right token it affects 1 row, and the row becomes invisible to the mailer.
    With a stale token it affects 0 rows. Completing an already `sent` row affects 0 rows.
22. **Lease expiry:** after `lease_until` passes, a second mailer can re-claim the row with a new token,
    and the first worker's completion then affects 0 rows (fencing).
23. **Message expiry:** a row with `expires_at <= now()` cannot be claimed, selected or updated. A row
    expiring during `sending` can no longer be completed.
24. **Retry and dead letter:**
    - A retry with the right token moves the row back to `queued`, with a later `available_at`.
    - A retry or dead-letter update with a **stale** token affects 0 rows.
    - On the last attempt, the retry statement affects 0 rows and the fenced dead-letter update succeeds.
    - A queued row with `attempt_count = max_attempts` is rejected by the CHECK constraint.
    - `dead` and `sent` rows are invisible. (**Amended by A7.7:** final, and visible to the mailer only until
      `expires_at`.)
25. **Denied columns and commands:**
    - UPDATE of `payload`, `recipient_email`, `user_id`, `kind` or `expires_at` → permission denied;
    - INSERT and DELETE → permission denied;
    - SELECT of `user_id` or `created_at` → permission denied (not granted to the mailer);
    - any access to `identity.users` or any `workspace.*` / tenant table → permission denied.
26. **Settings have no effect:** a mailer that sets `app.user_id` or `app.workspace_id` sees the same
    rows as without them.
27. **Control role on outbound messages:**
    - with `uid = A`, it inserts only for A;
    - it cannot SELECT `payload`;
    - it cannot see B's rows, even with `app.workspace_id` set;
    - it cannot UPDATE.
28. `docrelay_app` → permission denied. No raw token or payload appears in logs (a log-capture
    assertion).

**Mailer exhaustion and starvation (I01-T04, revision 5)**

39. **Exhausted rows never win the claim slot.** Setup: 50 `sending` rows with expired leases and
    `attempt_count = max_attempts`, ordered ahead of one eligible `queued` row.
    - A single claim returns the eligible row.
    - No exhausted row is ever returned by the claim.
40. **The dead-letter sweep.**
    - It moves expired, exhausted rows to `dead` in batches of at most `$sweep_batch`.
    - It skips rows locked by a concurrent claim (`SKIP LOCKED`).
    - It never touches a row whose lease is still live, or that still has an attempt left.
    - Afterwards, the original worker's completion with its stale token affects 0 rows.

**Bootstrap flow and guardrails (W01)**
29. Replay with the same key and payload → the same workspace and 201. A different payload → 409.
30. 16 parallel same-key requests → one workspace.
31. A crash between phases B and C is still replayed correctly.
32. A lease takeover after a rollback reuses the same id and creates one workspace.
33. A cannot replay B's key or become owner of B's reserved id.
34. A non-member gets 404 for the new workspace, and it is absent from their directory.
35. There is no second `Enter`.
36. No subscription row is written.
37. Plan-gated calls → 409 `PLAN_RESTRICTED` until B01.
38. **Guardrails:** a single setter for `app.user_id`; a single call site for `AllowWorkspaceBootstrap`;
    control and mailer contexts map no `ITenantRow` entity; the control and mailer data sources refuse a
    preset `app.workspace_id` or `app.user_id` at connection open (defense in depth; tests 1–2 prove the
    database holds without it).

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

## Implementation notes (post-merge records)
- **W00 merged:** PR #8, merge commit `0385eae7ada5d661800cfaf9cd7ea49fe17363e4`, 2026-11-29. Evidence is in
  `docs/evidence/W00.md`, and completion is recorded in `docs/backlog/amendment_progress.json`, verified by
  `scripts/check_dependency_plan.py`.
- **PostgreSQL compatibility floor: ≥ 17.** The registry's UUIDv7 CHECK uses `uuid_extract_version()`,
  available from PostgreSQL 17.
  - This raises the earlier "16+" floor (ADR-013, bootstrap `REVOKE … GRANTED BY`; reference DDL header).
  - D-01 must choose 17 or 18; 16 is no longer supported.
  - The local and test image stays `postgres:17.8-alpine`.
- **F04 requirement:** the registry-FK catalog check added in W00 asserts the FK's column and target. F04
  must extend it to also require **`ON DELETE RESTRICT`** (`pg_constraint.confdeltype = 'r'`) for every
  `messaging.*` registry FK, with a negative fixture. F04's completion evidence must state this, which the
  validator enforces.
- **Claim SQL note for I01-T04 (found in F04):** implement the mailer dead-letter sweep, and any other
  `LIMIT … FOR UPDATE SKIP LOCKED` claim, as a **locking CTE** (`WITH c AS (SELECT … LIMIT n FOR UPDATE SKIP LOCKED) UPDATE … FROM c`).
  The `WHERE id IN (SELECT … LIMIT n FOR UPDATE SKIP LOCKED)` form can be planned so that it claims more
  than `n` rows. F04's test Q24 caught exactly that (ADR-016 §4.2).
- **F04 hold released:** `blocked.F04` was removed from `progress.json` only after W00's completion
  verified. It becomes effective on `main` only once the administrative PR that removes it merges.

## Consequences
- The amended graph is acyclic, and its approvals and completions are machine-checked in CI.
- Workspaces exist before billing does, and every plan-gated action fails closed until B01.
- **Database Design amendments requested with this acceptance:**
  - `workspace.creation_requests` and `identity.outbound_messages`;
  - the role-specific policies listed in §3;
  - the `docrelay_control` and `docrelay_mailer` roles.

## Amendment A1 — I01-T01 implementation decisions (owner-authorized 2026-12-02)
> **Partly superseded by Amendment A2 (2026-12-03):**
> - the `identity.users` INSERT and UPDATE rows of the A1.1 grant matrix;
> - the registration request with password and display name;
> - the application-clock token timing (A1.3);
> - payload contract v1 (A1.4);
> - the open pre-hijacking item (A1.5), now resolved.
>
> Everything else in A1 stands.
**Status:** owner-authorized decisions D1–D9 for I01-T01 (owner messages of 2026-12-02), implemented in the I01-T01
draft PR and subject to the owner's review of that PR. They refine §2, §3 and §8 for the identity tables; nothing
above is rewritten. Evidence: `docs/evidence/I01-T01.md`.

**A1.1 Global Identity account tables (D1).**
- **No RLS on `identity.users` and `identity.user_tokens`:** they are global accounts, not tenant entities, and
  carry no policy at all. The catalog test asserts this.
- **The boundary is exact column grants to `docrelay_control`:**
  - nothing at table level, no DELETE, no TRUNCATE, nothing for PUBLIC or `docrelay_app`;
  - `docrelay_app` also loses USAGE on the `identity` schema.
- **Grant matrix:**

| Table | Privilege | Columns | Serves |
|---|---|---|---|
| `identity.users` | SELECT | id, user_name, normalized_user_name, email, normalized_email, email_confirmed, security_stamp, concurrency_stamp, locale | uniqueness validation, resend lookup, verification |
| `identity.users` | INSERT | id, user_name, normalized_user_name, email, normalized_email, email_confirmed, password_hash, security_stamp, concurrency_stamp, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, display_name, locale, time_zone | account creation (`created_at` defaults; `lockout_end` and `phone_number` stay NULL) |
| `identity.users` | UPDATE | email_confirmed, security_stamp, concurrency_stamp | the confirmation transition only |
| `identity.user_tokens` | SELECT, INSERT | user_id, login_provider, name, value | the persistent verification-token state |
| `identity.user_tokens` | UPDATE | value | token replacement and consumption (no DELETE) |
| `identity.outbound_messages` | INSERT / SELECT | exactly §3 | producer |

- **Never granted:** `password_hash` SELECT, and any update of credentials or personal data. Registration cannot
  overwrite an existing account.
- **`app.user_id`:** set transaction-locally, with a bind parameter, only by `ControlPlaneUnitOfWork` at the start of
  a control-plane transaction (architecture guardrail). This is the §2 "single setter".
  - The value comes from `ControlPlaneScope.EnterUser` (named so it cannot be confused with the workspace scope's
    `Enter` guardrail).
  - It is entered only by the reviewed Identity commands: registration's server-generated UUIDv7, or resend's
    server-side lookup.
  - Verification needs no user scope, because it writes no outbound row.
- **Residual risk:** a compromised `docrelay_control` credential, or SQL injection on it, could:
  - read every account's email, normalized names, stamps, locale, confirmation state and token **digests** (never
    password hashes or raw tokens; **since A8 also password hashes and session/stamp hashes** — see A8.2);
  - create accounts;
  - replace a verification-token state, which invalidates a pending verification;
  - **mark an email confirmed directly**;
  - queue an outbound row for any user and recipient address. Its payload cannot be forged without the Data
    Protection key ring, so the relay can only dead-letter it.

  It reaches no tenant table (catalog reach rule). Mitigations are parameterized SQL, the single setter, per-role
  credentials, exact column grants and no DELETE.
- **I02 review (required before sign-in):**
  - password verification needs a reviewed `password_hash` read path;
  - lockout needs `access_failed_count` / `lockout_end` updates;
  - sessions need `identity.sessions`.

  Each is a separate privilege decision. None of them is granted here.
  **Decided by Amendment A8 (I02):** the password read path and `identity.sessions` are granted (A8.2); no lockout
  columns are granted (the account quotas of A8.3 are the temporary lockout).

**A1.2 `identity.outbound_messages` ownership split (D2).**
- **Brought forward into I01-T01:**
  - the complete §3/§8 table: all columns, the six CHECKs, the users FK `ON DELETE RESTRICT`, a UUIDv7 id CHECK
    and both partial claim indexes;
  - ENABLE + FORCE RLS with exactly the four §3 policies;
  - the `docrelay_mailer` role in `infra/db/bootstrap-roles.sql`, with the same restrictions as `docrelay_app`;
  - the exact column grants of both roles;
  - the catalog rule 3/4 checks, with negative fixtures, including the §9.6 "mailer FOR ALL" fixture.
- **Types chosen where §8 lists no type** (recorded here, reviewable):
  - `kind` and `status`: `varchar(48)` (the enum convention);
  - `recipient_email`: `varchar(256)`;
  - `locale`: `varchar(10)`;
  - `key_version`: `integer`;
  - `last_error_code`: `varchar(64)`;
  - timestamps `timestamptz`, with `status` defaulting to `'queued'`, `attempt_count` to 0, and `available_at` /
    `created_at` to `now()`.
- **Migration:** the Identity module migration `IdentityAccounts` creates `users`, `user_tokens` and
  `outbound_messages`, its policies and grants, and the schema-USAGE change. The Migrator runs Identity first,
  before Workspaces. It is additive.
- **T01 owns the producer:** one parameterized INSERT of the control role's columns, without RETURNING, in the same
  control-plane transaction as the account/token change. `available_at` and `expires_at` come from the database
  clock.
- **I01-T04 still owns:**
  - the mailer data source and Worker integration;
  - claim, fenced lease, retry, the dead-letter sweep (as a locking CTE) and DLQ;
  - `IEmailSender`, the SMTP adapter, `DisabledEmailSender` and `EmailSenderContractTests`;
  - mailer credentials provisioning;
  - the complete §10.20–28 and §10.39–40 evidence.

  I01-T01 runs the producer-side parts of §10.27/§10.28 only, and I01-T04 is not complete.

**A1.3 Verification lifecycle (D3, D5, D6).**
- **Token:**
  - base64url(user id ‖ 32 random bytes), 64 characters, inside TokenRequest's 16–512 bound;
  - the user id is not secret; the random part carries the strength.
- **State:**
  - one `user_tokens` row `(user_id, 'DocRelay', 'EmailVerification')` per account;
  - its value is `v1.{keyVersion}.{issuedMs}.{expiresMs}.{a|c}.{HMAC-SHA256}`;
  - the HMAC covers a domain label, the purpose, user, key version, issue time, expiry and the secret. Only the
    digest is persisted.
- **Issue and replacement:** issuing replaces the state, so only the newest token validates.
- **Consumption:**
  - the account row is locked, then the token row;
  - the digest is compared in constant time and the expiry checked against the application clock;
  - a conditional UPDATE then sets the consumed state, and email confirmation follows in the same transaction;
  - the account update also checks the concurrency stamp, so exactly one concurrent confirmation succeeds;
  - the security stamp is rotated on confirmation.
- **Integration:** an `IUserTwoFactorTokenProvider` registered as Identity's email-confirmation provider. It accepts
  only the email-confirmation purpose.
- **Errors:**
  - every invalid, expired, replayed, wrong-purpose or unknown-account token gets **400 VALIDATION_FAILED**, field
    `token`, code `INVALID` (the operation's committed contract);
  - unavailable cryptography gets 503 SERVICE_UNAVAILABLE.
- **Defaults (configurable, validated):** token lifetime 24 h; resend cooldown 60 s (persistent issue time under the
  account lock); `max_attempts` 8 (proposed, for I01-T04 review).

**A1.4 Defaults and infrastructure (D4, D7, D8, D9).**
- **Time zone:** a new account's `time_zone` is `UTC`, never derived from locale, IP or geography. The explicit
  locale is stored.
- **Email addresses:** ASCII only, as the contract's `format: email` defines. Identity's NFC + upper-invariant
  normalization folds some non-ASCII letters (long `ſ`, the Kelvin sign) onto ASCII, which would let one address
  occupy another's unique `normalized_email`.
- **Rate limits:** the built-in ASP.NET Core rate limiter, fixed window per client address with zero queue:
  - Register 5 per 15 min, VerifyEmail 10 per min, ResendVerification 5 per 15 min, GetBusinessCsrf 30 per min;
  - 429 RATE_LIMITED with Retry-After;
  - IPv6 grouped by /64;
  - forwarded headers trusted only from configured proxies, and switched off when none is configured (the framework
    would otherwise trust every source);
  - process-local, not a global multi-replica quota (T03).
- **Store:** ASP.NET Core Identity's `UserManager`, password hasher, validators, normalizer and token-provider
  abstraction, on a narrow `UserStoreBase` adapter over `IdentityModuleDbContext`. Unsupported operations throw.
  No `Microsoft.AspNetCore.Identity.EntityFrameworkCore` package and no new package at all.
- **Keys:**
  - outbound payloads use Data Protection with application name `DocRelay.Identity.OutboundMessages`, purpose
    `DocRelay.Identity.OutboundMessage.v1` and payload contract v1 (`key_version` = 1, not a Data Protection key id);
  - the key ring lives in an explicitly configured persisted directory;
  - token digests use separate versioned HMAC keys from the secret configuration;
  - missing or invalid configuration fails closed (503) before any account lookup, with no plaintext or ephemeral
    fallback.
  - **Not decided here (deployment gates):** the production key store, encryption at rest, rotation and API/Worker
    key-ring sharing.

**A1.5 Open security and product items.**
- **Account pre-hijacking is an explicit production blocker.**
  - The attack: someone registers another person's email with their own password. The owner later verifies through
    resend, and the account becomes usable with the attacker's password.
  - What T01 already does:
    - registration never overwrites an existing account;
    - I02 must refuse sessions to unverified accounts (`RequireConfirmedEmail`);
    - verification rotates the security stamp.
  - These do not remove the risk. Candidate mitigations for an owner decision before production activation:
    1. verification completes only with the verifier setting the password (a contract/UX change);
    2. verification clears the pre-existing password and requires the reset flow (needs a reviewed
       `password_hash` UPDATE grant);
    3. unverified accounts expire and can be replaced by a new registration.
- **Consent and terms:** AUTH-02 (UX spec) requires terms acceptance with its version recorded, and a separate,
  optional marketing preference. `RegisterRequest` has no such fields, and none was added. The gap is recorded for
  I01-T02 and the legal review; public registration must not launch without it.

## Amendment A2 — Email-first account activation (owner-authorized 2026-12-03)
> **Refined by Amendment A3 (2026-12-03):**
> - A2.1 item 2 (registering an existing pending account reissues within the cooldown) is superseded: registration
>   never replaces a still-valid token, and reissues only after expiry, within the cooldown and the new issuance cap.
> - The pending OpenAPI exception in A2.2 is resolved by the scoped exception CR-I01-05.
>
> A2's lifecycle, database guard, residual risk, time authority and payload binding otherwise stand. The database
> guard protects confirmed accounts from credential changes; it is **not** independent proof of mailbox ownership, which
> remains the application-layer token check.
**Status:** owner-authorized correction of I01-T01 before merge readiness (I01-T01 security review, CR-I01-01..04).
It is implemented in PR #23 and subject to the owner's review. Evidence: `docs/evidence/I01-T01.md` §15–§20.

**A2.1 Lifecycle (CR-I01-01, replaces the A1 registration semantics).**
1. Register takes only the email and the resolved application locale. It creates a **pending** global account:
   `email_confirmed = false`, `password_hash` NULL, `display_name` NULL. It issues the single-use token and enqueues the
   bound, encrypted message in one control-plane transaction.
2. Registering an existing **pending** account never changes it. It reissues within the resend cooldown, so the
   mailbox owner can always obtain a fresh token even if someone else started the registration.
3. Registering a **confirmed** account changes nothing. Every case returns the same acknowledgement.
4. **VerifyEmail = activation.** The mailbox owner sends the token, a display name and a password. In one transaction:
   - lock the account, then consume the token (database time, after the locks);
   - `UserManager.AddPasswordAsync`: framework validation and hashing, plus security-stamp rotation;
   - one UPDATE writes the password, display name, confirmation and new stamps.

   Any failure (an invalid password, an invalid/expired/replaced/replayed token, a database error) rolls back and
   keeps the token usable. It returns 204 with no session. Login remains I02.
5. **No credential before activation:** no pending account has a password. Nobody but the token holder can set the
   initial password, and no pending account gets a session, workspace, membership, trial or entitlement.

**A2.2 Contract (explicitly authorized pre-release breaking change).**
- **`RegisterRequest`:** `{email, locale}`, both required, `additionalProperties: false`. `locale` is application
  context: the frontend fills it from the F05 negotiation and the user never selects it in the form.
- **New `VerifyEmailRequest`:** `{token (16–512), displayName (1–120), password (12–128)}`, all required. The 204 and
  the operation's 400 `VALIDATION_FAILED` contract are unchanged.
- **Unchanged:** `TokenRequest` (still used by AcceptInvitation) and ResendVerification.
- **Compatibility:** oasdiff reports 2 ERR (`new-required-request-property`: `displayName` and `password` on
  `POST /auth/email/verify`) and 2 warnings (`request-property-removed` on `POST /auth/register`).
  - The repository has **no** exception mechanism, so none was added and the CI check is not weakened.
  - An owner-approved, narrowly scoped exception (for example an oasdiff `--err-ignore` file listing exactly those
    two ERR lines) is pending.

**A2.3 Database (supersedes the A1.1 `identity.users` INSERT/UPDATE rows).**
- **`display_name` becomes nullable** (the smallest refinement: pending accounts have no profile), and
  `email_confirmed` defaults to `false`.
- **`ck_users_activation_state`:** pending means password and name are both NULL; confirmed means both are set.
- **`users_activation_guard`:** a BEFORE UPDATE row trigger; a plain PL/pgSQL function, **not** SECURITY DEFINER,
  with `search_path = pg_catalog`, and no EXECUTE for any application role. It allows exactly one change to
  confirmation, password or display name: pending → confirmed, with a password, a display name and **new** security
  and concurrency stamps.
  - A confirmed account cannot change, clear or revert them.
  - A pending account cannot get a password or name without activating in the same statement.
  - Multi-column combinations do not bypass it, because the trigger checks the whole new row against the old one.
- **`docrelay_control` on `identity.users`:**
  - **INSERT:** id, user_name, normalized_user_name, email, normalized_email, security_stamp, concurrency_stamp,
    phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone. It cannot
    insert confirmation, password or name, so every inserted account is pending.
  - **UPDATE:** email_confirmed, password_hash, display_name, security_stamp, concurrency_stamp, limited by the guard.
  - **SELECT:** unchanged; still **no** `password_hash`.
- **The control role cannot alter, disable or drop the trigger** (not the owner), nor set `session_replication_role`
  (tested). The catalog test compares the CHECK, trigger, function and default exactly, with negative fixtures.
- **Residual risk (documented, accepted only in this form):**
  - A compromised `docrelay_control` credential can still **activate a still-pending account** directly. The token
    proof is an application-layer check and the guard cannot see it.
  - It **cannot** change or clear any confirmed account's password, revert a confirmation, or insert a confirmed or
    credentialed account.
  - Future password changes and resets need their own authorization design.

**A2.4 Time authority (CR-I01-02, supersedes the A1.3 clock).**
- **One clock:** issue time, expiry, consumption and the resend cooldown use the database's `clock_timestamp()`, read
  after the row locks (not `now()`, which is the transaction start).
- **One expiry:** the queued message's `expires_at` is exactly the token's persisted expiry, so delivery cannot
  outlive the token. `available_at` is the database time.
- **Unchanged:** 24 h lifetime and 60 s cooldown. There is no grace period; only a new issuance yields a new expiry.

**A2.5 Payload binding (CR-I01-03, supersedes payload contract v1).**
- **Contract v2:** Data Protection purpose `DocRelay.Identity.OutboundMessage.v2` plus sub-purposes message id, kind,
  recipient email, locale and expiry in ms. The payload is `{token, userId}` and `key_version = 2`.
- **What fails to decrypt:** a ciphertext copied to another message, or a row whose recipient, kind, locale or expiry
  differs.
- **No new grant:** the relay verifies with values it can already read. The account is bound through the message id,
  because the row's `user_id` is fixed by the producer under RLS and the mailer cannot change it.
- **T04 must:** read those columns, call `OutboundMessageProtector.Unprotect(binding, payload)` before any delivery
  attempt, and dead-letter a row that fails.

**A2.6 Consent (CR-I01-04).** The account-completion step is the proposed acceptance point; see
`docs/development/I01-T02-CONSENT-PROPOSAL.md`. Nothing is implemented, and no legal text, version, retention or
lawful basis is chosen. The consent contract must be resolved before I01 is complete and before the final AUTH-02/03
screens.

## Amendment A3 — Verification reissue limits and final contract review (owner-authorized 2026-12-03)
**Status:** owner-authorized refinements for I01-T01 merge readiness (CR-I01-05..07). They are implemented in PR #23
and subject to the owner's review. Evidence: `docs/evidence/I01-T01.md` §21–§25.

**A3.1 Register and resend semantics (CR-I01-06, supersedes A2.1 item 2).**

| Request and state | Behaviour |
|---|---|
| Register, new email | pending account, token, bound encrypted message, in one transaction (unchanged) |
| Register, pending account with a valid (active, unexpired) token | generic acknowledgement; no token replacement, no account change, no message |
| Register, pending account whose token expired | new issuance, within the 60 s cooldown and the issuance cap |
| Register or resend, confirmed account | generic acknowledgement; nothing changes |
| Explicit resend, pending account | replaces the single active token and enqueues atomically, within the cooldown and the issuance cap |

- **Unchanged:** 24 h token lifetime, 60 s cooldown, exactly one active token, a resend that replaces it, database time
  after the account and token row locks.

**A3.2 Persistent per-account issuance cap.**
- **Policy:** at most `Identity:EmailVerification:IssuanceLimit` issuances (default **3**, bounds 1–10) within a
  rolling `IssuanceWindow` (default **15 minutes**, bounds 1 minute–24 hours). Registration and explicit resend count
  together.
- **Persistence:** the issuance times inside the window live in the same canonical `identity.user_tokens` row as the
  token state (state format v2). There is no new table, column, grant, dependency or schema change. The history is
  abuse-control bookkeeping, not covered by the digest; a compromised control credential could reset it, which is no
  worse than the A2.3 residual.
- **Enforcement:** the reissue handler checks the policy after the locks, and `EmailVerificationTokens.IssueAsync`
  re-checks it under the same lock for every issuer. A refusal at the re-check (for example after a database clock
  step) rolls back and returns the generic acknowledgement. A stored value that cannot be read (for example a pre-v2
  format) allows no issuance: it fails closed and is never treated as "no history". Registration,
  resend, concurrent requests and other application instances are therefore all serialized on the account row. Failed
  transactions roll the history back, so they consume no capacity.
- **Additive:** the cap adds to the per-IP rate limits and does not replace them. A capped request gets the same
  generic acknowledgement.
- **Residual denial of service (documented, not eliminated):**
  - Anyone who knows a pending address can, anonymously, replace its link once per cooldown and exhaust its cap for up
    to 15 minutes at a time, delaying (not preventing) activation.
  - Each replacement is a real email to the address owner, so the abuse is visible to them.
  - Bounded replacement does not remove every verification-link abuse.
  - Same-token redelivery is a future design alternative, not authorized here.
  - Multi-replica abuse resistance and comprehensive limits are I01-T03.

**A3.3 OpenAPI compatibility exception CR-I01-05.**
- **Manifest:** `docs/api/compatibility-exceptions/CR-I01-05.json` allows exactly:
  - `POST /auth/email/verify added the new required request property `displayName``
  - `POST /auth/email/verify added the new required request property `password``
- **Known warnings, kept visible:** `POST /auth/register` removed the request properties `displayName` and
  `password`.
- **Mechanism:** the pinned oasdiff 1.41.0's own `--err-ignore` option.
  - `scripts/check_openapi_breaking.sh` always prints the unfiltered comparison first.
  - It applies a manifest only when the SHA-256 of the base spec (main at `c553556`) **and** of the candidate spec
    (the reviewed PR #23 content) both match.
  - `scripts/openapi_compat_exceptions.py` proves that each listed line equals exactly one raw ERR change, and that
    oasdiff's matching rule ignores nothing else.
  - `--fail-on ERR`, the pinned version and checksum, and warning visibility are unchanged. No rule severity, endpoint
    or schema is ignored, and nothing uses a wildcard.
- **Controls:** synthetic negative controls (`scripts/openapi_exception_controls.py`, a new step of the CI contract
  job) check that each of these fails:
  - an unrelated breaking change, on another endpoint or on the same one;
  - an inapplicable exception;
  - a stale line;
  - a broad line.
- **Lifecycle:**
  - Any further change to `openapi.yaml` in the PR, or to main's spec, makes the exception inapplicable; the check then
    fails until it is re-approved.
  - After PR #23 merges the base differs, so it can never apply again.
  - The manifest is removed in the next API contract change (an explicit follow-up).
- **Not a general approval platform.**

**A3.4 Enumeration timing (CR-I01-07).**
- **Kept:** generic acknowledgements and fail-closed readiness checks (503 before any lookup).
- **No obvious early exit:** the second transaction has the same shape for every account state (unknown and confirmed
  emails run on a fresh id that matches no row), and the existing decoy covers the CPU work of non-issuing paths.
- **Paths that issue still do measurably more database work** (writes and a commit): a new-email registration, and a
  resend that issues.
  - A bounded local characterization (`VerificationTimingCharacterizationTests`) found about +1.1–1.3 ms on those
    paths.
  - All non-issuing states were indistinguishable from each other.
- **No artificial delay:** no sleep, fixed response floor, random delay or artificial work was added, and no
  constant-time property is claimed.
- **Residual:** registration distinguishes a new email from an existing one by timing; resend distinguishes an
  eligible pending account, but only when it actually sends mail to the owner, and at most 3 times per 15 minutes.
  Comprehensive timing analysis and multi-replica abuse resistance are deferred to I01-T03.

**A3.5 T04 handoff (payload binding v2 preserved).**
- **Claim result:** the relay's claim must return every binding field (`id`, `kind`, `recipient_email`, `locale`,
  `expires_at`) with the payload.
- **Before delivery:** verify the binding (`OutboundMessageProtector.Unprotect`), and dead-letter on failure.
- **At submission:** re-check expiry against the current time immediately before SMTP submission.
- **Time semantics:** the existing mailer RLS policies compare with transaction-start `now()`. A long relay transaction
  can therefore still see a row that expired during it, and the T04 design must account for that elapsed time.
- **Left to T04:** the operational relay, the stale-message policy and the proposed `max_attempts = 8`. No new mailer
  grant is authorized.

**A3.6 Consent handoff (CR-I01-04, clarified).**
- **Privacy Notice:** must be accessible at the initial email-collection step (AUTH-02), not only at activation.
- **Terms acceptance:** stays at the proposed account-completion step (AUTH-03).
- **Not decided here:** legal wording, a consent implementation, a consent schema and any real consent record.
- **Gates:** the final consent contract is resolved before I01 completion and the final AUTH-02/AUTH-03
  implementation; production registration stays gated.
- **Source:** `docs/development/I01-T02-CONSENT-PROPOSAL.md`.

## Amendment A4 — Identity backend architecture remediation (owner-authorized 2026-12-03)
**Status:** owner decisions Q1–Q7 of the I01-T01 architecture remediation (owner message of 2026-12-03), implemented in
PR #23. **Unmerged, and subject to the owner's review; not merge-approved.**

**Scope and non-scope:**
- This amendment refines D6 and D8 (A1), and the A3.2 enforcement wording, as stated below. Nothing else in §1–§11 or
  A1–A3 is rewritten.
- **Unchanged:** product behaviour, the public API contract (`openapi.yaml` untouched, so the CR-I01-05 exception still
  binds the same spec hashes), security policy, database privileges, and the physical schema (pg_dump-identical; see
  A4.8).
- **Evidence:** `docs/evidence/I01-T01.md` §26–§33.
- **Standard:** `docs/development/BACKEND_ENGINEERING_STANDARDS.md`.

**A4.1 Clean Architecture placement (Q1).**
- **Application:** the Register, VerifyEmail and ResendVerification handlers, the shared issuance step
  (`VerificationIssuer`) and the reissue flow (`VerificationReissue`) move to `Identity.Application`, behind narrow
  ports. Each port sits at a framework or database boundary:
  - `IAccountStore`, `IPasswordCredentials`;
  - `IVerificationTokenStore`, `IVerificationTokenService`, `IVerificationClock`, `IVerificationEmailQueue`;
  - `IVerificationReadiness`, `IEnumerationDecoy`;
  - `IControlPlaneTransaction` (BuildingBlocks.Application).
- **Domain:** pure rules:
  - `VerificationIssuancePolicy` (`Decide`, `Plan`, `PermitsTransition`);
  - `VerificationTokenState`, with `Consume`;
  - `StoredVerificationToken`, where Missing is distinct from Unreadable;
  - `AccountRules`, `VerificationRules`.
- **Infrastructure:** ASP.NET Core Identity, EF Core, Npgsql, cryptography and serialization stay here.
- **Enforced by tests:** handler placement and framework-free signatures (`BackendStandardsTests`).

**A4.2 Explicit activation (Q2, refines D8).**
- **What replaced what:** `UserManager.AddPasswordAsync`, routed through the store's generic `UpdateAsync` (which
  inferred intent from a `ConditionalWeakTable` fingerprint), is replaced by:
  - `IPasswordCredentials.HashAsync`: the configured framework password validators and the configured framework
    hasher;
  - `IAccountStore.ActivateAsync`: one EF `ExecuteUpdateAsync`.
- **What `ActivateAsync` writes:** `email_confirmed = true`, `password_hash`, `display_name`, a new security stamp and
  a new concurrency stamp. The WHERE clause is `id`, `NOT email_confirmed`, and the expected concurrency stamp (null-safe).
- **Unchanged:** `users_activation_guard` and `ck_users_activation_state`.
- **Equivalence with `AddPasswordAsync` (ASP.NET Core Identity 10), step by step:**

| `AddPasswordAsync` step | Now | Proof |
|---|---|---|
| Refuse if the user already has a password | The account is locked and must be pending; the `ActivateAsync` predicate is `NOT email_confirmed`; the CHECK (pending ⇒ no hash) and the guard trigger | `AccountActivationTests` (confirmed-account cases); mutant M04 |
| `ValidatePasswordAsync`: every configured validator; reject if **any** fails (even with no error); collect the errors | `PasswordCredentials` (same loop and semantics) | `PasswordCredentialsEquivalenceTests` (the framework's own `ValidatePasswordAsync` as oracle, custom and error-less validators); mutant M06 |
| `PasswordHasher.HashPassword` | The same DI-configured `IPasswordHasher<DocRelayUser>` | Verified with `VerifyHashedPassword` = Success; activation tests use the counting hasher |
| Security stamp rotation (20 random bytes, base32) | `SecurityStamps.New()`, the same format; the guard rejects an unchanged stamp | Activation stamp tests; mutant M05 |
| `UpdateUserAsync`: user validators (user name and email), normalization, store update with a new concurrency stamp | User name and email are unchanged by activation, so re-validation is not applicable; new concurrency stamp plus the expected-stamp predicate | `GeneratedSqlTests` (SET list and WHERE); `The_activation_predicate_is_null_safe_on_the_concurrency_stamp` |

- **Unsupported operations fail closed:**
  - `IdentityUserStore.UpdateAsync` and every claim, login, token and delete operation throw `NotSupportedException`;
  - `AddPasswordAsync`, `AccessFailedAsync` and `SetEmailAsync` therefore fail closed (tested);
  - lookups return exactly the 9 granted columns (as at `c708891`), never `password_hash`.
- **Error mapping:**
  - unchanged for every configured validator;
  - password failures are now identified by their **source** (a password validator), not by a `Password*` code prefix;
  - **one deviation, unreachable today:** a *custom* password validator whose code does not start with `Password` now
    yields `password` INVALID instead of the token error. No such validator is configured.
  - A validator failure without any error still yields the token error, as before. The adapter reports a rejection
    without field errors, and VerifyEmail maps it (the use case's decision).
  - Activation is reachable only from VerifyEmail (IL architecture test).

**A4.3 Dedicated verification service (Q3, refines D6).**
- **What replaced the token provider:** `EmailVerificationTokenProvider` (`IUserTwoFactorTokenProvider`) and the
  `_issued` side channel are removed. Issuance returns token and expiry together (`IssuedVerificationToken`).
- **Responsibilities are separate:**
  - cryptography (`VerificationTokenService`: format, CSPRNG, HMAC-SHA256, key versions, constant-time comparison);
  - the state codec (`VerificationTokenStateCodec`);
  - policy (Domain);
  - persistence (`VerificationTokenStore`);
  - orchestration (`VerificationIssuer`).
- **The framework token APIs fail closed:** `ConfirmEmailAsync`, `VerifyUserTokenAsync`, `Generate*TokenAsync` throw;
  no provider is registered.
- **Formats unchanged:**
  - token `base64url(account id ‖ 32 random bytes)`;
  - digest over the same domain label, purpose `EmailConfirmation`, account, key version, times and secret;
  - persisted `v2` state;
  - all pinned by known-answer vectors from an independent implementation.
- **Policy enforcement:**
  - The policy is evaluated **once** for the decision, under the account and token locks, with **one** database-clock
    reading.
  - **The re-check under the locks is preserved**, at the persistence boundary, as `c708891`'s
    `IssueAsync`/`ConsumeAsync` did it. `VerificationTokenStore.SaveAsync` re-checks every transition, for every
    caller, with `VerificationIssuancePolicy.PermitsTransition` (the same single policy), using **its own locked prior
    state** (never the caller's copy) and **its own database-clock reading**. The rules:
    - an unreadable state is never replaced;
    - a consumption must be exactly the stored token, still unexpired at the store's clock reading;
    - an issuance must be dated by this transaction's clock (not in the future, not more than 30 s old), and satisfy
      cooldown, cap, expiry and history.
  - **A refusal is a typed denial.** Nothing is written. An issuance answers with the generic acknowledgement, rolled
    back and with the decoy, as the A3.2 / round-3 N2 behaviour after a clock step required. A consumption answers with
    the invalid-token error, as `ConsumeAsync` returning false did.
  - **Lock proof:** the store writes only after **its own locked read of that account's token row in the same
    transaction** (keyed by EF's per-enlistment transaction id; Npgsql reuses transaction objects on pooled
    connections). A missing tracked row is therefore never taken as proof of a locked missing row. A state for another
    account, or a read from an earlier transaction, is a caller error and throws. An IL test pins the store's callers
    (VerifyEmail and `VerificationIssuer`, both of which lock the account first) and the issuer's callers (Register and
    `VerificationReissue`).
  - Evidence: mutants M03 and M17; the store re-check tests in `ControlPlaneTransactionTests`.

**A4.4 Token persistence (Q4).**
- **Schema unchanged:** `identity.user_tokens.value` keeps the v2 representation. No new table, column, grant or format.
- **In memory:** an immutable, typed state plus an isolated codec.
- **Missing vs unreadable:** Missing (no row) is distinct from Unreadable (a row the codec cannot parse), and Unreadable
  fails closed.
- **Deferred (P2):** typed columns.

**A4.5 Retained flows (Q5, Q6).**
- **Two transactions:** Register and Resend keep the unscoped lookup transaction and the user-scoped write
  transaction. Enumeration behaviour and acknowledgements are unchanged.
- **Locks:** the account-then-token lock order and the token-row `FOR UPDATE` are kept.
- **Statement order is unchanged:** user INSERT → token write → outbound INSERT; consumption UPDATE → activation
  UPDATE. The token store flushes explicitly to keep that order.
- **Timing:** re-measured against `c708891` (evidence §31); no artificial delay.
  - The registration gap between a new and an existing email widened from about 1.05 ms to about 2.05 ms.
  - The resend gap is unchanged.
  - **Owner decision (2026-12-03):** accepted **temporarily** for I01-T01, **not as production-ready**. It is an
    explicit I01-T03 security obligation (A4.13).

**A4.6 Control-plane transaction executor.**
- **What replaced what:** `ControlPlaneUnitOfWork` and `ControlPlaneScope` are replaced by `IControlPlaneTransaction`.
  `ExecuteAsync(ControlPlaneTransactionOptions, work, ct)` is implemented by
  `BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction`.
- **Options:** `Unscoped`, `UnscopedRollbackOnly` (a lookup that never commits; a commit outcome is refused), or
  `ForUser(server-established id)`.
- **What the executor does:**
  1. opens the connection and transaction;
  2. sets `app.user_id` transaction-locally (still the single setter) and, in the same statement, the transaction's
     ownership token (P1-D.2, below);
  3. enlists every registered control-plane context;
  4. runs the work;
  5. commits **only** for `TransactionOutcome.Commit`, after flushing staged changes, with `CancellationToken.None`;
  6. rolls back for a rollback outcome, an exception or a cancellation before the commit;
  7. always detaches, clears change trackers, and gives each context a fresh unopened connection.
- **Rules:**
  - no nesting and no concurrent use (an atomic claim);
  - the user never switches within a DI scope;
  - cancellation is checked immediately before the commit;
  - enlistment refuses changes staged outside a transaction;
  - cleanup is exception-safe, and never overrides a committed outcome or the original exception;
  - `ControlPlaneCommandGuard` still rejects commands outside the active transaction;
  - **an aborted transaction is never reported as committed.** Demonstrated before the fix: work that caught a
    database error and returned Commit was reported as committed, while PostgreSQL's COMMIT silently rolled the aborted
    transaction back. Now the command guard records every failed or cancelled command of the active transaction, and
    the executor refuses the commit (rollback and an exception). There is no extra round trip.
  - **a failing commit is reported as a failure**, never as success; its outcome may be ambiguous.
  - **every cleanup step is protected** (context reset, transaction dispose, connection dispose; any non-fatal
    exception). A cleanup failure never replaces a committed outcome or the original exception, and is logged without
    detail (event 41001). A context that could not be reset fails closed on its next use.
  - **Clarification (P1-D.1, 2026-12-04, approved design B′; `docs/evidence/P1-D.1.md`).** "Never reported as
    committed" rests on two complementary controls:
    - **the command guard** records every failed or cancelled *EF* command of the active transaction, and the executor
      refuses the commit before the commit round trip;
    - **the verified commit** covers failures the guard cannot see: a reader failing while its rows are consumed, or a
      raw command. The executor sends the COMMIT as one pipelined batch, a `SELECT 1` probe followed by `COMMIT`, with
      `CancellationToken.None`. On an aborted transaction the probe fails (25P02), PostgreSQL skips the COMMIT, and the
      commit is refused like a failed command.

    **What stays as stated above:**
    - one round trip at commit ("no extra round trip");
    - the cancellation semantics: the request token is checked before the commit starts and never cancels a started
      commit;
    - fail-closed refusal;
    - a COMMIT that fails at the server, or whose connection is lost, is reported as that provider failure (possibly
      ambiguous), never as success.

    **Corrected (P1-D.1 evidence §11):** "a started commit is never abandoned" holds for the request token only.
    - **The provider's command timeout still applies to the commit step.** That is Npgsql's default of 30 s, unless a
      deployed connection string overrides it; neither data source pins it.
    - **On timeout**, Npgsql tries to cancel the COMMIT and reports a failure (`NpgsqlException`, inner
      `TimeoutException`).
    - **Observed on the tenant executor (TC-06):** with the COMMIT held inside a deferred trigger, a timeout failure
      was reported and nothing was committed. That the server honoured the cancel is inferred from that result.
    - **If the delay is in transport, or the response is lost after the COMMIT completed:** the COMMIT may have been
      applied, and the reported failure is ambiguous (the same outcome class as a lost connection). This is inferred,
      not reproduced.
    - **A delay on the server does not guarantee "not applied" either:** a cancel that arrives after the commit record
      was written leaves the COMMIT applied (from PostgreSQL's documented behaviour, for example a cancelled
      synchronous-replication wait; not executed here). TC-06's result holds for its shape only.
    - **The control plane** uses the same batch API, so this applies to it by code reading.
    - **This narrows the approved invariant** that a started commit is never cancelled, and adds a path to the
      ambiguous outcome. It is a Major-class limitation: not downgraded, and not resolved.

    **Commit invariant (owner amendment, P1-D.2; approved 2026-12-04, `docs/evidence/P1-D.2.md` §7.1 and §8.1).** It
    replaces the earlier wording "a started commit is never cancelled or abandoned" and the temporary acceptance that
    followed it (P1-D.1 evidence §12). It applies to both executors.

    1. **Request-cancellation independence.** Cancellation of the request is honoured until the executor starts the
       commit step. From then on the request's cancellation token has no effect on the commit.
    2. **Bounded commit step: a conditional provider-level bound.** The executor sets a commit bound on the commit
       step, and the server ends a session whose transaction exceeds the transaction limit. With the pinned settings,
       the provider's wait is **calculated** to end once the commit bound, the provider's cancel connection (one retry
       included) and its cancellation wait have expired. That figure follows from the inspected provider version under
       stated conditions, among them that the database host name resolves promptly. **It is not an unconditional
       wall-clock guarantee.**
    3. **Truthful outcome.** Every outcome describes the executor's own transaction. It is decided from the failure
       mode the classification supports, the phase the executor was in, and whether transaction ownership held.
       - **Committed:** never without the server's confirmation of the executor's own transaction. The confirmation
         counts only together with the ownership check of the same commit step. The one transaction without that
         check is a tenant transaction that no context joined: it sent no statement, so there is nothing whose
         ownership could have been lost.
       - **Not committed:** only when sufficient evidence establishes that the original transaction was not applied.
         Two situations can provide it, and only while nothing indicates an ownership violation:
         - the executor never sent the COMMIT;
         - the commit step failed in a supported failure mode: the server reported a non-fatal error and the session
           stayed usable.

         Neither is unconditional proof of a rollback. If ownership was violated, earlier work may have been committed
         although the executor never sent COMMIT, and although the server reported an error on an open connection.
       - **Ownership violation:** when the executor finds that its transaction was ended or replaced behind it, it
         reports that, and it reports the effects of the earlier work as **unknown**.
       - **Ambiguous:** every other case, including every outcome the classification does not recognize or support.
         It is reported as a failure that may have been applied. It is never reported or classified as a rollback, or
         as "not applied".
    4. **No blind retry.** The executor never repeats a commit or a transaction. A caller repeats an operation after an
       ambiguous outcome only through a repeat-safe path, as the backend standards define it.
    5. **What is not guaranteed.**
       - A transport failure, a bound that expires without an answer, or a process that stops during the commit step
         leaves the outcome unknown to the caller. No configuration removes this. "Never abandoned" is not part of the
         invariant.
       - **The ownership check runs on commit paths only.** A premature COMMIT behind the executor that is followed by
         a rollback outcome, an exception or an aborted transaction, and a partial rollback through a savepoint, are
         not detected at runtime. This limitation is accepted **for development only**. Its production disposition is
         open.
       - A session the server ended is not proof that the client reclaimed its connection.
    6. **No new public contract.** The outcome classes are internal. No public result type and no API contract is
       introduced; callers observe the existing exceptions and HTTP answers.

    **Evidence:** P1-D.2 evidence §6 (run 47415408153, provider-level) and the tests of §10. A commit timeout the
    server answered left the session intact and nothing committed; a commit timeout whose answer was withheld after an
    applied COMMIT produced the same exception with a lost session; the server's statement limit did not act on the
    commit step.

    **How it is implemented (P1-D.2, first of three changes).**
    - **Classification:** an internal classifier decides the outcome from the step, the kind of failure and whether
      the session survived. It needs no attribution of an error to a command of the commit batch. After a failed
      commit step the provider's rollback is not called (its answer proves nothing); disposal ends what is still open.
      The one exception is the aborted-transaction refusal: there the transaction is still open and is rolled back
      explicitly.
    - **Logging:** every outcome other than a confirmed commit or rollback is logged once, as event 41004 (control
      plane) or 41005 (tenant), with the class, the step, the exception's type name, the SQLSTATE, the severity, the
      session state and the rollback state. Message text, SQL, parameters and identifiers are never logged. Cleanup
      events (41001, 41002) remain for the steps after the outcome. A tenant transaction that ends with work still
      running on a path that does not commit is reported by event 41003, as before, not by an outcome event.
    - **Time limits and pools:** the three restricted data sources force a statement, idle-in-transaction and
      transaction limit on the server (startup options appended after anything the connection string carries), the
      command timeout, the commit bound, the cancellation wait, the connect and pool-wait timeout, pooling itself and
      the pool size their host states. A connection string that names several hosts still gets one pool per host;
      the pool budget assumes one host. The values are **initial development and test defaults** (`DataSourceLimits`,
      `HostDatabaseLimits`); production values remain subject to the deployment topology, connection budgets,
      reserved connections, rolling-deployment capacity and load verification. The Migrator is not affected.
    - **Ownership check (P1-D.2, second change; both executors).** A random token is stored in the transaction-local
      setting `app.transaction_owner` by the statement the transaction already sends when it begins: the tenant
      executor's first scope statement, and the control plane's user statement. The commit probe fails unless the
      setting still holds the token, so PostgreSQL discards the COMMIT of a transaction that was ended or replaced
      behind the executor (a raw ROLLBACK or COMMIT followed by BEGIN, a session reset). The commit is refused as an
      ownership violation; the effects of the earlier work are reported as unknown. A rollback the provider refuses
      on an open connection, before any commit batch, is the same violation. This closes
      `KnownRisk-ControlPlaneReplacedTransaction` **for commit paths**.
    - **Amendment to "no extra round trip" (owner decision OD-4, option U3).** A user-scoped transaction and every
      tenant transaction a context joins store the token without a statement of their own (a context that would
      join without it is refused at the join, and that transaction cannot commit). An **unscoped transaction that may
      commit** (today: email verification) sends one statement at begin for it. An unscoped transaction that never
      commits (the registration and resend lookups) is declared rollback-only: it sends no statement, stores no
      token, and a commit outcome from it is refused. Neither pads nor equalizes timing (A4.13); I01-T03 stays open.
    - **Development-time controls.** Architecture tests screen production SQL text for transaction control,
      savepoints, session resets and changes of a forced limit, the lifecycle-owner test covers the savepoint
      APIs, and a guardrail keeps the token setting out of every file but the executors' own. They exist because
      the check runs on commit paths only (item 5 above). The screen is a guard against the ordinary mistake, not a
      proof: it reads the string literals of the compiled code, so it does not see SQL composed at run time, it
      recognizes a lower-case statement only in its plain forms, and it takes a comment marker inside a SQL string
      literal for the start of a comment.
    - **What the check is not.** It detects a transaction that was ended or replaced behind an executor by
      mistake. It is not a defence against code inside the transaction that reads the token and copies it into a
      replacement on purpose; such code already runs with the transaction's full rights.

    **M-1** stays Major and open until the timeout policy and its tests are merged. This amendment defines what
    "resolved" will mean; it does not resolve it. Closing M-1 after that merge is the owner's decision; the production
    values of the policy and their verification stay an open production-readiness item either way.

    **The commit probe** (`SELECT 1` when P1-D.1 introduced it; since P1-D.2 the ownership probe, and `SELECT 1` only
    for a tenant transaction no context joined) is a correctness check of the transaction's state, under the structured-awaiting contract
    (P1-D). It is not a "dummy database operation" in the sense of A4.13: it neither pads nor equalizes timing. It runs
    only on committing paths, which on registration and resend are the issuing paths, so it can only widen the A4.13
    gap. Locally that effect was bounded at or below the run-to-run spread (about 0.02–0.05 ms), a P1-D.1 input to
    I01-T03, which stays open.

    **Superseded (P1-D.2):** the verified commit used not to detect a transaction ended or replaced behind the
    executor, which was characterized as `KnownRisk-ControlPlaneReplacedTransaction`. The ownership check above
    detects it on commit paths. What it does not cover is stated in item 5 of the commit invariant and characterized
    by tests with the traits `KnownRisk-NonCommitPathOwnership` and `KnownRisk-SavepointRollback`.
- **Decoy timing:** the decoy runs after the transaction has ended (row locks released), as at `c708891`.
- **A1.1 wording:** references to `ControlPlaneUnitOfWork` / `ControlPlaneScope.EnterUser` now mean this executor and
  `ControlPlaneTransactionOptions.ForUser`. The guardrail tests are retargeted with the same exact-file assertions.
- **Tenant side unchanged:** the merged `TenantUnitOfWork` is not changed (P1-D/E).

**A4.7 EF Core-first persistence.**
- **Mapping:** `identity.outbound_messages` is mapped in the Identity model. Mapping grants no read.
- **Writes and their columns:** the producer INSERT lists exactly the 12 granted columns, and the pending-user INSERT
  exactly the 13. Ungranted columns are excluded from EF writes, and nothing is returned (no `RETURNING`).
- **EF Core instead of raw SQL:**
  - activation is `ExecuteUpdateAsync`;
  - token insert, replace and consume use change tracking, with `value` as the concurrency token.
- **Raw SQL that remains:** the two row locks and `clock_timestamp()` (inventory RS-01..03).
- **Proof:** generated SQL captured as `docrelay_control`.
- **One semantic difference:** `outbound_messages.available_at` is now the issuance's database-clock reading. Before,
  it was `clock_timestamp()` evaluated in the INSERT. Both are taken after the locks, and they differ by less than a
  millisecond.

**A4.8 Migration reorganization (unmerged migration only).**
- **What changed:** `20261202201055_IdentityAccounts` was regenerated from the EF model. It keeps the same id and
  position; the foreign-key index convention is removed, so no unapproved index is created.
- **Frozen scripts:** RLS, policies, schema access, grants and the activation trigger function are frozen as
  embedded, SHA-256-pinned scripts (`MigrationScripts.Load`). The mutable `IdentitySql` helper is deleted.
- **Equivalence:** pg_dump `--schema-only` is byte-identical to PR head `c708891`, for a fresh install and for the
  upgrade from main `c553556`.
- **Catalog invariants:** they compare against a test-owned expectation captured from `c708891`, not against the
  scripts, and each rule has negative mutations.
- **Merged migrations:** F02/F04 migrations are untouched (P1-A).

**A4.9 Standards and gates (Q7).**
- **New mandatory standard:** `docs/development/BACKEND_ENGINEERING_STANDARDS.md`, referenced from `CLAUDE.md` and
  `.claude/rules/backend.md`.
- **New gates, using existing tooling only (no package):**
  - IL-based handler placement;
  - context ownership;
  - the raw-SQL inventory (`docs/development/RAW_SQL_INVENTORY.md`);
  - the migration helper ban;
  - framework-free signatures;
  - the immutable migration-script manifest.
- **Merged debt:** recorded as explicit baselines.

**A4.10 Foundation work (Q8).**
- **Plan only:** `docs/development/P1_FOUNDATION_REMEDIATION_PLAN.md`.
- **No P1 implementation, branch or PR.**

**A4.11 Remaining gates (not closed by A4).**
- the owner's review and merge readiness of PR #23;
- the I01-T02 consent contract;
- I01-T03 timing and multi-replica rate limiting, including the registration timing obligation (A4.13);
- I01-T04 relay and `max_attempts`;
- the production key store, Data Protection key ring and key rotation operations;
- deployment and proxy configuration;
- code-owner review of compatibility-exception manifests. `.github/CODEOWNERS` now names the verified owner for
  `docs/api/compatibility-exceptions/`, but it is **not enforced**: branch protection and rulesets are unavailable on
  this private Free-plan repository (API 403), and a PR author cannot approve their own PR. Enforcement needs an owner
  action (a plan upgrade or a public repository, then a rule requiring code-owner review, and a second reviewer
  identity or a documented admin bypass).

**A4.12 Accepted internal semantic differences (owner's final targeted review, 2026-12-03).** These are reviewed,
internal behavioural refinements. They are **not** a claim that absolutely no behaviour changed.
- **A. `outbound_messages.available_at`:**
  - **What changed:** it is the issuance's database-clock reading, taken after the account and token locks and
    before the writes, instead of `clock_timestamp()` evaluated in the INSERT. The difference is below a millisecond.
  - **What did not change:** `expires_at` (the token's expiry, whole milliseconds).
  - **Why no message becomes eligible early:** the row is invisible to the relay until the commit, and
    `available_at` < `expires_at`.
  - **I01-T04 relay:** its assumptions hold, because it selects queued, unexpired rows whose `available_at` has
    passed.
  - Test: `VerificationTimeTests.The_outbound_row_is_available_from_the_issuance_time_and_expires_with_the_token`.
- **B. `VerificationIssuancePolicy.IssuanceClockTolerance` (30 s):**
  - **Why a tolerance exists at all:** the persistence re-check reads the database clock itself, as `c708891`'s
    `IssueAsync` did, milliseconds after the decision's reading. The new state's issue time must therefore be checked
    against a later reading.
  - **What it checks:** an issuance dated after the store's reading is refused (a clock step back, or a future date
    that would extend the lifetime or block later issuances). One older than 30 s is refused as not belonging to this
    transaction.
  - **Is the lower bound security-critical?** No. Backdating can only shorten a token or make cooldown and cap
    stricter. The bound is a sanity limit and is far above any real gap between the two readings.
  - **What a refusal does:** nothing is issued, and the generic acknowledgement is returned (round-3 N2 behaviour).
    For a new registration this means no account is created, and the owner registers again.
  - **Unchanged:** cooldown, the rolling cap and expiry precision (re-validated with the same `Decide`/`Plan` at the
    issue time).
  - **Not a security-policy change:** it adds no new acceptance. Before the fix nothing was re-checked against a
    second clock reading; now more is refused.
  - **Tests:** exact millisecond boundaries (unit); clock steps of −1 s, +25 s and +31 s (integration); an
    end-to-end step back; the caller's own state is never used (mutants M17 and M23).
- **C. Password error mapping by source:** behaviour with the configured validators is unchanged.
  - **What differs:** only a future *custom* validator whose code does not start with `Password` now maps to
    `password` INVALID instead of the token error.
  - **Regression coverage:** `PasswordCredentialsEquivalenceTests` (`CompanyBlocklist`, `PasswordRejectedByPolicy`,
    and a reasonless rejection) and `AccountActivationTests`.
  - No custom validator is introduced.

**A4.13 I01-T03 security obligation: registration timing (owner decision, 2026-12-03).**
- **What was accepted:** the measured widening of the registration gap between a new and an existing email (about
  1.05 ms to about 2.05 ms; local, small samples) is accepted **temporarily** for I01-T01. It is **not
  production-ready**, and it is **not resolved**.
- **I01-T03 must deliver:**
  - representative network-level characterization;
  - statistical timing analysis;
  - multiple application instances;
  - rate-limit interaction;
  - an account-enumeration threat assessment;
  - mitigation alternatives and their trade-offs;
  - explicit closure evidence, or owner risk acceptance.
- **Not allowed until then:** artificial delays, random jitter, unnecessary hashing, dummy database operations, or
  reverting EF Core to narrow the gap.

**Completion:** I01, I01-T01 and I01-T04 are **not** complete.

## Amendment A5 — Terms acceptance and consent at account completion (owner-authorized 2026-12-07)

**Status:** owner-approved design ("Approve terms and marketing", I01-T02 consolidated decision request; design note
`docs/evidence/I01-T02.md` §3 at `d01c80d`, architect review §3.10), implemented in PR #37. It resolves the consent
handoff of A2.6 and A3.6 **as a mechanism**. With this decision the owner accepted a default-closed mechanism with
synthetic test versions before the legal review (`UX_Screen_Spec.md` AUTH-02). **No legal text, version scheme,
lawful basis, retention period or marketing scope is decided here**; they stay launch gates, and no deployed
environment publishes a version before the legal approval.

**A5.1 Contract (`POST /auth/email/verify`, `VerifyEmailRequest`).**
- **Required:** `acceptTerms` (must be `true`), `termsVersion` (1–40 characters of `[A-Za-z0-9._-]`, equal to the
  published terms version) and `locale` (`tr` or `en`, the language the page was shown in; never defaulted).
- **Optional:** `marketingConsent` and, when it is `true`, `marketingConsentVersion` (equal to the published
  marketing-consent version).
- **Errors:** shape errors are 400 `VALIDATION_FAILED` from the validator. An acceptance that is absent, null or
  false is 400 `acceptTerms` (`REQUIRED`), answered by the validator and checked again by the use case. A version other
  than the published one is 400 with the field `termsVersion` or `marketingConsentVersion` (`INVALID`); marketing
  consent while none is published is 400 `marketingConsent` (`INVALID`). With no published terms version, activation
  is 503 `SERVICE_UNAVAILABLE`.
- **Order:** the use case reads one snapshot of the published versions, then: readiness (including "a terms version
  is published"), the acceptance, the version comparisons, and only then the token. A consent error therefore depends only on the
  request and the configuration, never on the token or the account, and never consumes the token.
- **Compatibility:** a pre-release breaking change (three new required properties). The scoped exception CR-I01-08
  lists exactly those three findings at the pinned specification hashes; CR-I01-05 is removed (its lifecycle ended).
- `RegisterRequest`, the resend request and every response are unchanged.

**A5.2 Evidence record (`identity.consent_records`).**
- **Columns:** `id` (UUIDv7, checked), `user_id` (foreign key to `identity.users`, `ON DELETE RESTRICT`), `document`
  (`terms` or `marketing`), `version` (the compared published value, format-checked), `decision` (`accepted` for
  terms; `granted` or `withdrawn` for marketing; `withdrawn` has no write path yet), `locale` (`tr`/`en`, the client's
  statement), `recorded_at` (`DEFAULT clock_timestamp()`).
- **Rows at activation:** one `terms`/`accepted` row, and one `marketing`/`granted` row only when consent was granted.
  They are written in the activation's control-plane transaction, after the activation statement, and committed with
  it or not at all.
- **Grant:** `docrelay_control` may INSERT the six columns other than `recorded_at`, and nothing else (no SELECT,
  UPDATE, DELETE, TRUNCATE, REFERENCES or TRIGGER). No other application role and not PUBLIC get anything. The insert
  returns nothing.
- **No RLS:** a global Identity table like `identity.users` (A1.1). An insert policy on the user id would need the user
  scope to be entered before the token is verified, which §2 forbids for a client-supplied id, and it would not stop a
  stolen credential.
- **Migration:** `ConsentRecords`, additive, with a frozen, hash-pinned grant script. Its down path drops the table
  and exists for development only (it destroys evidence); production moves forward only.
- **What a row proves:** the token holder submitted acceptance of version X in language L at server time T. It does
  not prove that a document was displayed. Document addresses are derived from the version and never change in
  place (convention).

**A5.3 Invariants and enforcement.**
- **I-1 (application path):** the activation use case never confirms an account without writing, in the same
  transaction, a terms record of the compared version.
- **I-2:** no record exists for an activation that did not commit. **I-3:** version and time come from the server.
  **I-4:** granting or declining marketing consent never changes the outcome of activation. **I-5:** no application
  role can change or remove a record. **I-6:** a consent error reveals nothing about the token or the account.
- **Enforced by tests:** `ConsentAtActivationTests` (PostgreSQL, real role), the Identity catalog expectation with
  negative controls, `GeneratedSqlTests` (statement order), unit tests of the request shape and configuration, the
  start-up validation test and the architecture test `Only_the_activation_use_case_writes_consent_records`. Planted
  defects for I-1 to I-4 and I-6 and for the single writer were run on the never-merge branch
  `mutation/i01-t02-consent` (evidence I01-T02 §10).
- **Version drift:** a refused version (or marketing consent while none is published) is marked by the warning event
  42001 (`ConsentDriftLog`), which names the document kind only, never a version, token or address. Any client can
  cause single events (and pages opened before a version change do), so an alert should look at these events together
  with the absence of successful activations: that combination can indicate that the portal and the API publish
  different versions, which stops every activation.

**A5.4 Configuration (default closed).** `Identity:Consent:TermsVersion` and `Identity:Consent:MarketingVersion` on
the API; the portal shows the forms only when its own terms version and the TR/EN document addresses are configured.
The portal's check is presentation, not enforcement: `POST /auth/register` stays reachable, and public registration
stays a deployment gate. A malformed configured version stops the host at startup.

**A5.5 Residual risk (accepted for development; production disposition with the security review).** A compromised
`docrelay_control` credential can insert records for any account, and can still activate a pending account without a
record (the A2.3 residual). The check is not a defence against that credential.

**A5.6 Defaults that wait for the legal review.** Declining marketing writes no row; no IP address or user agent is
stored; `ON DELETE RESTRICT` (erasing an account requires the records to be removed or anonymised first). Also open:
the re-acceptance policy when a version changes, the withdrawal path, and notice and retention for pending accounts.

## Amendment A6 — Shared per-client quotas, client attribution and the A4.13 timing position (owner-approved 2026-12-08)

**Status:** owner-approved design (I01-T03 consolidated decision of 2026-12-08; design note `docs/evidence/I01-T03.md`
revision 3 at `2d7ec40`, baseline main `7ae35b4`, architect review rounds 1 and 2 in its §13), implemented in the
I01-T03 PR.

**A6.1 Shared quota.** Register, VerifyEmail and ResendVerification consume one permit of a fixed window per operation
and client partition in `identity.request_quotas` **before** the use case runs, after the CSRF check and model binding.
The numbers are the D7 values (register and resend 5 per 15 minutes, verification 10 per minute), now enforced across
all replicas per client; the per-replica built-in limiter stays in front with the same numbers as a flood shield.
GetBusinessCsrf keeps the per-replica limit only (no side effect; a shared quota would turn each GET into a database
write).
- **Mechanism:** one unscoped committed control-plane transaction (the executor of A4.6, unchanged), an atomic
  `INSERT … ON CONFLICT DO UPDATE` (RS-26) whose window expiry is judged by `statement_timestamp()`, then a bounded purge
  (RS-27: at most 8 expired rows of other partitions, `SKIP LOCKED`, never the caller's row; no lock cycle). The count
  saturates at limit + 1; configured limits are bounded (1–1,000,000 permits, 1 s–1 day).
- **Outcomes:** a body that did not bind passes through without consuming a permit (the framework answers 400); allowed
  → the use case; over the limit → 429 `RATE_LIMITED` with `Retry-After` ∈ [1, window];
  operation not ready (its own readiness) → 503 before the store is touched; any store or commit fault → the pipeline's
  500 (backend standard §10), the use case never runs, an ambiguous commit may have consumed the permit (errs toward
  limiting). No outcome depends on an account.
- **Layering:** `RequestQuota` (Application) owns the transaction; `RequestQuotaStore` and `QuotaPartitionKey`
  (Infrastructure); the endpoint filter maps outcomes only. The three mutations carry the filter (endpoint-metadata
  test). **Convention, not enforcement:** a future anonymous mutation (I02 sign-in, recovery) must attach it.

**A6.2 No plaintext address.** `partition_hash = HMAC-SHA256(K, operation ‖ 0x00 ‖ partition)` with
`K = HKDF-SHA256(active verification-token key, info "DocRelay.Identity.RequestQuota.v1")` (owner decision D1: no new
secret). A change of the active key starts one fresh window per partition, and a rolling deployment with mixed active
keys allows up to 2 × limit while both serve — **accepted for development only**; safe production key rotation and
synchronized replica configuration are production-readiness requirements. Hashes of client partitions are
**pseudonymous, not anonymous**. A verification-key entry without material now makes the key ring not ready (503) instead
of throwing (a pre-existing defect found by the I01-T03 equivalence tests).

**A6.3 Storage and grants.** `identity.request_quotas (operation, partition_hash, window_ends_at, permits_used)`, no
RLS (no tenant or account data), owner `docrelay_migrator`; `docrelay_control` SELECT and INSERT on the four columns,
UPDATE on `window_ends_at` and `permits_used`, and table-level DELETE (the one reviewed table-level grant in the
schema); nothing for any other role. **Residual:** a compromised `docrelay_control` credential can reset quotas (it can
already create accounts and issue tokens).

**A6.4 Retention (owner decision D3).** The window ends at most one window after it starts; **physical retention is
not bounded by it**: an expired row stays until a later quota request purges it. Under traffic expired rows cannot
accumulate. No timer or background job. Production retention requirements, the legal review and any scheduled
deletion stay open.

**A6.5 Client attribution.** The ADR-014 boundary is unchanged (exact `KnownProxies`, `ForwardLimit = 1`, XFF and XFP
only). A request whose address is still a configured proxy after forwarded-header processing (IPv4-mapped normalized)
shares the partition `unattributed` in both limiter layers; event 42102 reports it at most once a minute per host, with
no address. The production edge must overwrite XFF/XFP; that and its smoke check stay open (ADR-014 deferred row).

**A6.6 A4.13 position (owner decision D2).** The HTTP-level characterization (I01-T03 evidence §8.3: single and two
instances, through the portal gateway, ground truth, A/A controls, jitter sensitivity) shows that one register request
distinguishes a new from an existing address with 0.93–0.97 balanced accuracy at loopback (before and after the
quota), and one resend request an eligible pending account with 0.87–0.93; pending states differ weakly (≈ 0.01–0.04 ms) from unknown and confirmed
ones. This is a **material security concern**. It is accepted **temporarily, for continued MVP development only**
(TM-5). **A4.13 stays OPEN as a mandatory production launch gate:** before public registration is enabled the owner
decides again, on production-representative security evidence. The channel is **not** eliminated. The A4.13
prohibitions stay in force (no artificial delays, jitter, unnecessary hashing, dummy database operations or EF Core
reversion). Deferred issuance (TM-1) is not part of this amendment; it would need its own design, ADR change and review.

**A6.7 Logging.** The redaction guarantee is tested for the shipped log levels (`Microsoft.AspNetCore` at Warning or
above; every other category captured at Trace in the test). Binding failures are a plain 400 in every environment
(`RouteHandlerOptions.ThrowOnBadRequest = false`), so Development no longer logs the JSON reader's message, which can
name a request member. An over-limit request logs event 42101 at Debug with the operation only. Production log levels
per category remain a production-readiness item.
- **Owner disposition (2026-12-08, PR #38 comment 7511408351): accepted for the shipped logging configuration and the
  current routes only (development stage), not as a general exemption.** Before secret-bearing routes, scope-printing
  providers, OpenTelemetry or a production logging configuration, it must be verified that raw tokens, sensitive paths
  and PII cannot be exported (security and observability launch gates). The finding as reviewed:
  ASP.NET Core Hosting's own logging scope
  (`RequestPath`, without the query string) carries the request path. No route of this API carries a secret in its path
  (the verification token is in the body; the link's token is a fragment, never sent), and the shipped console logger
  does not print scopes. A scope-printing provider (JSON console with scopes, OpenTelemetry) would record every path,
  and a future route with a secret path segment would leak through it. The redaction test therefore exempts exactly
  this scope entry for a path sentinel; design criterion A10 did not provide for that exemption.

**Completion:** I01 and I01-T04 are **not** complete. The global abuse ceiling (bot defence), the production edge, the
production key store and rotation, production retention and A4.13 remain open gates.

**Merge record:** PR #38 merged by the owner on 2026-12-08 (`c9b3c78`), implementation head `50cab52` accepted for
continued MVP development subject to the CI gate; no CI job ran on it (GitHub Actions billing). No production approval.

## Amendment A7 — Pre-workspace Identity email delivery and the terminal-row SELECT policy (owner-approved 2026-12-08)

**Status:** owner-approved design (I01-T04 consolidated decisions D1–D7 of 2026-12-08; design note
`docs/evidence/I01-T04.md` revision 3 at `8df2978`, architect review rounds 1 and 2 in its §14) and the owner's scoped
RLS correction of 2026-12-08 (option A, A7.6), implemented in the I01-T04 PR.

**A7.1 Components.** `IEmailSender`, `EmailMessage`, `SendOutcome`, the MailKit 5.0.0 SMTP adapter (the only MailKit
reference in the solution) and `DisabledEmailSender` live in BuildingBlocks.Infrastructure; the role-verifying
`MailerDataSource` (`docrelay_mailer`, pool 2, no transaction API) is the fourth role-specific factory. The Identity
relay (`OutboundMessageQueue`, `OutboundPayloadReader`, `VerificationEmailComposer`, `IdentityEmailRelay`) lives in
Identity.Infrastructure and runs only in the Worker. The API host never registers it.

**A7.2 Queue protocol (§3, refined).** Single autocommit statements (raw-SQL inventory RS-28..RS-31); no transaction,
row lock or pooled connection is held across SMTP.
- The bounded dead-letter sweep runs first (exhausted rows with an expired lease, `LIMIT`, `SKIP LOCKED`).
- The claim's candidate predicate includes the attempt cap and the supported kinds (`kind = ANY(...)`). RETURNING adds
  `expires_at`, `lease_token`, `max_attempts` and `now()`.
- The three finishes are fenced by id, lease token and `status = 'sending'` and have no RETURNING.
- Every committed claim consumes one attempt. A zero-row finish is never followed by a resend.

**A7.3 Delivery checks before SMTP.**
- The payload binding is verified with the API's key ring, read-only in the Worker: the Worker never generates keys,
  and an empty, missing or unusable ring is not ready.
- A key id absent from the ring forces a readiness check (not ready → stop, otherwise a bounded retry); an integrity
  failure dead-letters `payload_invalid`.
- The remaining validity must be at least 5 minutes, measured from the claim's database time plus a monotonic
  stopwatch started before the claim.
- A row is superseded (fenced dead letter `superseded`) only when another live row of the same kind and recipient is
  newer on both its UUIDv7 id and its `expires_at`.
- The lease must still cover the submission budget and one worst-case statement.

**A7.4 Outcomes (§8, this channel only).**
- Classification is by stage. Accepted is final after the server's 250; MailKit never retries.
- Transient outcomes retry with full-jitter backoff (base 1 minute, cap 2 hours). On the last attempt they
  dead-letter. Permanent outcomes dead-letter.
- Server-unavailable outcomes stop the cycle and pause the relay (30 s doubling to 15 minutes).
- Values: lease 3 minutes, SMTP budget 25 s, 8 attempts (D4).
- A bounded duplicate email is possible after an ambiguous submission or a lost lease. It is a development-accepted
  risk, not an impossibility (design note §7.1).

**A7.5 Content and configuration.**
- TR/EN verification email: `{PortalOrigin}/{locale}/verify-email#token=…`. The origin comes from configuration only;
  every dynamic value is HTML-encoded; no tracking.
- Invalid or missing SMTP, mailer connection, relay settings or key ring leave the relay not ready. Only setting
  names are logged, never values, addresses, tokens, links or bodies.
- Mailpit v1.34.1 (pinned digest) is for development and tests only.
- **Environment refinement (owner disposition, 2026-12-08):**
  - Plaintext SMTP (`Security: None`) is accepted only in the Development and Testing environments, and only for the
    approved loopback setup: a loopback IP literal plus `AllowUnencryptedLoopback`.
  - Every other environment requires implicit TLS or STARTTLS, with strict certificate validation and no downgrade.
  - An http `PortalOrigin` is accepted only in Development and Testing, and only for a loopback IP address; every
    other environment requires https.
  - Environment names compare case-insensitively. Unknown and empty names count as non-development.
  - The disabled-by-default configuration is unchanged. The check uses the existing validators (`SmtpOptions.Problems`,
    `IdentityEmailRelayOptions.Problems`); an invalid combination keeps the relay not ready (event 43002, Error).
- **MailKit upgrades:** any MailKit version change requires the certificate-validation and TLS regression tests
  (contract tests A2 and A3, and reproduction R-2 of the default validation) before it is accepted.

**A7.6 Correction of §3: terminal rows need a mailer SELECT policy.**
- **The invalid assumption.** §3 says "Mailer completion statements have no RETURNING. A row updated to `sent` or
  `dead` intentionally falls outside `outbound_mailer_select`". That is insufficient. When an UPDATE reads the table
  (a WHERE clause referencing its columns, which every fenced finish needs), PostgreSQL requires the **new** row to
  pass the role's SELECT policies too, not only for RETURNING.
- **Reproduction** (PostgreSQL 17.8, real `docrelay_mailer` credentials, merged I01-T01 policy set):
  - the fenced complete (→ `sent`), the fenced dead letter (→ `dead`) and the sweep (→ `dead`) fail with SQLSTATE
    **42501** ("new row violates row-level security policy");
  - the fenced retry (→ `queued`) succeeds;
  - the same complete without a WHERE clause succeeds.
  Four §10 tests failed before the correction (§10.21, §10.22, §10.24, §10.40).
- **Correction (owner option A).** The forward migration `20261208102951_OutboundMailerTerminalSelect` (frozen script,
  SHA-256 pinned) adds one permissive policy:

  | Table | Policy | Command | Roles | USING | WITH CHECK |
  |---|---|---|---|---|---|
  | `identity.outbound_messages` | `outbound_mailer_terminal_select` | SELECT | `docrelay_mailer` | `status IN ('sent','dead') AND expires_at > now()` | n/a |

- **What is unchanged:**
  - ENABLE and FORCE RLS;
  - every grant (no UPDATE on `payload`);
  - `outbound_mailer_update`, whose USING still admits only `queued`/`sending` unexpired rows, so terminal rows cannot
    be updated (zero rows);
  - every CHECK, the attempt cap, the fencing predicates and the claim;
  - every other role and table.
- **No** SECURITY DEFINER function, BYPASSRLS or new role. Options B (payload erasure) and C (definer functions) were
  rejected for this task.
- **Accepted development risk (owner, 2026-12-08):** the mailer can read the encrypted payload of a terminal row
  until `expires_at`, and it holds the means to decrypt it. That is a real expansion of accessible data, not a
  metadata change. Terminal payloads are **not** erased or inaccessible before expiry. Terminal-payload exposure,
  retention, possible payload erasure and production key management remain production security requirements.
- **Negative control:** a permanent test drops the policy in an isolated database and reproduces the 42501 failures.

**A7.7 Acceptance criteria amended by A7.6** (§10 otherwise unchanged):
- **§10.21 Completion:**
  - with the right token it affects 1 row, setting `sent`, `sent_at` and clearing the lease;
  - with a stale token it affects 0 rows;
  - the completed row is final for the mailer: it cannot be claimed; completing, retrying or dead-lettering it again
    affects 0 rows; any direct UPDATE affects 0 rows and changes nothing; updating `payload` is denied (42501);
  - it is visible to the mailer until `expires_at` and invisible afterwards.
- **§10.24 Retry and dead letter:**
  - as before, except that "`dead` and `sent` rows are invisible" becomes "`dead` and `sent` rows are final as in
    §10.21 and visible to the mailer only until `expires_at`";
  - a fenced dead letter with an attempt left also succeeds and is final.
- **Added:** expired terminal rows are invisible and unchangeable for the mailer, and the runtime, scheduler and
  control roles gain no access to terminal rows.

**Completion:** I01-T04 completion follows its evidence (`docs/evidence/I01-T04.md`); remote CI is required (D6). The
production email provider, sender domain, production key store and rotation, retention, terminal-payload exposure and
the global abuse ceiling remain open production gates.

## Amendment A8 — Business sign-in, durable sessions and sign-out (owner-approved 2026-12-08)

**Status:** owner-approved design (I02 consolidated decision of 2026-12-08: design note `docs/evidence/I02.md` revision 3,
`9d671d7`, architect rounds 1 and 2 in its §12, owner refinements in its §13), implemented in the I02 PR. A
development-readiness exception allowed I02 to start before the I01 completion record (§13 Q1); it is not a CI bypass.

**A8.1 Session model (supersedes API Specification §1 "server-side opaque tickets" for business sessions and the
`Database_Design.md` reference of `identity.sessions`).**
- `identity.sessions` holds one row per business session: the SHA-256 of a random 256-bit handle, the SHA-256 of the
  account's security stamp at sign-in, a remember-me flag, audience `business`, and database-clock times (`created_at`,
  `last_seen_at`, `expires_at`, `revoked_at`). No ticket, claims or personal data. FK to `identity.users` (RESTRICT).
  No RLS: a global Identity table with exact column grants to `docrelay_control` only (not extended to tenant tables).
- The cookie `__Host-dr-business` (HttpOnly, Secure, SameSite=Lax, Path=/, no Domain) carries the handle protected with
  the API Data Protection ring under the purpose `DocRelay.Identity.BusinessSession.v1`; forged values are rejected
  before any database work. Persistent only with remember-me, expiring with the session.
- A native ASP.NET Core authentication handler (scheme `DocRelay.Business`, the API's default) validates every request
  against the database: not revoked, audience `business`, `expires_at > now()`, `last_seen_at > now() − idle`, account
  confirmed, stamp hash equal (constant time). No cache: revocation applies to every request whose validation starts
  after the revoking commit. A database fault fails the request (500); it is never anonymous. Challenge/forbid write
  401/403 Problem Details; the API never redirects.
- The framework cookie handler's `SessionStore` is not used: on .NET 10 it reuses a presented session key for a new
  principal at sign-in (reproduced, design note §12.2 R1).
- Sign-in and sign-out are use cases owning their control-plane transactions: sign-in revokes the presented session and
  inserts the new one in one verified commit, and only then is the cookie appended; sign-out revokes, then deletes the
  cookie (zero rows = success). Antiforgery tokens carry the session id as additional data (never the handle).
- Lifetimes: idle 30 minutes, absolute 8 hours (owner decision Q4). Remember-me controls cookie persistence only;
  activity never extends the absolute lifetime. Longer remembered sessions wait for MFA (I04).

**A8.2 Privileges (the A1.1 "I02 review").** `docrelay_control`: `identity.sessions` SELECT on all columns, INSERT
without `created_at` and `revoked_at`, UPDATE (`last_seen_at`, `revoked_at`), no DELETE; `identity.users` SELECT
(`password_hash`, `two_factor_enabled`) in addition. No lockout grants, no new role, no SECURITY DEFINER, no BYPASSRLS;
mailer, runtime, scheduler and migrator boundaries unchanged. The A1.1 residual risk "never password hashes" becomes: one
reviewed statement (RS-32) reads the hash; an IL allow-list limits who may query the user set and an integration-suite
SQL guard fails any other statement that selects it. **These are application-level guardrails; the column grant itself
lets any statement run with the control credentials read the hash.** A compromised control credential can therefore
read password hashes, session hashes and stamp hashes, revoke or refresh sessions, and insert sessions for any account
(handles it could then use only with the API key ring). Production control-plane credential hardening and blast-radius
assessment stay open.

**A8.3 Abuse protection.** The shared quota (A6) gains `sign_in` (per client, 30 / 15 min), `sign_in_account_client`
(per normalized email and client, 10 / 15 min) and `sign_in_account` (per normalized email, 50 / 15 min), consumed for
every attempt whether or not the email has an account (no disclosure; emails are stored only as HMAC partitions). A6.1's
"no outcome depends on an account" gets this sign-in exception. The account limits are the temporary lockout; no
Identity lockout columns are used. **Development values only:** an attacker with many partitions (an IPv6 /48 or a
botnet) can keep one account's sign-in blocked while the attack lasts, and ≈ 4,800 attempts per account per day are not
accepted as a production policy. Credential stuffing, the global abuse ceiling, distributed attacks, account-targeted
denial of service, threshold tuning, further mitigations and the MFA interaction remain open before public launch.

**A8.4 Timing (owner decision Q6).** Sign-in with an unknown or pending account verifies the password against a
synthetic hash (created lazily by the configured framework hasher from a discarded random password; never a real
user's hash), so every path does one password verification. This is a narrowly scoped enumeration mitigation for
sign-in. It is distinct from the A4.13/A6.6 prohibitions, which stay in force for registration and resend (no
artificial delays, jitter, unnecessary hashing or dummy database operations there). It equalizes the dominant cost
only; sign-in is not constant-time, and the measured residual is in the I02 evidence. A4.13 stays open.

**A8.5 API Data Protection ring (owner decision Q5).** `Api:DataProtection:KeyDirectory` (application name
`DocRelay.Api`) protects the session handle, antiforgery tokens and cursors, each under its own purpose; separate from
the outbound-email ring. The directory must exist and be absolute, checked on every repository read and write (fail
closed: the framework repository would otherwise create a new, unshared ring). One instance per deployment generates
keys (`Api:DataProtection:GenerateKeys`); the others never do and are not ready without a key. Without a usable ring
`/auth/csrf` and sign-in answer 503 — I01 registration, verification and resend therefore also need the directory.
Production key storage, encryption at rest, replica configuration, rotation and recovery remain launch gates.

*Refinement (owner, I02 final security decisions, Decision 1, 2026-12-09).* Key generation is off by default
(`GenerateKeys` defaults to `false`). The one designated generating instance opts in explicitly, also for a single local
instance. Every other instance never generates and stays fail closed (503) until the ring holds a usable key — not
revoked, activated and not expired. No replacement key is generated silently and there is no fallback to ephemeral keys.
The outbound-email ring stays separate, and the Worker still cannot generate outbound-email keys. No coordination
mechanism is added; production key provisioning, rotation, encryption at rest and coordination remain open.

**A8.6 Contract.** `GET /api/v1/auth/session` (`getSignInState`): the caller's own user id and the absolute expiry, 401
otherwise, no-store, 120 requests per minute per client. `signIn` returns only `authenticated` before I03/I04: pending and
MFA-enabled accounts get `401 INVALID_CREDENTIALS` (the AUTH-01 flow "unverified account → AUTH-03" is unreachable because
pending accounts have no password).

**A8.7 Authentication forms before hydration (owner, I02 final security decisions, Decision 2, 2026-12-09).** Every
portal authentication form (sign-in, registration, account completion, new-link request) is a POST form whose submit
button is disabled until hydration. Before hydration, or without JavaScript, neither a click nor Enter submits it
natively, so no address, password or verification token reaches a URL and no mutation is sent. This is a cross-story
security correction of the I01 forms, carried in the I02 PR; API contracts, registration policy, consent and the
verification-token lifecycle are unchanged.

**Documents updated with it:** `Database_Design.md`, `model.json`, `schema.reference.sql`, `data_dictionary.csv`,
`API_Specification.md` §1 and header, `openapi.yaml` and `@docrelay/api-types`, `endpoint_catalog.csv`,
`RAW_SQL_INVENTORY.md` (RS-32), `LOCAL_ENVIRONMENT.md`, the catalog expectation.

**Completion:** I02 completion follows its evidence; remote CI is required (D6). The production gates above stay open.

## Amendment A9 — W01 workspace onboarding decisions (owner-approved 2026-12-09)

**Record.** The owner approved the consolidated W01 HIGH design, revision 2 (`docs/evidence/W01.md`, design commit
`f0b7745`, verified base `a6a117fa470e6e7346f9471a32eb9fe87219fc83`), on 2026-12-09, after an independent architect review
(no Blocker; nine Majors resolved; focused confirmation). D-21–D-23 were approved the same day after a narrow
confirmation. D-9 was withdrawn as already decided by §5 and API Specification §1; R7 is the `ForUser` allow-list
extension under D-21. Nothing here broadens a privilege beyond §3 except the schema `USAGE` that §3's own column grants
require (A9.2).

**A9.1 Directory contract (D-2).** `ListWorkspaces` returns `WorkspaceDirectoryPage { items: WorkspaceDirectoryEntry[],
nextCursor }`, where an entry is `{ id, name, status, role, locale }` — exactly what `docrelay_control` may read (§3). It
lists the caller's active memberships of active workspaces only (D-20), ordered by workspace id (UUIDv7: creation order),
with a cursor bound to the audience, subject, list, filters and sort and never to a workspace (`DirectoryCursorBinding`,
`Guid.Empty`, so a directory cursor is never accepted by a tenant list and vice versa). `CreateWorkspace` and
`GetWorkspace` keep `WorkspaceView`. The list change is the scoped compatibility exception **CR-W01-01**
(`docs/api/compatibility-exceptions/CR-W01-01.json`; the operation had never been implemented). Additive: `Retry-After`
on `createWorkspace` 409, sent only with `OPERATION_IN_PROGRESS` (D-23). The `CreateWorkspace` text no longer mentions a
trial (§7).

**A9.2 Schema, policies and grants (§3 as implemented).** Migration `20261209170844_WorkspaceOnboarding` adds
`workspace.memberships`, `workspace.settings` (tenant rows) and `workspace.creation_requests` (control plane) with the §3
policies exactly. Refinements:
- `GRANT USAGE ON SCHEMA workspace TO docrelay_control`: without it §3's column grants are unusable. It grants no table or
  column privilege; the catalog invariants pin the schema privileges of every role.
- **R6:** the runtime role's registry INSERT is column-level (`id, name, slug, status, locale, time_zone, billing_country,
  currency, region_code`), so it can never set `country_verified_at`, `version` or the timestamps. **Supersedes** §3's
  "INSERT (W01)" on `workspace.workspaces`.
- **D-3:** `workspace.settings.retention_days` and `link_ttl_hours` are nullable (`NULL` = not configured; `CHECK (… IS
  NULL OR … > 0)`), because PRD/SAD D-03 is open. Every later operation that needs them must refuse while they are NULL;
  W02 must change `SettingsView.retentionDays` (required, ≥ 1) or fail closed. **Supersedes** the NOT NULL columns of
  Database Design §08 for these two fields.
- **D-4:** `region_code = 'unassigned'` until D-01; it is not a residency claim and nothing routes on it.
- `creation_requests` also has `status_code`/`completed_at` consistency CHECKs, `CHECK (status <> 'pending' OR lease
  present)`, key-length and hash-length CHECKs, and an index `(user_id, created_at)` for the limit.

**A9.3 Bootstrap refinements of §5 (D-22).**
- **R1:** phase A takes a transaction-scoped, per-user advisory lock (two-key form, fixed W01 namespace, second key from
  the verified user id), then the reservation row `FOR UPDATE`, then reads `clock_timestamp()` once for every comparison
  and every written time. A new reservation is `INSERT … ON CONFLICT (user_id, idempotency_key) DO NOTHING` (any other
  unique violation still raises). **Supersedes** §5 step 3's "on a unique violation … roll back and restart step 3 once".
  Lock order: advisory lock, then the reservation row; phase C takes only the row.
- **R2:** the full request validation runs inside the authorizer before anything is reserved; an invalid request never
  reserves and never counts against the limit.
- **R3:** the decision is `AllowWorkspaceBootstrap(id)`; the lease token stays in the scoped `WorkspaceBootstrapState`,
  which only the bootstrap authorizer writes (IL guardrail). **Supersedes** the `(created_workspace_id, lease_token)`
  signature in §5 step 4. The handler may set one thing on that state, the retry delay (`AskToRetryAfter`, for the R8
  409); it cannot set or change the workspace, actor, reservation, mode or lease token, which only `Record` (authorizer
  only) writes, once.
- **R4:** after `expires_at` (24 h) a key is spent: `409 IDEMPOTENCY_CONFLICT`, never taken over or re-created. A `failed`
  reservation is terminal the same way; W01 writes no `failed` row (D-8).
- **R5:** when phase A finds a `pending` reservation whose workspace the caller currently owns (active membership, active
  workspace), it marks it completed (201) under the row lock and replays: a lost phase C is repaired.
- **Completion time:** `completed_at` is the database clock at the completion itself. The repair writes the phase A
  `clock_timestamp()` read after both locks; phase C takes the reservation row `FOR UPDATE`, then reads `clock_timestamp()`,
  then runs its token-fenced update with that value (RS-34, RS-35; no new raw SQL). Never `now()`, which is the transaction
  start and would precede any lock wait (owner closeout decision, 2026-12-09).
- **D-9 as implemented:** a replay needs the caller to be the current active owner of an active workspace; a completed
  reservation is never authority (removed, suspended or demoted → 404).
- **R8:** if the registry insert raises SQLSTATE 23505 (the same reserved id, or its slug, was committed by another
  attempt), phase B rolls back and answers `409 OPERATION_IN_PROGRESS` with `Retry-After`; the client's same-key retry then
  replays. There is no in-request re-resolution, no re-dispatch and no second `Enter`. **Supersedes** §5 phase B's "the
  request is re-resolved through phase A as a replay".
- **Lease and limits (D-7, D-8):** lease 120 s (≥ the pinned tenant `transaction_timeout` plus the worst-case commit wait;
  asserted by a test); replay window 24 h; at most 10 new reservations per user per rolling 24 h (replays and takeovers
  do not count) → `429 RATE_LIMITED` with `Retry-After`.
- **Slug (D-6):** a Turkish-aware ASCII fold of the name (≤ 60) + `-` + the full 128-bit workspace UUID in Crockford base32
  (26 characters, never truncated); unique because the id is unique; not in any API response.

**A9.4 Transaction ownership (D-21; ADR-014 A1 exception).** `TransactionBehavior` skips exactly
`IWorkspaceBootstrapRequest` (implemented only by `CreateWorkspaceCommand`; architecture tests pin the request type, the
unchanged `PipelineOrder` and that ordinary scoped commands still run in the unit of work). The handler owns phase B (one
`ITenantUnitOfWork.ExecuteAsync`: registry first and flushed, then the owner membership, the settings and the two outbox
events) and phase C (after the executor verified the phase B commit; a short control-plane transaction fenced by the lease
token, run without the request's cancellation; any failure is logged and never changes the 201). No pipeline behavior is
added. Use cases and authorizers live in Workspaces.Application behind ports; the `ForUser` allow-list gains exactly
`ListWorkspacesHandler`, `WorkspaceMemberAuthorizer`, `WorkspaceBootstrapAuthorizer` and `CreateWorkspaceHandler` (R7).
**Supersedes** §5's placement of the authorizer in Infrastructure and ADR-014 A1's "every scoped command" for this one
request type.

**A9.5 §10.37 ownership (D-11).** No W01 operation is plan-gated and ENT-00 is not implemented, so §10.37 is split:
- **W01 part** (cited as "§10.37 W01 part"): creation writes no trial, subscription, entitlement, usage or other billing
  row; no plan-gated operation (derived from the API Specification) becomes reachable; Workspaces references no Billing
  assembly.
- **ENT-00 part** (cited as "§10.37 PLAN_RESTRICTED"): `NoEntitlementQuery` answers None and a plan-gated boundary refuses
  with `409 PLAN_RESTRICTED` and no side effect, proven with a test-only gated probe; every gated story (W03, K01, …) proves
  it again for its own operations inside its transaction.
`scripts/check_dependency_plan.py` keeps requiring §10.37 in W01's evidence and additionally requires both statements
(W01 and ENT-00), checks amendment completions for their statements, and requires B01 → ENT-00. W01 does not implement or
close ENT-00.

**A9.6 Events and the pre-U01 audit fate (D-18).** `WorkspaceCreated` v1 (`workspaces.workspace_created`, Workspaces.Contracts)
and `AuditRequested` v1 (`audit.audit_requested`, Audit.Contracts, registered by the Audit module) carry identifiers and
codes only. F04's publish step marks an event without a registered consumer `published` with zero deliveries, so before
U01 the audit intents are durable outbox rows that were never delivered. **U01 handoff (mandatory):** read the published
`AuditRequested` rows that have no delivery job; backfill idempotently, deduplicated by the outbox event id; keep the
original timestamps and actor/workspace attribution; verify completeness before any purge is enabled. No outbox purge
exists today and none may run before that handoff. B01's reconciliation of existing workspaces stays mandatory.

**A9.7 Portal decisions.** D-12: sign-in continues to `/{locale}/workspaces` (no workspace → onboarding; no automatic
entry, nothing remembered). D-13: the workspace home shows the real name and role, the switcher and sign-out; navigation
lists only implemented destinations. D-19: creation retry metadata (opaque key, payload fingerprint, user, time) lives in
tab-scoped `sessionStorage` only, bound to the user, cleared on success, cancellation, sign-out or user change, expiring
with the replay window. D-14: Light/Dark/System (default System) as a first-party `dr-theme` cookie applied before first
paint by a same-origin script (no inline script); a browser preference only. Error pages that Next.js renders only in the
browser (after a server-render failure; `global-error`) cannot run that script, so the shared error boundary applies the
stored theme at hydration. Elsewhere a failed script still means light. D-16: the development `RequestPath`
disposition of A6 is extended only to `/api/v1/workspaces` and `/api/v1/workspaces/{workspaceId}` (a tenant-associated,
non-secret identifier); production route-template logging, identifier minimization, retention and telemetry review stay
open.

**Documents updated with it:** `Database_Design.md`, `schema.reference.sql`, `model.json`, `data_dictionary.csv`,
`API_Specification.md`, `openapi.yaml` and `@docrelay/api-types`, `RAW_SQL_INVENTORY.md` (RS-33–RS-36),
`LOCAL_ENVIRONMENT.md`, the catalog expectations, `dependency_amendments.csv` notes, `docs/evidence/W01.md`.

**A9.8 Closeout dispositions (owner, 2026-12-09; development only).** Accepted: the Worker registers a stateless,
fail-closed cursor protector (it issues and accepts no cursor; the Worker has no API key ring and no dependency on the
Endpoints building block); reservation rows are not purged (the retention story owns it; no DELETE grant, no cleanup job);
the missing API request-body limit is a mandatory production security requirement (the BFF's 8 KiB limit stays); creation
relies on the I02 session invariant for the confirmed email, valid only while no supported operation can remove email
verification without invalidating the session's authorization: before email-address change, de-verification or any other
lifecycle that affects it, the owning story must enforce and verify the confirmed-email requirement at creation; the
Identity BFF's pre-existing automatic OPTIONS 204 (no upstream call) stays; the OpenAPI narrowness limit stays three
findings, with one exemption pinned in the validator to CR-W01-01's exact comparison and four findings. Gitleaks history
findings of the W01 branch, accepted by fingerprint as synthetic: three in the closeout (`fa42de0…:apps/portal/test/workspaces.test.ts:generic-api-key:16`,
`54d2603…:tests/…/WorkspaceDatabaseSecurityTests.cs:generic-api-key:304`, `39511d4…:src/…/20261209170844_WorkspaceOnboarding.cs:generic-api-key:150`),
and one conditionally in the final disposition, verified synthetic (`e0aa4e8…:tests/…/WorkspaceRedactionTests.cs:generic-api-key:23`,
the D-16 sentinel idempotency key). Full fingerprints and verification are in `docs/evidence/W01.md` §16.9. No allowlist,
ignore file or rule change; the final working tree has no finding.

**Completion:** W01 completion requires the I01, I01-T04 and I02 completion records, green automatic CI on the exact
revision (D6) and its evidence; the development exception D-1 waives none of these. Production gates stay open.

## Amendment A10 — Reconciliation of pre-B01 workspaces (owner-approved 2026-12-20)

**Record.** On 2026-12-20 the owner approved the B01 HIGH design, revision 3 (`docs/evidence/B01.md`, design commit
`c1fe20d`), and decision OD-B01-3. That decision was conditional on the owner's explicit confirmation that no persistent
shared database holds workspace data that must be preserved; the owner gave that confirmation the same day and approved
this amendment and `RECON-01` as a mandatory pre-deployment gate. The text below is the design's §5.11 as approved.

**A10 — Reconciliation of pre-B01 workspaces (owner decision, B01).** **Supersedes** §7's "runs a reconciliation job…"
bullet and, in part, A9.6's "B01's reconciliation of existing workspaces stays mandatory": the obligation moves from B01 to
a pre-deployment gate, tracked as amendment item `RECON-01`. No environment outside development and tests is deployed.
Workspaces created before B01 therefore exist only in disposable databases. B01 provisions trials only from
`WorkspaceCreated` deliveries (§7). It contains no backfill, and Billing never reads Workspaces tables (ADR-019 §2.1(4)). A
pre-B01 or failed workspace stays unprovisioned and fails closed. **Reconciliation remains mandatory before the first
deployment outside development:** that gate is met by one reviewed mechanism that delivers retained published events to a
consumer with no successful delivery (none, or dead), shared with U01's audit backfill (A9.6, D-18) and adopted by its own
HIGH design and ADR-016 amendment. That mechanism is also the repair path for a dead-lettered provisioning; H04
`ReconcileWorkspaceBilling` may adopt trial repair under its own design. Nothing is repaired by ad hoc SQL. Counting seats
as 1 at a later reconciliation stays correct, because an unprovisioned workspace cannot gain members (`InviteMember` and
`AcceptInvitation` are gated). No outbox purge may run before both handoffs (A9.6).

**Not changed by A10:** §7's other B01 obligations (consume `WorkspaceCreated` idempotently, no cycle), A9.6's U01 handoff
and its no-purge rule, and every production-readiness gate.

## Amendment A11 — Optional MFA, second-factor challenges and action-bound step-up (owner-approved 2026-12-20)

**Status:** owner-approved design (I04 design note `docs/evidence/I04.md` revision 3.1, `4ae273b`: architect and security
reviews of revision 1, the owner's focused corrections and one focused re-review, §12), implemented in the I04-T01 PR. The
contract change is CR-I04-01 (`docs/api/compatibility-exceptions/CR-I04-01.json`).

**A11.1 Sign-in with a second factor (supersedes A8.6's "MFA-enabled accounts get 401").** After a correct password, an
account with MFA active — the flag **or** an active authenticator, fail-closed — gets `200 {state: mfa_required,
challengeId}` and the `__Host-dr-mfa` cookie (HttpOnly, Secure, SameSite=Strict, Path=/, Max-Age 5 minutes; a 256-bit
binding secret under the purpose `DocRelay.Identity.MfaChallenge.v1`, stored only as its SHA-256). No session exists until
`verifySignInMfa` proves a TOTP or recovery code for that challenge: bound to the browser and to the account's security
stamp, five minutes, five failures, single use. No quota is consumed after the password check. A8.1's "longer remembered
sessions wait for MFA" is withdrawn: lifetimes stay idle 30 minutes / absolute 8 hours, and remember-me never extends them.

**A11.2 Factors.** RFC 6238 TOTP (HMAC-SHA1, 6 digits, 30-second steps, ±1 step) on framework primitives only; one step takes
effect once (a conditional `last_used_step` update). The secret is protected with the A8.5 ring under
`DocRelay.Identity.Mfa.TotpSecret.v1` and the user id; a secret that cannot be unprotected refuses TOTP without counting it.
**Data Protection keys must never be purged while a protected MFA secret exists.** Ten recovery codes per enrolment: 9 random
bytes as 12 Base64URL characters (72 bits), case-sensitive, stored only as salted PBKDF2 over the user id and the code
(independent of the ring), single use.

**A11.3 Budgets (extends A6/A8.3).** Per account, under the account lock, with the check, the verification and the failure
record in one always-committed transaction: TOTP at most 10 failures per 24-hour window with a progressive cooldown (1, 5,
15, 30 minutes, 1, 2, 4 hours); recovery codes at most 20 per window; nothing but the end of the window resets a budget.
Quota operations `mfa_verify` (per client, on the anonymous verification), `step_up_session` and `mfa_confirm_session` (per
session). Every limit answers the canonical `429 RATE_LIMITED` with `Retry-After`. **Residuals (development values only):** a
password holder can guess a TOTP code with ≈ 1.1 % probability per year of continuous attack, and can block the account's
second factor for up to 24 hours per window, repeatedly; before I03 the owner's only remedy is an open session or waiting. The
owner accepted this residual for development only; secure account recovery and a lockout-policy review are mandatory before
production release.

**A11.4 Step-up (criterion "Step-up süresi/eylemi server-side doğrulanır").** `stepUp` issues a five-minute, single-use,
server-side grant bound to the session, the action and, for a resource-scoped action, its resource (required; an omitted
resource is never a wildcard). Identity's own operations consume a grant in the same transaction as their effect (consumed
only by a committed success); endpoint metadata `RequireStepUp(action)` is required on every mapped business operation that
the contract flags `x-step-up-required: true` (an architecture gate). **Cross-plane consumption by later tenant operations is
not a general guarantee:** every consuming story must, in its own approved design and before implementing a sensitive
operation, resolve revocation between consumption and effect, live authorization, resource binding and transaction
boundaries (obligation SU-OB, `I04.md` §10).

**A11.5 Privileges (extends A8.2).** `docrelay_control` gets exact column grants on `identity.mfa_authenticators`,
`mfa_setups`, `mfa_recovery_codes`, `mfa_challenges`, `mfa_failure_budgets` and `step_up_grants` (no DELETE) and UPDATE of
`users.two_factor_enabled`; monotonic triggers stop terminal timestamps, the replay record, attempts and budgets from being
rewound. Every MFA, step-up and session mutation takes the account row lock first (users → challenge / setup / grant →
failure budget → authenticator → recovery codes → sessions). The step-up password check reuses RS-32, still the only
statement selecting `password_hash`. **Residual:** a compromised control credential can additionally disable MFA, insert
grants and challenges, and read protected secrets (useless without the ring) and recovery-code hashes (PBKDF2).

**A11.6 Policy (D1).** MFA is optional for every business user in development. Platform-administrator and production-
operator MFA stays mandatory and never depends on `identity.mfa_*`; no workspace-wide requirement without a new decision.

**A11.7 Portal dependency.** `qrcode-generator` 2.0.4 (MIT, no dependencies, no install scripts): pinned, browser-only,
rendered from its module matrix as SVG elements (I04-T02).

**Launch gates (not closed by A11):** production key management and retention; MFA for production access; threshold tuning,
notifications and account-targeted denial of service; a recovery procedure when both factors are lost; a CSP; O-1; R-4.

## Amendment A12 — U01 audit sink: §9 named-role messaging tables and the A9.6 mechanism (owner-approved 2026-12-21)

Approved with the U01 design (`docs/evidence/U01.md` revision 2.2 at `15a299c`, Appendix A.2); applied in U01-T01.

**A12.1 §9 amendments.** The §9 lead ("exactly the tables below, and nothing else"), rule 1 (`tenant_scope … TO PUBLIC`)
and the rule 2/5 listing are amended: `messaging.outbox_messages`, `inbox_messages` and `jobs` become named-role tables
(`tenant_scope TO docrelay_app`, plus the narrowed `catch_up_scheduler_select` `FOR SELECT TO docrelay_scheduler`
policies of ADR-016 Amendment A1), handled like the rule-2 tables. Rule 4 keeps holding for every remaining `TO PUBLIC`
table: `messaging.idempotency_requests`, the module tenant tables and `audit.audit_events`, which uses canonical rule 1.
The catalog invariants (`CatalogInvariants`, `MessagingCatalogExpectation`) are updated with negative fixtures.

**A12.2 A9.6 status.** The U01 backfill mechanism is ADR-016 Amendment A1, adopted for `audit.recorder`. The handoff is
**verified** only when the completion condition of U01 §5.4.8 has been recorded in the evidence for the database
concerned. Until then, and until `RECON-01` (A10) is verified, **no outbox purge** may be introduced. D-18 stays open.

## Amendment A13 — What a sender knows was not accepted, and the scope of N01 (owner-approved 2026-12-23)

Approved with the N01 design (`docs/evidence/N01.md` revision 4 at `549b4ed`, §4.7, OD-N01-5, Appendix A.3), for development; applied in
N01 PR 2 (#110, merged as `79302af`).

**A13.1 The mark (§8, A7.1, A7.4).** `SendOutcome` keeps its three outcomes. A transient outcome also says whether the server **cannot** have
accepted the message (`DefinitelyNotAccepted`). It is false by default, so a sender that does not know, or forgets to say, reports an
uncertain submission. The SMTP adapter sets it for a failure to connect, to agree on TLS or to log in, for a 4xx answer, for a rejected
sender, and for an interruption before the server accepted the recipient, because no content is sent before that.

**A13.2 Who decides about a repeat.** The caller. Tenant notifications (N01) repeat only what is marked, and never send an uncertain message
again (ADR-016 §8, `DeadLetterOnAmbiguous`). Identity's relay does not look at the mark: A7.4 and its accepted risk of a bounded
duplicate are unchanged.

**A13.3 Scope (§8, last bullet).** N01 reuses the port for tenant notifications. Suppression, asynchronous bounces and the signed provider
webhook belong to N03, per-workspace sender identity to V05. An immediate 5xx for the recipient is recorded as `bounced` by N01.

**A13.4 Implementation extension (owner-approved 2026-12-23 with PR #110 at `b8c0223`, for development; N01 evidence §14.2 item 6, §14.10).** It
covers exactly these two points:
- After the final 250 the SMTP adapter waits at most 5 seconds for the answer to QUIT, whatever `Email:Smtp:TimeoutSeconds` is. The outcome is
  already accepted by then. This applies to Identity's relay too.
- Two definite answers have always been reported as interruptions: 530 (authentication required) to a command of the submission, and a 5xx to
  DATA. They stay that for Identity's relay. The exact answer is passed on beside the outcome (`SendOutcome.Answer`), and tenant notifications use it:
  `auth_failed` with the server unavailable, and `message_rejected`, permanent. Both carry the mark of A13.1, because the server refused the message.

The scope of the shared sender does not grow beyond that. The QUIT limit is the only part that reaches Identity's relay; the owner
confirmed that effect on 2026-12-23. The relay's classification of outcomes and its retry policy stay unchanged. Any further change to either needs its own decision.

**A13.5 Mandatory gates (owner, 2026-12-23).** They stand before production and before any real recipient of an invitation email. All three are open:
1. durable recovery and verification of failed secret-expiry jobs;
2. monitoring and alerting for retained expired ciphertext. It has to cover both events 46001 and 46012, and it has to identify such ciphertext independently of them;
3. key rotation, key availability and revocation procedures (A8.5). The revocation procedure has to consider provider calls in flight.

Revoking a key of the notification ring does not act at once: the API and the Worker each go on with the ring in memory until they open it again, about once a minute. **That
interval is no deadline for a revocation from end to end** (N01 evidence §14.11). Live invitation email stays unauthorized.

**Tests:** `EmailSenderContractTests` assert the mark on every outcome; a future adapter must pass them (§8).
