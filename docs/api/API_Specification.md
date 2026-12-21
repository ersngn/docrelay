# DocRelay — API Specification & Endpoint Design v0.1

15 November 2026 | Draft for implementation review

**181 operations / 208 schema components / 33 screen IDs / 12 modules / 33 error codes.** (I02 added `getSignInState` and `SignInState`, ADR-015 A8.6; I04 added the operation `getMfaStatus` and the schemas `MfaStatus`, `StepUpGrantRequest`, `StepUpGrantResult` and `StepUpAction`, CR-I04-01.)


## Contract status and launch boundary
Baseline: PRD, SAD, UX and Database Design v0.1, dated 15 Nov 2026. This is a design, not an implemented server. MVP in the catalog means candidate first-release scope, not all endpoints must be delivered in one sprint. Conditional operations need external support/incident/monitoring adapters. Native mobile, OCR/AI, recurrence, arbitrary active requirement edits, custom permission editor, public developer API keys, WhatsApp and SSO are deferred. The Markdown catalog and OpenAPI are canonical companion artifacts; export a smaller public contract when an integration API is designed.

## 1. HTTP conventions and security
Base `/api/v1`. Browser-facing BFF/reverse proxy exposes same-origin business, recipient and platform routes on separate origins; webhooks on a dedicated allowlisted ingress. Never expose admin routes from recipient or business origin. All private endpoints return `Cache-Control: no-store` (including errors); `Referrer-Policy: no-referrer` on recipient/token routes and sensitive downloads. Disable Next.js fetch caching. Use HTTPS, HSTS, exact CORS origins and credentials only if necessary; no `*` with credentials. API never sends HTML login redirect. Cookie `__Host-dr-business`, `__Host-dr-recipient`, `__Host-dr-platform` each Secure, HttpOnly, Path=/, no Domain, SameSite=Lax subject to provider callback review. Business sessions (I02, ADR-015 A8.1): the cookie holds a random handle protected with the API Data Protection ring; the server stores only its hash in `identity.sessions` and validates every request against it (no ticket store); shared Data Protection keys (production encryption at rest is a launch gate). No access token in localStorage.

Bootstrap via GET `/auth/csrf`, `/recipient/csrf`, `/platform/csrf`; cookie-bound token, require `X-CSRF-Token` plus strict Origin check for every browser mutation (also sign-in, token exchange and OTP). Refresh CSRF token after principal rotation; webhooks use provider signature instead. 401 means authenticate; 403 means same-tenant forbidden or step-up/CSRF; 404 hides outside scope. Always verify live membership, status and assignment before reading/writing; never trust `WorkspaceId`, role, price, object key or actor from JSON. Recipient cookie is scoped to link, epoch, workspace, collection; own in-flight upload ownership verified by link/contact lineage, not just session ID, so authorized resumption is possible after session rotation. Admin uses separate MFA and metadata-only control-plane projection; never use unrestricted RLS bypass in the public request path. Administration roles are explicit policies, not general support access. Rate limits on account/OTP/sign-in, upload quota and dispatch per workspace and subject; values are configurable. Rate-limit responses include Retry-After. Avoid leaking email existence via register/reset/resend. No raw token in URL logs; initial link landing uses scrubbed URL, then explicit POST exchange, replace browser URL. Proposal OTP 5 min/5 attempts, resend cooldown 60 s; session 30 min idle / 8 h absolute (owner-approved for MVP development, ADR-015 A8.1; remember-me changes cookie persistence only), final production TTL review required.

### 1.1 Infrastructure endpoints (outside the versioned business contract)
Approved in ADR-012. These routes are infrastructure probes for orchestrators and load balancers. They
are **not** part of the public `/api/v1` business API, are not listed in `openapi.yaml` or the endpoint
catalogue, carry no version, and give clients no compatibility guarantee.

| Route | Purpose | Behaviour |
|---|---|---|
| `GET /health/live` | Liveness: the process is up and serving HTTP | `200 text/plain "Healthy"`. Runs **no dependency checks** (SAD §14) and returns no tenant, user, version or configuration data. Anonymous, `Cache-Control: no-store`, host-filtered by `AllowedHosts`. |
| `GET /health/ready` (planned, F02+) | Readiness: database reachable and schema compatible | Not implemented yet. Will report only an aggregate status, never connection strings, error text or dependency details. |

Rules:
- Health routes must never be exposed through the public BFF/edge route allowlist. Only the
  orchestrator, load balancer or private network may reach them.
- Never add business data, identifiers or build/commit details to health responses.
- If health checks need richer diagnostics, they go to telemetry, not to the HTTP response.

## 2. Request, response, pagination and localization
JSON camelCase, enum wire values snake_case from Database Design (e.g. `ready_for_review`, `email_otp`), UUID strings, ISO-8601 UTC timestamps with offset, IANA timezone; date-only values YYYY-MM-DD. `version` serialized decimal string to avoid JS int64 loss. Money minor units with currency; cap all exposed monetary/byte counters at safe JSON integer (2^53−1) or migrate to decimal-string contract before exceeding; no floating money. Unknown JSON properties rejected, null only when schema allows, PATCH missing means unchanged; no generic JSON Patch. DTO fields do not expose EF entities or persistence secrets. Use trim/normalization, reject whitespace-only mandatory strings, Guid.Empty and ambiguous local times, validate date ranges/min<=max, ordered fields unique, not just JSON structural checks. `Accept-Language` explicitly tr/en selected by client; fallback actor/workspace locale, public default en; stable codes independent of locale; UI localizes status labels. Cursor opaque, signed/bound to workspace, subject, filters, sort; default 25, max 100, stable `(updated_at,id)` or `(created_at,id)` per resource; no total by default. Under concurrent changes non-snapshot list can shift; client deduplicates by ID; export uses frozen manifest. Return `items`, `nextCursor` null at end; query filters applied after authorization. Filter status matches listed resource enum or a documented adapter-specific status.

Success: 200 object (or ack), 201 Location and new resource, 202 Location + polling resource (accepted, NOT success of operation), 204 no body. No universal success envelope. Error `application/problem+json` with type URI (production domain to decide), title, status, stable code, traceId, optional detail and `errors[]` field/code/message. 400 malformed/transport validation, 422 semantic/domain validation, 409 state/quota/duplicate, 412 stale version, 428 missing If-Match, 429 throttled, 503 retryable service failure. Never expose stack trace, provider text, file contents or raw credentials. Example messages in `error_catalog.json` become resource files, not hardcoded handler strings.

## 3. Concurrency and idempotency
Use `If-Match` on each listed versioned operation; `x-etag-source` gives the GET resource. ETag is opaque strong validator for selected canonical representation, bound to resource, audience and variant, with persisted Version (and representation digest if derived display values change). A different representation must not reuse the same strong tag. Action endpoint explicitly evaluates the referenced parent resource precondition; reload source before retry. Reject `*` and missing header; 412 stale, 428 missing. Database concurrency token and actual version increment + transaction required, not just HTTP comparison. Collection version increments on draft field replacement, aggregate status/progress changes and access mutation; review checks requirement version, current attempt, file scan states and parent under lock, then updates aggregate. Avoid relying on reporting projection for concurrency.

`Idempotency-Key` required on marked writes. Scope key by audience, actor/verified grant lineage, workspace, operation+resource; canonical request body and route fingerprint plus original precondition (for `publishTemplate`, every original precondition: `If-Match` and `X-Template-If-Match`, ADR-022). Authorize before replay; identical retry may succeed after original ETag advances; same key different payload returns 409. Atomic DB reservation, side effect + receipt/outbox; in-flight 409 with retry policy; TTL proposal 24h, domain unique key still prevents duplicate beyond TTL. Do not cache secrets or presigned URLs in plaintext. For uploads and hosted checkout store opaque reservation/provider request ref, reauthorize and regenerate/recover same grant within expiry; after expiry new intent and key. Do not replay expired or revoked authorization. External send/webhook is at-least-once; reconcile ambiguous provider outcomes, no exactly-once claim.

## 4. Core collection write flow
1. `POST /workspaces/{workspaceId}/collections` creates Draft with contact selected. Server maps title→name; initial recipient snapshot from authorized contact, refresh at send. TemplateVersion must be published. Draft may have zero fields; actual send requires >=1 required field, future due, allowed link TTL, active assignee/contact, plan capacity.
2. GET detail / PATCH draft / PUT requirements uses collection ETag. Replace full list atomically; stable fieldKey, unique contiguous position, matching config discriminator; published template unchanged. `POST .../preview` renders redacted invitation and portal without sending. No public token in preview.
3. `POST .../send` under lock validates quota, activates, snapshots reminder/access settings, creates link epoch, outbox + audit in coordinated transaction. Return active collection 200; initial email async via notification log. Draft cap separate from active count. Batch preview is non-mutating; submit 202, per-contact transaction and isolated outcomes. Batch item retry only eligible failures; never recreate successful collection.
4. Requirement states: pending → uploaded → ready_for_review → accepted/rejected; quarantined and not_applicable separate. File Submission draft → pending_scan/ready_for_review → accepted/rejected/quarantined; immutable finalized manifest; older attempt preserved but cannot alter current state. Scalar submission skips scan, never review validation. Required accepted/applicable denominator; all-N/A excluded from North Star. Optional stays visible without blocking completion. Automatic completion in same transaction when all applicable required accepted or reasoned N/A; explicit complete cannot bypass. Cancel/complete stop reminder, release active slot exactly once; reopen reacquires slot and fresh link; archive terminal only. Cancellation blocks submission; terminal summary read-only grace policy TBD. Overdue and link expired computed separately. Active arbitrary requirement edits not MVP: explicit reasoned N/A only, reopen or create new request for material changes. 
5. Review via GET requirement (ETag), GET review detail, POST reviews with current submission ID and decision; rejected needs trimmed reason (visible to recipient, no sensitive content). Accepted only if exact files clean. Concurrent/stale review 409/412; reject triggers correction notice. Worker scan event on old attempt ignored for current projection, still records scan history.

## 5. Recipient and file lifecycle
`exchange` → optional OTP verification → cookie → checklist. `GET /recipient/requirements/{id}` then begin file submission (ETag required). The same draft can hold N upload sessions. `POST .../uploads` requests declared size/MIME/sha256; reserve quota/slots atomically; random private staging key; response exact headers/form fields, signed grant expiry. Client direct PUT or POST **to returned storage URL** (not API proxy), no API cookies or CSRF token sent to storage. Header/checksum contract provider-specific; storage CORS exposes version identifier only where necessary. Server forbids arbitrary client-supplied URL/key. `POST .../finalize` HEAD verifies exact candidate version length/hash, bound key/session; version ID never trusted alone. Use immutable version pinning or mediated upload; scanner streams exact bytes, format/malware checks, clean promote immutable, fail closed. Poll upload status; finalized means intake, fileStatus reports scan. `POST .../submit` freezes selected finalized file IDs, all belong to attempt and requirement, validated count/size; no partial submission, get draft ETag first. Scans may finish before or after submit; finalizer and event consumer re-evaluate current attempt; worker late old event cannot change newer requirement. If file quarantined require new attempt, not manual release. Abort reserved upload / abandon draft triggers controlled cleanup; quota release only as policy and confirmed physical deletion permit. Upload size 25,000,000 bytes, max 10 per item, PDF/JPG/PNG/DOCX/XLSX/CSV allowlist subject to per-field config, zip/password-protected/executable/macro rejected. CSV import uses mediated bounded scan/parse, header mapping, preview rows, commit 202; no formula evaluation, export escape formula injection. No bytes in Postgres or logs.

Download grant is POST (authorization and audit), no-store; short 1–5 min signed clean version, strict revocation requires mediated proxy; already issued URL may remain usable until expiry. Return attachment by default. Review safe PDF/image preview via isolated sandbox/origin with content disposition, CSP and no active document execution; Office render optional safe converter, otherwise attachment. Export creates async frozen manifest of authorized accepted files + exact versions, checks ZIP path traversal, max size, and expiry; re-check source authorization and retention before grant. Poll exponential backoff (2s→5s→15s, jitter), stop on terminal, honor Retry-After; no WebSocket dependency.

## 6. Billing, jobs, privacy, platform
TR/TRY and global/USD prices shown by selected country; verified invoice country/price eligibility enforced before paid entitlement. **Do not require country verification before hosted checkout if provider itself performs verification**: candidate quote, checkout server selects eligible price; provider result country mismatch -> reconciliation and hold activation, no grant until verified. Existing subscription uses pinned Price and PlanVersion. Checkout success browser redirect is not evidence; provider raw body signature verified before parse/dedup durable inbox, 200 only after persist, out-of-order reconcile provider state. Exact signatures, response adapters and invoice/fiscal handling are an open launch gate. Declined payment grace separate from subscription DB enum; existing active recipient bounded policy; no sudden file deletion. Usage accounts committed/reserved authoritative. 202 for batch, import commit, upload finalize, reminders, export, privacy approval, job retry/reconcile, each polls Location. Worker fenced lease + outbox/inbox, bounded retry, no raw payload in ops API.

Privacy subject request is contact or user as DB model requires; legal hold is per collection. Scope broader workspace closure, export/rectify workflow details and independent approval design require follow-up (do not silently implement a destructive endpoint). Retention preview is dry-run; future policy, current snapshots unchanged unless approved migration/operation. Erasure requires reason, step-up and separate approval; execution rechecks legal hold, scopes and backups; completion and backup cleanup tracked separately. Owner-only actions except designated approved policy. Platform jobs/incident/abuse metadata, no access to file contents. Support, incident and threshold settings are conditional external adapters; no invented DB tables. Legal/commercial policy not confirmed by this technical contract.

## 7. Database alignment: changes to approve before implementation
- `collections.collections` has non-null contact/recipient snapshot fields. Draft create requires contact; map API title→name; generated slug and defaults server-side. Draft `linkExpiresAt` and `reminderPolicyId` require `planned_link_expires_at` and `planned_reminder_policy_id` fields (or a versioned draft settings object). Do not write active link or reminder schedule on draft. `workspace.settings.default_reminder_policy_id` likewise needs migration or explicit default-resolution design.
- `workspace.invitations`, `contacts.import_jobs`, `templates.template_versions`, `workspace.legal_holds` lack version counters. Add `version bigint not null default 1` and increment on mutation (published template immutable), plus appropriate RLS and constraints. Access link uses Collection version/epoch, no separate version. Template metadata description maps to draft revision; published version unaffected. Group updates use group version. Contact phone/notes and group description removed from API because not in schema.
- `identity.users` lacks marketing preference storage; use explicit approved preference model or add `marketing_opt_in` + consent/source timestamps; default false. Session recent-auth/MFA marker requires protected ticket or session schema extension, not client flag. Control-plane policy/grants and designated privacy approver need approved store; do not infer from generic role. Viewer canDownload explicit existing membership flag. Scope-sensitive role policies enforce assignment even when role is Member. 
- `workspace.privacy_requests` only subject_contact_id or subject_user_id; `scope` mapped accordingly. Approval actor, reason code and redacted audit detail, independently verified backup cleanup progress require protected audit/workflow projection or migration; no raw PII in logs. Legal hold API reason mapped to controlled reason code + protected record; no broad holds. Workspace deletion endpoint not included pending workflow/legal decision.
- `billing.subscriptions.price_id` non-null: trial uses seeded immutable trial price. Verify country via provider or documented process, then update country_verified_at; eligibility must be re-evaluated. Cancellation return current recorded state until reconciled. `reporting` projections and ops jobs counts derived; use aggregate/allowlisted metadata. Provider webhook raw body/header DTO deferred per selected provider.
- `documents.upload_sessions` exact staging version is pinned in `file_objects` at finalize; never trust raw storageVersion. `actor_id` may be session ID but own resumption checks verified link lineage using session record, retained safely. CSV file ingress and cleanup use existing purpose contact_import. Support, incident, abuse and threshold adapters lack persistence; explicitly conditional. No API for fake health metrics, quarantine bypass or arbitrary admin impersonation.
- API-specific response fields (progress, overdue, current attempt, derived counts, display names, masked values) are projections, not additional database columns. `status` strings align to DB rather than invented states. `backupCleanupPending` and `nextRunAt` require reliable derived data and allowed null handling. Confirm schema and migrations before generating actual EF migrations.

## 8. .NET implementation and contract tests
Minimal API route groups per module. Endpoints bind route/query/body and headers, validate transport (size, content type, unknown field), get CurrentActor from server context, permission and resource check, tenant transaction/RLS resolution, FluentValidation (shape; avoid cross-tenant existence leak), domain guard and lock, idempotency execution and response mapper. For `If-Match` + Idempotency check replay after auth but before current-version check; new mutation validates version within transaction. Failure rolls back quota/message side effects. Auth endpoints use Identity manager/token providers; don't build password handling manually. Keep DB entities internal. Commands and Queries named in endpoint_catalog, POST preview is Query, GET CSRF is transport exception. Cross-module calls through typed Contracts and coordinator; no foreign DbContext mutation. `Result<T>` internal only; convert to `TypedResults` / ProblemDetails with localized resource lookup and code, HTTP status. Avoid direct EF exceptions leaked to BFF. CancellationToken propagates. Handler tests use real PostgreSQL/RLS, not EF InMemory. Contract CI: compare generated runtime OpenAPI (or contract-first request/client generator) to committed spec, reject breaking operation/DTO/status change without version plan, verify C# serializer enum snake_case and JSON null/presence semantics. Generate TS types from OpenAPI using a pinned vetted generator; handwritten DTO converters for discriminated FieldInput. Validate narrow provider-specific webhook adapters separately.

### Acceptance and negative matrix
| ID | Scenario | Expected |
|---|---|---|
| API-01 | Business cookie against platform/recipient API | 401, no cross-audience access |
| API-02 | Workspace A reads B ID or mixed nested IDs | 404 and zero leakage |
| API-03 | Member unassigned / viewer mutation / no download flag | 403 or 404 by scope, no sign grant |
| API-04 | Missing/bad CSRF, cross-origin mutation | 403; no changes |
| API-05 | Invalid/expired/revoked link and OTP brute force | Generic 401/429; epoch checked live |
| API-06 | Draft preview/link vs send | Draft invisible; preview side-effect-free; send atomic |
| API-07 | Two send requests compete for last slot | One active, other 409; no double reservation |
| API-08 | Same idempotency key same/different payload | Same intent receipt, changed payload 409 |
| API-09 | Missing/stale ETag and parallel review | 428/412; only one current review |
| API-10 | Signed upload URL overwritten after finalize | Exact version scanned and served, or fail closed |
| API-11 | Wrong hash/oversize/malware/timeout | 422/413/409; no clean download |
| API-12 | Finalize replay + stale scan event | No duplicate file/quota; current attempt unchanged |
| API-13 | Multiple files and invalid ID mixture | Atomic reject, other owner's file never attached |
| API-14 | Reject without reason and wrong scalar type | 422; no submission/review update |
| API-15 | Complete with required outstanding | 422; N/A requires specific reason and audit |
| API-16 | Reminder when all uploaded or collection terminal | No dispatch; no eligible requirement conflict |
| API-17 | Batch/import partial retry | Result per item/row; no recreation of successes |
| API-18 | Verifying unsigned webhook / duplicate/out-of-order | Reject unsigned; one inbox effect; reconcile provider |
| API-19 | Checkout return URL tampered | No paid entitlement without verified event |
| API-20 | Export revoke/delete/download race | No new grant after revoke; expiry/proxy policy applies |
| API-21 | Legal hold before deletion | Job blocked; reason and audit recorded |
| API-22 | Admin job retry or forbidden document read | Scoped MFA/policy; no content; lease fencing |
| API-23 | Cursor substituted between tenants/filters | 400 or 404; never leak data |
| API-24 | TR/EN problem payload + enum + JSON precision | Stable code, localized messages; typed client compiles |
| API-25 | Session rotation/revocation during upload | New issuance denied unless valid refreshed grant; no old grant reactivation |
| API-26 | List/detail response includes prohibited token/key | Contract/security test fails; redaction required |

## 9. References and open decisions
Internal: DocRelay PRD v0.1 §§4–17, UX Screen Spec v0.1 §05, SAD v0.1 §§07–11, Database Design v0.1 §§02–08. External: OpenAPI 3.1.1 https://spec.openapis.org/oas/v3.1.1.html ; RFC 9457 https://www.rfc-editor.org/rfc/rfc9457.html ; Microsoft ASP.NET Core API cookie behavior https://learn.microsoft.com/en-us/aspnet/core/security/authentication/api-endpoint-auth?view=aspnetcore-10.0 ; HTTP semantics https://www.rfc-editor.org/rfc/rfc9110.html . Standards references do not imply implementation compliance. Approve storage and provider signature mechanisms, actual TTLs and limits, pricing/tax, privacy scope and approver, data residency, plan/quota policy, MFA and rate limits, exact role matrix, side-effect provider outcomes and migration changes. No live API or C# compile in this delivery.


## 10. Full endpoint catalog

Routes relative to `/api/v1`. W = `/workspaces/{workspaceId}` is not used in this exhaustive catalog; full paths below. Request/response schemas in OpenAPI. `If-Match` + idempotency + step-up are explicit where required. No handler implementation implied.

### Identity (18)

#### GetBusinessCsrf — GET `/auth/csrf`

- Phase: MVP; Screen: AUTH-01; Success: 200; Request: none; Response: CsrfToken.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `GetBusinessCsrfQuery`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Issue pre-auth CSRF token; no-store; fresh token after auth.
- Tables (not direct CRUD contract): external/transport.
- Errors: RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### Register — POST `/auth/register`

- Phase: MVP; Screen: AUTH-02; Success: 200; Request: RegisterRequest; Response: Acknowledged.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `RegisterCommand`; Validator: `RegisterCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Email-first (ADR-015 Amendment A2): request is email + resolved application locale only (no password, no profile); creates a pending account; for an existing pending account it never replaces a still-valid token or queues another message, and after the token expired it reissues within the resend cooldown and the per-account issuance cap (ADR-015 Amendment A3); never changes a confirmed account. Generic acknowledgement; verification email queued. No public registration status endpoint. Transport (SEC-BOOTSTRAP-01, ADR-014 §3): the request body is at most 8 192 bytes as received (with chunked transfer, the chunk framing included; trailer fields are bounded by the request-header limits instead); a larger body is refused with 413 PAYLOAD_TOO_LARGE before it is bound and consumes no quota, although a body that is already malformed in the bytes read before the limit may get 400 VALIDATION_FAILED instead; a non-JSON media type is 415 UNSUPPORTED_MEDIA_TYPE; if the server cannot enforce the limit the request is refused with 500 INTERNAL_ERROR (fail closed).
- Tables (not direct CRUD contract): identity.users.
- Errors: VALIDATION_FAILED, CSRF_INVALID, PAYLOAD_TOO_LARGE, UNSUPPORTED_MEDIA_TYPE, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SignIn — POST `/auth/session`

- Phase: MVP; Screen: AUTH-01; Success: 200; Request: LoginRequest; Response: AuthResult.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `SignInCommand`; Validator: `SignInCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Enumeration-safe; rate limit; unverified cannot get full session; MFA challenge if enabled. Transport (SEC-BOOTSTRAP-01, ADR-014 §3): the request body is at most 8 192 bytes as received (with chunked transfer, the chunk framing included; trailer fields are bounded by the request-header limits instead); a larger body is refused with 413 PAYLOAD_TOO_LARGE before it is bound and consumes no quota, although a body that is already malformed in the bytes read before the limit may get 400 VALIDATION_FAILED instead; a non-JSON media type is 415 UNSUPPORTED_MEDIA_TYPE; if the server cannot enforce the limit the request is refused with 500 INTERNAL_ERROR (fail closed).
- Tables (not direct CRUD contract): identity.users, identity.sessions.
- Errors: VALIDATION_FAILED, INVALID_CREDENTIALS, CSRF_INVALID, PAYLOAD_TOO_LARGE, UNSUPPORTED_MEDIA_TYPE, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### VerifySignInMfa — POST `/auth/mfa/verify`

- Phase: MVP; Screen: AUTH-01; Success: 200; Request: MfaCode; Response: AuthResult.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `VerifySignInMfaCommand`; Validator: `VerifySignInMfaCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Bound challenge, attempts and expiry; rotate cookie on success.
- Tables (not direct CRUD contract): identity.sessions.
- Errors: VALIDATION_FAILED, INVALID_CREDENTIALS, CSRF_INVALID, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### VerifyEmail — POST `/auth/email/verify`

- Phase: MVP; Screen: AUTH-03; Success: 204; Request: VerifyEmailRequest; Response: none.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `VerifyEmailCommand`; Validator: `VerifyEmailCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: One-purpose expiring token; do not consume on GET. Activation (ADR-015 Amendment A2): the mailbox owner sets the initial `displayName` and `password`; token consumption, profile, password and confirmation commit together; invalid/expired/replayed token → 400 VALIDATION_FAILED (`token`, INVALID); no sign-in. Consent (ADR-015 Amendment A5): `acceptTerms` (true), `termsVersion` and `locale` are required, `marketingConsent` with `marketingConsentVersion` optional; versions are compared with the published ones before any token work (400 on a mismatch, nothing consumed); no published terms version → 503; the records are written in the activation's transaction. Transport (SEC-BOOTSTRAP-01, ADR-014 §3): the request body is at most 8 192 bytes as received (with chunked transfer, the chunk framing included; trailer fields are bounded by the request-header limits instead); a larger body is refused with 413 PAYLOAD_TOO_LARGE before it is bound and consumes no quota, although a body that is already malformed in the bytes read before the limit may get 400 VALIDATION_FAILED instead; a non-JSON media type is 415 UNSUPPORTED_MEDIA_TYPE; if the server cannot enforce the limit the request is refused with 500 INTERNAL_ERROR (fail closed).
- Tables (not direct CRUD contract): identity.users, identity.consent_records.
- Errors: VALIDATION_FAILED, CSRF_INVALID, PAYLOAD_TOO_LARGE, UNSUPPORTED_MEDIA_TYPE, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ResendVerification — POST `/auth/email/resend`

- Phase: MVP; Screen: AUTH-03; Success: 200; Request: EmailRequest; Response: Acknowledged.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `ResendVerificationCommand`; Validator: `ResendVerificationCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Generic response and cooldown; a successful resend replaces the single active token. Persistent per-account issuance cap shared with registration (default 3 per rolling 15 minutes, ADR-015 Amendment A3); a capped request gets the same generic response. Transport (SEC-BOOTSTRAP-01, ADR-014 §3): the request body is at most 8 192 bytes as received (with chunked transfer, the chunk framing included; trailer fields are bounded by the request-header limits instead); a larger body is refused with 413 PAYLOAD_TOO_LARGE before it is bound and consumes no quota, although a body that is already malformed in the bytes read before the limit may get 400 VALIDATION_FAILED instead; a non-JSON media type is 415 UNSUPPORTED_MEDIA_TYPE; if the server cannot enforce the limit the request is refused with 500 INTERNAL_ERROR (fail closed).
- Tables (not direct CRUD contract): identity.users.
- Errors: VALIDATION_FAILED, CSRF_INVALID, PAYLOAD_TOO_LARGE, UNSUPPORTED_MEDIA_TYPE, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RequestPasswordReset — POST `/auth/password/forgot`

- Phase: MVP; Screen: AUTH-03; Success: 200; Request: EmailRequest; Response: Acknowledged.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `RequestPasswordResetCommand`; Validator: `RequestPasswordResetCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Generic response; bounded rate.
- Tables (not direct CRUD contract): identity.users.
- Errors: VALIDATION_FAILED, CSRF_INVALID, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ResetPassword — POST `/auth/password/reset`

- Phase: MVP; Screen: AUTH-03; Success: 204; Request: PasswordReset; Response: none.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `ResetPasswordCommand`; Validator: `ResetPasswordCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Token one-purpose; invalidate existing sessions.
- Tables (not direct CRUD contract): identity.users, identity.sessions.
- Errors: VALIDATION_FAILED, CSRF_INVALID, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SignOut — DELETE `/auth/session`

- Phase: MVP; Screen: AUTH-01 BUS-17; Success: 204; Request: none; Response: none.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `SignOutCommand`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Revoke current cookie session.
- Tables (not direct CRUD contract): identity.sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetProfile — GET `/me`

- Phase: MVP; Screen: AUTH-04 BUS-17; Success: 200; Request: none; Response: Profile.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `GetProfileQuery`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Return own profile only.
- Tables (not direct CRUD contract): identity.users.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateProfile — PATCH `/me`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: ProfileUpdate; Response: Profile.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `UpdateProfileCommand`; Validator: `UpdateProfileCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Validate language/time zone; marketing distinct from transaction messages.
- Tables (not direct CRUD contract): identity.users.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ChangePassword — POST `/me/password/change`

- Phase: MVP; Screen: BUS-17; Success: 204; Request: PasswordChange; Response: none.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `ChangePasswordCommand`; Validator: `ChangePasswordCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Check current password; revoke other sessions.
- Tables (not direct CRUD contract): identity.users, identity.sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetMfaStatus — GET `/me/mfa`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: none; Response: MfaStatus.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `GetMfaStatusQuery`; Validator: none.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Whether MFA is on for the caller's own account: the flag or an active authenticator (I04, CR-I04-01).
- Tables (not direct CRUD contract): identity.users, identity.mfa_authenticators.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListSessions — GET `/me/sessions`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: none; Response: SessionViewPage.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `ListSessionsQuery`; Validator: `ListSessionsQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Only own active sessions.
- Tables (not direct CRUD contract): identity.sessions.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RevokeSession — DELETE `/me/sessions/{sessionId}`

- Phase: MVP; Screen: BUS-17; Success: 204; Request: none; Response: none.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `RevokeSessionCommand`; Validator: `RevokeSessionCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Own session only; clear cookie if current.
- Tables (not direct CRUD contract): identity.sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### BeginMfaSetup — POST `/me/mfa/setup`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: none; Response: MfaSetup.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `BeginMfaSetupCommand`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: True; Location: none.
- Rule: Recent auth required; secret returned once over TLS.
- Tables (not direct CRUD contract): identity.user_tokens.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ConfirmMfa — POST `/me/mfa/confirm`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: MfaConfirm; Response: RecoveryCodes.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `ConfirmMfaCommand`; Validator: `ConfirmMfaCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Verify setup; show recovery codes once; no replay storage.
- Tables (not direct CRUD contract): identity.user_tokens, identity.users.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### StepUp — POST `/me/step-up`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: StepUpGrantRequest; Response: StepUpGrantResult.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `StepUpCommand`; Validator: `StepUpCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: A five-minute, single-use, server-side grant bound to the session, the action and (for a resource-scoped action) its resource, which is required and never a wildcard; the password, plus the second factor when MFA is on and the action takes it at step-up (not `mfa.disable`); any wrong factor is the same 422 `credentials/INVALID` (I04, CR-I04-01, ADR-015 A11).
- Tables (not direct CRUD contract): identity.users, identity.mfa_authenticators, identity.mfa_recovery_codes, identity.mfa_failure_budgets, identity.step_up_grants, identity.sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### DisableMfa — POST `/me/mfa/disable`

- Phase: MVP; Screen: BUS-17; Success: 204; Request: DisableMfaRequest; Response: none.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `DisableMfaCommand`; Validator: `DisableMfaCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: True; Location: none.
- Rule: Fresh auth + MFA; deny when workspace policy requires; invalidate sessions.
- Tables (not direct CRUD contract): identity.users, identity.sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Workspaces (30)

#### ListWorkspaces — GET `/workspaces`

- Phase: MVP; Screen: AUTH-04; Success: 200; Request: none; Response: WorkspaceDirectoryPage (ADR-015 A9.1; CR-W01-01).
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `ListWorkspacesQuery`; Validator: `ListWorkspacesQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Verified session; the caller's active memberships of active workspaces only, read through the control-plane directory (`docrelay_control`, `membership_self` + `workspace_member_directory`); entries carry only `id, name, status, role, locale`. Ordered by workspace id (UUIDv7, creation order); the cursor is bound to the audience, subject, list, filters and sort, never to a workspace.
- Tables (not direct CRUD contract): workspace.workspaces, workspace.memberships.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateWorkspace — POST `/workspaces`

- Phase: MVP; Screen: AUTH-04; Success: 201; Request: WorkspaceCreate; Response: WorkspaceView.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `CreateWorkspaceCommand`; Validator: `CreateWorkspaceCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}.
- Rule: Three-phase bootstrap (ADR-015 §5, A9.3/A9.4): reserve or resolve the caller's (user, key) in the control plane, create the registry row, the active owner membership, default settings and the `WorkspaceCreated` and `AuditRequested` outbox events in one tenant transaction, then mark the reservation completed. Currency is a server-derived preview (TR → TRY, otherwise USD); the billing country stays unverified; the slug is generated server-side; no subscription or trial is created (§7, B01). The same key and payload replay the same 201 and Location while the caller is the current active owner (24 h window); a different payload or a spent key is `409 IDEMPOTENCY_CONFLICT`; a live lease or a lost duplicate race is `409 OPERATION_IN_PROGRESS` with `Retry-After`; at most 10 new reservations per user per 24 h (`429 RATE_LIMITED` with `Retry-After`). ETag: strong, opaque, derived from the workspace id, the registry version and the caller's membership id and version (ADR-023 OD-W02-6 supersedes D-23's "W02 must keep this composition": two members at equal versions no longer share a tag; a tag issued before W02 is stale, 412).
- Tables (not direct CRUD contract): workspace.workspaces, workspace.memberships, workspace.settings, workspace.creation_requests, messaging.outbox_messages.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetWorkspace — GET `/workspaces/{workspaceId}`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: none; Response: WorkspaceView.
- Auth: business; permission: `workspace.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetWorkspaceQuery`; Validator: `GetWorkspaceQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Live membership, tenant scope: the caller's current active membership of an active workspace, checked through the control-plane directory before the scope is entered and re-read in scope; unknown, non-member, suspended, removed and inactive are the same 404. ETag as for CreateWorkspace.
- Tables (not direct CRUD contract): workspace.workspaces, workspace.memberships.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateWorkspace — PATCH `/workspaces/{workspaceId}`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: WorkspaceUpdate; Response: WorkspaceView.
- Auth: business; permission: `workspace.manage` (Owner, Admin); CQRS: `UpdateWorkspaceCommand`; Validator: `UpdateWorkspaceCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Country/currency changes through billing verification, not profile patch. W02 (ADR-023): `name`, `locale`, `timeZone` only (strict body, no explicit null; values as CreateWorkspace, 400 `VALIDATION_FAILED` per field); Owner and Admin re-checked on the locked membership row (lock order registry → membership); the ETag binds the registry version and the caller's membership id and version; a no-op patch returns 200 with the same ETag and writes nothing; `STATE_CONFLICT` is not emitted (a non-active workspace is 404); audit `workspace.updated` (ids only).
- Tables (not direct CRUD contract): workspace.workspaces, workspace.memberships, messaging.outbox_messages.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetWorkspaceSettings — GET `/workspaces/{workspaceId}/settings`

- Phase: MVP; Screen: BUS-17 BUS-19; Success: 200; Request: none; Response: SettingsView.
- Auth: business; permission: `workspace.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetWorkspaceSettingsQuery`; Validator: `GetWorkspaceSettingsQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Expose safe configuration only. `retentionDays` and `defaultReminderPolicyId` are null while not configured (ADR-023). The settings ETag is independent of the workspace ETag.
- Tables (not direct CRUD contract): workspace.settings, workspace.workspaces, workspace.memberships.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateWorkspaceSettings — PATCH `/workspaces/{workspaceId}/settings`

- Phase: MVP; Screen: BUS-17; Success: 200; Request: SettingsUpdate; Response: SettingsView.
- Auth: business; permission: `workspace.manage` (Owner, Admin); CQRS: `UpdateWorkspaceSettingsCommand`; Validator: `UpdateWorkspaceSettingsCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/settings; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Policy references in workspace; apply prospectively. W02 (ADR-023): `defaultAccessPolicy` (`link_only`, `email_otp`) and `defaultReminderPolicyId`, which accepts only null until reminder policies exist (N02; any id is 422 `DOMAIN_VALIDATION_FAILED` `INVALID`); retention is read-only here; Owner and Admin re-checked on the locked membership row (lock order membership → settings; the registry is not locked); a no-op patch returns 200 with the same ETag; audit `workspace.settings_updated` (ids only). Defaults apply to requests created afterwards; collections materialize them at creation (K01 obligation).
- Tables (not direct CRUD contract): workspace.settings, workspace.memberships, messaging.outbox_messages.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListMembers — GET `/workspaces/{workspaceId}/members`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: none; Response: MemberViewPage.
- Auth: business; permission: `team.read` (Owner, Admin); CQRS: `ListMembersQuery`; Validator: `ListMembersQueryValidator`.
- Filters: cursor, limit, role, status, search; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Owner/admin only.
- Tables (not direct CRUD contract): workspace.memberships.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateMemberRole — PATCH `/workspaces/{workspaceId}/members/{membershipId}`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: MemberUpdate; Response: MemberView.
- Auth: business; permission: `team.manage` (Owner, Admin); CQRS: `UpdateMemberRoleCommand`; Validator: `UpdateMemberRoleCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/members/{membershipId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Never modify owner here; invalidate membership cache.
- Tables (not direct CRUD contract): workspace.memberships.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RemoveMember — DELETE `/workspaces/{workspaceId}/members/{membershipId}`

- Phase: MVP; Screen: BUS-16; Success: 204; Request: none; Response: none.
- Auth: business; permission: `team.manage` (Owner, Admin); CQRS: `RemoveMemberCommand`; Validator: `RemoveMemberCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/members/{membershipId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Cannot remove last owner; release seat only once; revoke access.
- Tables (not direct CRUD contract): workspace.memberships, billing.usage_accounts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListInvitations — GET `/workspaces/{workspaceId}/invitations`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: none; Response: InviteViewPage.
- Auth: business; permission: `team.read` (Owner, Admin); CQRS: `ListInvitationsQuery`; Validator: `ListInvitationsQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: No raw invitation secret.
- Tables (not direct CRUD contract): workspace.invitations.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### InviteMember — POST `/workspaces/{workspaceId}/invitations`

- Phase: MVP; Screen: BUS-16; Success: 201; Request: InviteRequest; Response: InviteView.
- Auth: business; permission: `team.manage` (Owner, Admin); CQRS: `InviteMemberCommand`; Validator: `InviteMemberCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/invitations/{invitationId}.
- Rule: Reserve seat; scoped email token; owner role excluded.
- Tables (not direct CRUD contract): workspace.invitations, billing.usage_reservations.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetInvitation — GET `/workspaces/{workspaceId}/invitations/{invitationId}`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: none; Response: InviteView.
- Auth: business; permission: `team.read` (Owner, Admin); CQRS: `GetInvitationQuery`; Validator: `GetInvitationQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: No raw secret.
- Tables (not direct CRUD contract): workspace.invitations.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ResendInvitation — POST `/workspaces/{workspaceId}/invitations/{invitationId}/resend`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: none; Response: InviteView.
- Auth: business; permission: `team.manage` (Owner, Admin); CQRS: `ResendInvitationCommand`; Validator: `ResendInvitationCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/invitations/{invitationId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Rotate secret, invalidate old; cooldown.
- Tables (not direct CRUD contract): workspace.invitations.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RevokeInvitation — POST `/workspaces/{workspaceId}/invitations/{invitationId}/revoke`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: none; Response: InviteView.
- Auth: business; permission: `team.manage` (Owner, Admin); CQRS: `RevokeInvitationCommand`; Validator: `RevokeInvitationCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/invitations/{invitationId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Release reservation exactly once.
- Tables (not direct CRUD contract): workspace.invitations, billing.usage_reservations.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### AcceptInvitation — POST `/invitations/accept`

- Phase: MVP; Screen: AUTH-04 BUS-16; Success: 200; Request: TokenRequest; Response: WorkspaceView.
- Auth: business; permission: `session.self` (Verified business user (own account)); CQRS: `AcceptInvitationCommand`; Validator: `AcceptInvitationCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Verified account email matches grant; convert seat reservation atomically.
- Tables (not direct CRUD contract): workspace.invitations, workspace.memberships.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### TransferOwner — POST `/workspaces/{workspaceId}/owner-transfer`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: OwnerTransfer; Response: WorkspaceView.
- Auth: business; permission: `owner.transfer` (Owner only (privacy.approve also designated independent Admin if approved)); CQRS: `TransferOwnerCommand`; Validator: `TransferOwnerCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}; Idempotency-Key: True; step-up: True; Location: none.
- Rule: Owner only; target active member; atomic ownership transfer + audit.
- Tables (not direct CRUD contract): workspace.memberships, workspace.workspaces.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### PreviewRetention — POST `/workspaces/{workspaceId}/retention/preview`

- Phase: MVP; Screen: BUS-19; Success: 200; Request: RetentionPreview; Response: RetentionImpact.
- Auth: business; permission: `privacy.manage` (Owner; designated Admin); CQRS: `PreviewRetentionQuery`; Validator: `PreviewRetentionQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Read-only dry run; no delete.
- Tables (not direct CRUD contract): workspace.settings, collections.collections, workspace.legal_holds.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateRetention — PUT `/workspaces/{workspaceId}/retention`

- Phase: MVP; Screen: BUS-19; Success: 200; Request: RetentionUpdate; Response: SettingsView.
- Auth: business; permission: `privacy.manage` (Owner; designated Admin); CQRS: `UpdateRetentionCommand`; Validator: `UpdateRetentionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/settings; Idempotency-Key: False; step-up: True; Location: none.
- Rule: Prospective policy; existing snapshots unchanged unless separately approved; legal range configurable.
- Tables (not direct CRUD contract): workspace.settings.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, LEGAL_HOLD_ACTIVE, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListPrivacyRequests — GET `/workspaces/{workspaceId}/privacy-requests`

- Phase: MVP; Screen: BUS-19; Success: 200; Request: none; Response: PrivacyViewPage.
- Auth: business; permission: `privacy.manage` (Owner; designated Admin); CQRS: `ListPrivacyRequestsQuery`; Validator: `ListPrivacyRequestsQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped requests; no documents.
- Tables (not direct CRUD contract): workspace.privacy_requests.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreatePrivacyRequest — POST `/workspaces/{workspaceId}/privacy-requests`

- Phase: MVP; Screen: BUS-19; Success: 201; Request: PrivacyRequestCreate; Response: PrivacyView.
- Auth: business; permission: `privacy.manage` (Owner; designated Admin); CQRS: `CreatePrivacyRequestCommand`; Validator: `CreatePrivacyRequestCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: True; Location: /workspaces/{workspaceId}/privacy-requests/{privacyRequestId}.
- Rule: Request only; erase requires separate approval; scope verified. Subject contact or user only; resourceId maps to corresponding subject FK.
- Tables (not direct CRUD contract): workspace.privacy_requests.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetPrivacyRequest — GET `/workspaces/{workspaceId}/privacy-requests/{privacyRequestId}`

- Phase: MVP; Screen: BUS-19; Success: 200; Request: none; Response: PrivacyView.
- Auth: business; permission: `privacy.manage` (Owner; designated Admin); CQRS: `GetPrivacyRequestQuery`; Validator: `GetPrivacyRequestQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Track completion and backup cleanup separately.
- Tables (not direct CRUD contract): workspace.privacy_requests.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ApprovePrivacyRequest — POST `/workspaces/{workspaceId}/privacy-requests/{privacyRequestId}/approve`

- Phase: MVP; Screen: BUS-19; Success: 202; Request: Reason; Response: PrivacyView.
- Auth: business; permission: `privacy.approve` (Owner only (privacy.approve also designated independent Admin if approved)); CQRS: `ApprovePrivacyRequestCommand`; Validator: `ApprovePrivacyRequestCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/privacy-requests/{privacyRequestId}; Idempotency-Key: True; step-up: True; Location: /workspaces/{workspaceId}/privacy-requests/{privacyRequestId}.
- Rule: Fresh auth + independent approver policy; legal hold check at execution; enqueue only.
- Tables (not direct CRUD contract): workspace.privacy_requests, workspace.legal_holds.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, LEGAL_HOLD_ACTIVE, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListLegalHolds — GET `/workspaces/{workspaceId}/legal-holds`

- Phase: MVP; Screen: BUS-19; Success: 200; Request: none; Response: LegalHoldViewPage.
- Auth: business; permission: `privacy.manage` (Owner; designated Admin); CQRS: `ListLegalHoldsQuery`; Validator: `ListLegalHoldsQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Read metadata only.
- Tables (not direct CRUD contract): workspace.legal_holds.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateLegalHold — POST `/workspaces/{workspaceId}/legal-holds`

- Phase: MVP; Screen: BUS-19; Success: 201; Request: LegalHoldCreate; Response: LegalHoldView.
- Auth: business; permission: `privacy.hold` (Owner only (privacy.approve also designated independent Admin if approved)); CQRS: `CreateLegalHoldCommand`; Validator: `CreateLegalHoldCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: True; Location: /workspaces/{workspaceId}/legal-holds/{holdId}.
- Rule: Authorized owner; no release implicit. Collection scope only, store reason code + protected audit reason; recheck execution.
- Tables (not direct CRUD contract): workspace.legal_holds.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetLegalHold — GET `/workspaces/{workspaceId}/legal-holds/{holdId}`

- Phase: MVP; Screen: BUS-19; Success: 200; Request: none; Response: LegalHoldView.
- Auth: business; permission: `privacy.manage` (Owner; designated Admin); CQRS: `GetLegalHoldQuery`; Validator: `GetLegalHoldQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scope only.
- Tables (not direct CRUD contract): workspace.legal_holds.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ReleaseLegalHold — POST `/workspaces/{workspaceId}/legal-holds/{holdId}/release`

- Phase: MVP; Screen: BUS-19; Success: 200; Request: Reason; Response: LegalHoldView.
- Auth: business; permission: `privacy.hold` (Owner only (privacy.approve also designated independent Admin if approved)); CQRS: `ReleaseLegalHoldCommand`; Validator: `ReleaseLegalHoldCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/legal-holds/{holdId}; Idempotency-Key: True; step-up: True; Location: none.
- Rule: Audit; deletion still requires approved request.
- Tables (not direct CRUD contract): workspace.legal_holds.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetMember — GET `/workspaces/{workspaceId}/members/{membershipId}`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: none; Response: MemberView.
- Auth: business; permission: `team.read` (Owner, Admin); CQRS: `GetMemberQuery`; Validator: `GetMemberQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Resource scope validated before returning.
- Tables (not direct CRUD contract): workspace.memberships.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateMemberPermissions — PATCH `/workspaces/{workspaceId}/members/{membershipId}/permissions`

- Phase: MVP; Screen: BUS-16; Success: 200; Request: MemberPermissions; Response: MemberView.
- Auth: business; permission: `team.manage` (Owner, Admin); CQRS: `UpdateMemberPermissionsCommand`; Validator: `UpdateMemberPermissionsCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/members/{membershipId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Only delegated canDownload; cannot escalate owner; invalidate cache.
- Tables (not direct CRUD contract): workspace.memberships.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### DenyPrivacyRequest — POST `/workspaces/{workspaceId}/privacy-requests/{privacyRequestId}/deny`

- Phase: MVP; Screen: BUS-19; Success: 200; Request: PrivacyReject; Response: PrivacyView.
- Auth: business; permission: `privacy.approve` (Owner only (privacy.approve also designated independent Admin if approved)); CQRS: `DenyPrivacyRequestCommand`; Validator: `DenyPrivacyRequestCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/privacy-requests/{privacyRequestId}; Idempotency-Key: True; step-up: True; Location: none.
- Rule: Requested only; audit disposition; no deletion.
- Tables (not direct CRUD contract): workspace.privacy_requests.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListActivity — GET `/workspaces/{workspaceId}/activity`

- Phase: MVP; Screen: BUS-14 BUS-05; Success: 200; Request: none; Response: AuditViewPage.
- Auth: business; permission: `activity.read` (Owner, Admin, Member scoped; Viewer scoped read; U01: Owner and Admin only until K01 — Member and Viewer get 403, OD-U01-2); CQRS: `ListActivityQuery`; Validator: `ListActivityQueryValidator`.
- Filters: cursor, limit, collectionId, resourceId, from, to, action; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Resource-scoped metadata; no secrets or content. Module: Workspaces, through the Audit read port (CR-U01-01, OD-U01-8). `collectionId` is rejected with 400 `VALIDATION_FAILED` until K01 (OD-U01-12).
- Tables (not direct CRUD contract): audit.audit_events.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Contacts (19)

#### ListContacts — GET `/workspaces/{workspaceId}/contacts`

- Phase: MVP; Screen: BUS-09; Success: 200; Request: none; Response: ContactViewPage.
- Auth: business; permission: `contacts.read` (Owner, Admin, Member, Viewer: the whole contact directory of the authorized workspace; UX-D07 Contacts, owner 2026-12-10); CQRS: `ListContactsQuery`; Validator: `ListContactsQueryValidator`.
- Filters: cursor, limit, search, archived, groupId; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scope; archive filter.
- Tables (not direct CRUD contract): contacts.contacts.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateContact — POST `/workspaces/{workspaceId}/contacts`

- Phase: MVP; Screen: BUS-09; Success: 201; Request: ContactCreate; Response: ContactView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member: the whole contact directory of the authorized workspace; Viewer none; UX-D07 Contacts, owner 2026-12-10); CQRS: `CreateContactCommand`; Validator: `CreateContactCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/contacts/{contactId}.
- Rule: Normalized email; duplicate policy server-side.
- Tables (not direct CRUD contract): contacts.contacts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, DUPLICATE_CONTACT, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetContact — GET `/workspaces/{workspaceId}/contacts/{contactId}`

- Phase: MVP; Screen: BUS-09; Success: 200; Request: none; Response: ContactView.
- Auth: business; permission: `contacts.read` (Owner, Admin, Member, Viewer: the whole contact directory of the authorized workspace; UX-D07 Contacts, owner 2026-12-10); CQRS: `GetContactQuery`; Validator: `GetContactQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Authorized contact only.
- Tables (not direct CRUD contract): contacts.contacts.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateContact — PATCH `/workspaces/{workspaceId}/contacts/{contactId}`

- Phase: MVP; Screen: BUS-09; Success: 200; Request: ContactUpdate (CR-C01-01, owner-approved 2026-12-10: `externalRef` omitted keeps the value, a string replaces it, `null` clears it; an empty or whitespace-only string is 400; `null` on any other member is 400; a cleared value is omitted from ContactView); Response: ContactView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member: the whole contact directory of the authorized workspace; Viewer none; UX-D07 Contacts, owner 2026-12-10); CQRS: `UpdateContactCommand`; Validator: `UpdateContactCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contacts/{contactId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Active collection recipient snapshot unchanged.
- Tables (not direct CRUD contract): contacts.contacts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, DUPLICATE_CONTACT, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ArchiveContact — POST `/workspaces/{workspaceId}/contacts/{contactId}/archive`

- Phase: MVP; Screen: BUS-09; Success: 200; Request: none; Response: ContactView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member: the whole contact directory of the authorized workspace; Viewer none; UX-D07 Contacts, owner 2026-12-10); CQRS: `ArchiveContactCommand`; Validator: `ArchiveContactCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contacts/{contactId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Archive not hard-delete; existing collections unchanged.
- Tables (not direct CRUD contract): contacts.contacts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RestoreContact — POST `/workspaces/{workspaceId}/contacts/{contactId}/restore`

- Phase: MVP; Screen: BUS-09; Success: 200; Request: none; Response: ContactView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member: the whole contact directory of the authorized workspace; Viewer none; UX-D07 Contacts, owner 2026-12-10); CQRS: `RestoreContactCommand`; Validator: `RestoreContactCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contacts/{contactId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Validate duplicate policy.
- Tables (not direct CRUD contract): contacts.contacts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, DUPLICATE_CONTACT, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListContactGroups — GET `/workspaces/{workspaceId}/contact-groups`

- Phase: MVP; Screen: BUS-10; Success: 200; Request: none; Response: GroupViewPage.
- Auth: business; permission: `contacts.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListContactGroupsQuery`; Validator: `ListContactGroupsQueryValidator`.
- Filters: cursor, limit, search; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped group membership.
- Tables (not direct CRUD contract): contacts.contact_groups.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateContactGroup — POST `/workspaces/{workspaceId}/contact-groups`

- Phase: MVP; Screen: BUS-10; Success: 201; Request: GroupCreate; Response: GroupView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `CreateContactGroupCommand`; Validator: `CreateContactGroupCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/contact-groups/{groupId}.
- Rule: Unique name policy.
- Tables (not direct CRUD contract): contacts.contact_groups.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetContactGroup — GET `/workspaces/{workspaceId}/contact-groups/{groupId}`

- Phase: MVP; Screen: BUS-10; Success: 200; Request: none; Response: GroupView.
- Auth: business; permission: `contacts.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetContactGroupQuery`; Validator: `GetContactGroupQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Group summary.
- Tables (not direct CRUD contract): contacts.contact_groups.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateContactGroup — PUT `/workspaces/{workspaceId}/contact-groups/{groupId}`

- Phase: MVP; Screen: BUS-10; Success: 200; Request: GroupCreate; Response: GroupView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `UpdateContactGroupCommand`; Validator: `UpdateContactGroupCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contact-groups/{groupId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Unique name within workspace.
- Tables (not direct CRUD contract): contacts.contact_groups.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### DeleteContactGroup — DELETE `/workspaces/{workspaceId}/contact-groups/{groupId}`

- Phase: MVP; Screen: BUS-10; Success: 204; Request: none; Response: none.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `DeleteContactGroupCommand`; Validator: `DeleteContactGroupCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contact-groups/{groupId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Remove group links only.
- Tables (not direct CRUD contract): contacts.contact_groups, contacts.group_members.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListGroupMembers — GET `/workspaces/{workspaceId}/contact-groups/{groupId}/members`

- Phase: MVP; Screen: BUS-10; Success: 200; Request: none; Response: ContactViewPage.
- Auth: business; permission: `contacts.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListGroupMembersQuery`; Validator: `ListGroupMembersQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Authorized contacts.
- Tables (not direct CRUD contract): contacts.group_members, contacts.contacts.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### AddGroupMembers — POST `/workspaces/{workspaceId}/contact-groups/{groupId}/members`

- Phase: MVP; Screen: BUS-10; Success: 200; Request: GroupMembersChange; Response: GroupView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `AddGroupMembersCommand`; Validator: `AddGroupMembersCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contact-groups/{groupId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Validate all IDs; atomic add, duplicate no-op.
- Tables (not direct CRUD contract): contacts.group_members.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RemoveGroupMember — DELETE `/workspaces/{workspaceId}/contact-groups/{groupId}/members/{contactId}`

- Phase: MVP; Screen: BUS-10; Success: 204; Request: none; Response: none.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `RemoveGroupMemberCommand`; Validator: `RemoveGroupMemberCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contact-groups/{groupId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Existing collections unaffected.
- Tables (not direct CRUD contract): contacts.group_members.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UploadContactCsv — POST `/workspaces/{workspaceId}/contact-imports`

- Phase: MVP; Screen: BUS-10; Success: 201; Request: multipart CSV; Response: ImportView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `UploadContactCsvCommand`; Validator: `UploadContactCsvCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/contact-imports/{importId}.
- Rule: Multipart CSV max 2 MB, 2,000 rows proposed; parse bounded, no contact write. Use bounded mediated staging upload and safe scan/parse; preview not visible until safe; no untrusted spreadsheet evaluation.
- Tables (not direct CRUD contract): contacts.import_jobs, contacts.import_rows.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, PAYLOAD_TOO_LARGE, UNSUPPORTED_MEDIA_TYPE, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetContactImport — GET `/workspaces/{workspaceId}/contact-imports/{importId}`

- Phase: MVP; Screen: BUS-10; Success: 200; Request: none; Response: ImportView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `GetContactImportQuery`; Validator: `GetContactImportQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Return counts/error status.
- Tables (not direct CRUD contract): contacts.import_jobs.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ValidateContactImport — PUT `/workspaces/{workspaceId}/contact-imports/{importId}/mapping`

- Phase: MVP; Screen: BUS-10; Success: 200; Request: ImportMapping; Response: ImportView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `ValidateContactImportCommand`; Validator: `ValidateContactImportCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contact-imports/{importId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Column mapping, duplicate check; update requires contact write scope; validate only.
- Tables (not direct CRUD contract): contacts.import_jobs, contacts.import_rows.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListContactImportRows — GET `/workspaces/{workspaceId}/contact-imports/{importId}/rows`

- Phase: MVP; Screen: BUS-10; Success: 200; Request: none; Response: ImportRowViewPage.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `ListContactImportRowsQuery`; Validator: `ListContactImportRowsQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: CSV formula safe for UI/export; row errors.
- Tables (not direct CRUD contract): contacts.import_rows.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CommitContactImport — POST `/workspaces/{workspaceId}/contact-imports/{importId}/commit`

- Phase: MVP; Screen: BUS-10; Success: 202; Request: none; Response: ImportView.
- Auth: business; permission: `contacts.write` (Owner, Admin, Member scoped); CQRS: `CommitContactImportCommand`; Validator: `CommitContactImportCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/contact-imports/{importId}; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/contact-imports/{importId}.
- Rule: Validated mapping snapshot; partial results; idempotent row keys.
- Tables (not direct CRUD contract): contacts.import_jobs, contacts.import_rows, contacts.contacts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Templates (12)

#### ListTemplates — GET `/workspaces/{workspaceId}/templates`

- Phase: MVP; Screen: BUS-11; Success: 200; Request: none; Response: TemplateViewPage.
- Auth: business; permission: `templates.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListTemplatesQuery`; Validator: `ListTemplatesQueryValidator`.
- Filters: cursor, limit, search, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Archived excluded by default.
- Tables (not direct CRUD contract): templates.templates.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateTemplate — POST `/workspaces/{workspaceId}/templates`

- Phase: MVP; Screen: BUS-12; Success: 201; Request: TemplateCreate; Response: TemplateView.
- Auth: business; permission: `templates.write` (Owner, Admin, Member scoped); CQRS: `CreateTemplateCommand`; Validator: `CreateTemplateCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/templates/{templateId}.
- Rule: Create metadata and first draft version; stable unique keys/order.
- Tables (not direct CRUD contract): templates.templates, templates.template_versions, templates.template_fields.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, PAYLOAD_TOO_LARGE, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetTemplate — GET `/workspaces/{workspaceId}/templates/{templateId}`

- Phase: MVP; Screen: BUS-12; Success: 200; Request: none; Response: TemplateView.
- Auth: business; permission: `templates.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetTemplateQuery`; Validator: `GetTemplateQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Metadata and latest published pointer.
- Tables (not direct CRUD contract): templates.templates.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateTemplateMetadata — PATCH `/workspaces/{workspaceId}/templates/{templateId}`

- Phase: MVP; Screen: BUS-12; Success: 200; Request: TemplateMetadataUpdate; Response: TemplateView.
- Auth: business; permission: `templates.write` (Owner, Admin, Member scoped); CQRS: `UpdateTemplateMetadataCommand`; Validator: `UpdateTemplateMetadataCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/templates/{templateId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: No mutation of published fields.
- Tables (not direct CRUD contract): templates.templates.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListTemplateVersions — GET `/workspaces/{workspaceId}/templates/{templateId}/versions`

- Phase: MVP; Screen: BUS-12; Success: 200; Request: none; Response: TemplateVersionViewPage.
- Auth: business; permission: `templates.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListTemplateVersionsQuery`; Validator: `ListTemplateVersionsQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Immutable published revisions.
- Tables (not direct CRUD contract): templates.template_versions.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetTemplateVersion — GET `/workspaces/{workspaceId}/templates/{templateId}/versions/{templateVersionId}`

- Phase: MVP; Screen: BUS-03 BUS-12; Success: 200; Request: none; Response: TemplateVersionView.
- Auth: business; permission: `templates.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetTemplateVersionQuery`; Validator: `GetTemplateVersionQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Published snapshot or authorized draft.
- Tables (not direct CRUD contract): templates.template_versions, templates.template_fields.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateTemplateDraft — POST `/workspaces/{workspaceId}/templates/{templateId}/draft`

- Phase: MVP; Screen: BUS-12; Success: 201; Request: none; Response: TemplateVersionView.
- Auth: business; permission: `templates.write` (Owner, Admin, Member scoped); CQRS: `CreateTemplateDraftCommand`; Validator: `CreateTemplateDraftCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/templates/{templateId}; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/templates/{templateId}/draft.
- Rule: Copy latest published version; single open draft.
- Tables (not direct CRUD contract): templates.template_versions, templates.template_fields.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetTemplateDraft — GET `/workspaces/{workspaceId}/templates/{templateId}/draft`

- Phase: MVP; Screen: BUS-12; Success: 200; Request: none; Response: TemplateVersionView.
- Auth: business; permission: `templates.write` (Owner, Admin, Member scoped); CQRS: `GetTemplateDraftQuery`; Validator: `GetTemplateDraftQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Return editable version only.
- Tables (not direct CRUD contract): templates.template_versions, templates.template_fields.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ReplaceTemplateFields — PUT `/workspaces/{workspaceId}/templates/{templateId}/draft`

- Phase: MVP; Screen: BUS-12; Success: 200; Request: TemplateDraftUpdate; Response: TemplateVersionView.
- Auth: business; permission: `templates.write` (Owner, Admin, Member scoped); CQRS: `ReplaceTemplateFieldsCommand`; Validator: `ReplaceTemplateFieldsCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/templates/{templateId}/draft; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Unique fieldKey/position; typed config validation.
- Tables (not direct CRUD contract): templates.template_fields.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, PAYLOAD_TOO_LARGE, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### PublishTemplate — POST `/workspaces/{workspaceId}/templates/{templateId}/draft/publish`

- Phase: MVP; Screen: BUS-12; Success: 200; Request: none; Response: TemplateVersionView.
- Auth: business; permission: `templates.write` (Owner, Admin, Member scoped); CQRS: `PublishTemplateCommand`; Validator: `PublishTemplateCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/templates/{templateId}/draft; X-Template-If-Match: /workspaces/{workspaceId}/templates/{templateId} (ADR-022; CR-T03-01; both preconditions compared atomically, a stale one is 412 VERSION_MISMATCH, a missing or `*` one 428); Idempotency-Key: True (the fingerprint binds both original preconditions); step-up: False; Location: none.
- Rule: At least one required item; published immutable; snapshot remains untouched.
- Tables (not direct CRUD contract): templates.template_versions, templates.templates.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ArchiveTemplate — POST `/workspaces/{workspaceId}/templates/{templateId}/archive`

- Phase: MVP; Screen: BUS-11; Success: 200; Request: none; Response: TemplateView.
- Auth: business; permission: `templates.write` (Owner, Admin, Member scoped); CQRS: `ArchiveTemplateCommand`; Validator: `ArchiveTemplateCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/templates/{templateId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Existing collection snapshots remain usable.
- Tables (not direct CRUD contract): templates.templates.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### DuplicateTemplate — POST `/workspaces/{workspaceId}/templates/{templateId}/duplicate`

- Phase: MVP; Screen: BUS-11; Success: 201; Request: none; Response: TemplateView.
- Auth: business; permission: `templates.write` (Owner, Admin, Member scoped); CQRS: `DuplicateTemplateCommand`; Validator: `DuplicateTemplateCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/templates/{templateId}.
- Rule: Copy latest authorized published/draft into new draft; do not copy usage.
- Tables (not direct CRUD contract): templates.templates, templates.template_versions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Collections (25)

#### ListCollections — GET `/workspaces/{workspaceId}/collections`

- Phase: MVP; Screen: BUS-02; Success: 200; Request: none; Response: CollectionSummaryPage.
- Auth: business; permission: `collections.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListCollectionsQuery`; Validator: `ListCollectionsQueryValidator`.
- Filters: cursor, limit, search, status, contactId, assigneeMembershipId, batchId, overdue, dueFrom, dueTo; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scope first then filters; overdue computed.
- Tables (not direct CRUD contract): collections.collections, collections.requirements.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateCollectionDraft — POST `/workspaces/{workspaceId}/collections`

- Phase: MVP; Screen: BUS-03; Success: 201; Request: CollectionDraft; Response: CollectionDetail.
- Auth: business; permission: `collections.write` (Owner, Admin, Member scoped); CQRS: `CreateCollectionDraftCommand`; Validator: `CreateCollectionDraftCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/collections/{collectionId}.
- Rule: Draft only; template published snapshot; assigned resource scope; draft cap. Contact required from step 1; copy recipient snapshot on draft and refresh at activation.
- Tables (not direct CRUD contract): collections.collections, collections.requirements, templates.template_versions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetCollection — GET `/workspaces/{workspaceId}/collections/{collectionId}`

- Phase: MVP; Screen: BUS-03 BUS-05; Success: 200; Request: none; Response: CollectionDetail.
- Auth: business; permission: `collections.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetCollectionQuery`; Validator: `GetCollectionQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Aggregate view; ETag for draft/collection operations.
- Tables (not direct CRUD contract): collections.collections, collections.requirements.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateCollectionDraft — PATCH `/workspaces/{workspaceId}/collections/{collectionId}`

- Phase: MVP; Screen: BUS-03; Success: 200; Request: CollectionDraftUpdate; Response: CollectionDetail.
- Auth: business; permission: `collections.write` (Owner, Admin, Member scoped); CQRS: `UpdateCollectionDraftCommand`; Validator: `UpdateCollectionDraftCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Draft only; validate references and allowed partial fields.
- Tables (not direct CRUD contract): collections.collections.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ReplaceDraftRequirements — PUT `/workspaces/{workspaceId}/collections/{collectionId}/requirements`

- Phase: MVP; Screen: BUS-03; Success: 200; Request: RequirementsReplace; Response: CollectionDetail.
- Auth: business; permission: `collections.write` (Owner, Admin, Member scoped); CQRS: `ReplaceDraftRequirementsCommand`; Validator: `ReplaceDraftRequirementsCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Draft only; unique positions/keys; all-or-nothing replacement; increment aggregate version.
- Tables (not direct CRUD contract): collections.requirements, collections.collections.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, PAYLOAD_TOO_LARGE, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### PreviewCollection — POST `/workspaces/{workspaceId}/collections/{collectionId}/preview`

- Phase: MVP; Screen: BUS-03; Success: 200; Request: none; Response: CollectionPreview.
- Auth: business; permission: `collections.write` (Owner, Admin, Member scoped); CQRS: `PreviewCollectionQuery`; Validator: `PreviewCollectionQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Pure preview; no email or link created.
- Tables (not direct CRUD contract): collections.collections, collections.requirements.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SendCollection — POST `/workspaces/{workspaceId}/collections/{collectionId}/send`

- Phase: MVP; Screen: BUS-03 BUS-05; Success: 200; Request: none; Response: CollectionDetail.
- Auth: business; permission: `collections.send` (Owner, Admin, Member scoped); CQRS: `SendCollectionCommand`; Validator: `SendCollectionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Draft→active; require contact, verified address format, future due, link TTL, required item; reserve slot + grant + outbox atomic.
- Tables (not direct CRUD contract): collections.collections, access.recipient_links, automation.collection_policies, billing.usage_accounts, messaging.outbox_messages.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ChangeCollectionDueDate — PATCH `/workspaces/{workspaceId}/collections/{collectionId}/due-date`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: DueDateUpdate; Response: CollectionDetail.
- Auth: business; permission: `collections.write` (Owner, Admin, Member scoped); CQRS: `ChangeCollectionDueDateCommand`; Validator: `ChangeCollectionDueDateCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Active only; reason; advance reminder generation; link expiry independent.
- Tables (not direct CRUD contract): collections.collections, automation.collection_policies.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### AssignCollection — PATCH `/workspaces/{workspaceId}/collections/{collectionId}/assignment`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: AssignmentUpdate; Response: CollectionDetail.
- Auth: business; permission: `collections.assign` (Owner, Admin); CQRS: `AssignCollectionCommand`; Validator: `AssignCollectionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Active/draft; target active membership; explicit assign permission.
- Tables (not direct CRUD contract): collections.collections, workspace.memberships.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CompleteCollection — POST `/workspaces/{workspaceId}/collections/{collectionId}/complete`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: none; Response: CollectionDetail.
- Auth: business; permission: `collections.write` (Owner, Admin, Member scoped); CQRS: `CompleteCollectionCommand`; Validator: `CompleteCollectionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: All applicable required accepted or reasoned N/A; close atomically; no bypass.
- Tables (not direct CRUD contract): collections.collections, billing.usage_accounts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, REQUIREMENTS_INCOMPLETE, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CancelCollection — POST `/workspaces/{workspaceId}/collections/{collectionId}/cancel`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: Reason; Response: CollectionDetail.
- Auth: business; permission: `collections.manage` (Owner, Admin); CQRS: `CancelCollectionCommand`; Validator: `CancelCollectionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Active/draft policy; release slot once if active; revoke links and reminders.
- Tables (not direct CRUD contract): collections.collections, access.recipient_links.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ReopenCollection — POST `/workspaces/{workspaceId}/collections/{collectionId}/reopen`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: Reason; Response: CollectionDetail.
- Auth: business; permission: `collections.manage` (Owner, Admin); CQRS: `ReopenCollectionCommand`; Validator: `ReopenCollectionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Completed/cancelled allowed by policy; acquire slot and rotate access epoch.
- Tables (not direct CRUD contract): collections.collections, billing.usage_accounts, access.recipient_links.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ArchiveCollection — POST `/workspaces/{workspaceId}/collections/{collectionId}/archive`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: Reason; Response: CollectionDetail.
- Auth: business; permission: `collections.manage` (Owner, Admin); CQRS: `ArchiveCollectionCommand`; Validator: `ArchiveCollectionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Terminal collection only; no physical delete.
- Tables (not direct CRUD contract): collections.collections.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetRequirement — GET `/workspaces/{workspaceId}/collections/{collectionId}/requirements/{requirementId}`

- Phase: MVP; Screen: BUS-05 BUS-07; Success: 200; Request: none; Response: RequirementView.
- Auth: business; permission: `collections.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetRequirementQuery`; Validator: `GetRequirementQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Requirement belongs to specified collection; ETag requirement version.
- Tables (not direct CRUD contract): collections.requirements.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### MarkNotApplicable — POST `/workspaces/{workspaceId}/collections/{collectionId}/requirements/{requirementId}/not-applicable`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: NotApplicable; Response: ReviewResult.
- Auth: business; permission: `collections.override` (Owner, Admin); CQRS: `MarkNotApplicableCommand`; Validator: `MarkNotApplicableCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}/requirements/{requirementId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Reason required; no processing attempt in progress; re-evaluate completion.
- Tables (not direct CRUD contract): collections.requirements, collections.state_history.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, FILE_NOT_CLEAN, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, REVIEW_STALE, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListReviewQueue — GET `/workspaces/{workspaceId}/reviews`

- Phase: MVP; Screen: BUS-06; Success: 200; Request: none; Response: ReviewQueueItemPage.
- Auth: business; permission: `reviews.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListReviewQueueQuery`; Validator: `ListReviewQueueQueryValidator`.
- Filters: cursor, limit, collectionId, assigneeMembershipId; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Current ready_for_review only; assigned scope.
- Tables (not direct CRUD contract): collections.requirements, collections.submissions.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetReviewDetail — GET `/workspaces/{workspaceId}/collections/{collectionId}/requirements/{requirementId}/review`

- Phase: MVP; Screen: BUS-07; Success: 200; Request: none; Response: ReviewDetail.
- Auth: business; permission: `reviews.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetReviewDetailQuery`; Validator: `GetReviewDetailQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Current attempt and prior metadata, no file bytes; ETag requirement version.
- Tables (not direct CRUD contract): collections.requirements, collections.submissions, collections.reviews.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ReviewSubmission — POST `/workspaces/{workspaceId}/collections/{collectionId}/requirements/{requirementId}/reviews`

- Phase: MVP; Screen: BUS-07; Success: 200; Request: ReviewRequest; Response: ReviewResult.
- Auth: business; permission: `reviews.write` (Owner, Admin, Member scoped); CQRS: `ReviewSubmissionCommand`; Validator: `ReviewSubmissionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}/requirements/{requirementId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Current attempt only; all files clean; one review; rejection reason; lock aggregate + requirement; completion + outbox.
- Tables (not direct CRUD contract): collections.reviews, collections.requirements, collections.submissions, collections.collections, messaging.outbox_messages.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, FILE_NOT_CLEAN, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, REVIEW_STALE, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, REJECTION_REASON_REQUIRED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListBatches — GET `/workspaces/{workspaceId}/batches`

- Phase: MVP; Screen: BUS-02 BUS-08; Success: 200; Request: none; Response: BatchViewPage.
- Auth: business; permission: `collections.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListBatchesQuery`; Validator: `ListBatchesQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Member sees only authorized batches/items; aggregate counts scoped. Batch counts must not leak other assignments.
- Tables (not direct CRUD contract): collections.batches, collections.batch_items.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateBatch — POST `/workspaces/{workspaceId}/batches`

- Phase: MVP; Screen: BUS-04; Success: 202; Request: BatchCreate; Response: BatchView.
- Auth: business; permission: `collections.send` (Owner, Admin, Member scoped); CQRS: `CreateBatchCommand`; Validator: `CreateBatchCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/batches/{batchId}.
- Rule: Distinct contacts <=200; published template; confirmed queue creation after preview; per-item transaction and live quota.
- Tables (not direct CRUD contract): collections.batches, collections.batch_items, messaging.jobs.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetBatch — GET `/workspaces/{workspaceId}/batches/{batchId}`

- Phase: MVP; Screen: BUS-08; Success: 200; Request: none; Response: BatchView.
- Auth: business; permission: `collections.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetBatchQuery`; Validator: `GetBatchQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped counts and state.
- Tables (not direct CRUD contract): collections.batches.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListBatchItems — GET `/workspaces/{workspaceId}/batches/{batchId}/items`

- Phase: MVP; Screen: BUS-08; Success: 200; Request: none; Response: BatchItemViewPage.
- Auth: business; permission: `collections.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListBatchItemsQuery`; Validator: `ListBatchItemsQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped per-item results and error codes.
- Tables (not direct CRUD contract): collections.batch_items.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RetryBatchItems — POST `/workspaces/{workspaceId}/batches/{batchId}/retry`

- Phase: MVP; Screen: BUS-08; Success: 202; Request: BatchRetry; Response: BatchView.
- Auth: business; permission: `collections.send` (Owner, Admin, Member scoped); CQRS: `RetryBatchItemsCommand`; Validator: `RetryBatchItemsCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/batches/{batchId}; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/batches/{batchId}.
- Rule: Retry failed eligible items only; no duplicate collection.
- Tables (not direct CRUD contract): collections.batches, collections.batch_items, messaging.jobs.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetCollectionActivity — GET `/workspaces/{workspaceId}/collections/{collectionId}/activity`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: none; Response: AuditViewPage.
- Auth: business; permission: `activity.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetCollectionActivityQuery`; Validator: `GetCollectionActivityQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Resource scope validated before returning.
- Tables (not direct CRUD contract): audit.audit_events.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### PreviewBatch — POST `/workspaces/{workspaceId}/batches/preview`

- Phase: MVP; Screen: BUS-04; Success: 200; Request: BatchCreate; Response: BatchPreview.
- Auth: business; permission: `collections.send` (Owner, Admin, Member scoped); CQRS: `PreviewBatchQuery`; Validator: `PreviewBatchQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: No mutation; evaluate snapshot and quota; recheck per item at execution.
- Tables (not direct CRUD contract): collections.batches, billing.usage_accounts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Access (17)

#### GetCollectionAccess — GET `/workspaces/{workspaceId}/collections/{collectionId}/access`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: none; Response: LinkView.
- Auth: business; permission: `access.manage` (Owner, Admin, Member scoped); CQRS: `GetCollectionAccessQuery`; Validator: `GetCollectionAccessQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Link metadata only; no raw bearer secret.
- Tables (not direct CRUD contract): access.recipient_links.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RotateCollectionAccess — POST `/workspaces/{workspaceId}/collections/{collectionId}/access/rotate`

- Phase: MVP; Screen: BUS-05; Success: 200; Request: LinkRotate; Response: LinkView.
- Auth: business; permission: `access.manage` (Owner, Admin, Member scoped); CQRS: `RotateCollectionAccessCommand`; Validator: `RotateCollectionAccessCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}/access; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Active only; new epoch; invalidate old links/sessions; send fresh link by email only. If-Match uses collection aggregate version; link epoch bumped under lock.
- Tables (not direct CRUD contract): access.recipient_links, access.recipient_sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RevokeCollectionAccess — POST `/workspaces/{workspaceId}/collections/{collectionId}/access/revoke`

- Phase: MVP; Screen: BUS-05; Success: 204; Request: Reason; Response: none.
- Auth: business; permission: `access.manage` (Owner, Admin, Member scoped); CQRS: `RevokeCollectionAccessCommand`; Validator: `RevokeCollectionAccessCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}/access; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Revoke grant; collection remains active; stop reminders until fresh grant. If-Match uses collection aggregate version; link epoch bumped under lock.
- Tables (not direct CRUD contract): access.recipient_links, access.recipient_sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetRecipientCsrf — GET `/recipient/csrf`

- Phase: MVP; Screen: REC-01; Success: 200; Request: none; Response: CsrfToken.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `GetRecipientCsrfQuery`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Same-origin pre-auth CSRF token.
- Tables (not direct CRUD contract): external/transport.
- Errors: RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ExchangeRecipientLink — POST `/recipient/access/exchange`

- Phase: MVP; Screen: REC-01; Success: 200; Request: ExchangeRequest; Response: ExchangeResult.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `ExchangeRecipientLinkCommand`; Validator: `ExchangeRecipientLinkCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Opaque token checked HMAC, expiry, epoch, scope; OTP if policy; clear URL.
- Tables (not direct CRUD contract): access.recipient_links, access.otp_challenges, access.recipient_sessions.
- Errors: VALIDATION_FAILED, LINK_INVALID, CSRF_INVALID, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### VerifyRecipientOtp — POST `/recipient/otp/verify`

- Phase: MVP; Screen: REC-01; Success: 200; Request: OtpRequest; Response: ExchangeResult.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `VerifyRecipientOtpCommand`; Validator: `VerifyRecipientOtpCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Bound challenge; max attempts/cooldown; cookie only upon success.
- Tables (not direct CRUD contract): access.otp_challenges, access.recipient_sessions.
- Errors: VALIDATION_FAILED, LINK_INVALID, OTP_INVALID, CSRF_INVALID, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ResendRecipientOtp — POST `/recipient/otp/resend`

- Phase: MVP; Screen: REC-01; Success: 200; Request: OtpResend; Response: Acknowledged.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `ResendRecipientOtpCommand`; Validator: `ResendRecipientOtpCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Bound challenge; generic acknowledgement; replace OTP with atomic counter.
- Tables (not direct CRUD contract): access.otp_challenges.
- Errors: VALIDATION_FAILED, LINK_INVALID, CSRF_INVALID, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RevokeRecipientSession — DELETE `/recipient/session`

- Phase: MVP; Screen: REC-05; Success: 204; Request: none; Response: none.
- Auth: recipient; permission: `recipient.session` (Recipient (scoped grant)); CQRS: `RevokeRecipientSessionCommand`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Revoke only current scoped grant.
- Tables (not direct CRUD contract): access.recipient_sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetRecipientCollection — GET `/recipient/collection`

- Phase: MVP; Screen: REC-02; Success: 200; Request: none; Response: RecipientCollection.
- Auth: recipient; permission: `recipient.read` (Recipient (scoped grant)); CQRS: `GetRecipientCollectionQuery`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Grant identifies collection; hide internal IDs/notes/history.
- Tables (not direct CRUD contract): collections.collections, collections.requirements.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetRecipientSummary — GET `/recipient/summary`

- Phase: MVP; Screen: REC-05; Success: 200; Request: none; Response: RecipientSummary.
- Auth: recipient; permission: `recipient.read` (Recipient (scoped grant)); CQRS: `GetRecipientSummaryQuery`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Delivered differs from accepted; read-only terminal grace per policy.
- Tables (not direct CRUD contract): collections.collections, collections.requirements.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetRecipientRequirement — GET `/recipient/requirements/{requirementId}`

- Phase: MVP; Screen: REC-03 REC-04; Success: 200; Request: none; Response: RecipientRequirement.
- Auth: recipient; permission: `recipient.read` (Recipient (scoped grant)); CQRS: `GetRecipientRequirementQuery`; Validator: `GetRecipientRequirementQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Only current requirement under grant; return ETag.
- Tables (not direct CRUD contract): collections.requirements.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### BeginFileSubmission — POST `/recipient/requirements/{requirementId}/submissions`

- Phase: MVP; Screen: REC-03; Success: 201; Request: none; Response: FileSubmissionDraft.
- Auth: recipient; permission: `recipient.submit` (Recipient (scoped grant)); CQRS: `BeginFileSubmissionCommand`; Validator: `BeginFileSubmissionCommandValidator`.
- Filters: none; If-Match: /recipient/requirements/{requirementId}; Idempotency-Key: True; step-up: False; Location: /recipient/requirements/{requirementId}/submissions/{submissionId}.
- Rule: File requirement only; pending/rejected/quarantined; single open draft, no accepted overwrite.
- Tables (not direct CRUD contract): collections.submissions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetRecipientSubmission — GET `/recipient/requirements/{requirementId}/submissions/{submissionId}`

- Phase: MVP; Screen: REC-03 REC-05; Success: 200; Request: none; Response: SubmissionView.
- Auth: recipient; permission: `recipient.read` (Recipient (scoped grant)); CQRS: `GetRecipientSubmissionQuery`; Validator: `GetRecipientSubmissionQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Only own current/draft attempt; no previous third-party files.
- Tables (not direct CRUD contract): collections.submissions, collections.submission_files.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SubmitFileAttempt — POST `/recipient/requirements/{requirementId}/submissions/{submissionId}/submit`

- Phase: MVP; Screen: REC-03; Success: 200; Request: SubmissionFinalize; Response: SubmissionView.
- Auth: recipient; permission: `recipient.submit` (Recipient (scoped grant)); CQRS: `SubmitFileAttemptCommand`; Validator: `SubmitFileAttemptCommandValidator`.
- Filters: none; If-Match: /recipient/requirements/{requirementId}/submissions/{submissionId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: All file IDs finalized and bound to draft; atomic manifest; pending_scan or ready if already all clean; no partial submit. If-Match is draft submission ETag; lock requirement and collection and recheck eligibility before finalizing.
- Tables (not direct CRUD contract): collections.submissions, collections.submission_files, collections.requirements.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SubmitAnswer — POST `/recipient/requirements/{requirementId}/answer`

- Phase: MVP; Screen: REC-04; Success: 200; Request: AnswerSubmit; Response: SubmissionView.
- Auth: recipient; permission: `recipient.submit` (Recipient (scoped grant)); CQRS: `SubmitAnswerCommand`; Validator: `SubmitAnswerCommandValidator`.
- Filters: none; If-Match: /recipient/requirements/{requirementId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Typed scalar validated by field config; immutable new attempt; ready_for_review; require current version.
- Tables (not direct CRUD contract): collections.submissions, collections.requirements.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListRecipientDraftSubmissions — GET `/recipient/requirements/{requirementId}/submissions`

- Phase: MVP; Screen: REC-03; Success: 200; Request: none; Response: FileSubmissionDraftPage.
- Auth: recipient; permission: `recipient.read` (Recipient (scoped grant)); CQRS: `ListRecipientDraftSubmissionsQuery`; Validator: `ListRecipientDraftSubmissionsQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Resume only own open draft; never reveal prior unrelated attempts.
- Tables (not direct CRUD contract): collections.submissions.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### AbandonFileSubmission — DELETE `/recipient/requirements/{requirementId}/submissions/{submissionId}`

- Phase: MVP; Screen: REC-03; Success: 204; Request: none; Response: none.
- Auth: recipient; permission: `recipient.submit` (Recipient (scoped grant)); CQRS: `AbandonFileSubmissionCommand`; Validator: `AbandonFileSubmissionCommandValidator`.
- Filters: none; If-Match: /recipient/requirements/{requirementId}/submissions/{submissionId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Draft only; cleanup reserved objects; no finalized attempt mutation.
- Tables (not direct CRUD contract): collections.submissions, documents.deletion_tasks.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Documents (7)

#### InitializeUpload — POST `/recipient/requirements/{requirementId}/submissions/{submissionId}/uploads`

- Phase: MVP; Screen: REC-03; Success: 201; Request: UploadInit; Response: UploadGrant.
- Auth: recipient; permission: `recipient.upload` (Recipient (scoped grant)); CQRS: `InitializeUploadCommand`; Validator: `InitializeUploadCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /recipient/requirements/{requirementId}/submissions/{submissionId}/uploads/{uploadId}.
- Rule: Reserve bytes/file slot; sanitize name; signed constrained staging upload; no client key; bounded TTL. Replays reauthorize and reconstruct a grant for same reservation, never log URL; expired grant requires a new key/session.
- Tables (not direct CRUD contract): documents.upload_sessions, billing.usage_reservations.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, UPLOAD_EXPIRED, PAYLOAD_TOO_LARGE, UNSUPPORTED_MEDIA_TYPE, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetUploadStatus — GET `/recipient/requirements/{requirementId}/submissions/{submissionId}/uploads/{uploadId}`

- Phase: MVP; Screen: REC-03; Success: 200; Request: none; Response: UploadStatus.
- Auth: recipient; permission: `recipient.upload` (Recipient (scoped grant)); CQRS: `GetUploadStatusQuery`; Validator: `GetUploadStatusQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Same grant + attempt; no signed URL/token in status.
- Tables (not direct CRUD contract): documents.upload_sessions.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### FinalizeUpload — POST `/recipient/requirements/{requirementId}/submissions/{submissionId}/uploads/{uploadId}/finalize`

- Phase: MVP; Screen: REC-03; Success: 202; Request: UploadFinalize; Response: UploadStatus.
- Auth: recipient; permission: `recipient.upload` (Recipient (scoped grant)); CQRS: `FinalizeUploadCommand`; Validator: `FinalizeUploadCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /recipient/requirements/{requirementId}/submissions/{submissionId}/uploads/{uploadId}.
- Rule: HEAD exact pinned version/size/checksum; one finalization; enqueue scan; do not trust client headers. Poll fileStatus; finalized is storage intake, not scan completion.
- Tables (not direct CRUD contract): documents.upload_sessions, documents.file_objects, messaging.jobs.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, UPLOAD_EXPIRED, DOMAIN_VALIDATION_FAILED, FILE_CHECKSUM_MISMATCH, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### AbortUpload — DELETE `/recipient/requirements/{requirementId}/submissions/{submissionId}/uploads/{uploadId}`

- Phase: MVP; Screen: REC-03; Success: 204; Request: none; Response: none.
- Auth: recipient; permission: `recipient.upload` (Recipient (scoped grant)); CQRS: `AbortUploadCommand`; Validator: `AbortUploadCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Reserved only; release quota after cleanup per policy; finalized immutable.
- Tables (not direct CRUD contract): documents.upload_sessions, documents.deletion_tasks.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, UPLOAD_EXPIRED, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetDocumentMetadata — GET `/workspaces/{workspaceId}/documents/{fileId}`

- Phase: MVP; Screen: BUS-07 BUS-05; Success: 200; Request: none; Response: FileView.
- Auth: business; permission: `documents.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetDocumentMetadataQuery`; Validator: `GetDocumentMetadataQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped through collection/submission; no storage coordinates.
- Tables (not direct CRUD contract): documents.file_objects, collections.submission_files.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### AuthorizeDocumentDownload — POST `/workspaces/{workspaceId}/documents/{fileId}/download`

- Phase: MVP; Screen: BUS-07 BUS-15; Success: 200; Request: none; Response: SignedDownload.
- Auth: business; permission: `documents.download` (Owner, Admin, Member assigned; Viewer assigned + canDownload); CQRS: `AuthorizeDocumentDownloadCommand`; Validator: `AuthorizeDocumentDownloadCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Clean exact version; audit each authorization; no-store; TTL short; reject quarantine/deleted.
- Tables (not direct CRUD contract): documents.file_objects, audit.audit_events.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, FILE_NOT_CLEAN, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### AuthorizeRecipientDownload — POST `/recipient/requirements/{requirementId}/files/{fileId}/download`

- Phase: MVP; Screen: REC-03; Success: 200; Request: none; Response: SignedDownload.
- Auth: recipient; permission: `recipient.download` (Recipient (scoped grant)); CQRS: `AuthorizeRecipientDownloadCommand`; Validator: `AuthorizeRecipientDownloadCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Only own current clean upload, if policy permits; no legacy content.
- Tables (not direct CRUD contract): documents.file_objects, collections.submission_files.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, FILE_NOT_CLEAN, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Automation (12)

#### ListReminderPolicies — GET `/workspaces/{workspaceId}/reminder-policies`

- Phase: MVP; Screen: BUS-13; Success: 200; Request: none; Response: PolicyViewPage.
- Auth: business; permission: `automation.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListReminderPoliciesQuery`; Validator: `ListReminderPoliciesQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scope and default policy.
- Tables (not direct CRUD contract): automation.reminder_policies.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateReminderPolicy — POST `/workspaces/{workspaceId}/reminder-policies`

- Phase: MVP; Screen: BUS-13; Success: 201; Request: PolicyRequest; Response: PolicyView.
- Auth: business; permission: `automation.manage` (Owner, Admin); CQRS: `CreateReminderPolicyCommand`; Validator: `CreateReminderPolicyCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/reminder-policies/{policyId}.
- Rule: Unique dayOffset/time; timezone valid; bounded frequency.
- Tables (not direct CRUD contract): automation.reminder_policies, automation.reminder_rules.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetReminderPolicy — GET `/workspaces/{workspaceId}/reminder-policies/{policyId}`

- Phase: MVP; Screen: BUS-13; Success: 200; Request: none; Response: PolicyView.
- Auth: business; permission: `automation.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetReminderPolicyQuery`; Validator: `GetReminderPolicyQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Policy with exact version.
- Tables (not direct CRUD contract): automation.reminder_policies, automation.reminder_rules.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateReminderPolicy — PUT `/workspaces/{workspaceId}/reminder-policies/{policyId}`

- Phase: MVP; Screen: BUS-13; Success: 200; Request: PolicyRequest; Response: PolicyView.
- Auth: business; permission: `automation.manage` (Owner, Admin); CQRS: `UpdateReminderPolicyCommand`; Validator: `UpdateReminderPolicyCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/reminder-policies/{policyId}; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Future activations only; no silent change to existing snapshots.
- Tables (not direct CRUD contract): automation.reminder_policies, automation.reminder_rules.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetCollectionReminderPolicy — GET `/workspaces/{workspaceId}/collections/{collectionId}/reminder-policy`

- Phase: MVP; Screen: BUS-05 BUS-13; Success: 200; Request: none; Response: CollectionPolicyView.
- Auth: business; permission: `automation.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetCollectionReminderPolicyQuery`; Validator: `GetCollectionReminderPolicyQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped collection snapshot, next run.
- Tables (not direct CRUD contract): automation.collection_policies, automation.reminder_schedules.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### UpdateCollectionReminderPolicy — PUT `/workspaces/{workspaceId}/collections/{collectionId}/reminder-policy`

- Phase: MVP; Screen: BUS-13; Success: 200; Request: CollectionPolicyUpdate; Response: CollectionPolicyView.
- Auth: business; permission: `automation.collection.manage` (Owner, Admin, Member scoped); CQRS: `UpdateCollectionReminderPolicyCommand`; Validator: `UpdateCollectionReminderPolicyCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/collections/{collectionId}/reminder-policy; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Active only; generation bump and cancel stale schedule.
- Tables (not direct CRUD contract): automation.collection_policies, automation.reminder_schedules.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### PreviewReminder — POST `/workspaces/{workspaceId}/collections/{collectionId}/reminders/preview`

- Phase: MVP; Screen: BUS-05 BUS-13; Success: 200; Request: none; Response: ReminderPreview.
- Auth: business; permission: `automation.collection.manage` (Owner, Admin, Member scoped); CQRS: `PreviewReminderQuery`; Validator: `PreviewReminderQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Only pending/rejected/quarantined required items; no dispatch.
- Tables (not direct CRUD contract): collections.requirements, automation.collection_policies.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SendReminder — POST `/workspaces/{workspaceId}/collections/{collectionId}/reminders`

- Phase: MVP; Screen: BUS-05 BUS-13; Success: 202; Request: none; Response: NotificationView.
- Auth: business; permission: `automation.collection.manage` (Owner, Admin, Member scoped); CQRS: `SendReminderCommand`; Validator: `SendReminderCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/notifications/{notificationId}.
- Rule: Live state and link/cooldown; no eligible item -> conflict; dedup and outbox.
- Tables (not direct CRUD contract): automation.notifications, messaging.outbox_messages.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, NO_ELIGIBLE_REQUIREMENTS, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListNotifications — GET `/workspaces/{workspaceId}/notifications`

- Phase: MVP; Screen: BUS-14; Success: 200; Request: none; Response: NotificationViewPage.
- Auth: business; permission: `activity.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListNotificationsQuery`; Validator: `ListNotificationsQueryValidator`.
- Filters: cursor, limit, collectionId, status, kind; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped metadata, not payload or link.
- Tables (not direct CRUD contract): automation.notifications.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetNotification — GET `/workspaces/{workspaceId}/notifications/{notificationId}`

- Phase: MVP; Screen: BUS-14; Success: 200; Request: none; Response: NotificationView.
- Auth: business; permission: `activity.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetNotificationQuery`; Validator: `GetNotificationQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped metadata.
- Tables (not direct CRUD contract): automation.notifications.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListDeliveryAttempts — GET `/workspaces/{workspaceId}/notifications/{notificationId}/attempts`

- Phase: MVP; Screen: BUS-14; Success: 200; Request: none; Response: DeliveryAttemptViewPage.
- Auth: business; permission: `activity.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListDeliveryAttemptsQuery`; Validator: `ListDeliveryAttemptsQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Redacted failure information.
- Tables (not direct CRUD contract): automation.delivery_attempts.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ReceiveEmailWebhook — POST `/webhooks/email/{provider}`

- Phase: MVP; Screen: BUS-14; Success: 200; Request: provider raw body; Response: WebhookReceipt.
- Auth: webhook; permission: `provider.signature` (Verified provider); CQRS: `ReceiveEmailWebhookCommand`; Validator: `ReceiveEmailWebhookCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Provider raw-body signature before parse, persist inbox/dedup; acknowledge only after durable acceptance.
- Tables (not direct CRUD contract): automation.delivery_attempts, messaging.inbox_messages.
- Errors: VALIDATION_FAILED, WEBHOOK_SIGNATURE_INVALID, PAYLOAD_TOO_LARGE, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Billing (8)

#### ListEligiblePrices — GET `/workspaces/{workspaceId}/billing/prices`

- Phase: MVP; Screen: BUS-18; Success: 200; Request: none; Response: PriceViewPage.
- Auth: business; permission: `billing.read` (Owner, Admin (read only)); CQRS: `ListEligiblePricesQuery`; Validator: `ListEligiblePricesQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Selected invoice country yields candidate prices; verify before granting paid entitlement, not IP or client amount.
- Tables (not direct CRUD contract): billing.plans, billing.plan_versions, billing.prices.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetSubscription — GET `/workspaces/{workspaceId}/billing/subscription`

- Phase: MVP; Screen: BUS-18; Success: 200; Request: none; Response: SubscriptionView.
- Auth: business; permission: `billing.read` (Owner, Admin (read only)); CQRS: `GetSubscriptionQuery`; Validator: `GetSubscriptionQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Mapped provider state; grace as separate timestamp, not extra DB status.
- Tables (not direct CRUD contract): billing.subscriptions.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetUsage — GET `/workspaces/{workspaceId}/billing/usage`

- Phase: MVP; Screen: BUS-18 BUS-01; Success: 200; Request: none; Response: UsageView.
- Auth: business; permission: `billing.usage` (Owner, Admin (read only)); CQRS: `GetUsageQuery`; Validator: `GetUsageQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Committed/reserved/limit authoritative.
- Tables (not direct CRUD contract): billing.usage_accounts.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateCheckout — POST `/workspaces/{workspaceId}/billing/checkout`

- Phase: MVP; Screen: BUS-18; Success: 200; Request: CheckoutRequest; Response: HostedSession.
- Auth: business; permission: `billing.manage` (Owner only (privacy.approve also designated independent Admin if approved)); CQRS: `CreateCheckoutCommand`; Validator: `CreateCheckoutCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Server candidate price and fixed return URL; no card data; short-lived hosted session; provider verifies invoice country before paid activation. Never persist hosted URL as plain idempotency response; replay via authorized provider session reference.
- Tables (not direct CRUD contract): billing.prices, billing.subscriptions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, PLAN_RESTRICTED, QUOTA_EXCEEDED, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateBillingPortal — POST `/workspaces/{workspaceId}/billing/portal`

- Phase: MVP; Screen: BUS-18; Success: 200; Request: none; Response: HostedSession.
- Auth: business; permission: `billing.manage` (Owner only (privacy.approve also designated independent Admin if approved)); CQRS: `CreateBillingPortalCommand`; Validator: `CreateBillingPortalCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Hosted provider portal; fixed return URL.
- Tables (not direct CRUD contract): billing.subscriptions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CancelSubscription — POST `/workspaces/{workspaceId}/billing/subscription/cancel`

- Phase: MVP; Screen: BUS-18; Success: 200; Request: Reason; Response: SubscriptionView.
- Auth: business; permission: `billing.manage` (Owner only (privacy.approve also designated independent Admin if approved)); CQRS: `CancelSubscriptionCommand`; Validator: `CancelSubscriptionCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/billing/subscription; Idempotency-Key: True; step-up: True; Location: none.
- Rule: Request period-end cancellation; pending provider confirmation; no instant entitlement grant.
- Tables (not direct CRUD contract): billing.subscriptions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListInvoices — GET `/workspaces/{workspaceId}/billing/invoices`

- Phase: MVP; Screen: BUS-18; Success: 200; Request: none; Response: InvoiceViewPage.
- Auth: business; permission: `billing.read` (Owner, Admin (read only)); CQRS: `ListInvoicesQuery`; Validator: `ListInvoicesQueryValidator`.
- Filters: cursor, limit; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scoped invoice metadata, no card data.
- Tables (not direct CRUD contract): billing.invoices.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ReceiveBillingWebhook — POST `/webhooks/billing/{provider}`

- Phase: MVP; Screen: BUS-18; Success: 200; Request: provider raw body; Response: WebhookReceipt.
- Auth: webhook; permission: `provider.signature` (Verified provider); CQRS: `ReceiveBillingWebhookCommand`; Validator: `ReceiveBillingWebhookCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Verify raw bytes + provider timestamp where supported; dedup provider event; worker reconciles authoritative state.
- Tables (not direct CRUD contract): billing.webhook_events, billing.subscriptions.
- Errors: VALIDATION_FAILED, WEBHOOK_SIGNATURE_INVALID, PAYLOAD_TOO_LARGE, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Exports (5)

#### ListExports — GET `/workspaces/{workspaceId}/exports`

- Phase: MVP; Screen: BUS-15; Success: 200; Request: none; Response: ExportViewPage.
- Auth: business; permission: `exports.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListExportsQuery`; Validator: `ListExportsQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scope membership + collection/batch.
- Tables (not direct CRUD contract): exports.export_jobs.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateExport — POST `/workspaces/{workspaceId}/exports`

- Phase: MVP; Screen: BUS-05 BUS-08 BUS-15; Success: 202; Request: ExportCreate; Response: ExportView.
- Auth: business; permission: `exports.create` (Owner, Admin, Member scoped); CQRS: `CreateExportCommand`; Validator: `CreateExportCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/exports/{exportId}.
- Rule: Freeze only authorized accepted clean versions; cap files/bytes, no arbitrary paths; enqueue.
- Tables (not direct CRUD contract): exports.export_jobs, exports.export_items, messaging.jobs.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, FILE_NOT_CLEAN, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetExport — GET `/workspaces/{workspaceId}/exports/{exportId}`

- Phase: MVP; Screen: BUS-15; Success: 200; Request: none; Response: ExportView.
- Auth: business; permission: `exports.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetExportQuery`; Validator: `GetExportQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Job status and error code; no download URL.
- Tables (not direct CRUD contract): exports.export_jobs, exports.export_artifacts.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### AuthorizeExportDownload — POST `/workspaces/{workspaceId}/exports/{exportId}/download`

- Phase: MVP; Screen: BUS-15; Success: 200; Request: none; Response: SignedDownload.
- Auth: business; permission: `exports.download` (Owner, Admin, Member assigned; Viewer assigned + canDownload); CQRS: `AuthorizeExportDownloadCommand`; Validator: `AuthorizeExportDownloadCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: True; Location: none.
- Rule: Revalidate source + membership + artifact expiry/deletion; stale artifacts revoked; short grant.
- Tables (not direct CRUD contract): exports.export_artifacts, audit.audit_events.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, FILE_NOT_CLEAN, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RevokeExport — POST `/workspaces/{workspaceId}/exports/{exportId}/revoke`

- Phase: MVP; Screen: BUS-15; Success: 200; Request: Reason; Response: ExportView.
- Auth: business; permission: `exports.create` (Owner, Admin, Member scoped); CQRS: `RevokeExportCommand`; Validator: `RevokeExportCommandValidator`.
- Filters: none; If-Match: /workspaces/{workspaceId}/exports/{exportId}; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Revoke artifact and queue cleanup; not source deletion.
- Tables (not direct CRUD contract): exports.export_jobs, exports.export_artifacts.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Audit (1)

#### ListPlatformAudit — GET `/platform/audit`

- Phase: MVP; Screen: ADM-04; Success: 200; Request: none; Response: AuditViewPage.
- Auth: platform; permission: `ops.audit.read` (Platform assigned policy + MFA); CQRS: `ListPlatformAuditQuery`; Validator: `ListPlatformAuditQueryValidator`.
- Filters: cursor, limit, workspaceId, from, to, action; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Separate MFA; ops events only, immutable. Workspace filter only if metadata projection contains verified workspace reference.
- Tables (not direct CRUD contract): audit.admin_events.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

### Reporting (25)

#### GetDashboard — GET `/workspaces/{workspaceId}/dashboard`

- Phase: MVP; Screen: BUS-01; Success: 200; Request: none; Response: Dashboard.
- Auth: business; permission: `collections.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetDashboardQuery`; Validator: `GetDashboardQueryValidator`.
- Filters: from, to, assigneeMembershipId; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Scope before aggregate; projection asOf; no authorization from projection.
- Tables (not direct CRUD contract): reporting.collection_projections, reporting.daily_metrics.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListHelpArticles — GET `/workspaces/{workspaceId}/help/articles`

- Phase: MVP; Screen: BUS-20; Success: 200; Request: none; Response: HelpArticlePage.
- Auth: business; permission: `workspace.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `ListHelpArticlesQuery`; Validator: `ListHelpArticlesQueryValidator`.
- Filters: cursor, limit, search, locale; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Localized curated public docs; adapter/CMS; no DB table.
- Tables (not direct CRUD contract): external/transport.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateSupportRequest — POST `/workspaces/{workspaceId}/support-requests`

- Phase: Conditional; Screen: BUS-20; Success: 201; Request: SupportRequest; Response: SupportReceipt.
- Auth: business; permission: `workspace.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `CreateSupportRequestCommand`; Validator: `CreateSupportRequestCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /workspaces/{workspaceId}/support-requests/{supportRef}.
- Rule: Metadata-only; reject secrets/doc attachments; external support adapter decision open. Location uses opaque provider ticket reference.
- Tables (not direct CRUD contract): external/transport.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetPlatformDashboard — GET `/platform/dashboard`

- Phase: MVP; Screen: ADM-01; Success: 200; Request: none; Response: OpsDashboard.
- Auth: platform; permission: `ops.health.read` (Platform assigned policy + MFA); CQRS: `GetPlatformDashboardQuery`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Aggregates only; no content.
- Tables (not direct CRUD contract): reporting.daily_metrics, messaging.jobs.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListPlatformWorkspaces — GET `/platform/workspaces`

- Phase: MVP; Screen: ADM-02; Success: 200; Request: none; Response: OpsWorkspacePage.
- Auth: platform; permission: `ops.workspace.read` (Platform assigned policy + MFA); CQRS: `ListPlatformWorkspacesQuery`; Validator: `ListPlatformWorkspacesQueryValidator`.
- Filters: cursor, limit, status, search; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Allowlisted metadata only.
- Tables (not direct CRUD contract): workspace.workspaces, billing.subscriptions.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetPlatformWorkspace — GET `/platform/workspaces/{workspaceId}`

- Phase: MVP; Screen: ADM-02; Success: 200; Request: none; Response: OpsWorkspace.
- Auth: platform; permission: `ops.workspace.read` (Platform assigned policy + MFA); CQRS: `GetPlatformWorkspaceQuery`; Validator: `GetPlatformWorkspaceQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Control-plane role; not tenant RLS bypass in request path.
- Tables (not direct CRUD contract): workspace.workspaces, billing.subscriptions.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SuspendWorkspace — POST `/platform/workspaces/{workspaceId}/suspend`

- Phase: MVP; Screen: ADM-02 ADM-04; Success: 200; Request: Reason; Response: OpsWorkspace.
- Auth: platform; permission: `ops.workspace.suspend` (Platform assigned policy + MFA); CQRS: `SuspendWorkspaceCommand`; Validator: `SuspendWorkspaceCommandValidator`.
- Filters: none; If-Match: /platform/workspaces/{workspaceId}; Idempotency-Key: True; step-up: True; Location: none.
- Rule: MFA + recent auth; explicit suspension policy; audit; no document reads.
- Tables (not direct CRUD contract): workspace.workspaces, audit.admin_events.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RestoreWorkspace — POST `/platform/workspaces/{workspaceId}/restore`

- Phase: MVP; Screen: ADM-02; Success: 200; Request: Reason; Response: OpsWorkspace.
- Auth: platform; permission: `ops.workspace.suspend` (Platform assigned policy + MFA); CQRS: `RestoreWorkspaceCommand`; Validator: `RestoreWorkspaceCommandValidator`.
- Filters: none; If-Match: /platform/workspaces/{workspaceId}; Idempotency-Key: True; step-up: True; Location: none.
- Rule: Revalidate eligibility; audit.
- Tables (not direct CRUD contract): workspace.workspaces, audit.admin_events.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, VERSION_MISMATCH, DOMAIN_VALIDATION_FAILED, PRECONDITION_REQUIRED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ReconcileWorkspaceBilling — POST `/platform/workspaces/{workspaceId}/billing/reconcile`

- Phase: MVP; Screen: ADM-02; Success: 202; Request: Reason; Response: JobReceipt.
- Auth: platform; permission: `ops.billing.reconcile` (Platform assigned policy + MFA); CQRS: `ReconcileWorkspaceBillingCommand`; Validator: `ReconcileWorkspaceBillingCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: True; Location: /platform/jobs/{jobId}.
- Rule: Provider authoritative; no manual payment state; queued job.
- Tables (not direct CRUD contract): billing.subscriptions, messaging.jobs.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListPlatformJobs — GET `/platform/jobs`

- Phase: MVP; Screen: ADM-03; Success: 200; Request: none; Response: OpsJobPage.
- Auth: platform; permission: `ops.jobs.read` (Platform assigned policy + MFA); CQRS: `ListPlatformJobsQuery`; Validator: `ListPlatformJobsQueryValidator`.
- Filters: cursor, limit, status, kind; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: No raw payloads, tokens or storage keys.
- Tables (not direct CRUD contract): messaging.jobs.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetPlatformJob — GET `/platform/jobs/{jobId}`

- Phase: MVP; Screen: ADM-03; Success: 200; Request: none; Response: OpsJob.
- Auth: platform; permission: `ops.jobs.read` (Platform assigned policy + MFA); CQRS: `GetPlatformJobQuery`; Validator: `GetPlatformJobQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Masked metadata; error code only.
- Tables (not direct CRUD contract): messaging.jobs.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### RetryPlatformJob — POST `/platform/jobs/{jobId}/retry`

- Phase: MVP; Screen: ADM-03; Success: 202; Request: Reason; Response: JobReceipt.
- Auth: platform; permission: `ops.jobs.retry` (Platform assigned policy + MFA); CQRS: `RetryPlatformJobCommand`; Validator: `RetryPlatformJobCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: True; Location: /platform/jobs/{jobId}.
- Rule: Only failed/dead retryable; atomic lease fencing; no manual quarantine release.
- Tables (not direct CRUD contract): messaging.jobs, audit.admin_events.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListIncidents — GET `/platform/incidents`

- Phase: Conditional; Screen: ADM-03; Success: 200; Request: none; Response: IncidentPage.
- Auth: platform; permission: `ops.health.read` (Platform assigned policy + MFA); CQRS: `ListIncidentsQuery`; Validator: `ListIncidentsQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: External incident adapter; no DB table yet.
- Tables (not direct CRUD contract): external/transport.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### CreateIncident — POST `/platform/incidents`

- Phase: Conditional; Screen: ADM-03; Success: 201; Request: IncidentCreate; Response: Incident.
- Auth: platform; permission: `ops.incidents.manage` (Platform assigned policy + MFA); CQRS: `CreateIncidentCommand`; Validator: `CreateIncidentCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: /platform/incidents/{incidentRef}.
- Rule: External incident adapter; redacted note.
- Tables (not direct CRUD contract): external/transport.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ResolveIncident — POST `/platform/incidents/{incidentRef}/resolve`

- Phase: Conditional; Screen: ADM-03; Success: 200; Request: Reason; Response: Incident.
- Auth: platform; permission: `ops.incidents.manage` (Platform assigned policy + MFA); CQRS: `ResolveIncidentCommand`; Validator: `ResolveIncidentCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: True; step-up: False; Location: none.
- Rule: Adapter handles race/version; audit resolution.
- Tables (not direct CRUD contract): external/transport.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, IDEMPOTENCY_CONFLICT, OPERATION_IN_PROGRESS, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListAbuseCases — GET `/platform/abuse-cases`

- Phase: Conditional; Screen: ADM-04; Success: 200; Request: none; Response: AbuseCasePage.
- Auth: platform; permission: `ops.security.read` (Platform assigned policy + MFA); CQRS: `ListAbuseCasesQuery`; Validator: `ListAbuseCasesQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: External case adapter or future schema; no content.
- Tables (not direct CRUD contract): external/transport.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### ListPlatformPrivacyRequests — GET `/platform/privacy-requests`

- Phase: MVP; Screen: ADM-04; Success: 200; Request: none; Response: OpsPrivacyViewPage.
- Auth: platform; permission: `ops.privacy.read` (Platform assigned policy + MFA); CQRS: `ListPlatformPrivacyRequestsQuery`; Validator: `ListPlatformPrivacyRequestsQueryValidator`.
- Filters: cursor, limit, status; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Separate metadata projection; mask resourceId per policy; no documents.
- Tables (not direct CRUD contract): workspace.privacy_requests.
- Errors: INVALID_CURSOR, VALIDATION_FAILED, AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SetAlertThreshold — PUT `/platform/alert-thresholds`

- Phase: Conditional; Screen: ADM-01; Success: 204; Request: AlertThreshold; Response: none.
- Auth: platform; permission: `ops.alerts.manage` (Platform assigned policy + MFA); CQRS: `SetAlertThresholdCommand`; Validator: `SetAlertThresholdCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: True; Location: none.
- Rule: Monitoring adapter; no data-table assumed; audit.
- Tables (not direct CRUD contract): external/transport.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, STEP_UP_REQUIRED, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetPlatformCsrf — GET `/platform/csrf`

- Phase: MVP; Screen: ADM-01; Success: 200; Request: none; Response: CsrfToken.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `GetPlatformCsrfQuery`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Separate ops origin; pre-auth CSRF.
- Tables (not direct CRUD contract): external/transport.
- Errors: RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SignInPlatform — POST `/platform/session`

- Phase: MVP; Screen: ADM-01; Success: 200; Request: LoginRequest; Response: AuthResult.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `SignInPlatformCommand`; Validator: `SignInPlatformCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Separate admin identity check; mandatory MFA; no business session reuse.
- Tables (not direct CRUD contract): identity.platform_admins, identity.sessions.
- Errors: VALIDATION_FAILED, INVALID_CREDENTIALS, CSRF_INVALID, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### VerifyPlatformMfa — POST `/platform/session/mfa`

- Phase: MVP; Screen: ADM-01; Success: 200; Request: MfaCode; Response: AuthResult.
- Auth: public; permission: `anonymous` (Public / bootstrap only); CQRS: `VerifyPlatformMfaCommand`; Validator: `VerifyPlatformMfaCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Mandatory factor verified; separate ops cookie.
- Tables (not direct CRUD contract): identity.platform_admins, identity.sessions.
- Errors: VALIDATION_FAILED, INVALID_CREDENTIALS, CSRF_INVALID, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### StepUpPlatform — POST `/platform/step-up`

- Phase: MVP; Screen: ADM-03 ADM-04; Success: 200; Request: StepUpRequest; Response: StepUpResult.
- Auth: platform; permission: `ops.session` (Platform assigned policy + MFA); CQRS: `StepUpPlatformCommand`; Validator: `StepUpPlatformCommandValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Fresh MFA required for privileged mutations.
- Tables (not direct CRUD contract): identity.sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### SignOutPlatform — DELETE `/platform/session`

- Phase: MVP; Screen: ADM-01; Success: 204; Request: none; Response: none.
- Auth: platform; permission: `ops.session` (Platform assigned policy + MFA); CQRS: `SignOutPlatformCommand`; Validator: `Pipeline guards`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Revoke ops session only.
- Tables (not direct CRUD contract): identity.sessions.
- Errors: VALIDATION_FAILED, AUTH_REQUIRED, CSRF_INVALID, FORBIDDEN, NOT_FOUND, STATE_CONFLICT, DOMAIN_VALIDATION_FAILED, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetSupportStatus — GET `/workspaces/{workspaceId}/support-requests/{supportRef}`

- Phase: Conditional; Screen: BUS-20; Success: 200; Request: none; Response: SupportStatus.
- Auth: business; permission: `workspace.read` (Owner, Admin, Member scoped; Viewer scoped read); CQRS: `GetSupportStatusQuery`; Validator: `GetSupportStatusQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: Adapter scope check; requester only or owner/admin; reference opaque.
- Tables (not direct CRUD contract): external/transport.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

#### GetIncident — GET `/platform/incidents/{incidentRef}`

- Phase: Conditional; Screen: ADM-03; Success: 200; Request: none; Response: Incident.
- Auth: platform; permission: `ops.health.read` (Platform assigned policy + MFA); CQRS: `GetIncidentQuery`; Validator: `GetIncidentQueryValidator`.
- Filters: none; If-Match: no; Idempotency-Key: False; step-up: False; Location: none.
- Rule: External incident adapter metadata only.
- Tables (not direct CRUD contract): external/transport.
- Errors: AUTH_REQUIRED, FORBIDDEN, NOT_FOUND, RATE_LIMITED, INTERNAL_ERROR, SERVICE_UNAVAILABLE.

## 11. Permission matrix

| Policy | Proposed grants |
|---|---|
| `access.manage` | Owner, Admin, Member scoped |
| `activity.read` | Owner, Admin, Member scoped; Viewer scoped read |
| `anonymous` | Public / bootstrap only |
| `automation.collection.manage` | Owner, Admin, Member scoped |
| `automation.manage` | Owner, Admin |
| `automation.read` | Owner, Admin, Member scoped; Viewer scoped read |
| `billing.manage` | Owner only (privacy.approve also designated independent Admin if approved) |
| `billing.read` | Owner, Admin (read only) |
| `billing.usage` | Owner, Admin (read only) |
| `collections.assign` | Owner, Admin |
| `collections.manage` | Owner, Admin |
| `collections.override` | Owner, Admin |
| `collections.read` | Owner, Admin, Member scoped; Viewer scoped read |
| `collections.send` | Owner, Admin, Member scoped |
| `collections.write` | Owner, Admin, Member scoped |
| `contacts.read` | Owner, Admin, Member scoped; Viewer scoped read |
| `contacts.write` | Owner, Admin, Member scoped |
| `documents.download` | Owner, Admin, Member assigned; Viewer assigned + canDownload |
| `documents.read` | Owner, Admin, Member scoped; Viewer scoped read |
| `exports.create` | Owner, Admin, Member scoped |
| `exports.download` | Owner, Admin, Member assigned; Viewer assigned + canDownload |
| `exports.read` | Owner, Admin, Member scoped; Viewer scoped read |
| `ops.alerts.manage` | Platform assigned policy + MFA |
| `ops.audit.read` | Platform assigned policy + MFA |
| `ops.billing.reconcile` | Platform assigned policy + MFA |
| `ops.health.read` | Platform assigned policy + MFA |
| `ops.incidents.manage` | Platform assigned policy + MFA |
| `ops.jobs.read` | Platform assigned policy + MFA |
| `ops.jobs.retry` | Platform assigned policy + MFA |
| `ops.privacy.read` | Platform assigned policy + MFA |
| `ops.security.read` | Platform assigned policy + MFA |
| `ops.session` | Platform assigned policy + MFA |
| `ops.workspace.read` | Platform assigned policy + MFA |
| `ops.workspace.suspend` | Platform assigned policy + MFA |
| `owner.transfer` | Owner only (privacy.approve also designated independent Admin if approved) |
| `privacy.approve` | Owner only (privacy.approve also designated independent Admin if approved) |
| `privacy.hold` | Owner only (privacy.approve also designated independent Admin if approved) |
| `privacy.manage` | Owner; designated Admin |
| `provider.signature` | Verified provider |
| `recipient.download` | Recipient (scoped grant) |
| `recipient.read` | Recipient (scoped grant) |
| `recipient.session` | Recipient (scoped grant) |
| `recipient.submit` | Recipient (scoped grant) |
| `recipient.upload` | Recipient (scoped grant) |
| `reviews.read` | Owner, Admin, Member scoped; Viewer scoped read |
| `reviews.write` | Owner, Admin, Member scoped |
| `session.self` | Verified business user (own account) |
| `team.manage` | Owner, Admin |
| `team.read` | Owner, Admin |
| `templates.read` | Owner, Admin, Member scoped; Viewer scoped read |
| `templates.write` | Owner, Admin, Member scoped |
| `workspace.manage` | Owner, Admin |
| `workspace.read` | Owner, Admin, Member scoped; Viewer scoped read |

## 12. Error code dictionary

| Code | HTTP | TR | EN |
|---|---:|---|---|
| `VALIDATION_FAILED` | 400 | Girdileri kontrol edin. | Check the provided fields. |
| `INVALID_CURSOR` | 400 | Listeyi yeniden yükleyin. | Reload the list. |
| `AUTH_REQUIRED` | 401 | Oturum açın. | Sign in required. |
| `INVALID_CREDENTIALS` | 401 | Giriş bilgileri doğrulanamadı. | Could not verify credentials. |
| `LINK_INVALID` | 401 | Bağlantıya erişilemiyor. | This link is unavailable. |
| `OTP_INVALID` | 401 | Kod doğrulanamadı. | Could not verify the code. |
| `WEBHOOK_SIGNATURE_INVALID` | 401 | İstek doğrulanamadı. | Request verification failed. |
| `FORBIDDEN` | 403 | Bu işlem için yetkiniz yok. | You do not have permission. |
| `CSRF_INVALID` | 403 | Oturumu yenileyin. | Refresh your session. |
| `STEP_UP_REQUIRED` | 403 | Tekrar doğrulama gerekiyor. | Recent authentication required. |
| `NOT_FOUND` | 404 | Kaynak bulunamadı. | Resource not found. |
| `STATE_CONFLICT` | 409 | İşlemin mevcut durumu uygun değil. | The current state does not allow this operation. |
| `IDEMPOTENCY_CONFLICT` | 409 | İşlem anahtarı farklı bir istekle kullanıldı. | The key was used for a different request. |
| `OPERATION_IN_PROGRESS` | 409 | İşlem devam ediyor. | Operation is in progress. |
| `QUOTA_EXCEEDED` | 409 | Paket kullanım sınırına ulaşıldı. | Plan limit reached. |
| `PLAN_RESTRICTED` | 409 | Paket bu işlemi desteklemiyor. | Plan does not permit this operation. |
| `REVIEW_STALE` | 409 | Belge artık güncel değil. | The submission is no longer current. |
| `UPLOAD_EXPIRED` | 409 | Yükleme süresi doldu. | Upload expired. |
| `FILE_NOT_CLEAN` | 409 | Dosya henüz erişilebilir değil. | The file is not available. |
| `NO_ELIGIBLE_REQUIREMENTS` | 409 | Hatırlatılacak eksik öğe bulunamadı. | No eligible items to remind. |
| `LEGAL_HOLD_ACTIVE` | 409 | Saklama engeli nedeniyle işlem yapılamıyor. | An active legal hold prevents this action. |
| `DUPLICATE_CONTACT` | 409 | Bu alıcı mevcut. | The contact already exists. |
| `VERSION_MISMATCH` | 412 | Kayıt değişti; yeniden yükleyin. | Resource changed; reload and retry. |
| `PAYLOAD_TOO_LARGE` | 413 | Dosya veya istek boyutu sınırı aşıldı. | Payload exceeds allowed size. |
| `UNSUPPORTED_MEDIA_TYPE` | 415 | Dosya türü desteklenmiyor. | Media type is not supported. |
| `DOMAIN_VALIDATION_FAILED` | 422 | İş kurallarını kontrol edin. | Check the business rules. |
| `REJECTION_REASON_REQUIRED` | 422 | Ret gerekçesi zorunlu. | A rejection reason is required. |
| `FILE_CHECKSUM_MISMATCH` | 422 | Dosya doğrulaması başarısız. | File verification failed. |
| `REQUIREMENTS_INCOMPLETE` | 422 | Zorunlu öğeler tamamlanmadı. | Required items are incomplete. |
| `PRECONDITION_REQUIRED` | 428 | Güncel sürüm bilgisi gerekiyor. | A current version precondition is required. |
| `RATE_LIMITED` | 429 | Daha sonra tekrar deneyin. | Try again later. |
| `INTERNAL_ERROR` | 500 | Beklenmeyen hata. | Unexpected error. |
| `SERVICE_UNAVAILABLE` | 503 | Hizmet geçici olarak kullanılamıyor. | Service temporarily unavailable. |

## 13. JSON contract examples

### CollectionDraft

```json
{
  "title": "Supplier onboarding",
  "contactId": "0193b8e0-1a4d-7a21-8abc-1234567890ab",
  "dueAt": "2027-01-20T15:00:00Z",
  "timeZone": "Europe/Istanbul",
  "locale": "en",
  "accessPolicy": "email_otp",
  "linkExpiresAt": "2027-02-01T15:00:00Z"
}
```

### RequirementsReplace

```json
{
  "fields": [
    {
      "fieldKey": "insurance_policy",
      "label": "Insurance policy",
      "isRequired": true,
      "position": 0,
      "type": "file",
      "config": {
        "schemaVersion": 1,
        "maxFiles": 3,
        "maxBytes": 25000000,
        "allowedMime": [
          "application/pdf"
        ]
      }
    },
    {
      "fieldKey": "contact_name",
      "label": "Primary contact name",
      "isRequired": true,
      "position": 1,
      "type": "short_text",
      "config": {
        "schemaVersion": 1,
        "minLength": 1,
        "maxLength": 120
      }
    }
  ]
}
```

### ReviewRequest

```json
{
  "submissionId": "0193b8e0-1a4d-7a21-8abc-1234567890ac",
  "decision": "rejected",
  "reason": "Please upload the current policy."
}
```

### UploadInit

```json
{
  "fileName": "insurance.pdf",
  "mediaType": "application/pdf",
  "sizeBytes": 245000,
  "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
}
```

### UploadFinalize

```json
{
  "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "storageVersion": "example-version-id"
}
```

### SubmissionFinalize

```json
{
  "fileObjectIds": [
    "0193b8e0-1a4d-7a21-8abc-1234567890ad"
  ]
}
```

### AnswerSubmit

```json
{
  "value": "Alex Example"
}
```

### CheckoutRequest

```json
{
  "priceId": "0193b8e0-1a4d-7a21-8abc-1234567890ab"
}
```

### Problem

```json
{
  "type": "https://example.invalid/problems/version-mismatch",
  "title": "Resource changed",
  "status": 412,
  "code": "VERSION_MISMATCH",
  "traceId": "demo-trace-123",
  "detail": "Reload the current resource and retry."
}
```

### BatchCreate

```json
{
  "title": "Supplier renewals",
  "templateVersionId": "0193b8e0-1a4d-7a21-8abc-1234567890ab",
  "contactIds": [
    "0193b8e0-1a4d-7a21-8abc-1234567890ac",
    "0193b8e0-1a4d-7a21-8abc-1234567890ad"
  ],
  "dueAt": "2027-01-20T15:00:00Z",
  "timeZone": "Europe/Istanbul",
  "locale": "en",
  "accessPolicy": "email_otp",
  "assigneeMembershipId": "0193b8e0-1a4d-7a21-8abc-1234567890ab"
}
```

### OtpRequest

```json
{
  "challengeId": "0193b8e0-1a4d-7a21-8abc-1234567890ab",
  "code": "123456"
}
```

## 14. Verification

Static checks PASSED
Operations: 179; paths: 147; component schemas: 203; all local references resolved; unique operation IDs and method/path pairs; all 33 screen IDs covered; table names checked against Database Design v0.1; 201/202 Location routes verified; ETag source GET routes checked; 11 example payloads validated via JSON Schema Draft 2020-12 + FormatChecker.
No live API, OpenAPI-specific full validator, .NET compilation, auth integration, provider signature or performance tests were executed.
