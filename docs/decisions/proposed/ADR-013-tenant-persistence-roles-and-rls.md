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
  superuser, production IaC/DBA). The script is idempotent, re-asserts attributes and revokes stray
  memberships. Passwords are optional session settings (`docrelay.*_password`), so they never live
  in files. Production may use IAM or certificate auth instead. Application code and migrations never
  create roles.
- The production grant matrix and the control-plane, scheduler and recipient roles (Database Design
  §02) are **not** decided here. They arrive with I01/W01, F04 and A02 respectively.

### 2. Migrations
- Each module has its own DbContext (`ModuleDbContext`, or `TenantDbContext` for tenant modules),
  default schema and history table `<schema>.__ef_migrations_history`.
- F02 adds one `InitialSchema` migration per module. It creates the schema, revokes PUBLIC and grants
  `USAGE` to the runtime role. It adds **no tables**: business tables belong to their stories (the
  workspace registry and memberships are W01).
- The Migrator applies modules in a fixed order: Identity, then Workspaces (registry), then the rest.
  It refuses to run as a superuser, a BYPASSRLS role or the runtime role. API and Worker never migrate.
- Migrations are generated with the pinned local tool `dotnet-ef` 10.0.15
  (`.config/dotnet-tools.json`), with the Migrator as startup project and design-time factories that
  never connect.
- Tenant tables must call `AddTenantTableSecurity(schema, table, privileges)`, or
  `AddRegistryTableSecurity` for the registry. These emit ENABLE + FORCE RLS, the `tenant_scope`
  policy on `NULLIF(current_setting('app.workspace_id', true), '')::uuid` for USING and WITH CHECK,
  and the runtime grant. Identifiers are validated.
- `CatalogInvariantTests` fails CI if any table with a `workspace_id` column lacks forced RLS and the
  policy, or if the runtime role holds TRUNCATE, REFERENCES or TRIGGER anywhere.

### 3. Transaction-local workspace scope
- `WorkspaceScope` (BuildingBlocks.Application) is per DI scope. Code that has verified membership or
  a grant enters it once with a non-empty id, and it cannot switch tenants afterwards.
- `TenantScopeInterceptor` is attached to every tenant DbContext:
  - refuses to begin or adopt a transaction without a scope;
  - runs `SELECT set_config('app.workspace_id', $1, true)` on the same connection and transaction
    when a transaction starts or is adopted, with the id as a bind parameter;
  - rejects **every** EF command that is not inside such a transaction, reads included.
- `ExecuteInTenantTransactionAsync` is the unit of work: begin, work, SaveChanges, commit, with
  rollback on exception. Nested tenant transactions are rejected.
- `TenantDbContext`:
  - adds a query filter on every `ITenantRow`;
  - rejects new rows whose WorkspaceId differs from the scope, and any change to WorkspaceId;
  - fails model building if an entity has a `WorkspaceId` but doesn't implement `ITenantRow`.
- `RuntimeDataSource` (one pooled Npgsql data source):
  - checks every new physical connection and refuses superuser, BYPASSRLS or object-owner credentials;
  - disables ambient enlistment;
  - keeps Npgsql's reset of pooled connections.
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
  transaction pooling, `set_config(..., true)` stays correct, but this must be re-verified before adopting it.
