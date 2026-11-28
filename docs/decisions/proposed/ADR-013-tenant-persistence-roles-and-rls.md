# ADR-013 — Tenant persistence: database roles, migrations, transaction-local scope and RLS conventions

- **Status:** Proposed. Owner review is needed before it moves to `docs/decisions/`. It implements
  approved SAD §06/§14/§16 and Database Design §02/§06 and does not supersede them.
- **Date:** 2026-11-29
- **Story:** F02 — Database migration ve tenant transaction (F02-T01..T03)
- **Impacted specs:** SAD §06, §14, §16; Database Design §02, §06; `ef/IntegrationNotes.cs`;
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

### 1. Roles and bootstrap
- `docrelay_migrator`: LOGIN, NOSUPERUSER, NOBYPASSRLS, NOCREATEROLE, NOCREATEDB. It owns every
  module schema and table and is used only by `src/Hosts/DocRelay.Migrator`. It has `CREATE` on the
  database so it can create schemas.
- `docrelay_app`: LOGIN, NOSUPERUSER, NOBYPASSRLS, NOCREATEROLE, NOCREATEDB, NOINHERIT and no role
  memberships. It owns nothing, has no `CREATE` on any schema and no `TEMP`. It holds only
  `CONNECT` plus explicit per-table DML grants; there are **no default privileges**, so a new table
  is inaccessible until its migration grants access.
- PUBLIC gets nothing on the database or the `public` schema.
- Roles are created by `infra/db/bootstrap-roles.sql`, run by a cluster administrator (local compose
  superuser, production IaC/DBA). Application code and migrations never create roles.
- The script is idempotent and corrects drift:
  - re-asserts role attributes;
  - `RESET ALL` role and database-role settings for `docrelay_app`;
  - revokes its memberships `GRANTED BY` each recorded grantor (PostgreSQL 16+ semantics);
  - revokes direct database and `public` schema privileges;
  - revokes EXECUTE on future migrator functions from PUBLIC.
- It then **fails closed** if any membership, default-privilege entry, role setting, CREATE or TEMP
  privilege, or database ownership by a DocRelay role remains.
- Passwords:
  - Interactive: set them with psql `\password`, which hides input and sends a SCRAM hash.
  - Automation: pass a pre-hashed SCRAM verifier in the optional `docrelay.*_password` session settings.
  - Password errors are re-raised without the statement text.
  - Production may use IAM or certificate auth instead.
- The production grant matrix and the control-plane, scheduler and recipient roles (Database Design
  §02) are **not** decided here. They arrive with I01/W01, F04 and A02 respectively.

### 2. Migrations
- Each module has its own DbContext (`ModuleDbContext`, or `TenantDbContext` for tenant modules),
  default schema and history table `<schema>.__ef_migrations_history`.
- F02 adds one `InitialSchema` migration per module. It creates the schema, revokes PUBLIC and grants
  `USAGE` to the runtime role. It adds **no tables**: business tables belong to their stories (the
  workspace registry and memberships are W01).
- The Migrator applies modules in a fixed order: Identity, then Workspaces (registry), then the rest.
  It runs only when the **login** role (`session_user`) is `docrelay_migrator` with no role switch and
  without SUPERUSER or BYPASSRLS. Managed-cloud admin roles and the runtime role are refused. API and
  Worker never migrate.
- Migrations are generated with the pinned local tool `dotnet-ef` 10.0.15
  (`.config/dotnet-tools.json`), with the Migrator as startup project and design-time factories that
  never connect.
- Tenant tables must call `AddTenantTableSecurity(schema, table, privileges)`, or
  `AddRegistryTableSecurity` for the registry. These emit ENABLE + FORCE RLS, the `tenant_scope`
  policy on `NULLIF(current_setting('app.workspace_id', true), '')::uuid` for USING and WITH CHECK,
  and the runtime grant. Identifiers are validated.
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

### 3. Transaction-local workspace scope
- `WorkspaceScope` (BuildingBlocks.Application) is per DI scope. Code that has verified membership or
  a grant enters it once with a non-empty id, and it cannot switch tenants afterwards.
- `TenantScopeInterceptor` is attached to every tenant DbContext:
  - refuses to begin or adopt a transaction without a scope;
  - runs `SELECT set_config('app.workspace_id', $1, true)` on the same connection and transaction
    when a transaction starts or is adopted, with the id as a bind parameter;
  - rejects **every** EF command that is not inside such a transaction, reads included.
- The interceptor also drops a transaction's mark on commit, rollback or failure, and rolls the
  transaction back if `set_config` itself fails.
- `ExecuteInTenantTransactionAsync` is the unit of work: begin, work, SaveChanges, commit, with
  rollback on exception. Nested tenant transactions are rejected. `AutoTransactionBehavior.Always`
  makes any `SaveChanges` run in a scoped transaction, even a single-statement one.
- `TenantDbContext`:
  - **Sealed model building:** `ModuleDbContext.OnModelCreating` is sealed. Modules configure in
    `ConfigureModel`, and the tenant rules always run last, so call order can't remove them.
  - **Named filter:** it adds the **named** query filter `TenantScope` on every `ITenantRow` hierarchy
    root (owned and derived types inherit it). Module filters must also be named, so they coexist and
    `IgnoreQueryFilters(["ModuleFilter"])` keeps the tenant filter.
  - **Model validation:** model building fails if an entity has a `WorkspaceId` but doesn't implement
    `ITenantRow`, or if a tenant type's hierarchy root isn't a tenant row.
  - **Write guard (tracked entities):** Added rows must carry the scoped workspace. Modified and Deleted
    rows must originally belong to it. WorkspaceId never changes. Bulk `ExecuteUpdate`/`ExecuteDelete`
    bypass the change tracker and rely on RLS USING/WITH CHECK, which is tested.
  - **No pooling:** tenant contexts must not use DbContext pooling, because the scope binds per instance.
    A unit test enforces scoped registration.
- `RuntimeDataSource` (one pooled Npgsql data source; the raw source is `internal`, so modules can't
  bypass the interceptor). It checks every new physical connection and refuses it unless all of these
  hold:
  - `session_user = current_user = docrelay_app`, so privileged credentials can't hide behind
    `Options=-c role=…`;
  - no SUPERUSER, BYPASSRLS, CREATEROLE or CREATEDB;
  - no role memberships;
  - no ownership of the database, any schema or any relation;
  - **no preset `app.workspace_id`** from a role default or the connection string. A default would
    survive the pool reset and turn "no scope" into "some tenant".

  It also forces `Enlist=false`, `NoResetOnClose=false`, `Multiplexing=false`,
  `IncludeErrorDetail=false` and `LogParameters=false`.
- Provider retries stay disabled. If enabled later, the whole tenant transaction must run inside the
  execution strategy.

### 4. Dependencies
| Package / tool | Version | Licence | Basis |
|---|---|---|---|
| Microsoft.EntityFrameworkCore(.Relational, .Design) | 10.0.15 | MIT | Database Design §01 (EF Core 10) |
| Npgsql, Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.4 | PostgreSQL License | Database Design §01 (Npgsql 10) |
| Testcontainers.PostgreSql | 4.17.0 (test only) | MIT | SAD §16 |
| dotnet-ef (local tool) | 10.0.15 | MIT | migration authoring only |

No naming-convention library (for example EFCore.NamingConventions) is added. Snake_case column
mapping is explicit until the first business entity story decides otherwise.

## Consequences
- Isolation holds at the database even when EF filters are bypassed (`IgnoreQueryFilters`, `FromSql`,
  raw ADO.NET on the scoped transaction). Integration tests prove this on a test-only probe schema
  that uses the same conventions.
- Every tenant data access needs a verified scope and an explicit tenant transaction. Code without one
  fails loudly rather than returning other tenants' or empty data silently.
- Local development needs the bootstrap step once per database (`docs/development/LOCAL_ENVIRONMENT.md`).
- The setting is a defense-in-depth context marker, not an authentication boundary. A compromised
  runtime credential or SQL injection could set it (Database Design §02), so application
  authorization (W04/F03) remains mandatory.

## Open items (not decided here)
- Production grant matrix; control-plane (identity/workspace discovery), scheduler (F04) and
  recipient roles; per-environment role names.
- The workspace registry table and its cross-schema FK from tenant tables (W01). The
  convention is proven here only on the probe schema.
- Snake_case naming strategy for EF entities; UUIDv7 generation policy at the database level.
- A readiness endpoint (`/health/ready`) with migration-compatibility checks (API Specification §1.1, later story).
- Connection retry/execution-strategy policy and PgBouncer (transaction pooling) compatibility. With
  transaction pooling, `set_config(..., true)` stays correct, but this must be re-verified before
  adopting it. **Known gap:** Database Design §02 asks for retry tests. Retries are disabled in F02,
  so there is nothing to test yet; enabling them requires those tests.
- Creating a new workspace: the registry policy requires `app.workspace_id` to equal the new id, so the
  W01 onboarding flow must define how a not-yet-member user enters the scope of a freshly generated id
  (an approved control-plane operation, Database Design §02 "Bootstrap").
- `messaging` (outbox/inbox/jobs) schema and the multi-context shared-connection unit of work: F04.
- Bootstrap requires PostgreSQL 16+ (`REVOKE … GRANTED BY` semantics); the local and test image is 17.8.
- A tenant-table primary key on `id` alone lets a duplicate-id insert reveal that a UUID exists in
  another tenant. The impact is negligible with random or UUIDv7 ids; reconsider for guessable keys.
