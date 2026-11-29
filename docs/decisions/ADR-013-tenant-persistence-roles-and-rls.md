# ADR-013 — Tenant persistence: database roles, migrations, transaction-local scope and RLS conventions

- **Status:** Accepted, with the owner's conditions below (2026-11-29). Implements and refines approved
  SAD §06/§14/§16 and Database Design §02/§06; where this ADR is more specific, it governs.
- **Date:** proposed 2026-11-29; accepted 2026-11-29
- **Owner:** product/engineering owner. Accepted on review of PR #5 with seven conditions, all
  implemented (see the implementation note).
- **Story:** F02 — Database migration ve tenant transaction (F02-T01..T03)
- **Impacted specs:** SAD §06, §14, §16, §17; Database Design §02, §06; `ef/IntegrationNotes.cs`;
  `security-smoke.reference.sql`; ADR-012

## Context
The approved documents fix the principles:
- shared database, one schema per module, a separate DbContext and history table per module;
- a transaction-local `app.workspace_id`;
- ENABLE + FORCE RLS with the `tenant_scope` policy and `UNIQUE (workspace_id, id)` composite keys;
- a non-owner runtime role without BYPASSRLS, and a separate DDL role used only by a one-shot
  migration job;
- EF filters as defense in depth;
- Testcontainers integration tests.

They do **not** fix role names, how roles are created, how the setting is applied in EF, or how
module schemas are created before any business table exists. This ADR records those choices.
No cloud region, storage provider or CQRS dispatcher is chosen (D-01, D-02, D-08 stay open).

## Decisions

### 1. Roles and bootstrap (owner conditions 1 and 7)
- **`docrelay_migrator`:** LOGIN, NOSUPERUSER, NOBYPASSRLS, NOCREATEROLE, NOCREATEDB. It owns every
  module schema and table and is used only by `src/Hosts/DocRelay.Migrator`. It has `CREATE` on the
  database so it can create schemas.
- **`docrelay_app`:** LOGIN, NOSUPERUSER, NOBYPASSRLS, NOCREATEROLE, NOCREATEDB, NOINHERIT, and no role
  memberships. It owns nothing, has no `CREATE` on any schema and no `TEMP`. It holds only `CONNECT`
  plus explicit per-table DML grants; there are **no default privileges**, so a new table is
  inaccessible until its migration grants access.
- **PUBLIC** gets nothing on the database or the `public` schema.
- **Who creates roles:** `infra/db/bootstrap-roles.sql`, run by a cluster administrator (local compose
  superuser, production IaC/DBA). Application code and migrations never create roles.
- **Passwords:**
  - Interactive: set them with psql `\password`, which hides input and sends a SCRAM hash.
  - Automation: pass a pre-hashed SCRAM verifier in the optional `docrelay.*_password` session settings.
  - Password errors are re-raised without the statement text.
  - Production may use IAM or certificate auth instead.
- **Drift handling:** the script is idempotent. It repairs only what is safe to repair automatically,
  and it **fails closed** (raises an exception, applies nothing) when an invariant cannot be restored
  safely:

| Drift | Handling |
|---|---|
| Role attributes (SUPERUSER, BYPASSRLS, CREATEROLE, CREATEDB, REPLICATION, INHERIT) | **Repaired** by `ALTER ROLE`, then **asserted** |
| Role or database-role settings (e.g. a default `app.workspace_id`) | **Repaired** (`RESET ALL`), then asserted |
| Memberships of `docrelay_app`, including those granted by other admins | **Repaired** (`REVOKE … GRANTED BY grantor`), then asserted |
| Direct database privileges (CREATE, TEMP) or `public` schema privileges | **Repaired** (revoke, then grant exactly CONNECT), then asserted |
| PUBLIC privileges on the database or `public` schema; EXECUTE on future migrator functions | **Repaired** |
| Default privileges granting anything to `docrelay_app` | **Fail closed.** Removing them could change other owners' future grants; needs a deliberate fix |
| `docrelay_app` owns a schema or relation | **Fail closed.** Re-homing ownership affects data and policies; reassign deliberately |
| The database is owned by a DocRelay role | **Fail closed** |

- **Out of scope here:** the production grant matrix and the control-plane, scheduler and recipient
  roles. See the deferred decisions.

### 2. Migrations
- Each module has its own DbContext (`ModuleDbContext`, or `TenantDbContext` for tenant modules),
  default schema and history table `<schema>.__ef_migrations_history`.
- F02 adds one `InitialSchema` migration per module. It creates the schema, revokes PUBLIC and grants
  `USAGE` to the runtime role. It adds **no tables**: business tables belong to their stories.
- The Migrator applies modules in a fixed order: Identity, then Workspaces (registry), then the rest.
  It runs only when the **login** role (`session_user`) is `docrelay_migrator` with no role switch and
  without SUPERUSER or BYPASSRLS. API and Worker never migrate.
- Migrations are generated with the pinned local tool `dotnet-ef` 10.0.15
  (`.config/dotnet-tools.json`), with the Migrator as startup project and design-time factories that
  never connect.
- Tenant tables must call `AddTenantTableSecurity(schema, table, privileges)`, or
  `AddRegistryTableSecurity` for the registry. These emit ENABLE + FORCE RLS, the `tenant_scope`
  policy on `NULLIF(current_setting('app.workspace_id', true), '')::uuid` for USING and WITH CHECK,
  and the runtime grant. Identifiers are validated, and `public` / `information_schema` are rejected.
- `CatalogInvariantTests` evaluates `pg_catalog` and fails CI if any of these holds:
  - a table the runtime role can access, or any `workspace_id` table, lacks ENABLE + FORCE RLS. The
    only exceptions are a reviewed, currently empty list of global tables.
  - an RLS table doesn't have exactly one policy that is `tenant_scope`, PERMISSIVE, FOR ALL and TO
    PUBLIC, with USING and WITH CHECK exactly equal to PostgreSQL's deparse of the canonical
    expression (`workspace_id`, or `id` for registry tables).
  - `workspace_id` is nullable, or `UNIQUE (workspace_id, id)` is missing.
  - a foreign key between two `workspace_id` tables omits `workspace_id` on either side.
  - the runtime role holds TRUNCATE, REFERENCES or TRIGGER.
- Negative fixtures prove that each rule fires.

### 3. Authorization contract for `WorkspaceScope.Enter()` (owner condition 3, mandatory)
- `WorkspaceScope.Enter(id)` may be called **only after** application-level authentication and
  authorization succeeded **for that exact workspace**. That means one of:
  - a live, active membership with the required role or assignment (business/platform);
  - a valid, unexpired, unrevoked recipient grant whose workspace and link epoch match (recipient).
- Ids from a route, query string, header, cookie value or body are **selectors, not authority**
  (SAD §07). Never enter a scope with them unless that check has just passed.
- **RLS does not replace authentication or authorization.** RLS, the EF filter, the write guard and
  the interceptor only confine data to the workspace that was entered. They don't decide whether the
  caller may access that workspace, or which rows, roles, assignments or downloads within it are
  permitted. A wrong `Enter()` exposes that whole workspace.
- Ownership: authentication belongs to I0x stories; workspace membership and roles to W01/W04; the
  API pipeline that performs authorization before entering the scope to F03. The contract is
  restated in the `WorkspaceScope` XML documentation and in `docs/development/LOCAL_ENVIRONMENT.md`.

### 4. Transaction-local workspace scope (owner condition 2)
- **`WorkspaceScope`** (BuildingBlocks.Application) is per DI scope. It is entered once with a
  non-empty id and cannot switch tenants.
- **`TenantScopeInterceptor`**, attached to every tenant DbContext:
  - refuses to begin or adopt a transaction without a scope;
  - runs `SELECT set_config('app.workspace_id', $1, true)` on the same connection and transaction
    when a transaction starts or is adopted, with the id as a bind parameter;
  - rejects **every** EF command outside such a transaction, reads included;
  - drops a transaction's mark on commit, rollback or failure, and rolls back if `set_config` fails;
  - is the only code allowed to call `set_config('app.workspace_id', …)` (guardrail test).
- **`ExecuteInTenantTransactionAsync`** is the unit of work: begin, work, SaveChanges, commit, with
  rollback on exception. Nested tenant transactions are rejected. `AutoTransactionBehavior.Always`
  makes any `SaveChanges` run in a scoped transaction.
- **`TenantDbContext`:**
  - **Sealed model building:** `OnModelCreating` is sealed. Modules configure in `ConfigureModel`,
    and the tenant rules always run last.
  - **Named filter:** the **named** `TenantScope` query filter sits on every `ITenantRow` hierarchy
    root. Module filters must be named too.
  - **Model validation:** model building fails for an entity with a `WorkspaceId` that isn't an
    `ITenantRow`.
  - **Write guard (tracked entities):** Added rows carry the scope; Modified and Deleted rows must
    originally belong to it; WorkspaceId is immutable. Bulk `ExecuteUpdate`/`ExecuteDelete` rely on
    RLS, which is tested.
  - **No pooling:** no DbContext pooling, enforced by a unit test and a source guardrail.
- **`RuntimeDataSource`** (one pooled Npgsql data source; the raw source is `internal`). It refuses a
  new physical connection unless all of these hold:
  - `session_user = current_user = docrelay_app`;
  - no SUPERUSER, BYPASSRLS, CREATEROLE or CREATEDB, and no memberships;
  - no ownership of the database, any schema or any relation;
  - no preset `app.workspace_id`.

  It forces `Enlist`, `NoResetOnClose`, `Multiplexing`, `IncludeErrorDetail` and `LogParameters`
  off.

### 5. Provider retries stay disabled (owner condition 4)
- No execution strategy with retries is configured. A retried statement could run outside the scoped
  transaction or repeat a non-idempotent side effect.
- **Regression tests:**
  - every runtime-registered tenant context (11) and every Migrator context (12) asserts
    `CreateExecutionStrategy().RetriesOnFailure == false`;
  - a source guardrail fails CI if `src/` contains `EnableRetryOnFailure`, a custom
    `ExecutionStrategy(…)`, `AddDbContextPool` or `AddPooledDbContextFactory`.
- Enabling retries requires an ADR amendment, an execution-strategy design that wraps the **whole**
  tenant transaction, and the retry tests requested by Database Design §02.

### 6. Dependencies
| Package / tool | Version | Licence | Basis |
|---|---|---|---|
| Microsoft.EntityFrameworkCore(.Relational, .Design) | 10.0.15 | MIT | Database Design §01 (EF Core 10) |
| Npgsql, Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.4 | PostgreSQL License | Database Design §01 (Npgsql 10) |
| Testcontainers.PostgreSql | 4.17.0 (test only) | MIT | SAD §16 |
| dotnet-ef (local tool) | 10.0.15 | MIT | migration authoring only |

No naming-convention library is added; snake_case mapping stays explicit for now.

## Mandatory W01 design dependency: workspace onboarding and bootstrap authorization (owner condition 5)
**W01 (Workspace onboarding) must not be implemented until its design resolves this problem and the
owner approves it, as an ADR or an ADR-013 amendment.**

- **The problem:** `workspace.workspaces` will use the registry policy (`id = app.workspace_id`), and
  every tenant table references that registry. Creating a workspace therefore requires entering the
  scope of an id that **does not exist yet**, for a user who **is not yet a member**. That conflicts
  with condition 3: there is no membership to authorize against.
- **W01 must specify all of the following:**
  1. **Approved control-plane operation.** Workspace creation is a dedicated, audited control-plane
     command (Database Design §02 "Bootstrap"). It runs for an authenticated, verified user (I0x),
     under an approved registration and rate-limit policy, and is never a generic tenant endpoint.
  2. **Server-generated id.** The new workspace id is generated server-side (UUIDv7), never accepted
     from the client. The scope for that id is entered only inside this command.
  3. **One atomic transaction.** Registry row, owner membership, default settings and audit/outbox
     records are created atomically. The W01 criterion is "Üyelik ve owner atomik oluşur" (membership
     and owner are created atomically).
  4. **Which database role and policy permit it.** Choose explicitly between the runtime role under
     the registry policy (WITH CHECK `id = scope`) and a narrowly granted control-plane role. Neither
     may be able to read or modify other workspaces.
  5. **Workspace discovery and switching.** Listing a user's own memberships happens before any scope
     exists, so it needs a restricted control-plane query or role. That is not a tenant-scope bypass.
  6. **Negative tests.** No scope reuse after creation; no creation on behalf of another user; replay
     and idempotency; a user who is not a member cannot enter the new id.

## Deferred decisions and future ownership (owner condition 6)
| Decision | Owner (story / decision) | Notes |
|---|---|---|
| Workspace onboarding / bootstrap authorization | **W01 (mandatory, blocking)** | See the section above |
| Production grant matrix and per-environment role names | Security review before the first production environment (G01 / D-01) | Database Design §02 "production grant matrix ayrı güvenlik incelemesi" (a separate security review) |
| Control-plane role(s): identity, workspace discovery | I01 / W01 | Restricted queries; not a tenant RLS bypass |
| Scheduler / worker claim role and the `messaging` schema (outbox, inbox, jobs) | F04 | Global queue metadata only, then a scoped worker transaction (Database Design §02) |
| Recipient session access path | A02 | Grant-derived scope under the condition 3 contract |
| PgBouncer / transaction pooling compatibility | Infra decision with D-01 (cloud/region), before adopting a pooler | `set_config(…, true)` is expected to stay correct under transaction pooling; re-verify with the pool-reuse suite |
| Provider retries / execution strategy | ADR amendment when needed | Disabled and regression-tested (decision 5) |
| Readiness endpoint `/health/ready` (DB + migration compatibility) | Deployment-readiness story (SAD §14) | Liveness exists (ADR-012) |
| Snake_case naming strategy; DB-level UUIDv7 policy | First business-entity story (W01) | Explicit mapping until then |
| Duplicate-id existence disclosure through an id-only primary key | Revisit if any key becomes guessable | Negligible with UUIDv7 |
| Bootstrap requires PostgreSQL 16+ (`REVOKE … GRANTED BY`); **raised to ≥ 17 by W00** (`uuid_extract_version`, ADR-015 implementation notes) | D-01 provider choice | Local and test image is 17.8 |

## Consequences
- Isolation holds at the database even when EF filters are bypassed (`IgnoreQueryFilters`, `FromSql`,
  raw ADO.NET on the scoped transaction, bulk operations). This is proven on a test-only probe schema
  that uses the same conventions.
- Every tenant data access needs an **authorized** scope and an explicit tenant transaction. Code
  without one fails loudly.
- Local development needs the bootstrap step once per database (`docs/development/LOCAL_ENVIRONMENT.md`).
- The setting is a context marker, not an authentication boundary. A compromised runtime credential
  or SQL injection could set it, so condition 3 and the application authorization stories are
  mandatory.

## Implementation note (PR #5, branch `task/F02-tenant-transaction`)
| Owner condition | Implementation |
|---|---|
| 1. Keep roles + Migrator host | Unchanged; decision 1 and §2 |
| 2. Transaction scope, RLS, EF filter, write guards | Unchanged; decision 4 |
| 3. `Enter()` only after authorization | Decision 3; `WorkspaceScope` XML docs; `LOCAL_ENVIRONMENT.md` |
| 4. Retries disabled + regression test | Decision 5; `TenantModelTests` (runtime + Migrator contexts), `PersistenceGuardrailTests` |
| 5. W01 dependency | "Mandatory W01 design dependency" section |
| 6. Deferred decisions with owners | Deferred decisions table |
| 7. Safe drift repair, fail closed otherwise | Decision 1 table; ownership assertion added; `RoleDriftTests` (3) |

Evidence: `docs/evidence/F02.md`.
