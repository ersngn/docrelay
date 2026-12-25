# DocRelay — Software Architecture Document (SAD)

**v0.1 · 14 Kasım 2026 · Proposed architecture / review draft**

## 01 — Mimari kapsam ve karar ilkeleri

DocRelay, sektör bağımsız B2B belge ve bilgi toplama otomasyonudur. Türkiye ve global pazar aynı kod tabanı ve eş zamanlı lansman hedefiyle desteklenir. TR/EN dil, TL/USD fiyat listeleri, mobil alıcı portalı, işletme ve platform yönetimi MVP'nin parçasıdır. SAD, PRD v0.1 ve UX Screen Specification v0.1 ile bağlantılı teknik tasarım önerisidir; kesinleşmiş ürün davranışlarını değiştirmez. Figma'daki 33 ana ekran ve 3 wizard durumu görsel referanstır; örnek verilerin tutarsız olduğu yerde PRD esas alınır.

| Mimari sürücü | Karşılık / öncelik |
|---|---|
| FR-004, FR-030–036 | Tenant izolasyonu ve kapsamlı alıcı erişimi; P0 |
| FR-040–046 | Güvenli dosya işleme, sürümleme ve export; P0 |
| FR-020–026 | Collection aggregate ve tutarlı yaşam döngüsü; P0 |
| FR-050–055 | Dayanıklı e-posta, retry, deduplication; P0 |
| FR-063–065 | Bölgesel fiyat ve backend entitlements; P0 |
| NFR-01–10 | İzleme, kurtarma, erişilebilirlik ve yayın kapıları |

### Mimari prensipler
- Önce modüler monolith; ayrı deploy edilen API, web ve worker. Domain sınırları ağ çağrısıyla değil derleme bağımlılığı ve açık kontratlarla korunur.
- CQRS mantıksal ayrım; tek PostgreSQL kaynağı. DDD yalnız davranışın yoğun olduğu aggregate'lerde; CRUD alanları sade kalır. Event sourcing kullanılmaz.
- Her dış işlemde başarısızlık ihtimali tasarlanır. DB transaction içinde e-posta, ödeme, scanner veya nesne depolama çağrısı yapılmaz.
- Minimum veri, minimum yetki; doğrulanmış workspace bağlamı, ayrı alıcı yetkisi, varsayılan erişim reddi.
- Recurring Collection, koşullu alanlar, OCR/AI, WhatsApp/SMS ve public integration API PRD P1/P2; MVP'de sadece genişleme noktaları bırakılır.

**Belge statüsü:** Teknik kararlar öneridir. Cloud, satın alma, saklama süreleri, OTP varsayılanı, ödeme sağlayıcısı, yasal aktarım ve güvenlik doğrulaması onay bekler. Bu doküman uygulanmış veya test edilmiş sistem iddiası değildir.

## 02 — Teknoloji ve container mimarisi

| Katman | Önerilen seçim | Gerekçe |
|---|---|---|
| Web | Next.js App Router, TypeScript, Tailwind v4 | Tek monorepo; TR/EN, SSR marketing ve portal |
| API | .NET 10 LTS, ASP.NET Core, EF Core 10 / Npgsql uyumlu sürüm | Mevcut ekip uzmanlığı; güncel güvenlik yamaları [1] |
| Identity | ASP.NET Core Identity + cookie/session | Parola, doğrulama, MFA; JWT public portal için zorunlu değil |
| Data | PostgreSQL 17 veya 18 managed | Relational integrity, JSONB, RLS; sürüm provider doğrulamasına bağlı |
| Async | PostgreSQL job store + .NET Worker | Broker maliyeti yok; durable leases ve retry |
| Storage | Private S3-compatible object storage | API'yi dosya trafiğinden ayırma; immutable version pinning |
| Security | Isolated AV worker (ClamAV aday), KMS, secrets manager | Tarama, encryption, key rotation |
| Telemetry | OpenTelemetry + managed log/metrics backend | Taşınabilir gözlemlenebilirlik |
| Delivery | Docker, GitHub Actions, IaC (Terraform/OpenTofu aday) | Reproducible build / deployment |

```text
Business browser / Recipient browser / Admin browser
                 │ HTTPS
           CDN · WAF · TLS
                 │
           Next.js Web / BFF ── /api/v1 ── ASP.NET Core API
                 │                               │
                 │ signed upload                 ├── PostgreSQL (schemas)
                 └─────────► private staging     └── Outbox / Jobs
                                  │                      │
                             scan worker ◄────── .NET Worker
                                  │                      ├── Email provider
                           clean private bucket          ├── Billing provider
                                                         └── Export / deletion
```

**Network:** Public edge yalnız web ve izinli upload endpoint'leri; DB private network, worker inbound public yok. Provider webhook'ları ayrı route/limit; scanner sandbox ayrı kimlik ve network policy. Browser storage ile doğrudan yalnız scoped upload/download. API iç route'ları BFF tarafından sabit allowlist üzerinden yönlendirilir; genel open proxy yok. Secret ve service credential browser'a girmez.

## 03 — Bounded contexts ve modül sınırları

| Modül / schema | Sahip olduğu domain | Diğerlerine açık kontrat |
|---|---|---|
| Identity / identity | User, credentials, sessions, MFA | IUserDirectory, session revoke |
| Workspaces / workspace | Workspace, Membership, Invitation | IWorkspaceAccess, role check |
| Contacts / contacts | Contact, Group, ImportJob | Contact snapshot / usable contact |
| Templates / templates | Template, TemplateVersion, fields | Published version snapshot |
| Collections / collections | Collection, Batch, Requirement, Review, Submission metadata | Create/send, review, apply scan outcome |
| Access / access | Link, OTP challenge, RecipientSession | Issue/revoke, validate scoped grant |
| Documents / documents | UploadSession, FileObject, scan state | Initiate/finalize, safe object read |
| Automation / automation | ReminderPolicy, Notification, Delivery | Schedule/cancel, send notification |
| Billing / billing | Plan, Price, Subscription, Entitlement, UsageLedger | Reserve/commit/release quotas |
| Exports / exports | ExportJob, ExportArtifact | Request/status/expire |
| Audit / audit | Append-only AuditEvent, admin action | Append security/business event |
| Reporting / reporting | Read projections / dashboard | Tenant-scoped read only |

Platform Operations is not a tenant bypass; admin endpoints orchestrate billing/ops, job and abuse functions through restricted contracts. Data retention is coordinated by a lifecycle job in Workspaces; each module deletes its own records or emits completion. Collections owns requirement acceptance; Documents owns file safety, not acceptance.

### Bağımlılık kuralları
- Domain depends on small SharedKernel only. Application depends on own Domain + other module Contracts. Infrastructure implements ports; Endpoints invoke application. Host composition root wires modules. No module imports another module's EF entities or DbContext.
- Synchronous calls only for immediate invariants (membership, quota, snapshot). Notifications, exports, projection and deletion use durable events/jobs. Cross-module SQL writes prohibited except explicit shared-transaction port; no distributed transaction.
- Use `IModule` composition, explicit contract DTOs and architecture tests. Reporting read model is not permission authority. Module dependencies must not form cycles; use events to remove cycles. **Amendment (ADR-019, accepted 2026-12-20):** the only exception is a component registered under ADR-019 §2.2 (ADR-019 §2.1–§2.6; in short: Contracts-only edges with exact type allow-lists, no synchronous invocation cycle and a declared lock order; project and assembly cycles stay forbidden). It is effective since ADR019-T01 was merged (2026-12-25). No component is registered, so every module cycle still fails.

## 04 — Solution structure ve uygulama katmanları

```text
DocRelay.slnx
src/
  Hosts/DocRelay.Api/                 # HTTP composition root
  Hosts/DocRelay.Worker/              # dispatch / scheduling
  BuildingBlocks/SharedKernel/        # Entity, ValueObject, DomainEvent
  BuildingBlocks/Application/         # Result, Error, clock, request context
  BuildingBlocks/Infrastructure/      # IModule; outbox, telemetry, storage primitives
  BuildingBlocks/Endpoints/           # IEndpointModule; HTTP-only route registration (ADR-012)
  Modules/Collections/
    DocRelay.Collections.Domain/
    DocRelay.Collections.Application/
    DocRelay.Collections.Infrastructure/
    DocRelay.Collections.Contracts/
    DocRelay.Collections.Endpoints/
  Modules/{Identity,Workspaces,Contacts,Templates,Access,Documents,
           Automation,Billing,Exports,Audit,Reporting}/
apps/                                 # separate deployable Next.js apps (ADR-012)
  portal/                             # authenticated business + recipient (+ platform until a separate ops origin is decided)
    app/[locale]/(business)/w/[workspaceId]/
    app/[locale]/(recipient)/r/
    app/[locale]/(platform)/ops/
    features/  components/  lib/api/  messages/
  marketing/                          # public site; no tenant data, cookies or API session
    app/[locale]/(marketing)/
packages/
  design-tokens/                      # approved tokens from docs/design (drift-checked); shared UI later in packages/ui
tests/ DocRelay.UnitTests/ DocRelay.IntegrationTests/ DocRelay.ArchitectureTests/ (E2E/ Security/ later)
infra/ docker/ iac/ .github/workflows/ docs/decisions/
```

**Amendment (ADR-012, accepted 2026-11-28):** the single `src/Web/` project in v0.1 is replaced by two
**separately deployable** Next.js apps, `apps/portal` and `apps/marketing`. They share only
`packages/design-tokens` (and a future `packages/ui`), and use separate hosts, cookies and access
policies. The marketing app never calls tenant APIs. Route-group names inside `apps/portal` are
indicative until F05.

**Building-block boundaries (ADR-012):**

| Project | May reference | Must not reference / contain |
|---|---|---|
| SharedKernel | nothing | any package, framework reference or other project |
| BuildingBlocks.Application | SharedKernel | ASP.NET Core, EF Core, Npgsql, FluentValidation, MediatR |
| BuildingBlocks.Infrastructure | SharedKernel, BuildingBlocks.Application; reviewed infrastructure packages | ASP.NET Core shared framework; BuildingBlocks.Endpoints |
| BuildingBlocks.Endpoints | SharedKernel, BuildingBlocks.Application; ASP.NET Core shared framework | BuildingBlocks.Infrastructure, persistence, storage or outbox types |
| Module Endpoints | own Application + Contracts, BuildingBlocks.Endpoints/Application, SharedKernel | own Domain/Infrastructure, BuildingBlocks.Infrastructure, any other module project |

`tests/DocRelay.ArchitectureTests` enforces these rules on both csproj references and compiled
assembly references, so transitive use (for example Endpoints using Domain types through Application)
also fails the build pipeline.

### Command / query pipeline
`Endpoint → identity + rate limit → workspace/recipient context → authorization → validation → idempotency → transactional handler → audit/outbox → response`. Queries skip command transaction/idempotency machinery but still use scoped DB transactions for RLS. Use lightweight in-process dispatcher over `ICommand<T>` / `IQuery<T>` and handlers. Decide MediatR vs custom dispatcher after license review; no framework dependency in Domain. FluentValidation adapter for shape validation if approved; domain guards remain authoritative. Explicit mapping for complex domain DTOs; EF projection for lists; avoid generic repository over every table. `ICollectionRepository` for aggregate persistence; `IUnitOfWork` only where transaction behavior is required.

**Refinement (ADR-014, technical decisions accepted by the owner 2026-11-29):** D-08 is resolved as an
in-repo dispatcher (no MediatR) with the fixed behavior order authorization → validation → idempotency
→ handler. `AuthorizationBehavior` is the only production caller of `WorkspaceScope.Enter()`.
FluentValidation 12.2.0 is used only in Infrastructure projects, behind `IRequestValidator<T>`.
Idempotency is a port only; the durable store is deferred (proposed F04-T04), so idempotent commands
fail closed with 503 until it exists (F04-T04, after the registry prerequisite W00, ADR-015).

**Coding standards:** English identifiers (ASCII); nullable enabled, analyzers, async cancellation, no hardcoded localized error message. Stable error codes such as `COLLECTION.VERSION_CONFLICT`; codes map to TR/EN resource strings. Domain does not depend on EF, HTTP, translation or billing SDK.

**Frontend:** Server Components where read-only; Client Components for builder/upload/review; state local to form, query cache for server data, no sensitive localStorage. API contracts generated from OpenAPI; auth and document screen routes no-store. Workspace switching invalidates query caches and remounts sensitive screens.

## 05 — Domain model ve transaction boundaries

| Aggregate root | Invariants / ownership |
|---|---|
| Workspace | One active owner minimum; membership changes authorized. Billing country has verification state. |
| ContactGroup | Unique members from same workspace; no cross-workspace association. |
| Template | Published version immutable; draft changes do not rewrite snapshots. |
| Collection | One recipient, one workspace; required items, status, owner assignment, due date, active link epoch. |
| Requirement (child) | Required flag, type, constraints, sequence; revision / active Submission reference. |
| Submission / Review | New attempt immutable after finalization; review bound to active submission and revision. Ret needs reason. |
| UploadSession | Workspace, requirement, actor, reserved bytes, expected file, expiry, exact object version. |
| Subscription / UsageAccount | Plan price snapshot and entitlement counters; quota concurrency controlled. |
| ExportJob | Immutable manifest and requester scope; artifact released only after checks. |

Business entity IDs UUID (UUIDv7 preferred where libraries support); UTC `DateTimeOffset`, IANA timezone for scheduling; use DB timestamp with time zone. Money in minor units; currency explicit. Typed IDs in domain optional; no float for prices. Template configuration uses versioned structured JSON for type-specific constraints, not arbitrary executable expressions. File requirement with multiple files: one submission attempt contains N finalized clean files; all files must pass before review; acceptance is attempt-level, not individual file acceptance in MVP. Re-upload rejected creates new attempt; no overwriting previous document versions.

### Collection state machine
| Transition | Guard / side effect |
|---|---|
| Draft → Active | Valid recipient & required item; reserve/consume active slot, create link and invite outbox atomically. |
| Active → Completed | Every required requirement Accepted or reasoned NotApplicable; optional may remain empty; release active slot, cancel schedules, emit event. |
| Active → Cancelled | Permission + reason; revoke grants, release slot, cancel new uploads/reminders. |
| Completed/Cancelled → Active | Permission + reason + quota; renew link epoch, recalculate requirements and schedules. |
| Completed/Cancelled → Archived | Retain prior terminal status; hide from operational list; retention still runs. |

Overdue = Active and deadline passed and outstanding work; not an independent persisted state. Link expiry is separate. Progress: accepted / applicable-required count; N/A excluded and shown separately; all N/A is reasoned completion but excluded from North Star if no actual response. Same row revision checked during review, resend and reopen; lock aggregate row or use optimistic concurrency consistently. On review accept, update Requirement and Collection in one transaction. A rejected or quarantined current attempt requires recipient action; previous accepted historical versions never silently replace current decision.

## 06 — PostgreSQL design ve tenant isolation

Schema per module, separate DbContext/migrations. DB role for runtime non-owner, no superuser/BYPASSRLS; DDL role only pipeline. EF query filters scope convenience; database RLS is defense-in-depth [2]. All tenant data has non-null WorkspaceId. Use `(workspace_id,id)` unique keys and matching composite FKs inside schemas; cross-module IDs checked by owning contract, and same database composite FK only where intentionally accepted coupling. All queries, job payloads, cache keys and object accesses scoped. Global users and workspace registry handled by restricted identity/control-plane queries, not unrestricted tenant-data policies.

```sql
ALTER TABLE collections.collections ENABLE ROW LEVEL SECURITY;
ALTER TABLE collections.collections FORCE ROW LEVEL SECURITY;
CREATE POLICY workspace_scope ON collections.collections
  USING (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  WITH CHECK (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
-- at start of scoped transaction; value derived from verified server context
SELECT set_config('app.workspace_id', :verified_workspace_id, true);
```

Transaction-local setting must run on same connection/transaction as query, including reads; fail closed if absent. No client-controlled ID directly passed to set_config. Connection pool reuse and exception paths tested; never leave session-scoped settings. RLS does not prove Membership or collection assignment; app authorization required. Avoid security-definer functions unless explicitly reviewed. Worker claims global minimal queue metadata through dedicated role/queries, then opens tenant-scoped transaction; worker and admin cannot bypass tenant content isolation. Audit table append only for runtime role; special audited maintenance role for purge.

### Index and read design
- Collections `(workspace_id,status,due_at,id)`, `(workspace_id,assignee_id,updated_at,id)`; requirements `(workspace_id,collection_id,status)`, submissions `(workspace_id,requirement_id,created_at desc)`.
- Contacts normalized email lookup per workspace (uniqueness policy depends on business rule); no global email deduplication across tenants. Unique job/event keys and webhook provider/event ID; partial index on due queued jobs.
- Cursor pagination with stable tiebreaker `(updated_at,id)`, query limits <=100, no unbounded exports. Dashboard query from indexed DB first; projection later; eventual consistency for dashboard only, not permission/quota.
- EF optimistic concurrency explicit numeric `Version`; conditional updates. Migrations expand–migrate–contract; backfill in batches; schema-only rollback where safe; PITR before destructive changes.

## 07 — Identity, authorization ve güvenli alıcı akışı

Business sign-in uses ASP.NET Core Identity; API sets secure HttpOnly session cookie through same-origin reverse proxy/BFF. Cookie scope and session store isolate business, recipient and admin sessions. Persist Data Protection keys encrypted, shared by replicas; rotate passwords/session grants on security change. CSRF tokens + Origin checks on cookie-authenticated mutation; SameSite Lax where appropriate; no token in localStorage. Owner/Admin MFA available at launch, required for platform admins and production operators; recommend enforcing owner MFA before sensitive exports, policy subject to approval. Lockout, enumeration-safe account recovery, rate limits and email verification.

| Actor | Access scope |
|---|---|
| Owner | Workspace, billing, role management, authorized documents |
| Admin | Workspace operations; owner transfer and restricted billing excluded unless policy permits |
| Member | Assigned collections and permitted contacts/templates; no tenant-wide file access |
| Viewer | Assigned read-only scope; download permission explicit |
| Recipient | Exactly one collection/contact and allowed current own submission actions |
| Platform Admin | Separate admin origin/session, MFA, metadata; no default file content access |

Resource authorization evaluates Membership live or short cache with invalidation; route WorkspaceId is a selector not authority. `AuthorizationHandler` per resource; ownership, assignment, collection state, link epoch and entitlement checked on API. Cross-tenant lookup returns indistinguishable 404, same-tenant forbidden 403 as appropriate. No generic user-provided storage keys or admin impersonation.

### Recipient grant lifecycle
1. Send creates random 256-bit opaque secret; store HMAC/hash with key version, expiry and revoke flag. Plain secret needed for delivery only, encrypted in short-lived outbox payload; never log it. **Amendment (N01, owner-approved 2026-12-23):** that payload is `automation.notifications.protected_payload`, erased in every final state; `messaging.outbox_messages` and event payloads never hold the secret. Link does not contain PII. GET serves minimal landing, no state-trusting side effect; POST exchanges secret after user action. Initial path scrubbed from proxy/APM; `Referrer-Policy: no-referrer`, no analytics on token route.
2. Server validates link, active collection, rate limits, and optional OTP policy. OTP random, hashed with server secret and challenge context, 5-minute expiry, max 5 attempts and resend cooldown (proposed); no enumeration. No login account required.
3. Exchange yields short-lived HttpOnly cookie grant, scoped workspace/collection/recipient/link epoch. Browser replaces URL with token-free route. Revalidate grant at each sensitive operation. Expired/revoked session returns safe retry; new link/OTP only via approved sender channel.
4. Link revoke or membership change bumps epoch, invalidates sessions and prevents new signed URLs. Already-issued storage URLs cannot reliably be revoked immediately; 1–5 min expiry + mediated download for strict revocation. Explicit resend creates fresh grant while invalidating old one if chosen.

## 08 — Secure document pipeline ve object lifecycle

Files never become public. Staging/quarantine and clean bucket separated with IAM; application signer cannot read unscanned objects. Random opaque object keys include workspace-scoped prefix; file names stored only as sanitized metadata. S3 presigned URLs can be replayed until expiration and overwrite same key [3]; therefore version pinning/conditional writes and one-time finalization are mandatory. Use provider feature test; if immutable version cannot be guaranteed use server-side upload gateway. Recommended 25 MB/file, max 10/file requirement pending pilot; reject ZIP, encrypted/password-protected, macro-enabled, executables and unsupported types in MVP. PDF/JPG/PNG/DOCX/XLSX/CSV allowed only after signature/content validation [4].

```text
Recipient → API: Init upload (permission/size/quota/reserve)
API → Recipient: short-lived signed upload + sessionId
Recipient → staging: direct PUT/POST (bounded size, checksum)
Recipient → API: Finalize(sessionId)
API → staging: verify HEAD/version/size/checksum; bind exact version
API → DB: PendingScan + durable ScanRequested atomically
Worker → scanner: stream exact pinned bytes; type/size/AV verify
Worker → clean: write immutable object; verify digest
Worker → DB: Clean OR Quarantined; emit FileScanCompleted
Collections consumer: all files clean → ReadyForReview
Reviewer → API: accept/reject current attempt with revision
```

Signed POST policy content-length or equivalent enforced path; provider limitations are not bypassed by trusting client-provided size. On finalize, verify independent object metadata and checksum (not ETag as content hash). Finalize idempotent and reserves exact version, locks session; overwrite after finalization cannot change scanned/served object. Failed copy or DB update leaves orphan cleanup/reconciliation; delete precise version after commit. Scanner network isolated, read staging exact version only, no broad clean read; time/CPU/decompression limits, signature update and fail closed on scanner error. OOXML archive parsing bounded; CSV exports protect formula injection. No active HTML/SVG preview; PDF rendered isolated sandbox/origin or attachment-only; never run untrusted content in main app origin. Download with Content-Disposition, nosniff and no-store. Scan result is safety precheck, not legal authenticity.

**Submission semantics:** UploadSession Initiated → Uploaded/Finalized → ScanPending → Clean/Quarantined/Failed; expiry releases reserved quota. File object and Requirement statuses distinct. Once attempt is sealed and all files are clean, it becomes reviewable. Text submissions skip scanner but validate schema and go to ReadyForReview. Partial multi-file uploads remain draft attempt; reminders suppressed only for bounded active scan/review, scan job escalation prevents silent stalls.

## 09 — CQRS, Outbox, Inbox ve background jobs

Domain events are in-memory until aggregate commit. Integration events persisted in owning module outbox in same transaction (durable job creation included); no broker in MVP. Dispatcher leases batches with `FOR UPDATE SKIP LOCKED`, sets `lease_until`, commits, processes outside transaction. Never hold DB lock during external HTTP. Consumer inserts unique Inbox `(consumer,event_id)` in transaction with domain write; acknowledgment after commit. Job status Queued → Running → Succeeded/RetryScheduled → DeadLetter; expired leases reclaimed, fencing token prevents stale worker completing newer lease. Retry exponential jitter, bounded attempts; operators replay after incident root-cause with audit and original event ID.

| Event v1 | Producer → consumer / effect |
|---|---|
| CollectionActivated | Collections → Automation schedule / Reporting |
| UploadFinalized | Documents → scanner job |
| FileScanCompleted | Documents → Collections exact attempt update |
| RequirementReviewed | Collections → Automation / Audit / Reporting |
| CollectionCompleted / Cancelled | Collections → Automation cancel / Reporting |
| SubscriptionChanged | Billing → entitlement projection / notification |
| ExportRequested | Exports → build job |
| RetentionDue | Workspaces lifecycle → module deletion handlers |

Event envelope: `eventId, eventType, schemaVersion, occurredAtUtc, workspaceId, aggregateId, aggregateVersion, correlationId, causationId, payload`. No raw document/text/token/email in integration payload; receiver fetches minimum needed under scope. Version ordering only per aggregate; ignore stale revisions/reconcile future gaps; don't assume global ordering. Outbox records short TTL on successful dispatch after operational policy; DLQ longer bounded retention. Job per tenant fairness (concurrency caps) and per provider backpressure; scan and email queue separate, large export job cannot block invitation.

### Reminder engine
Store local-time rule + IANA timezone + computed UTC due; deterministic schedule key `(workspace_id,collection_id,policy_version,occurrence_at,channel)`; DST ambiguous time deterministic choice and nonexistent time advance to next legal instant. When job due, re-read collection, pending/rejected items and policy; suppress if completed/cancelled/revoked or nothing requires action. Send generic email without document contents or sensitive field names by default, link to secure checklist. Distinguish operational vs marketing messages; bounce/complaint suppression and sender domain SPF/DKIM/DMARC. Recheck eligible state immediately before provider call; races with actual send cannot be perfectly eliminated, document narrow race. Use stable provider idempotency key if supported; if send outcome unknown and no provider deduplication, reconcile or mark `Unknown` rather than blindly resend. **Amendment (N01, owner-approved 2026-12-23):** for notifications `Unknown` is stored as `failed` with `outcome_unknown` and is never sent again automatically; SMTP has no outcome query to reconcile with. Exactly-once external delivery is not guaranteed; test effective dedupe with provider capabilities.

## 10 — API contracts ve kullanıcı arayüzü

REST `/api/v1`; OpenAPI as versioned artifact, generated TS client. JSON camelCase, Problem Details (RFC 9457), stable code, traceId, localization and field errors; no stack trace, secrets or internal identifiers in public errors. Use If-Match/version for mutating resources, 409/412 conflict, 422 domain validation, 429 Retry-After. Idempotency-Key for send, batch, upload finalize, review, export; unique scoped key + request-body hash + response/operation reference, TTL configurable; same key different payload returns conflict. 202 + status resource for async jobs. All portal routes use exchanged session rather than raw token in repeated URLs; intentional refinement of PRD's token route example.

| Endpoint group (illustrative) | Responsibility |
|---|---|
| POST /auth/register, /auth/session | Identity (verification, recovery, logout) |
| /workspaces/{w}/members, /invitations | Membership and roles |
| /workspaces/{w}/contacts, /contact-imports | Contacts/groups, async CSV |
| /workspaces/{w}/templates | Template revisions, publish |
| /workspaces/{w}/collections, /batches | Draft, batch, send, complete/cancel/reopen |
| /workspaces/{w}/collections/{c}/requirements/{r}/reviews | Review current attempt |
| POST /recipient/access/exchange, /otp/verify | Scoped session grant |
| /recipient/collection, /requirements/{r}/uploads | Checklist, init/finalize and submit |
| /workspaces/{w}/documents/{d}/download | Authorization, audit, signed URL |
| /workspaces/{w}/exports, /billing/usage | Async export and limits |
| POST /webhooks/billing/{provider}, /webhooks/email/{provider} | Verify raw-body signature; inbox |
| /platform/jobs, /workspaces, /incidents | Separate ops auth/policies; no file reads |

### UX/API integration
AUTH-01–04 identity/workspaces; BUS-01 reporting, BUS-02–05 collections/batches + access, BUS-06–07 reviews/documents, BUS-08 batch status, BUS-09–10 contacts, BUS-11–12 templates, BUS-13–14 automation/audit, BUS-15 exports, BUS-16–17 workspace/access, BUS-18 billing, BUS-19 retention, BUS-20 support metadata. REC-01 access, REC-02 checklist, REC-03 uploads/scan, REC-04 typed submission, REC-05 summary. ADM-01–04 ops dashboards, billing status, job/DLQ, abuse/privacy/audit. Collection Builder's 4 steps maintain draft server-side with revision and client-side unsaved changes warning; no actual send before final confirmation.

**Contract gate:** Detailed endpoint schemas and status transitions will be specified in API Specification; no final OpenAPI artifact is claimed here. Next.js server boundary can cache public marketing, never recipient or tenant responses. Public APIs use no-store. Poll job/file status with backoff; real-time WebSocket not required initially.

## 11 — Billing, entitlements ve iki pazar

| Plan hypothesis | TR / month | Global / month | Active collections / members / storage |
|---|---:|---:|---|
| Starter | 399 TL | $19 | 15 / 1 / 5 GB |
| Professional | 999 TL | $49 | 75 / 3 / 25 GB |
| Business | 2.490 TL | $99 | 250 / 10 / 100 GB |

Prices are proposal, not current sales or tax-inclusive claim. Plan, PriceVersion (country/currency/version/effective dates), Subscription, Entitlement, UsageLedger and Reservation modeled separately. Verified billing country selects eligible price; not IP. Use USD global list and TRY local list; checkout uses provider-eligible currency, tax and invoice rules confirmed before launch. `IBillingProvider` with checkout, cancel, subscription lookup and verified event adapter. Paddle candidate for MoR; iyzico candidate if local invoices/payment require it; commercial acceptance not assumed. Never store PAN/card CVV. Hosted checkout; return URL is not evidence of payment.

Webhook: capture bounded raw body → verify signature/timestamp [5] → dedup unique provider + event ID → persist inbox → 200 quickly → worker checks authoritative subscription (out-of-order event handling) → update state and entitlement atomically → audit/reconcile. Provider event at-least-once and possibly unordered [6]. Handle Trialing, Active, PastDue, Grace, Cancelled, Expired; cancellation at period end vs immediate distinct. Refunds/chargebacks require policy. Retry reconciliation daily; do not grant plan from browser cookie or callback.

**Quota invariants:** Active slot reserved transactionally under billing row lock or conditional update. Collection send consumes slot; completion/cancel releases exactly once; reopen reacquires. Drafts bounded separately anti-abuse. Storage bytes count clean + retained versions; reserve during init, reconcile actual bytes on finalize, release on confirmed delete. Temporary staging/export bytes separately capped. Existing active recipients keep bounded upload reservation in grace/over quota, no unlimited bypass; new requests restricted. Downgrade retains data per policy, no surprise deletion. Exports/deletion requests and privacy controls remain available under agreed retention policy. 14-day trial, grace length and fair-use limits remain proposals.

## 12 — Privacy, threat model ve audit strategy

| Threat | Control / verification |
|---|---|
| Cross-tenant IDOR / BOLA | Scoped claims + RLS + composite references + negative access tests |
| Link theft/leak | Opaque secret, no-referrer, exchange, OTP, expiry/revoke, rate limits |
| Upload malicious/overwrite | Pin exact version, isolated scanner, allowlist, quarantine, fail closed |
| Phishing / bulk email abuse | Verified business email, sending quotas, complaint/abuse workflow, disable workspace sending |
| CSRF/XSS/session theft | Secure cookies, CSRF + Origin, CSP, escaping, no active previews |
| Admin misuse | MFA, limited privileges, separation of duties, metadata-only support, audited break glass if approved |
| Insider/provider leak | KMS, least privilege, separate environments, restricted logs, vendor DPA |
| Replay/retries | Inbox/outbox dedupe, idempotency, webhook signature, lease fencing |
| Data destruction | Retention/hold controls, explicit destructive confirmation, restore drills |

Data classification: public marketing; internal operational metrics; confidential workspace metadata; restricted document/answer/link/credentials. No PII or file contents in telemetry, traces, provider messages or analytics; audit uses pseudonymous actor/object IDs. TLS in transit, managed encryption at rest incl. backup, key rotation and access log. Strict CSP, dependency scanning, secrets scanning, threat review, penetration test before public launch.

AuditEvent: event_id, workspace_id (nullable for control-plane), actor_type/id, action, resource_type/id, result, UTC, correlation_id, reason_code; sensitive free text stored only in authorized domain record. Append-only application permission; no claim of immutable/WORM until storage configured. Download issuance recorded distinct from actual transfer; storage access telemetry optionally correlates actual GET. Privileged admin audit separate; content access break-glass excluded from MVP unless approved and legally justified.

TR and global data map includes DB, storage, backups, email, payment, scanner, telemetry and support. Single region is only permitted after legal review of transfers and subprocessors; if blocked, deploy same code per approved data region, route workspace residency, no cross-region document replication by default. DPA, notice, lawful basis, retention, subprocessors, breach runbook and DSAR workflows reviewed prior to real customer data. No blanket compliance claim; healthcare/biometric/minor/highly regulated workflows disabled by policy pending separate assessment. Document content never used for AI training.

## 13 — Retention, deletion, export ve backup

Retention policies at workspace + plan boundary: illustrative 90 days after close, 7 days quarantine, 24 h export expiry, 24–48 h expired upload cleanup; actual terms and legal hold TBD. Data retention job calculates effective RetentionUntil; legal hold prevents deletion; support cannot silently override. Mark `DeletionPending` and revoke access immediately, then idempotently remove all precise object versions, derived previews, export artifacts and associated personal metadata/answer data; check delete outcomes; confirm only after required stores succeed. Backups age out per schedule; retain minimal deletion ledger to suppress restored deleted records; after restore, apply deletion ledger before opening traffic. Audit retention separate, legally reviewed. Avoid permanent object lock without assessing erasure needs.

ZIP export async: permission check at request, snapshot authorized clean version IDs, no cross-tenant manifest; deterministic safe names (strip traversal, control chars, collisions), stream file objects with memory ceiling, bounded total size, private encrypted artifact, expiry. Recheck requester and resource access on status/download; revoke on membership loss, cancellation/deletion; ZIP contains manifest and selected version metadata, not raw token. Only approved clean documents by default; include other clean submissions only with explicit policy. Job partial failure no misleading complete artifact; retry/rebuild from manifest. No password-protected export unless reviewed; secure URL instead of attachment.

Backup: managed PostgreSQL PITR (baseline RPO <=24h/RTO <=8h from PRD); storage versioning + lifecycle, encrypted backups separate account/role; coordinate DB snapshot and object version retention; before restore, verify objects referenced by DB and missing versions, run deletion/tombstone reconciliation and pause scheduler/email provider. Smoke tests on restored non-public environment. Restore procedure: incident declaration → isolate → recover DB & object versions → replay deletion ledger → validate permissions/data/queues → reopen, record measured RPO/RTO. Quarterly rehearsal recommended; before launch mandatory.

## 14 — Deployment, environments ve CI/CD

MVP proposed provider-neutral topology with concrete AWS candidate: CloudFront/WAF and ALB, ECS Fargate (Web, API, Worker and scanner isolation), RDS PostgreSQL private, S3 quarantine/clean/export buckets, KMS/Secrets Manager, SES or transactional email adapter, OTel collector/managed monitoring. Region EU candidate only if approved; no hard choice until cost, residency and vendor terms verified. Simpler managed container service equivalent acceptable. No Kubernetes initially. Deploy 2 API/web replicas if availability budget permits; worker autoscaling by backlog and separate scanner limits. DB Multi-AZ for paid production if required by validated SLO; dev/staging single instance. Private DB access, no public inbound admin; IaC separate accounts/projects and IAM roles. Staging uses synthetic data, provider sandbox, never copies live documents.

```text
GitHub PR → lint + unit + architecture + integration (Postgres/S3 stub)
         → SAST / SCA / secret scan / container scan / SBOM
         → build immutable image → staging deploy + migrate
         → E2E / security smoke / upload and webhook contract checks
         → manual production approval → backup + compatible migration
         → rolling deploy → health/smoke → observe → rollback image if safe
```

Production migrations via separate one-shot job with DDL role; API cannot change schema. Backward compatibility for rolling deploy, schema rollback not automatic; forward fix for irreversible change. Feature flags control TR/global signup, provider routing, risky file types and beta cohorts; no tenant bypass flag. GitHub Actions OIDC for cloud role (no long-lived deploy keys), branch protection, reviewed PRs, environment approval and release evidence. API liveness (`GET /health/live`) has no dependency checks; readiness (`/health/ready`, planned) checks DB connectivity and migration compatibility. Both are infrastructure probes outside the versioned `/api/v1` business contract and are not routed through the public edge (API Specification §1.1, ADR-012); worker heartbeat/job lag; scanner unavailable disables document release, not health falsely green. Secret rotation runbook; emergency kill switch for email/exports/upload.

## 15 — NFR, capacity ve cost model

| SLO / target hypothesis | Measurement / gate |
|---|---|
| API availability >=99.5% monthly | Valid external synthetic/API success; define exclusions; ~3.6h/30-day error budget |
| API p95 <500 ms (file transfer excluded) | Load test 20 RPS sustained, 50 burst, with 100 tenant dataset; tune after measurement |
| Scan p95 <120s for allowed <=25 MB | From finalized to terminal scan; alert on oldest queued >5 min |
| Reminder schedule lag p95 <5 min | Due→provider attempt, not delivered timestamp |
| RPO<=24h, RTO<=8h | Restore rehearsal; file + DB consistency |
| Security | Zero unresolved critical/high tenant or file findings, launch pen test |
| UX | WCAG 2.2 AA target; E2E mobile + TR/EN flows |

Capacity scenario, not forecast: 100 workspaces × 50 active recipients × 10 files/month × 3 MB average = 50,000 files / 150 GB new objects per month (decimal). At 90-day retention steady-state ~450 GB primary file data before versions, copies, staging, backups; without deletion ~1.8 TB/year. Peak workload assume 20% files in 2 hours = ~1.4 uploads/s average during peak, test burst 5–10/s. Use file-size percentiles; AV concurrency benchmark actual scan CPU/time (e.g. 10 s avg × 1.4/s ≈14 concurrent scans at peak, before headroom). Do not size from monthly average alone.

Cost model: monthly = container-hours + DB instance/storage/IO + object GB-month + PUT/GET + egress + scanner compute + emails + telemetry + backup + payment fees + support. Measure storage per workspace and email/scan/export counts; configure budgets and abuse thresholds. No fixed cloud dollar quote; supplier rates and region not confirmed. Scale trigger: sustained p95 or queue lag SLO breaches after tuning; move worker pools separately, tune SQL indexes, add caching only where measured. At 1000 workspaces model 10× scenario separately, not promised capacity.

## 16 — Observability, reliability ve testing strategy

OpenTelemetry trace from HTTP → outbox/job → provider where possible. Structured logs with correlationId, actor type, masked IDs, operation and result. No file names, token routes, Authorization, answers or raw webhook bodies in telemetry. Metrics: request rate/error/p95, DB connections/locks, oldest outbox age, retries/DLQ, scan lag/quarantine, quota reservations, storage orphan count, email bounce/complaint, webhook lag, paid entitlement mismatch, export and deletion lag. Avoid high-cardinality tenant labels in generic metrics; tenant usage aggregate in DB. Alerts: security token brute force, cross-scope attempts, 5xx burn, job backlog, antivirus stale signature, backup age, provider auth failure. Ops runbooks: disable offending send, quarantine pending, circuit breaker, replay with approval; record incident timeline. Product analytics event IDs deduped; completed collections counted only with real response, no PII.

| Test type | Mandatory scope |
|---|---|
| Unit | State guards, required/N/A completion, reminder eligibility, quota math, OTP rules |
| Integration (Testcontainers) | PostgreSQL RLS, pool reuse, EF transaction/outbox, concurrency, migrations |
| Storage contract | Version pinning, replay/overwrite, checksum/size, expired upload, cleanup using real staging provider |
| Architecture tests | Module dependencies, no domain EF/HTTP, no cross-schema write bypass |
| E2E (Playwright) | AUTH→BUS→REC→Review→Export; TR/EN, mobile, role denied; provider sandbox |
| Fault / security | worker crash after lease/side effect, webhook duplicate/order, BOLA/IDOR, CSRF, malware test fixture, no-store |
| Performance / recovery | 100 tenants, slow scanner, DB contention, quota race, restore + deletion ledger |

Release gate mapping: AT-02 tenant batch isolation; AT-03/04 file safety; AT-05 cross-tenant DB and object; AT-06 current attempt revision; AT-07 dedupe and ambiguous send handling; AT-08 closure/reminder suppression; AT-09 revoked link; AT-10 quota/grace; AT-11 localization; AT-12 deletion; AT-13 restore; AT-14 role revoke/signed URL TTL. Tests not executed by this SAD; acceptance evidence required in CI/staging. QA uses only synthetic files, e.g. standardized harmless AV test fixture in isolated stage.

## 17 — ADR register, growth path ve implementation plan

| ADR | Decision (proposed) | Rejected initial alternative / trigger |
|---|---|---|
| ADR-001 | Modular monolith + separate worker | Microservices now; extract when independent scaling/team boundary proven |
| ADR-002 | PostgreSQL + logical CQRS | Mongo read model/Redis initially; add measured projections/cache |
| ADR-003 | Multi-tenant shared DB + RLS | DB per tenant now; isolate enterprise/region only approved need |
| ADR-004 | Private storage + version-pinned scan | API streaming every upload; fallback if immutable provider guarantee fails |
| ADR-005 | Cookie session + scoped recipient grant | Long-lived browser JWT; public API token later if needed |
| ADR-006 | DB outbox/inbox + lease worker | RabbitMQ/Kafka upfront; add broker when throughput/fanout justifies |
| ADR-007 | Provider abstraction for billing/email/storage | Hardcoded SDK in domain; adapter contract tests |
| ADR-008 | TR/EN + regional price lists | Separate product forks; same code with config |
| ADR-009 | Explicit domain ownership & review revision | Shared EF model / cross-module CRUD |
| ADR-010 | Single approved data region candidate | Global replication by default; residency gate first |
| ADR-012 | F01 foundation: separate portal/marketing apps, BuildingBlocks.Endpoints, toolchain pins, xUnit v3 + in-repo architecture tests | **Accepted 2026-11-28** (`docs/decisions/ADR-012-…`); single `src/Web` app rejected |
| ADR-013 | Tenant persistence: `docrelay_migrator`/`docrelay_app` roles, Migrator job, transaction-local scope, mandatory RLS + EF filter/guards, no provider retries; `WorkspaceScope.Enter()` only after authorization | **Accepted 2026-11-29** (`docs/decisions/ADR-013-…`); W01 onboarding design is a mandatory dependency |

Extraction strategy: Documents/scan worker easiest operational separation; then Automation/Exports by workload; Billing separate only when ownership and SLA justify. Keep event envelope version and contract backward compatibility, strangler routing, outbox dual delivery only with dedupe; no dual-write without reconciliation. Database ownership split through export/backfill/CDC plan and verify; no mandatory broker until need. Collections core stays coherent to avoid distributed aggregate transaction.

| Milestone | Deliverable / exit criteria |
|---|---|
| M0 Foundation | Repo, CI, ADR approval, auth + workspace + RLS test, IaC baseline |
| M1 Core | Contacts/templates, draft/send/batch, quota reservation and outbox |
| M2 Recipient + Documents | Link/OTP grant, actual provider upload + quarantine, review state machine |
| M3 Async ops | Reminders, exports, audit, dashboard, DLQ and job replay controls |
| M4 Commerce & privacy | TR/global pricing checkout, webhook, retention, admin controls, data notices |
| M5 Launch gate | Load, security, restore, provider contracts and legal review; beta feedback |

**Next documents:** Database Design & ER Diagram (table dictionaries, composite keys, indexes, RLS migration strategy); API Specification (OpenAPI, DTOs, conflict and idempotency semantics); Product Backlog (epics, stories, testable acceptance). SAD change control: ADR status proposed/accepted/superseded with owner/date, PRD conflict resolution through product review.

## 18 — Open decisions, traceability ve kaynaklar

| ID | Pending decision / owner |
|---|---|
| D-01 | Cloud + region, transfer agreements and allowed launch countries / product + counsel |
| D-02 | Storage provider version pinning, content-length enforcement, AV engine benchmark / backend + security |
| D-03 | MFA policy, link TTL, OTP default and portal privacy wording / security + product |
| D-04 | Price/region verification, billing country, provider fees & invoice/tax / finance + product |
| D-05 | Retention, backup lifecycle, quarantine/export TTL, legal holds / counsel + ops |
| D-06 | Member/Viewer granular permissions and reopen/override behavior / product + security |
| D-07 | Grace, hard storage/active quotas, abuse caps, support metadata / product + ops |
| D-08 | Shared dispatcher/library license choices, package versions, IaC / engineering — **resolved in ADR-014, accepted 2026-11-29** (custom dispatcher + FluentValidation in Infrastructure; openapi-typescript + oasdiff) |
| D-09 | Initial load profile and HA budget; availability and recovery sign-off / engineering + finance |
| D-10 | Figma variants, sample data consistency and production UI localization / design |

### Internal reference documents
DocRelay_PRD_v0.1.md — 13 Kasım 2026, FR/BR/NFR/AT baseline. DocRelay_UX_Screen_Spec_v0.1.md — 33 main screens. DocRelay_UI_Design_System_v0.1.md — tokens, localization, accessibility. High-Fidelity UI v0.1 — https://www.figma.com/design/VjVePU52x4HyvX7rohWSNe (visual draft, 36 frames). Where diagram/demo samples conflict, PRD and accepted ADRs govern.

### External technical references (checked 14 Nov 2026)
[1] Microsoft .NET Support Policy — https://dotnet.microsoft.com/en-us/platform/support/policy
[2] PostgreSQL Row Security Policies — https://www.postgresql.org/docs/current/ddl-rowsecurity.html
[3] Amazon S3 presigned URL mechanics — https://docs.aws.amazon.com/AmazonS3/latest/userguide/using-presigned-url.html
[4] OWASP File Upload Cheat Sheet — https://cheatsheetseries.owasp.org/cheatsheets/File_Upload_Cheat_Sheet.html
[5] Paddle webhook signature verification — https://developer.paddle.com/webhooks/about/signature-verification/
[6] Paddle webhook delivery model — https://developer.paddle.com/webhooks/about/how-webhooks-work/

**Approval status:** v0.1 proposed. No implementation, infrastructure provisioning, security certification, provider contract, legal approval, load benchmark or recovery test executed. Documentation choices above are architecture hypotheses to be validated before deployment.
