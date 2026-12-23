# ADR-014 — F03 API pipeline: CQRS dispatcher (D-08), validation, HTTP contract primitives and contract tooling

- **Status:** Accepted (owner, 2026-11-29):
  - **Technical decisions §1–§5:** the custom dispatcher and FluentValidation adapter, the fixed behavior
    order, RFC 9457 Problem Details and fail-closed authorization, CSRF, ETag, cursors and the OpenAPI
    tooling, and port-only idempotency with a fail-closed 503 in production. D-08 is closed.
  - **The amended F03 acceptance scope:** idempotency contract semantics are verified with a test double
    only, and **F04-T04** is the durable PostgreSQL implementation.
  - **The dependency plan** this ADR refers to is governed by ADR-015 (**Accepted** 2026-11-29, gate
    `GATE-ADR015`).
- **Amended by ADR-021 (accepted 2026-12-14):** decision 4's fingerprint input for the opted-in `createTemplate`
  command only (deferred canonical digest from the validator); every other command keeps the eager fingerprint, and the
  behaviour order, store, scope, outcomes and replay semantics are unchanged. Effective with the T02 implementation.
- **Amended by ADR-022 (accepted 2026-12-18):** for `publishTemplate` only, decision 4's "plus the original `If-Match`"
  reads "plus every original precondition of the operation": the template precondition `X-Template-If-Match` is bound as
  the body-less operation's eager payload. Primitive, store, scope, outcomes and replay semantics are unchanged.
- **Date:** 2026-11-29
- **Owner:** product/engineering owner
- **Story:** F03 — API pipeline ve sözleşme (F03-T01..T03)
- **Impacted specs:** SAD §03 "Command / query pipeline", §17/§18 (D-08); API Specification §1–3, §8;
  API Implementation Guide §1–3, §8; ADR-012 §2 (dependency boundaries); ADR-013 decision 3 and the
  deferred-decisions table; backlog F03/F04 (see "Outstanding acceptance criterion")

## Owner decisions (2026-11-29)
| # | Question | Decision |
|---|---|---|
| 1 | D-08 dispatcher and validation | **Custom in-repo dispatcher + FluentValidation.** BuildingBlocks.Application stays free of FluentValidation; the adapter lives in an outer layer. Explicit DI registration, ordered pipeline behaviors. |
| 2 | OpenAPI tooling | **openapi-typescript + oasdiff**, pinned, licences verified, contract checks and type generation in CI. |
| 3 | Idempotency store | **Port only, no table.** No partial `messaging` schema and no table without its workspace-registry FK. Abstraction, conflict handling and contract tests run against test doubles. Durable idempotency is not advertised and dependent production mutations stay disabled until the PostgreSQL implementation exists. |
| 4 | SDK 10.0.404 | Reuse the existing user-local install from the F02 work; no system SDK change, no sudo. |

## Decisions

### 1. CQRS dispatcher (closes D-08)
- **Contracts (BuildingBlocks.Application, no packages):** `ICommand<TResult>`, `IQuery<TResult>`,
  `ICommandHandler<,>`, `IQueryHandler<,>`, `IPipelineBehavior<,>`, `IDispatcher`, `Result<T>` and `Error`.
  Handlers return `Result<T>`, which stays internal and is mapped to HTTP only in BuildingBlocks.Endpoints
  (API guide §8).
- **Explicit registration (BuildingBlocks.Infrastructure):** `AddDocRelayCqrs()` registers the dispatcher
  and the fixed behavior order. Modules register each handler with `AddCommandHandler<TCommand, TResult, THandler>()`
  or `AddQueryHandler<…>()`. There is no assembly scanning.
- **Fixed behavior order** (SAD §03), outermost first, owned centrally so no module can reorder it:
  1. `AuthorizationBehavior`: resolves exactly one `IRequestAuthorizer<TRequest>`. A request without an
     authorizer **fails closed** (403 `FORBIDDEN`) unless it implements `IPublicRequest`. On success with a
     workspace, the behavior calls `WorkspaceScope.Enter(verifiedWorkspaceId)`. That is the only production
     call site of `Enter()`, enforced by an architecture guardrail (ADR-013 decision 3).
  2. `ValidationBehavior`: runs every `IRequestValidator<TRequest>`; field errors → 400 `VALIDATION_FAILED`.
  3. `IdempotencyBehavior`: commands implementing `IIdempotentCommand` only (decision 4).
  4. The handler. It opens its own tenant transaction with `ExecuteInTenantTransactionAsync`, so the
     transaction stays on the module's own DbContext. Queries skip idempotency but still read in a scoped
     transaction (SAD §03).
- **Why custom:** about 200 lines, no licence or key management, and no dependency in Application. MediatR
  13+ is commercially licensed. The ban on MediatR in Application and Domain stays.

### 2. Validation (FluentValidation adapter)
- `IRequestValidator<TRequest>` is the port in BuildingBlocks.Application.
- **FluentValidation 12.2.0** (Apache-2.0, no dependencies on net8.0+) is referenced **only** by Infrastructure
  projects: BuildingBlocks.Infrastructure (the `FluentRequestValidator<T>` adapter) and module Infrastructure
  (concrete `AbstractValidator<TCommand>` classes). Register with `AddRequestValidator<TRequest, TValidator>()`.
  Architecture tests forbid it everywhere else.
- Validator messages are never returned. The adapter maps FluentValidation error codes to stable field codes
  (`REQUIRED`, `TOO_LONG`, `OUT_OF_RANGE`, `INVALID_FORMAT`, `INVALID`), which are localized from resources.
- Shape validation must not reveal cross-tenant existence. Domain guards remain authoritative.

### 3. HTTP pipeline (BuildingBlocks.Endpoints and the API host)
- **Middleware order:** exception handler → status-code problems → `Cache-Control: no-store` → routing →
  authentication → CSRF → authorization → endpoints.

  *Clarification (SEC-BOOTSTRAP-01, owner decisions OD-B-1, OD-B-2, OD-B-7 and OD-B-10, 2026-12-13):*
  - The four anonymous bootstrap operations (`POST /auth/register`, `/auth/email/verify`, `/auth/email/resend`,
    `/auth/session`) carry a request-body limit of 8 192 bytes as received (with chunked transfer, the chunk framing
    included; trailer fields are bounded by the server's request-header limits instead), declared as endpoint metadata (`RequestBodyLimit`) and enforced by the server. A larger body is
    answered 413 `PAYLOAD_TOO_LARGE` before it is bound and before the shared quota, validation or the handler; a
    chunked body that is already malformed in the bytes read before the limit may get the binder's 400 instead.
  - The order becomes "… → authorization → **body-limit guard** → endpoints". The guard acts only on endpoints with
    `RequestBodyLimit` metadata. When the server's effective limit is missing, unlimited, invalid or larger than the
    endpoint's, it refuses the request with 500 `INTERNAL_ERROR` and one Error event (42103) that names only the route
    pattern. It never reads the body, and it checks enforcement at its own position only.
  - Nothing reads a request body before routing and the security checks (convention, with regression tests).
  - Every other limit is unchanged: the host-wide transport limit, C-9 and the other endpoints. No other decision
    changes.
- **Route groups:** `/api/v1`, then one group per module tagged with the module name. The group
  **requires authorization by default** (fail closed); public operations must opt out with `AllowAnonymous()`.
- **Problem Details (RFC 9457):**
  - Exactly the OpenAPI `Problem` shape: `type`, `title`, `status`, `code`, `traceId`, optional `detail`,
    `instance` and `errors[]`. No other members, no stack trace, no exception text.
  - Media type `application/problem+json`; `type` is `urn:docrelay:problem:<code>`. A URN avoids asserting a
    production domain, which is still provisional.
  - `title` and field messages are localized from `ProblemMessages.resx` / `.tr.resx`. They mirror
    `docs/api/error_catalog.json` and a test fails on drift. Codes and statuses come from that catalog only.
  - **Language:** explicit `Accept-Language` `tr` or `en`, otherwise `en`. Actor/workspace locale fallback
    arrives with I0x/W0x. `Content-Language` is set on every response.
  - **Framework errors are mapped too:** 400 (malformed or unknown JSON) → `VALIDATION_FAILED`, 401 →
    `AUTH_REQUIRED`, 403 → `FORBIDDEN`, 404 and 405 → `NOT_FOUND` (405 is not in the contract and would reveal
    the route shape), 413, 415, 429, 500 → `INTERNAL_ERROR`, 503.
- **401/403 without redirects:** an `IAuthorizationMiddlewareResultHandler` writes 401 `AUTH_REQUIRED` or
  403 `FORBIDDEN` itself, so no authentication handler's challenge or forbid runs. A future cookie scheme
  (I02) cannot redirect API calls to a login page. **No authentication scheme is added.** `ICurrentActor`
  reads the authenticated principal through the documented claim names `sub` and `docrelay:aud`, which I02
  must issue.
- **CSRF:** every unsafe method on **every** endpoint needs the following. The middleware decides from
  endpoint metadata, never from the raw path: routing is case-insensitive, so a path-prefix test could be
  bypassed with `/API/V1`.
  - an `Origin` header that exactly matches `Api:AllowedOrigins`. Missing or foreign → 403 `CSRF_INVALID`;
  - a valid `X-CSRF-Token`, checked by ASP.NET Core antiforgery (shared framework, no package), with cookie
    `__Host-dr-csrf` (Secure, HttpOnly, SameSite=Strict, Path=/).

    *Clarification (SEC-CSRF-01, owner decision OD-SEC-4, 2026-12-12):* the token is read from the
    `X-CSRF-Token` header only. Form-body token transport is not supported: antiforgery form-body token
    extraction is disabled (`SuppressReadingTokenFromFormBody = true`, enforced at startup), so the antiforgery
    token check never reads or parses a request body. This clarifies the existing requirement; no other decision
    changes.

  Webhook endpoints opt out explicitly with `DisableCsrf()`, and must verify the provider signature instead.
  The token-issuing endpoints (`/auth/csrf`, `/recipient/csrf`, `/platform/csrf`) belong to I02/A02/ADM-04.
- **JSON:** camelCase, snake_case enums, unknown members rejected (`UnmappedMemberHandling.Disallow`).
  `Int64AsStringConverter` is available for `version` and other int64 fields.

### 4. Concurrency, idempotency and pagination primitives
- **ETag / If-Match (API guide §3):**
  - `EntityTag.For(resource, id, audience, variant, version)` builds an opaque strong tag
    (`"v1.<base64url SHA-256>"`) bound to the resource, audience, variant and persisted version.
  - Endpoints call `RequireIfMatch()`. A missing header or `*` (alone or inside a list) → 428
    `PRECONDITION_REQUIRED`. A tag that is
    weak, part of a list, or malformed is passed through and can never match.
  - Handlers compare the tag against the current version **inside** their transaction → 412 `VERSION_MISMATCH`.
    A database concurrency token remains each story's duty.
- **Idempotency (port only, owner decision 3):**
  - Port: `IIdempotencyStore`, with `ReserveAsync` → `Reserved` | `Replay(receipt)` | `Conflict` | `InProgress`,
    then `CompleteAsync` / `AbandonAsync`.
  - **Scope:** audience + actor digest + **authorized** workspace + operation + key. The behavior runs after
    authorization, so a replay is re-authorized.
  - **Fingerprint:** SHA-256 over the operation, the route resource and canonical JSON of the payload plus
    the original `If-Match`.
  - **Outcomes:** same key + different fingerprint → 409 `IDEMPOTENCY_CONFLICT`; in flight → 409
    `OPERATION_IN_PROGRESS`; replay → the handler's `ReplayAsync` returns the current state of the receipt's
    resource.
  - **Handler failure:** a failure `Result` → `AbandonAsync`, so a corrected retry is possible. Handler
    contract: a failure `Result` means **nothing was committed**.
  - **Handler exception:** the outcome is unknown, because the handler may have committed before throwing.
    The reservation stays in progress until it expires, so a retry gets 409 `OPERATION_IN_PROGRESS`
    instead of a second execution (fail safe).
  - **Binding requirement for the durable store (F04-T04):** reservation and completion must happen
    inside the handler's tenant transaction, through a unit-of-work hook, so a rollback also removes the
    reservation and a commit includes the receipt. This closes the gap between commit and `CompleteAsync`
    that a port outside the transaction cannot close.
  - The receipt holds only the resource id and the outcome status, never response bodies, secrets or URLs
    (Database Design `messaging.idempotency_requests`).
  - **Production default:** the API registers `UnavailableIdempotencyStore`, so every idempotent command
    **fails closed** with 503 `SERVICE_UNAVAILABLE`. The only working store is a test double.
    `IdempotencyStoreContractTests` is the abstract suite that the future PostgreSQL store must also pass:
    same and different payload, isolation across workspace/actor/operation, 32-way concurrent reservation,
    expiry and abandonment.
- **Cursor pagination:**
  - The cursor is opaque and protected with ASP.NET Core Data Protection (purpose `DocRelay.Cursor.v1`). It is
    bound to workspace, audience + subject, list name, a filter digest and the sort order, and carries the
    keyset position `(timestamp, id)`.
  - Any tampering, or a mismatch with the current request → 400 `INVALID_CURSOR`. Limit defaults to 25, max
    100. Filters apply after authorization.
  - Production Data Protection key storage and sharing across instances is an infrastructure decision, made
    with D-01 together with the cookie keys of I02.

### 5. Contract tooling (F03-T03)
| Tool | Version | Licence | Use |
|---|---|---|---|
| `openapi-typescript` | 7.13.0 (devDependency of `packages/api-types`) | MIT | Generates `packages/api-types/src/schema.d.ts` from `docs/api/openapi.yaml`. CI regenerates the file and fails on drift, and a type test proves the client types compile. |
| `oasdiff` | v1.41.0 binary, SHA-256 pinned per platform in `scripts/check_openapi_breaking.sh` | Apache-2.0 | `oasdiff breaking` of the PR's contract against the merge base on `main`; any `ERR`-level change fails CI. Downloaded in CI or on demand only. Not a repository dependency. |
| FluentValidation | 12.2.0 | Apache-2.0 | Decision 2 |

- `openapi-typescript` declares a peer dependency on `typescript ^5`. The repo pins TS 6.0.3, so
  `peerDependencyRules.allowedVersions` records that exception explicitly. Generation and type checks are
  verified on 6.0.3.
- **Runtime ⊆ contract:** `OpenApiRouteContractTests` enumerates every production `/api/v1` endpoint the API
  host maps and fails if its method and path template are missing from `openapi.yaml`. The parser is
  checked against the documented 179 operations. The contract stays contract-first (API Specification §8);
  no runtime OpenAPI generator package is added.

## Amended F03 acceptance scope (Accepted 2026-11-29)
**Criterion 3, "Aynı idempotency anahtarı farklı payload ile 409"** (same key with a different payload →
409; API-08), is amended. For F03 it reads:

> The idempotency **contract** (409 `IDEMPOTENCY_CONFLICT` on a changed payload, 409
> `OPERATION_IN_PROGRESS` while in flight, replay after re-authorization, and isolation by workspace,
> actor, operation and key) is implemented in the pipeline and tested end to end against the in-memory
> **test double** and `IdempotencyStoreContractTests`. **Durable PostgreSQL idempotency is not part of
> F03.**

- **Never claim the durable criterion is complete under F03.** The evidence, PR and any completion entry
  must say "test double only".
- **Production stays fail-closed.** `UnavailableIdempotencyStore` remains the registered default, and
  every idempotent command returns 503 `SERVICE_UNAVAILABLE`. This lasts until F04-T04 is merged with its
  transaction integration and tests. Removing the default before then is a reviewed change that must
  cite F04-T04's evidence.
- The other F03 criteria (401/403, 412/428, cursor binding) are fully met.

### F04-T04: durable idempotency (separately tracked)
- **Tracking:** `docs/backlog/dependency_amendments.csv`. The baseline `stories.csv` and
  `technical_tasks.csv` stay unchanged.
- **Dependencies:** F03 and **W00**. W00 is the registry prerequisite in ADR-015 §1, so F04-T04 does
  **not** wait for W01. F04 cannot complete without F04-T04.
- **Acceptance:**
  1. `messaging.idempotency_requests` exists exactly as Database Design §08 defines it, with
     `UNIQUE(workspace_id, id)`, the registry FK to `workspace.workspaces(id)`, ENABLE + FORCE RLS
     `tenant_scope`, and a least-privilege runtime grant. `CatalogInvariantTests` pass.
  2. The store passes `IdempotencyStoreContractTests` on real PostgreSQL, run as the runtime role.
  3. **Transaction integration.**
     - The reservation is inserted in the **same** tenant transaction as the side effect, and the receipt
       is written before commit.
     - A rollback removes the reservation.
     - A commit followed by an exception never runs the effect twice.
     - A failed `Complete` rolls back the effect.
     - Each case has a fault-injection test.
  4. **Concurrency:** parallel same-key requests produce one effect, enforced by the unique constraint
     rather than by an application lock, and are tested with 32 connections.
  5. **Production switch:** only after 1–4 pass is `UnavailableIdempotencyStore` replaced. The 503
     regression test is updated to assert the durable path.
- **Downstream:** every story that exposes an idempotent mutation (`CreateWorkspace` in W01, K02, upload
  finalize, review, export, batch) depends on F04-T04 through F04.
- **Bootstrap exception:** `CreateWorkspace` idempotency is keyed per user before the workspace exists
  (ADR-015 §4, Option B).

### Acyclic dependency plan (governed by ADR-015)
- **Where it lives:**
  - The plan is defined in ADR-015 and tracked in `docs/backlog/dependency_amendments.csv`.
  - Non-baseline approvals and completions are recorded in `docs/backlog/amendment_progress.json`.
  - `scripts/check_dependency_plan.py` validates all of this in CI, including approvals that point at an
    Accepted ADR and merged completion evidence.
- **Order:**
```
F01 → F02 → F03 (amended scope) → GATE-ADR015 → W00 → F04-T04 → F04 → F05
    → I01-T04 → I01 → I02 → W01 (no subscription) → … → ENT-00 → W03 / K01 → B01 (trials)
```
- **Holding F04:** `progress.json` keeps F04 in `blocked` until W00 is **verifiably** complete in
  `amendment_progress.json`, with evidence, a merged commit and an approved gate. `backlog.py next`
  (unchanged) therefore selects F05, not F04, after F03 merges.
- **F03 completion:** the completion entry is added only on owner instruction, and only with the
  "test double only" wording.

## F04 amendment: transaction / unit-of-work behavior (Accepted 2026-11-29, revision 3)
Status: **Accepted** by the owner on 2026-11-29. It was conditionally approved; the corrections are
incorporated in ADR-016 revision 3: the dedicated `attempt_fence`, and fenced `FinalizeDeadJob` under the
same lease re-verification rule as `CompleteJob`.
- **Revision 2** added worker command boundaries (A5), the lease-verification exception to the I/O rule
  (A2) and tests U16–U19.
- **Revision 3:** `ILeaseVerifier` may also run inside `StartJobCommand` and `FinalizeDeadJobCommand`
  while they hold the job row lock (ADR-016 §4). It amends decision 1
(fixed order) and decision 4 (idempotency). It implements ADR-014's binding F04-T04 requirement and the
ADR-015 §6 `TenantUnitOfWork`.

### A1. Fixed behavior order (amended)
Registered centrally in `AddDocRelayCqrs()`; modules cannot add or reorder behaviors:

`AuthorizationBehavior` → `ValidationBehavior` → **`TransactionBehavior`** → `IdempotencyBehavior` → handler

- **Eligible requests:** a **command** (`ICommand<T>`) whose authorization **entered a workspace scope**.
  `TransactionBehavior` opens the `ITenantUnitOfWork` **before** `ReserveAsync`. The transaction stays
  active through the handler, outbox writes and `CompleteAsync`, and commits once at the end.
- **Not eligible:**
  - **Queries:** they keep F02 behavior, with the handler's own scoped read transaction through
    `ExecuteInTenantTransactionAsync`. Nothing changes for them.
  - Public requests and commands that entered no scope (control-plane commands use their own data source,
    ADR-015).
- **Fail closed:** an `IIdempotentCommand` without an active unit of work → 503 `SERVICE_UNAVAILABLE`, and
  no effect.

### A2. Transaction ownership (one physical connection, one transaction)
| Concern | Owner | Mechanism |
|---|---|---|
| Port `ITenantUnitOfWork` (`BeginAsync`, `CommitAsync`, `RollbackAsync`, `IsActive`) | BuildingBlocks.Application | No EF / Npgsql types (ADR-012) |
| Implementation `TenantUnitOfWork` (scoped, one per DI scope) | BuildingBlocks.Infrastructure | Opens **one** `NpgsqlConnection` from `RuntimeDataSource` and **one** transaction. Owns commit and rollback. Never nests. |
| Context sharing | `TenantUnitOfWork.EnlistAsync(TenantDbContext)` | `Database.SetDbConnection(conn, contextOwnsConnection: false)` + `UseTransactionAsync(tx)`. `TenantScopeInterceptor.TransactionUsed` then sets `app.workspace_id` on the shared transaction (ADR-013 decision 4, unchanged). |
| Module work inside a unit of work | `ExecuteInTenantTransactionAsync` | When a unit of work is active in the DI scope, it **enlists** the context, runs the work and calls `SaveChanges`, **without** committing. Otherwise it behaves exactly as in F02. Independent nested transactions are still rejected. |
| Outbox, jobs, pointers, idempotency rows | `MessagingDbContext` (BuildingBlocks.Infrastructure) enlisted in the same unit of work | No module accesses another module's DbContext. Messaging is a building block (ADR-015 §6). |
| Raw ADO on the unit-of-work connection | Forbidden | A guardrail test checks this. All statements go through enlisted DbContexts, so the interceptor always applies. |

- **No external I/O inside a unit of work.** Command handlers must not call providers (email, storage,
  payment, HTTP). External effects are scheduled as outbox events or jobs and run by workers as
  *start (commit) → external call → complete (commit)* (ADR-016 §4–§5). An architecture guardrail forbids
  `HttpClient` / provider adapter dependencies in command handlers.
  - **The one permitted call inside a unit of work** is `ILeaseVerifier`: a read-only, single-row query
    on the **scheduler** data source, inside `StartJobCommand`, `CompleteJobCommand` and
    `FinalizeDeadJobCommand`, while the job row lock is held (ADR-016 §4). It is bounded by
    `statement_timeout`, and a failure rolls back the command. **Amended (ADR-016 Amendment A2, owner-approved
    2026-12-23, N01):** `PrepareExternalStepCommand` is the fourth command that may verify its lease this way.
- **Rollback rules:** every exception and every failure `Result` rolls back the **whole** mutation:
  reservation, business effect, outbox / job / pointer rows and receipt. **A failing `CompleteAsync` throws,
  which rolls back the business effect.** There is no partial commit.

### A3. Durable idempotency semantics (`PostgresIdempotencyStore`, F04-T04)
- **Reserve**, inside the unit of work:
  ```sql
  INSERT INTO messaging.idempotency_requests (...) VALUES (...)
  ON CONFLICT (workspace_id, actor_scope_hash, operation, idempotency_key)
  DO UPDATE SET request_hash = EXCLUDED.request_hash, resource_id = NULL, status_code = NULL,
                expires_at = EXCLUDED.expires_at, created_at = now()
  WHERE messaging.idempotency_requests.expires_at <= now()
  RETURNING id;
  ```
  A returned row means the key is **reserved**, either new or reusing an expired entry. Otherwise the live
  row is read:
  - a different `request_hash` → **Conflict** (409 `IDEMPOTENCY_CONFLICT`);
  - a receipt is present → **Replay**.
- **Concurrency comes from the unique constraint,** not an application lock. A concurrent request with the
  same key blocks on the uncommitted unique entry until the owner commits (it then sees **Replay** or
  **Conflict**) or rolls back (it then **reserves**). The block is bounded by `SET LOCAL lock_timeout`
  (configurable, default 5 s). A timeout becomes 409 `OPERATION_IN_PROGRESS`, and the waiter's whole
  transaction rolls back.
- **Complete:** an `UPDATE … SET resource_id, status_code` in the same transaction, before commit.
- **Abandon:** a no-op; rollback removes the reservation.
- **Replays are re-authorized,** because authorization runs before the unit of work. A replay runs the
  handler's read-only `ReplayAsync` inside the unit of work, with **no second business effect**.
- **The contract suite** gains a transactional variant that the PostgreSQL store must pass: same, different
  and expired payloads; isolation by workspace, actor, operation and key; block-then-replay; block-then-reserve
  after a rollback; lock timeout → in progress. The in-memory double keeps the non-transactional suite.
- **Production switch:** `UnavailableIdempotencyStore` stays registered until A4's tests pass on
  PostgreSQL. The switch is a separate, reviewed commit in the F04 PR, and the 503 regression test is
  updated to assert the durable path.

### A5. Worker commands (ADR-016 §5)
- **The orchestrator never opens a tenant transaction.** The non-transactional `JobOrchestrator` (Worker
  host) runs **separate** short commands, each in a **new DI scope** through the full pipeline:
  - `StartJobCommand`;
  - `PrepareExternalStepCommand`, only for a job type with an external step (ADR-016 Amendment A2, N01);
  - `CompleteJobCommand`;
  - `FinalizeDeadJobCommand`.
- **Each command** has its own unit of work and its own single `WorkspaceScope.Enter()` by
  `AuthorizationBehavior`, after `WorkerJobAuthorizer` allowed it (System actor plus a live lease).
- **External provider calls run only in the orchestrator,** between `Start` and `Complete`, with no
  database transaction open.
- **The System actor** comes only from the Worker host's `WorkerActorFactory`. It is never derived from
  client input, and never available in the API host.
- **`AuthorizationBehavior` remains the single `Enter()` call site.**

### A4. Mandatory PostgreSQL tests (transaction boundary)
| # | Test |
|---|---|
| U1 | Two contexts (a module test context plus `MessagingDbContext`) share **one** backend (`pg_backend_pid`) and **one** transaction (`txid_current`); the scope is set on adoption |
| U2 | A rollback removes the rows of both contexts, including outbox, job, pointer and reservation |
| U3 | A context cannot adopt a unit-of-work transaction without a scope; an independent nested transaction is rejected |
| U4 | After commit or rollback, the connection returns to the pool clean: no `app.workspace_id`, no open transaction (pool-reuse suite) |
| U5 | 32 concurrent same-key requests on 32 connections → exactly **one** business effect; the others replay or get 409 in progress |
| U6 | Same key, different payload → 409 `IDEMPOTENCY_CONFLICT`, and no effect |
| U7 | A replay after commit returns the same resource, with no second effect; a replay by an unauthorized actor → 404, with no receipt disclosed |
| U8 | Handler throws after its writes → everything rolls back; a retry with the same key reserves and runs once |
| U9 | A failure `Result` → rollback; the corrected retry reserves |
| U10 | Fault injection: `CompleteAsync` throws → the business effect and reservation are rolled back |
| U11 | Fault injection: the connection is killed mid-transaction (`pg_terminate_backend`) to simulate a crash → no partial rows; a retry runs once |
| U12 | An expired key is reused → it reserves again (domain unique keys still prevent duplicates) |
| U13 | Queries are unchanged: a query handler's own scoped transaction still works, with no unit of work opened |
| U14 | Without the durable store, or without a unit of work, an idempotent command → 503, with no effect |
| U15 | Guardrails: no raw ADO on the unit-of-work connection; no external-I/O dependency in command handlers; `AuthorizationBehavior` remains the single `Enter()` call site |
| U16 | Worker: `StartJob` and `CompleteJob` run in different DI scopes and different transactions (`txid_current`); each went through authorization, and a non-System actor is denied |
| U17 | Worker: during a job's external step, no runtime connection has an open transaction for that worker (`pg_stat_activity.xact_start` is NULL); a fake provider asserts that no ambient unit of work exists |
| U18 | Worker: `CompleteJob` with a replaced lease token, or with a newer started attempt, rolls back the inbox row and the consumer effect (ADR-016 Q20/Q21) |
| U19 | Worker: lease verification fails, or times out, inside `CompleteJob` → the whole completion rolls back; the pointer is retried or finalized, never completed `succeeded` |

## Consequences
- Every request needs an authorizer or an explicit `IPublicRequest` marker, and the workspace scope is entered
  in one audited place.
- Every API error has one stable, localized shape, including framework-generated errors.
- No mutation that requires `Idempotency-Key` can run in production until the durable store exists.
- Contract-breaking OpenAPI changes and stale TS types fail CI.

## Deferred
| Item | Owner |
|---|---|
| Durable idempotency store and registry FK | F04-T04, after W00 (not W01) |
| Authentication schemes, CSRF token endpoints, session rotation | I02 (business), A02 (recipient), ADM-04 (platform) |
| Membership/role authorizers | W01/W04 |
| Data Protection key ring storage and sharing | Infrastructure, with D-01 |
| Rate limiting (429 `RATE_LIMITED` mapping exists) | I02 and owning stories |
| Actor/workspace locale fallback | I0x/W0x |
| Forwarded headers behind a TLS-terminating proxy (trusted proxies only; until then non-HTTPS mutations fail closed). Since I01-T02 the portal's Identity gateway passes the client's `X-Forwarded-For` and `X-Forwarded-Proto` on, so the edge must overwrite both; smoke check before the first production environment: through the deployed edge, a spoofed `X-Forwarded-For` does not change the rate-limit partition and a spoofed `X-Forwarded-Proto` does not satisfy the API's HTTPS check | Infrastructure, with D-01 |
| Startup guard rejecting module-registered `IPipelineBehavior` types outside the central order | First story that registers module handlers |
| Time-limited cursors (`ToTimeLimitedDataProtector`); every page re-authorizes today | K03 |

**Security review (F03 PR, read-only reviewer).** Fixed:
- a CSRF bypass through path casing;
- unsafe endpoints outside `/api/v1` were not protected by default;
- `*` inside an `If-Match` list;
- the idempotency key was released after a handler exception, which could cause double execution.

Each fix has a regression test. The items above are deferred with owners.
