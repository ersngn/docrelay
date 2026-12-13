# SEC-BOOTSTRAP-01 — Public Authentication Request Resource Protection: investigation and design

- **Kind:** owner-authorized HIGH-risk security work package (owner instruction "SEC-CSRF-01 Final Acceptance and
  SEC-BOOTSTRAP-01 Investigation", 2026-12-13). Not a canonical backlog story; no progress record.
- **Status:** design **revision 5** (`b44fbec`) **approved by the owner** with OD-B-10 (§18, 2026-12-13); implementation
  in progress on this branch (§19). Earlier revisions: 3 (`f3c5444`, reviewed by the owner), 4 (`0df47ec`, the owner
  decisions of 2026-12-13 and the OD-B-3 analysis, §17).
- **Baseline:** `main` `92cfd4c516ef603bba30925cedcf62bcd55ed188` (the SEC-CSRF-01 merge).
- **Branch / worktree:** `task/SEC-BOOTSTRAP-01-public-auth-resource-protection`, `/Users/eg/docrelay-sec-bootstrap-01`.

## 1. Preflight (2026-12-13)

| Check | Result |
|---|---|
| PR #68 | merged by the owner at 2026-12-12T23:13:54Z as `92cfd4c` (parents `9893b1a`, `95c28f9`); its tree equals the reviewed head `95c28f9`; the merge adds exactly the nine approved files (ADR-014, SEC-CSRF-01 evidence, `ApiPipeline.cs`, the validator, four test files, `TestApiHost.cs`) |
| Post-merge `main` CI | push run 49038907318 on `92cfd4c`: `CI gate` success; classification backend; hygiene and the .NET build and tests passed; frontend, contract and E2E jobs skipped by classification. The supplementary frontend run 49036612706 is not used as a substitute |
| `origin/main` | equals remote `main` (`git ls-remote`) |
| Overlapping work | open PRs are Dependabot only (#31, #35, #64–#67); no other SEC or Identity branch in flight |
| Canonical state | `backlog.py next` = **NEXT T02** (suspended by the owner); T01 formally complete (`07d4dfb`); `ownerApprovedGates` empty (GATE-OD6 open); issue #58 open; ADR-021 Proposed (on the unpushed T02 branch only); no backlog, billing or compliance file changed since `9893b1a` |
| Preserved | T02 design `3d4f296` (branch `task/T02-template-library-draft`, worktree `/Users/eg/docrelay-backlog-test-01`, unpushed, clean); export `/Users/eg/docrelay-t02-design-export-3d4f296` checksums OK; `diagnostic/t01-t03-native-x64-calibration`; `/Users/eg/docrelay-t01-t03-raw-evidence-2026-12-12`; the owner's primary checkout (only its own `.claude/settings.json` change) |
| Disk | 7.3 GB free before and after the experiments; every disposable database and key directory removed |

## 2. Scope and non-goals

**In scope:** the currently mapped anonymous Identity bootstrap mutations, their request-body processing and resource
protection, the RR-7 observation, a proposed remediation and its contract implications.

**Non-goals:** future public operations (`/auth/mfa/verify`, `/auth/password/forgot`, `/auth/password/reset`, recipient,
platform/Ops, webhooks) are listed in the API specification but not mapped; they get their own limits when they are
implemented. No T02 admission, fairness, memory reservation or resource-lifetime mechanism. None of the SEC-CSRF-01
residuals (framework 405/415 rate-limit metadata, route-shape observability, key-ring 403 versus 503, HTTP/2 and HTTP/3,
post-start options conventions) is remediated here. No change to the C-9 limit (16 777 216 bytes), to the host-wide
transport limit, to CSRF, `Origin`/HTTPS, rate limits, authentication or authorization. No new dependency.

## 3. Runtime endpoint inventory (production metadata on `92cfd4c`)

All under `/api/v1/auth`, module `Identity`, anonymous group (`AllowAnonymous`), CSRF-protected (HTTPS, exact `Origin`,
`X-CSRF-Token` header only since SEC-CSRF-01). Binding: minimal-API JSON body parameter (System.Text.Json, `ApiJson`:
camelCase, **unknown members rejected** (`UnmappedMemberHandling.Disallow`), strict numbers; duplicate members are not
rejected). Accepted media type: `application/json` only (other types: routing's 415 endpoint). Transport limit today:
Kestrel's default `MaxRequestBodySize` **30 000 000 bytes** for every route (no Kestrel option is configured in `src`);
minimum request-body data rate 240 B/s after a 5 s grace period (observed per request, §5.4).

| Operation | Method, path | Request schema (OpenAPI) and bounds (UTF-16 units) | Per-replica limit (default) | Shared quota (control-plane DB) | Validation | First database use | Contract errors today |
|---|---|---|---|---|---|---|---|
| Register | `POST /auth/register` | `RegisterRequest`: `email` 3–254 (required), `locale` `tr`/`en` (required); `additionalProperties: false` | 5 / 15 min | `register`, same numbers | `RegisterCommandValidator` (dispatcher) | quota filter (control plane), then the handler | 400, 403, 429, 500, 503 |
| ResendVerification | `POST /auth/email/resend` | `EmailRequest`: `email` 3–254 (required), `locale` | 5 / 15 min | `resend_verification` | `ResendVerificationCommandValidator` | quota filter, then the handler | 400, 403, 429, 500, 503 |
| VerifyEmail | `POST /auth/email/verify` | `VerifyEmailRequest`: `token` 16–512, `displayName` 1–120, `password` 12–128, `acceptTerms`, `termsVersion` 1–40, `locale`, `marketingConsent`, `marketingConsentVersion` 1–40 | 10 / 1 min | `verify_email` | `VerifyEmailCommandValidator` | quota filter, then the handler | 400, 403, 429, 500, 503 |
| SignIn | `POST /auth/session` | `LoginRequest`: `email` 3–254, `password` 1–128, `rememberMe` | 30 / 15 min | `sign_in` (plus the per-account quotas in the handler) | `SignInCommandValidator` | quota filter, then the handler (account quotas, credential check) | 400, 401, 403, 429, 500, 503 |

Also anonymous but **without a request body**: `GET /auth/csrf` (30 / 1 min; 503 without a usable key ring). Not
anonymous: `GET` and `DELETE /auth/session` (business session). The framework 405/415 endpoints are SEC-CSRF-01
residuals.

**Pipeline order for the four mutations (existing):** forwarded headers → exception handler → status-code pages →
`no-store` → routing (415 endpoint selection) → **per-replica rate limiter** → authentication → **CSRF** (header only;
never reads the body) → authorization → endpoint: **JSON binding reads the whole body** → **shared quota filter** (one
control-plane transaction; skipped when binding already set 400) → dispatcher **validation** → handler.

So body parsing happens **after** the per-replica limit and CSRF, but **before** the shared quota, validation, the
handler and every database use. The only bound on it is the host-wide 30 MB transport limit.

## 4. RR-7 reproduction

### 4.1 What the original observation actually was

The SEC-CSRF-01 design-stage harness (session record, never committed) sent:

- **RR-7:** `{"email":"aaa…"}` (20 000 012 bytes, no `locale`) to a **default `TestApiHost`**: whole body read, 500.
- **N5 check:** `{"email":"…","password":"…","locale":"en","acceptTerms":true}` (81 bytes) to the same host: 400.

The two requests differ in more than size. N5 carries two members that `RegisterRequest` does not have, so with
`UnmappedMemberHandling.Disallow` it fails **binding**, before the shared quota filter. RR-7 binds. The default
`TestApiHost` configures an unreachable runtime database (`Port=1`, "unreachable by design") and **no control-plane
connection string**. The host used for the A runs below is configuration-equivalent to the RR-7 host: SEC-CSRF-01
changed `TestApiHost` only for its failure-path lifetime.

### 4.2 Controlled reproduction

Temporary, uncommitted harness (copies kept in the session scratch directory). Synthetic data only. Sanitized capture:
status, problem code, field error codes, bytes consumed by the server, exception **type names** and logger categories of
Warning+ events (never messages with content, never addresses, passwords or tokens), process-wide allocation deltas
(`GC.GetTotalAllocatedBytes`, test process including the client: experimental, not attributable to one request, not
capacity evidence), and database side effects (`identity.users` rows, summed `identity.request_quotas.permits_used`).

**A. The original host (default `TestApiHost`):**

| Case | Bytes | Result |
|---|---|---|
| A1 RR-7 exact `{"email":"a…"}` | 20 000 012 (all consumed) | **500** `INTERNAL_ERROR`; `ExceptionHandlerMiddleware` error, `System.InvalidOperationException` |
| A2 the same shape, small | 35 | **500**, the same exception |
| A4 small valid `{email, locale}` | 49 | **500**, the same exception |
| A5 20 MB `email` + `locale` | 20 000 039 | **500**, the same exception |
| A3 N5 exact shape (unknown members) | 81 | 400 `VALIDATION_FAILED` (binding) |

Exception (A6, synthetic small body; message seen in the A6 run, type and top frame retained in R2, §16):
`InvalidOperationException: ConnectionStrings:DocRelayControl is not configured.`,
thrown by the control data-source factory in `ControlPlaneServiceCollectionExtensions.AddDocRelayControlPlane` while the
shared quota filter resolves `RequestQuota` (→ `IControlPlaneTransaction` → `ControlPlaneDataSource`). The data source
is resolved on first use by design ("hosts start without a database; use without configuration fails closed").

**B. Healthy disposable PostgreSQL, production-representative Identity configuration** (control role, token key,
outbound key ring, published terms version), TestServer:

| Case | Result | Bytes consumed | Alloc (MiB) | Side effects |
|---|---|---|---|---|
| B1 legitimate register | 200 | 43 | – | 1 user, 1 permit |
| B2 RR-7 exact (20 MB `email`, no `locale`) | **400** `VALIDATION_FAILED` (`email` TOO_LONG, `locale` REQUIRED) | 20 000 012 (all) | 78 | **1 permit consumed**, no user |
| B3 `email` 300 / 65 536 / 1 000 000 / 20 000 000 + `locale` | 400 (`email` TOO_LONG) each | all | 0.3 / 0.5 / 4.9 / 57.6 | 1 permit each |
| B4 20 MB chunked | 400 | all | 58 | 1 permit |
| B5 20 MB unterminated string (malformed) | 400 (binding) | all | 0.2 | none |
| B6 invalid token early (malformed) | 400 (binding) | 9 | 0.1 | none |
| B7 unknown member first, 20 MB value | 400 (binding) | 12 (reading stopped) | 0.2 | none |
| B8 20 MB `email` then a duplicate valid `email` | **200** (last member wins; account created) | all | 58 | 1 user, 1 permit |
| B10 20 MB whitespace, then a valid body | **200** (account created) | all | 0.6 | 1 user, 1 permit |
| B9 1 MB `locale` value | 400 (`locale` INVALID) | all | 4.1 | 1 permit |
| B11 `text/plain` 1 MB | 415 `UNSUPPORTED_MEDIA_TYPE` (routing) | 10 | 0.1 | none |
| C resend / sign-in / verify, 20 MB field | 400 TOO_LONG each | all | 58–60 | 1 permit each (sign-in: no account quota, no credential check) |

No 500 on a healthy host for any shape, size or route.

**K. Real Kestrel on loopback, healthy database, shipped code** (client acts as the trusted proxy: `X-Forwarded-Proto:
https`, `X-Forwarded-For`; server-side status recorded by an outermost middleware):

| Case | Server | Client | Written by client | Alloc (MiB) |
|---|---|---|---|---|
| K5 register 29 MB `email` (`Content-Length`) | 400 | 400 | 29 000 039 (all) | 112 |
| K6 the same, chunked | 400 | 400 | all | 112 |
| K12 sign-in 29 MB `password` | 400 | 400 | all | 112 |
| K13 verify 29 MB `token` | 400 | 400 | all | 84 |
| K17 resend 29 MB `email` | 400 | 400 | all | 112 |
| K7 31 MB declared (`Content-Length`) | **413** | transport error (Kestrel closes the connection) | ≈ 2.75 MB | 1.3 |
| K8 31 MB chunked | **413** | 413 `PAYLOAD_TOO_LARGE` | all (≈ 30 MB read before the limit) | 31 |
| K14 31 MB declared, 16 KB sent | 413 | transport error | 16 039 | 0.3 |
| K9 / K15 10 bytes, then an 8 s / 20 s stall, then the rest | 400 from **binding** (no user, no permit; see R1) | 400, after the client's own stall | all | 0.1 / 0.4 |
| K10 client cancels after 10 bytes | 499 | cancelled | 10 | 0.2 |

Side effects after the shipped Kestrel run: 7 users (the legitimate and whitespace-padded valid bodies), 12 permits.

### 4.3 Root cause of RR-7 (confirmed) and remaining uncertainty

- **The RR-7 500 is not caused by the body size.** It is reproduced by a 35-byte body of the same shape and by a small
  valid body on the same host, with the same exception. Its cause is the test host's configuration: no
  `ConnectionStrings:DocRelayControl`, so resolving the shared quota's control-plane transaction throws
  `InvalidOperationException`, which the global handler maps to 500. This is the documented fail-closed behaviour of an
  unconfigured host, not a production defect.
- **The N5 400 came from binding** (unknown members), before the code path that failed. N5 therefore never showed that
  "a small request succeeds where a large one fails".
- On a healthy host the same 20 MB request gets 400 `VALIDATION_FAILED`; the business handler is not reached; no user is
  created; one shared-quota permit is consumed.
- **Slow bodies are timed out (corrected in revision 2).** Revision 1 read K9/K15 as "no timeout". R1 (§16) shows the
  opposite: after 10 bytes and a stall, the server answered after about 5.3 s, with Kestrel's bad-request event 27 and a
  `BadHttpRequestException` in the binder; no user was created and no permit consumed. The 408 that Kestrel raises is
  reported as **400 `VALIDATION_FAILED`**, because `ProblemCatalog.ForFrameworkStatus` maps every unlisted 4xx to 400
  (O6). The client saw the 400 only after its own stall ended.
- **Uncertainty kept:** the chunk-framing semantics of the limit are inferred from seven data points (§8.2), not from the
  framework source; and whether an over-limit, early-malformed chunked body gets 413 or 400 depends on how much has
  arrived (R5 gave 413; M3 in §16).

**Secondary observation (not in scope):** the quota filter resolves `RequestQuota` before `RequestQuota` checks its
readiness, so an unconfigured control-plane connection answers 500, not the 503 that a missing key gives. Production
configuration supplies the connection; recorded for the owner, not changed.

## 5. The defect that remains

### 5.1 Statement

**F1 — anonymous bootstrap bodies are read and materialized up to the host-wide 30 MB limit before validation, the shared
quota and any field bound applies.** Any caller can obtain an anonymous CSRF token. For each of the four routes a single
request with one oversized field is read completely and turned into a string, with about 4× the body size in
process-wide allocation on Kestrel (112.2 MiB for a 29 MB body, that is 27.7 MiB), although no legitimate body exceeds 5 199 bytes (§6). The
only per-request bound is the 30 MB transport limit, shared with every route; the per-client limits (5–30 requests per
window) do not bound concurrency across clients, and no admission control exists. Bodies that are valid JSON but
padded (whitespace, a duplicate oversized member) are accepted with 200.

Severity: resource-exhaustion amplification on unauthenticated endpoints. The T01-T03 constrained-memory runs observed
that the process stays alive at about 100% CPU after an out-of-memory failure (T01.md §12, production resilience
verification), so memory pressure from these routes is a real availability risk. No confidentiality or integrity impact
was found: no handler, credential check, account quota or business side effect is reached by an oversized body; the only
side effect is one shared-quota permit per bound request, which errs toward limiting (ADR-015 A6).

### 5.2 Contract gap (F2)

The four operations' contracts (API Specification §10, `openapi.yaml`) list 400, 401 (sign-in), 403, 429, 500 and 503.
The running API already answers **413 `PAYLOAD_TOO_LARGE`** above 30 MB and **415 `UNSUPPORTED_MEDIA_TYPE`** for other
media types on these routes. Both are framework behaviour outside the documented contract (415 is the SEC-CSRF-01 OD-SEC-7
precedence, accepted as pre-existing). Any endpoint limit makes 413 a routine outcome, so the contract must list it.

### 5.3 Observations (recorded, not proposed for change)

| Id | Observation |
|---|---|
| O1 | Duplicate JSON members are accepted, last wins (B8). .NET 10 can reject them (`AllowDuplicateProperties = false`), but that is an API-wide wire-contract change; out of scope |
| O2 | A bound-but-invalid request consumes a shared-quota permit (B2, B3), by the accepted ADR-015 A6 order (quota before the use case). A body limit removes the oversized share of this; the order is unchanged |
| O3 | Slow bodies are timed out by Kestrel's minimum data rate (240 B/s after 5 s; R1: server outcome after about 5.3 s). A body limit additionally bounds the memory a slow client can hold to the limit |
| O4 | An unconfigured control-plane connection gives 500 rather than 503 (§4.3) |
| O5 | The portal gateway already refuses bodies above 8 KiB with its own 413 for these operations (I01-T02, `identityGateway.ts` `MAX_BODY_BYTES`); the API, which can be reached directly (SEC-CSRF-01 threat model), has no such bound. The alignment is a convention, not enforced across the two apps |
| O6 | **Truthfulness gap (pre-existing):** a Kestrel 408 (body-read timeout), and any other framework 4xx that `ProblemCatalog.ForFrameworkStatus` does not list, is reported as 400 `VALIDATION_FAILED` (R1). Recorded only; not remediated here |
| O7 | **Draining after 403/429 changes (side effect of the proposal):** routing sets the per-request limit before the rate limiter and CSRF run. Today Kestrel drains an unread body after a 403 and reuses the connection (R3 shipped, and SEC-CSRF-01 K1's 25 MB drain); with an 8 KiB limit it stops draining past the limit and closes the connection (R3 prototype: 403 still received, new connection for the next request). This touches the SEC-CSRF-01 transport residual (it reduces draining); the server-side status is unchanged, but a client still sending may see a transport error instead of the 403 or 429 |
| O8 | **Two conventions for oversized JSON:** Contacts (authenticated) answers bodies above 16 KiB with 400 `body` `TOO_LONG` from its own bounded reader (`ContactsEndpoints.MaxBodyBytes`, C01); this proposal answers 413 `PAYLOAD_TOO_LARGE` from the transport. OD-B-6 |

### 5.4 Transport facts measured (relevant to the design)

- An endpoint's `IRequestSizeLimitMetadata` is applied by routing to `IHttpMaxRequestBodySizeFeature` on Kestrel
  (prototype below): the per-request value becomes the endpoint's limit.
- **On a server without that feature (TestServer) the limit is not applied**; routing logs warning event 9 "A request
  body size limit could not be applied. This server does not support the IHttpMaxRequestBodySizeFeature." and the request
  is processed unbounded. Retained (R2, §16): event 9 and an unbounded 20 MB bind on the default host, which then
  answers 500 at the quota filter (no control-plane connection). The healthy-host outcome of the same case (20 MB read,
  400) was seen in the prototype B run but its output was not retained. The mechanism fails open on such servers.
- **How the 413 is produced (R4):** with `RouteHandlerOptions.ThrowOnBadRequest = false` (`ApiPipeline.cs`), the minimal-API
  binder catches Kestrel's `BadHttpRequestException(413)`, logs it at **Debug** (`RequestDelegateFactory` event 1), sets
  413 and returns **before endpoint filters run**; the status-code pages middleware then writes the problem through
  `ProblemCatalog.ForFrameworkStatus(413)`. The exception handler is **not** involved and no Warning or Error event is
  written.
- The value cannot be changed after the body has started to be read (`IsReadOnly`); CSRF no longer reads bodies
  (SEC-CSRF-01), and nothing before routing reads them.
- For chunked requests Kestrel appears to count chunk framing toward the limit (§8.2), so the usable chunked payload is
  slightly below the configured value.
- Kestrel also buffers up to `MaxRequestBufferSize` (1 MiB by default) per connection at the transport, independently
  of the application; the bound in I1 is on what the application reads, not on transport buffering.

## 6. Limit derivation

Bodies are UTF-8 JSON. Field bounds are counted in UTF-16 code units (FluentValidation `MaximumLength` on
`string.Length`). Worst case for a legitimate client: every string unit escaped as `\uXXXX` (6 bytes), compact JSON,
every optional member present. The portal's own client (`JSON.stringify`) writes non-ASCII as raw UTF-8 (≤ 3 bytes per
unit) and escapes only control characters, quotes and backslashes.

| Operation | String units (max) | Structure bytes | Max raw UTF-8 | **Max all-escaped** |
|---|---|---|---|---|
| Register | 256 | 24 | 792 | **1 560** |
| ResendVerification | 256 | 24 | 792 | **1 560** |
| SignIn | 382 | 45 | 1 191 | **2 337** |
| VerifyEmail | 842 | 147 | 2 673 | **5 199** |

**Recommended limit: one shared constant of 8 192 bytes (8 KiB) for the four operations.**

- **Fit:** it is 1.58× the largest legitimate worst case (VerifyEmail, fully escaped) and about 3× its realistic maximum
  (raw UTF-8). The margin of 2 993 bytes above the worst case also absorbs chunk framing for chunked clients (§8.2): a
  fully escaped VerifyEmail body still fits in up to several hundred chunks. The portal gateway sends a known length.
- **Portal alignment:** it equals the portal gateway's accepted limit (O5). The API therefore never refuses a body the
  portal forwards, and the portal never forwards one the API would refuse.
- **Shared rather than per-route:** the four routes are one group with the same caller class (anonymous, browser-shaped)
  and the same transport and threat model. A per-route split (for example 2 KiB for Register and ResendVerification,
  4 KiB for SignIn, 8 KiB for VerifyEmail) adds four numbers to maintain for no material gain, because all values are
  four orders of magnitude below today's 30 MB. The owner may choose otherwise (OD-B-1).
- **Formatting margin:** indented JSON, a UTF-8 byte-order mark and the whitespace that the validators trim around
  `email` and `displayName` are legitimate but add bytes; they fit in the 2 993-byte margin for any realistic client,
  and beyond it they get 413.
- **Not a field validator:** the body limit is a transport resource bound. The semantic limits (254, 128, 512, …) stay
  in the validators, return 400 with field codes, and are unchanged. A body between 5 199 and 8 192 bytes is still
  validated normally.
- **Scope of application:** never applied globally. T02's C-9 16 777 216 bytes, future uploads and every other route keep
  their own limits; the host-wide 30 MB default is unchanged.

## 7. Alternatives (ASP.NET Core 10.0.16 as shipped)

| | A. Endpoint `IRequestSizeLimitMetadata` (recommended) | B. Bounded reader in the endpoint (like the T01 probe) | C. Lower the host-wide Kestrel limit | D. Content-Length check only (middleware or filter) | E. Do nothing (rely on the 30 MB limit and the portal) |
|---|---|---|---|---|---|
| Enforcement point | Kestrel, through the per-request feature set by routing; violated on the first read beyond the limit | application code before deserializing | Kestrel for every route | before binding; declared length only | – |
| Body ownership | the framework's JSON binder, unchanged | the endpoint (replaces minimal-API binding for four routes) | framework | framework | – |
| `Content-Length` / chunked | both (declared: 413 when reading starts; chunked: 413 at limit + 1) | both | both | declared only; chunked unbounded | – |
| Binding interaction | none; the binder catches the over-limit `BadHttpRequestException(413)` and returns before filters (R4) | binding rewritten by hand | none | none | – |
| Status / code | 413 `PAYLOAD_TOO_LARGE` through status-code pages and `ProblemCatalog` (no exception handler, Debug log only) | 413 or 400 by the endpoint (Contacts uses 400 `body` `TOO_LONG`) | 413 | 413 | 400 above 5 KB, 413 above 30 MB |
| TR/EN | existing `PAYLOAD_TOO_LARGE` resources | same | same | same | – |
| Compatibility | portal unaffected (≤ 8 KiB); direct clients above 8 KiB get 413 | same | **breaks** C-9 (16 MiB) and future uploads | chunked bypass | – |
| Security / resource | per-request memory bounded at the transport; fails **open** where the server lacks the feature (TestServer) | works on every server; more code to get right (the T01 probe needed several review rounds) | wrong scope | incomplete | F1 remains |
| Testability | needs real Kestrel for enforcement; TestServer proves metadata only | TestServer and Kestrel | – | – | – |
| New mechanism | no (framework metadata, one record type) | yes (a reader per route) | no | partial | no |

**Precedent (B in practice):** Contacts reads its authenticated JSON bodies with its own bounded reader and answers
400 `body` `TOO_LONG` above 16 KiB (C01). B for the bootstrap routes would match that convention but would replace the
minimal-API binder on four anonymous routes and duplicate the reader. A is smaller and keeps the binder; the cost is a
second convention (413 here, 400 there), recorded as O8 and OD-B-6.

**Recommended: A**, with the fail-open property handled by enforcement tests rather than new runtime machinery (§9,
OD-B-3). The production host is Kestrel. That Kestrel honours the per-request feature for HTTP/2 and HTTP/3 as it does
for HTTP/1.1 comes from the framework documentation, **not from this evidence** (only HTTP/1.1 was exercised; HTTP/2 and
HTTP/3 remain a SEC-CSRF-01 residual).

## 8. Proposed remediation (for owner approval; not implemented)

1. **One metadata record** in `BuildingBlocks.Endpoints` (for example `RequestBodyLimit(long MaxRequestBodySize) :
   IRequestSizeLimitMetadata`) and one Identity constant `PublicBootstrapBodyLimit = 8_192`, applied with `.WithMetadata`
   to `POST /auth/register`, `/auth/email/verify`, `/auth/email/resend` and `/auth/session`. Nothing else in the pipeline
   changes: same middleware order, same binder, same validators, quota, handlers and error mapping.
2. **Contract amendment** in all three contract sources: API Specification §10 (the four operations' error lists and
   rules), `openapi.yaml` (a 413 response on the four paths) and `docs/api/endpoint_catalog.csv` (the `errors` column of
   rows 3, 5, 7 and 8, as C01 amended it). Rule text: "Request bodies larger than 8 192 bytes as received (for chunked
   transfer, including chunk framing) are refused with 413 `PAYLOAD_TOO_LARGE`; a body that is malformed before the
   limit is reached may get 400 `VALIDATION_FAILED` instead." Whether to document the existing 415 at the same time is
   OD-B-2. The `PAYLOAD_TOO_LARGE` TR/EN texts already exist. **Governance (OD-B-7):** ADR-014 already maps framework 413
   (§3, "Framework errors are mapped too"); the per-operation limit is new contract, recorded by the owner's decision in
   this note plus a narrow ADR-014 clarification, as SEC-CSRF-01 did (OD-SEC-4).
3. **Tests** from §12, including real-Kestrel enforcement tests and a coverage test.

### 8.1 Error contract and precedence (before → after)

| Request | Today | After |
|---|---|---|
| non-JSON media type | 415 (routing) | 415 (unchanged; no body read) |
| per-replica limit exceeded | 429 | 429 (before any read); the unread body is no longer drained past the limit (O7) |
| missing or invalid `X-CSRF-Token`, bad `Origin`, plain HTTP | 403 | 403 (before any read, any size); draining as O7 |
| JSON ≤ 8 192 bytes (`Content-Length`) | 200 / 204 / 400 / 401 / 429 / 503 as today | unchanged |
| JSON with `Content-Length` > 8 192 (up to 30 MB) | 400 or 200 after a full read; 1 permit; or 429 / 503 / 500 from the shared quota | **413** before any byte is parsed; no permit, no validation, no database use |
| chunked or under-declared JSON whose bytes received exceed 8 192 (framing included) | as above | **413**, or **400** when the JSON is already malformed in the bytes read before the limit (which one depends on how much has arrived: R5 gave 413); never a permit, never 500 |
| JSON > 30 MB | 413 (host limit) | 413 (endpoint limit, earlier) |
| a body larger than the limit still being uploaded | – | the server answers 413 and closes the connection; a client still sending may see a transport error instead of the 413 (the server-side outcome is 413) |
| slow body (below 240 B/s after 5 s) | 400 (Kestrel 408 mapped to 400, O6) | unchanged |

Precedence: **415 → 429 (per replica) → 403 → [413 | 400 binding] → 429/503/500 (shared quota) → 400 (validation) →
handler**. What moves: oversized bodies that were 200, 400 (validation), or 429/503/500 from the shared quota become
413; for chunked bodies the order between 413 and a binding 400 is decided by arrival. Nothing else moves. Enumeration
safety is unchanged: the limit depends only on the byte count, never on an account or on whether one exists.

### 8.2 Prototype evidence (temporary edit, reverted; `git diff` empty afterwards)

Metadata 16 384 bytes on the four routes, real Kestrel, healthy database. The prototype value was chosen before §6 and
only demonstrates the mechanism.

| Case | Result |
|---|---|
| legitimate register, `Content-Length` and chunked | 200 |
| valid bodies of 16 387 – 32 047 bytes (whitespace-padded) | 413 `PAYLOAD_TOO_LARGE` (client received it) |
| 29 MB and 31 MB, `Content-Length` and chunked, all four routes | server 413; the client saw a transport error after 0.8–3.4 MB; about 1 MiB allocated |
| declared 31 MB, 16 KB sent | server 413 |
| malformed 20 KB | 413 (before parsing) |
| side effects | only the two legitimate registrations: 2 users, 2 permits |
| TestServer with the same metadata | limit **not** applied; warning event 9; 20 MB bound (healthy host: 400, output not retained; default host in R2: 500 at the quota filter) |

**Reproduction requests R3–R5 (8 192 bytes on all four routes, revision 2):** 8 193 bytes with `Content-Length` →
413 `PAYLOAD_TOO_LARGE`, no permit, no user; chunked 9 000 bytes → 413; chunked 20 KB with an invalid token at byte 10,
and chunked 20 KB with an unknown first member → **413** (shipped code: 400 from binding, `JsonException`); no
Warning or Error event in the captured ASP.NET Core categories (the earlier K harness, which captured every category
at Warning and above, also recorded none for any 413); after a 403 with a 1 MB body the connection is closed, not reused (§16).

**Exact boundary (second prototype, 8 192 bytes on `register`, real Kestrel):**

| Body | Transfer | Result |
|---|---|---|
| 8 190, 8 191, 8 192 bytes | `Content-Length` | 200 (the limit itself is accepted) |
| 8 190, 8 191, 8 192 bytes | chunked (three writes: `{`, the padding, the tail) | **413** |
| 8 100 bytes | chunked, 1 chunk | 200 |
| 8 180, 8 190, 8 192 bytes | chunked, 1 chunk | 413 |
| 8 100 bytes | chunked, 100 chunks | 413 |
| 7 000, 7 500 bytes | chunked, 100 chunks | 200 |

The source of this boundary run was not retained as a file (it is in the session record only); its results rest on
the log `secboot-k-boundary.txt`, and T-B3 and T-B4 re-establish them. The framing run's source is retained
(`secboot-harness/ScratchSecBootstrap01Kestrel-framing.cs`). The chunked results are consistent with Kestrel counting the chunk framing (chunk-size lines and CRLFs, about 5–13
bytes per chunk) toward `MaxRequestBodySize`; this is inferred from these seven data points, not from the framework
source. Consequence: for a chunked request the usable payload is the limit minus its framing. The earlier 16 383-byte
chunked 413 (first prototype, 16 384 limit) fits the same explanation. The `+1` boundary with `Content-Length` (8 193)
was not run; T-B3 covers it.

## 9. Security invariants

| # | Invariant | Mechanism | Tests |
|---|---|---|---|
| I1 | No anonymous bootstrap request causes the application to read or materialize more than the limit (+ one read buffer) of its body. Transport buffering below the application (Kestrel's per-connection `MaxRequestBufferSize`) is outside this bound | A on each of the four routes | T-B3 – T-B8, T-B24 (Kestrel) |
| I2 | An over-limit request reaches no shared quota, validator, handler or database. **Dependency:** the quota filter skips only when the status is already 400 (`SharedClientQuota`); a 413 consumes no permit only because the binder returns before endpoint filters run (R4). Changing the filter's check to `>= 400` is optional (OD-B-8) | 413 set during binding, before filters | T-B9, T-B20, T-B21; NC1 |
| I3 | Legitimate requests up to the derived maximum (all-escaped worst case) keep working, with `Content-Length` and chunked | limit ≥ 5 199 plus framing margin | T-B1, T-B2, T-B4 |
| I4 | CSRF, `Origin`, HTTPS, per-replica rate limits and their precedence over 413 are unchanged (server-side status) | no pipeline change | T-B10 – T-B12, T-B23 |
| I5 | 413 is a stable, localized problem response; no token, body or PII in it or in logs | status-code pages and `ProblemCatalog` | T-B13, T-B14 |
| I6 | The limit applies only to the four routes; the T01 probe (C-9) and every other route keep their limits | per-endpoint metadata | T-B15 |
| I7 | Every anonymous production endpoint that accepts a body appears in a reviewed **route → expected limit** table, and carries `IRequestSizeLimitMetadata` equal to its row. Today the table has exactly four rows, each mapped to the shared constant; a future anonymous body route adds its own row with the value its own design derives (no 8 KiB ceiling). "Anonymous" = `IAllowAnonymous` present or no `IAuthorizeData`; "accepts a body" = `IAcceptsMetadata`. Endpoints that read `Request.Body` by hand are covered by convention and review | reviewed table, in the style of `ApiHostTests` | T-B16; NC3, NC3b |
| I8 | No 500 for any size, shape or transfer mode on a configured host | – | T-B5 – T-B8, T-B21 |
| I9 | A 413 writes no Warning or Error event at the shipped minimum levels (anonymous 413s cannot flood the error log) | binder handles it at Debug (R4) | T-B22 |

## 10. Failure-mode table

| Situation | Who owns what | Outcome told to the caller |
|---|---|---|
| declared length > limit | Kestrel refuses on the first read; the binder never sees data | 413; connection may close while the client is still sending |
| chunked body crosses the limit | Kestrel throws at the limit (framing included) during the binder's read; partial buffers are the binder's and are released with the request | 413, or 400 if the JSON was already malformed |
| client sends less than declared, then stalls | Kestrel's minimum data rate times the read out (about 5 s, R1); memory bounded by the limit | 400 (a 408 reported as 400, O6); never 500 |
| client disconnects mid-body | request aborted (`RequestAborted`); no quota or handler | no response (server 499) |
| shared quota exhausted, unavailable or failing, with an oversized body | the quota is never consulted | 413 (was 429, 503 or 500) |
| server without `IHttpMaxRequestBodySizeFeature` | limit **not** applied (warning event 9) | as today (fail open); OD-B-3 |
| feature read-only (body already being read before routing) | limit not applied | as today; nothing reads the body before routing (T-B3 detects it: an early read makes the feature read-only and the limit inert; NC7) |
| concurrent oversized requests | each bounded by the limit; no admission or fairness added (T02 scope) | 413 each |
| a legitimate body at exactly the limit | accepted | normal outcome (T-B3) |
| an unread body after 403 or 429 | Kestrel stops draining past the limit and closes the connection (O7) | server-side 403 or 429; a client still sending may see a transport error |

## 11. Programming contract

- **Enforced by tests:**
  - the exact anonymous-body allowlist and the constant (T-B16);
  - every other anonymous body endpoint carries some limit (T-B16);
  - Kestrel enforcement (T-B3 – T-B9);
  - no log flood (T-B22);
  - the production composition's server is Kestrel (T-B25).
- **Conventions:**
  - nothing reads the request body before routing;
  - an endpoint that reads `Request.Body` by hand bounds it itself (Contacts does);
  - a future public operation derives its own limit in its own design;
  - the API limit stays equal to the portal gateway's `MAX_BODY_BYTES` (O5);
  - deployments run the API on Kestrel.

## 12. Acceptance and test matrix (proposed; nothing here has been run as an acceptance test)

Server-side oracle for Kestrel cases: SEC-CSRF-01's byte-counting request body (`CountingBody`: bytes the server
accepted) and an outermost recorder of the server status, as in SEC-CSRF-01 K1. Client-side statuses are recorded,
not asserted, when the server closes the connection.

| Id | Kind | Scenario | Expected |
|---|---|---|---|
| T-B1 | regression | each route, legitimate body, TestServer and Kestrel, `Content-Length` and chunked | as today (200/204/400/401) |
| T-B2 | boundary | each route, a valid all-escaped worst-case body (§6), Kestrel, `Content-Length` | accepted (validated normally) |
| T-B3 | boundary | each route, body of exactly 8 192 and 8 193 bytes, `Content-Length` | 8 192 processed; 8 193 → 413 |
| T-B4 | boundary | chunked: the worst-case VerifyEmail body in 1 and in 64 chunks; a chunked body whose payload alone exceeds the limit | worst case accepted; over-limit → 413 |
| T-B5 | resource | 29 MB and 40 MB declared, all routes | server 413; application-consumed bytes ≤ limit + one buffer; no 500 |
| T-B6 | resource | 29 MB chunked, all routes | server 413; the same byte bound |
| T-B7 | resource | declared larger than sent | server 413 |
| T-B8 | shape | malformed, unknown member, duplicate member, whitespace padding, below and above the limit, both transfer modes | below: today's outcome; above with `Content-Length`: 413; above chunked: status in {413, 400}; always the byte bound, no permit, no 500 |
| T-B9 | side effects | over-limit requests: `request_quotas`, `identity.users`, outbox, account quotas | unchanged; no handler or credential check reached |
| T-B10 | precedence | over-limit body without a token, with a forged token, bad `Origin`, plain HTTP | server-side 403; body not read (byte oracle) |
| T-B11 | precedence | over-limit body with a non-JSON media type | 415 |
| T-B12 | precedence | over-limit body while rate limited (per replica) | server-side 429 |
| T-B13 | contract | 413 problem shape, TR and EN titles, `no-store`, `Content-Language` | stable code `PAYLOAD_TOO_LARGE`, localized |
| T-B14 | leakage | sentinel values in the oversized body; capture all categories at Debug | no sentinel, token or address in any log or the response |
| T-B15 | scope | the T01 probe (16 MiB budget) and an authenticated route accept bodies above 8 KiB as before | unchanged |
| T-B16 | coverage | production endpoints: every anonymous body-accepting endpoint is a row of the reviewed route → expected-limit table (today the four routes → the shared constant) and carries exactly that value | passes; an anonymous body route missing from the table, or one whose value differs from its row, fails |
| T-B17 | client | cancellation and disconnect on Kestrel | no 500; no permit; byte bound |
| T-B18 | compatibility | portal unit, portal E2E and identity E2E through the gateway | unchanged (CI frontend scope) |
| T-B19 | characterization | slow body: 10 bytes, then a 20 s stall; control: the same body without a stall | stall: server outcome within about 5–7 s, 400, no permit, no user; control: 200, 1 user, 1 permit. Recorded; only "no 500, no permit" asserted (O6) |
| T-B20 | precedence | client's shared quota exhausted; a 20 KB valid body with `Content-Length` | 413 (today 429) |
| T-B21 | fault | quota store failing (as in the existing quota fault tests); oversized body | 413; no Error event (today 500) |
| T-B22 | logging | 413 via `Content-Length` and via chunked at the shipped log levels | zero Warning or Error events |
| T-B23 | transport | keep-alive client, 1 MB body without a token, then a second request | server-side 403 for the first; the connection is closed rather than drained (O7) |
| T-B24 | concurrency | 8 clients released together after their headers and first write; then all bodies | 413 each; total application-consumed bytes ≤ 8 × (limit + one buffer) |
| T-B25 | hosting | the production composition (`Program`/`ApiHost`) | the server is Kestrel |
| T-B26 (optional) | transport | `Content-Length` 20 000 with `Expect: 100-continue` | 413 without body bytes read |

**Negative controls (each must make the named tests fail):**

| Control | Tests that must fail |
|---|---|
| **NC1 (principal):** the metadata removed from one route at a time (restores unbounded processing) | T-B3 – T-B9, T-B20, T-B21, T-B23, T-B24 for that route; T-B16 |
| NC2: the constant raised to 30 000 000 | T-B3, T-B5 (the 29 MB cases), T-B8 |
| NC-low: the constant lowered to 5 198 | T-B2 and T-B4 for VerifyEmail (the other routes' worst cases are 1 560 and 2 337 bytes) |
| NC3: a temporary anonymous JSON route without a limit added to `IdentityEndpoints` (production composition) | T-B16 (missing row) |
| NC3b: one of the four routes given a different value (temporary) | T-B16 (value differs from its row) |
| NC4: 413 mapping removed from `ProblemCatalog.ForFrameworkStatus` | T-B13 |
| NC5: `PAYLOAD_TOO_LARGE` TR resource removed | T-B13 (TR) |
| NC6: the metadata applied to the T01 probe as well | T-B15 |
| NC7: a temporary middleware before CSRF that buffers the body | T-B10 (byte oracle), T-B3 (the feature becomes read-only, the limit inert) |
| NC8: a 413 routed through the exception handler. First form: `ThrowOnBadRequest = true` (temporary) — **to be confirmed on the built binary**, because the binder may still handle a `BadHttpRequestException` itself; fallback: a temporary post-routing middleware that throws `BadHttpRequestException(413)` for an over-limit `Content-Length` on these routes | T-B22 |
| NC-TestServer: the Kestrel suite run on TestServer | T-B3 – T-B9 |
| NC9: the production composition's server replaced (temporary) | T-B25 |

Bounded workloads only (largest body 40 MB, at most 8 concurrent requests); no stress test. Expected noise: every
TestServer request to the four routes will log Warning event 9 (the limit cannot be applied there); no existing test
asserts on it.

## 13. Relationship to T02 and SEC-CSRF-01

- This package bounds four anonymous routes only. It contributes nothing to T02's SR-m1, SR-m2 or D5 obligations
  (admission, fairness, permit lifetime, process-wide envelope); T02 keeps all of them.
- It uses no admission or memory-reservation machinery, so it cannot conflict with the suspended T02 design; the same
  metadata could serve T02's 16 MiB transport bound later, but that is T02's decision.
- The SEC-CSRF-01 residuals stay open and unchanged. Relationship found: the 405/415 framework endpoints have no limit
  metadata, but they never read the body, so this package adds no exposure there.

## 14. Owner decisions

| Id | Decision | Recommendation |
|---|---|---|
| OD-B-1 | the limit: one shared 8 192-byte limit for the four routes (aligned with the portal gateway), a larger shared value such as 16 384 (more headroom for chunked direct clients, still 1 800× below today), or per-route values | shared 8 192 |
| OD-B-2 | contract amendment: add 413 to the four operations in all three contract sources; also document the pre-existing 415 there | add 413; document 415 too (it is already returned; documenting it changes no behaviour) |
| OD-B-3 | fail-open on servers without the feature: (i) accept, with the Kestrel enforcement tests and a test that the production server is Kestrel (T-B25); or (ii) a fail-closed post-routing guard that refuses when the metadata is present but the feature is missing, read-only or larger — then every TestServer test on these routes needs a shim that supplies the feature | (i) |
| OD-B-4 | O6, the 408 → 400 truthfulness gap (pre-existing, affects every route): no change here, or a separate item | separate item if wanted; not in this package |
| OD-B-5 | observations O1 (duplicate members) and O4 (500 versus 503 when unconfigured): no change here | no change; separate items if wanted |
| OD-B-6 | the convention for oversized JSON: 413 `PAYLOAD_TOO_LARGE` from the transport for these anonymous routes, while Contacts keeps 400 `body` `TOO_LONG` (O8); or align one with the other in a separate item | 413 here (it is the framework's and the catalog's meaning of an oversized request); Contacts unchanged |
| OD-B-7 | governance of the contract change: the owner's decision recorded here plus a narrow ADR-014 clarification, or a new ADR | decision here + ADR-014 clarification |
| OD-B-8 | the shared quota filter's skip check: keep `== 400` (I2 then relies on the binder returning before filters, guarded by T-B9/T-B20/T-B21 and NC1) or change it to `>= 400` | keep; the tests guard the dependency |
| OD-B-9 | O7, shorter draining after 403/429 on these routes (a side effect that reduces SEC-CSRF-01's transport residual): accept | accept |

## 15. Effort

One PR: the record, the constant, four `.WithMetadata` calls, the contract amendment, the tests in §12 (Kestrel harness
reused from SEC-CSRF-01 K1), negative controls, code and security reviews. Estimate 6–10 h.

## 16. Architect review

### Round 1: revision 1 (`7ae8f30`), 2026-12-13 (`architect-reviewer`, Opus, read-only)

**Verdict: revise. No Blocker.** The reviewer confirmed:
- the RR-7 root cause;
- the inventory;
- the arithmetic;
- the scope;
- that a 413 skips the quota, the validator and the handler.

| Finding | Disposition (revision 2) |
|---|---|
| **M1** slow-body result misread ("no timeout") | reproduced (R1): the stalled body was timed out after about 5.3 s at binding (Kestrel event 27, binder `BadHttpRequestException`), reported as 400. §4.2, §4.3, O3, §10 and OD-B-4 corrected; new O6 (408 → 400 truthfulness, recorded only) |
| **M2** I7/T-B16 would force 8 KiB on future anonymous routes; NC3 could not fail | I7 rewritten as an exact allowlist of the four routes plus "any other anonymous body endpoint carries its own derived limit"; manual readers by convention; NC3 adds a temporary route to the production module |
| **M3** precedence and contract text wrong for chunked bodies; quota outcomes omitted | §8.1 split by transfer mode; 429/503/500 from the quota → 413 listed; contract rule text revised; T-B8 asserts {413, 400} for chunked; R5 run (gave 413) |
| **M4** contract-amendment governance missing (`endpoint_catalog.csv`, ADR) | §8 item 2 names all three contract sources; OD-B-7 (decision here + ADR-014 clarification) |
| m1 413 mechanism misdescribed | corrected from R4 (binder at Debug, status-code pages; no exception handler); new I9 and T-B22, NC8 |
| m2 draining after 403/429 shortened | reproduced (R3); O7, §8.1, §10, T-B23, OD-B-9 |
| m3 Contacts precedent omitted | §7 precedent paragraph, O8, OD-B-6 |
| m4 OD-B-3 incomplete; HTTP/2/3 claim unsupported | OD-B-3 options (i)/(ii) with cost; T-B25 and NC9; the HTTP/2/3 statement labelled as framework documentation |
| m5 claims not in retained logs | event 9 and the A6 exception type and top frame retained by R2 (§16 below); the framing harness source is kept in `secboot-harness/` (the `K_boundary` source was not retained: corrected in round 2) |
| m6 oracles and controls | T-B5 oracle defined (SEC-CSRF-01 byte-counting body and server recorder); I1 names transport buffering; NC-low, NC-TestServer and a concrete NC7 added; §10 cites T-B3 instead of I7 |
| m7 I2 depends on the binder returning before filters | stated in I2; OD-B-8 |
| Nits | 3.9× → about 4× (MiB/MiB); "≈ 1 B/s" removed; formatting margin (indentation, BOM, trimmed whitespace) in §6; A-host equivalence stated in §4.1; portal alignment recorded as a convention (O5) |

**Reproduction requests run (temporary harness, reverted; real Kestrel unless stated; synthetic; sanitized):**

| Request | Shipped code | Prototype (8 192 on the four routes) |
|---|---|---|
| R1 slow body (10 bytes, 20 s stall) vs control | stall: server 400 after 5 345 ms, Kestrel BadRequests event 27, binder `BadHttpRequestException`, no user, no permit; client 400 after 20 s. Control: 200, 1 user, 1 permit | the same (5 322 ms) |
| R2 TestServer event 9 and A6 | A6: 500, `InvalidOperationException`, top frame `ControlPlaneServiceCollectionExtensions…AddDocRelayControlPlane…` | Warning event 9 `EndpointRoutingMiddleware` on every request; A6 unchanged |
| R3 403 with 1 MB body, then a second request on a keep-alive client | 403; connection reused (1 connection) | 403; connection closed (Kestrel BadRequests event 17), second request on a new connection |
| R4 8 193 bytes `Content-Length`; 9 000 chunked | 200 each (1 user, 1 permit each) | 413 `PAYLOAD_TOO_LARGE` each; binder event 1 (`BadHttpRequestException`) at Debug; no exception-handler event; no Warning+; no permit |
| R5 chunked 20 KB, invalid token at byte 10; chunked 20 KB, unknown first member | 400 each, binder `JsonException`, no permit | **413** each, no permit |

Raw logs: `secboot-repro-shipped.txt`, `secboot-repro-proto.txt` in the session scratch directory. (The R1 log label
says "valid 139-byte body"; the body actually sent was 75 bytes, as its `wrote` field shows. The design does not use
the label.)

### Round 2: revision 2 (`df5bfa3`), 2026-12-13 (same reviewer, focused)

**Verdict: ready for the owner design gate after five Minor text corrections; no Blocker, no Major.** All round-1
findings resolved, every statement traced to R1–R5 or round-1 evidence except the points below, no scope creep, a
negative control for every invariant (I9's to be confirmed). Applied in revision 3:

| Finding | Disposition |
|---|---|
| Minor 1: the `K_boundary` source is not in `secboot-harness/` | corrected: not retained as a file; results rest on its log; T-B3/T-B4 re-establish them (§8.2) |
| Minor 2: the TestServer "400" outcome is unretained; R2 ran on the default host (500) | §5.4 and §8.2 state what R2 retains (event 9, unbounded 20 MB bind, 500 at the quota filter) and that the healthy-host 400 was not retained |
| Minor 3: NC8 unverified | marked "to be confirmed on the built binary" with a named fallback |
| Minor 4: I7/T-B16 wording self-contradictory | reviewed route → expected-limit table; NC3 (missing row) and NC3b (different value) |
| Minor 5: NC1 omitted T-B23 | added |
| Nits | "captured ASP.NET Core categories" qualifier; NC-low names VerifyEmail; R1 label noted; event 9 noise noted |

## 17. Owner decisions and the OD-B-3 analysis (2026-12-13)

### 17.1 Decisions recorded

Instruction "SEC-BOOTSTRAP-01 — Owner Decisions and Conditional Implementation Authorization", 2026-12-13. Reviewed design
`f3c54440c23f6d1d8b0e89eda40765edb45c60fd`; baseline `main` `92cfd4c516ef603bba30925cedcf62bcd55ed188`; SEC-CSRF-01
post-merge CI 49038907318. Investigation conclusion accepted: RR-7's 500 was the investigation host's missing
`ConnectionStrings:DocRelayControl`; size was not established as its cause; the resource defect F1 is real and is to be
remediated, subject to the decisions below and a focused architect confirmation before production implementation.

| Id | Owner decision | Consequence in this design |
|---|---|---|
| OD-B-1 | **accepted:** exactly 8 192 bytes, shared by the four routes; not global; the host-wide limit and C-9 (16 777 216) unchanged | §6; inventory and derivation re-verified (§17.2, §17.3) |
| OD-B-2 | **accepted:** add 413 `PAYLOAD_TOO_LARGE`, document the existing 415 `UNSUPPORTED_MEDIA_TYPE`, in the API Specification, `openapi.yaml`, `endpoint_catalog.csv` and the generated API artifacts; no new error code; an approved contract change; the OpenAPI gate is not weakened | §17.7 |
| OD-B-3 | **conditionally accepted:** framework metadata preferred; **production fail-open not accepted**; establish whether the composition guarantees enforcement; otherwise the smallest fail-closed correction, which needs targeted review and renewed approval; real Kestrel tests mandatory | §17.4 – §17.6: the composition does **not** guarantee it; G1 proposed (OD-B-10) |
| OD-B-4 | **deferred:** the timeout reported as 400 stays a documented residual (O6) | no change |
| OD-B-5 | **accepted unchanged:** duplicate members; no 500 → 503 mapping for missing control-database configuration | no change; main acceptance tests on a healthy disposable database |
| OD-B-6 | **accepted:** 413 here; Contacts keeps its 400 `body` `TOO_LONG` | no Contacts change |
| OD-B-7 | **accepted:** decisions recorded here; a narrow ADR-014 clarification on the bootstrap transport limit and its enforcement contract | §17.7; G1, if approved, is part of that clarification |
| OD-B-8 | **conditionally accepted:** ordering unchanged; quota exclusion must be **proven** (no permit, no handler, no database side effect for a rejected body; valid requests keep their quota behaviour), not inferred from a status-code convention; stop if the framework does not preserve it | T-B9, T-B20, T-B21 with per-route NC1 (§12); the guard adds T-B28 (§17.6) |
| OD-B-9 | **accepted:** the connection may close after 403/429/413 with an unread oversized body; the server's response and what the client receives are reported separately; no guaranteed delivery is claimed | §8.1, §10, T-B23 |

### 17.2 Inventory re-verified (production endpoint metadata)

`ApiHostTests` asserts that the anonymous production endpoints are exactly `GET /api/v1/auth/csrf`, `POST
/api/v1/auth/email/resend`, `POST /api/v1/auth/email/verify`, `POST /api/v1/auth/register` and `POST /api/v1/auth/session`.
`GET /auth/csrf` binds no body. The four POSTs are the anonymous body-accepting set, as in §3.

### 17.3 Derivation re-verified against the schemas and the portal

- **Schemas** (`openapi.yaml`, `additionalProperties: false`) and validator bounds: as in §6 (UTF-16 units; FluentValidation
  `MaximumLength`). Every optional member is included in the worst case (`rememberMe`; `marketingConsent` and
  `marketingConsentVersion`).
- **Portal behaviour:**
  - The portal builds the bodies with `openapi-fetch`, which writes compact `JSON.stringify` output:
    - `register` and `resend` send `{email, locale}`;
    - `verify` sends the account-completion fields plus `locale`;
    - `session` sends `{email, password, rememberMe}`.
  - The gateway caps the body at 8 KiB and forwards it as a byte array, so the API receives a known `Content-Length`.
  - Raw UTF-8 maxima are 792, 792, 2 673 and 1 191 bytes: all below the limit with a margin of at least 3×.

### 17.4 Framework source facts (ASP.NET Core `v10.0.16`, commit `da0018c2d2c9d66ceb4a1e4427b1e786c1554d1b`)

Read from the public repository at the tag matching the repository runtime 10.0.16, by a web-fetch agent (not from
this repository). The facts agree with the K, R and boundary runs of this investigation, in particular the chunk
framing.

| Fact | Source | Status |
|---|---|---|
| Routing applies `IRequestSizeLimitMetadata` (`SetMaxRequestBodySize`) for an endpoint it matches, before the endpoint's delegate runs | `src/Http/Routing/src/EndpointRoutingMiddleware.cs` | verified |
| Feature **missing**: Warning event 9 `RequestSizeFeatureNotFound`, request continues. Feature **read-only**: Warning event 10 `RequestSizeFeatureIsReadOnly`, nothing assigned, request continues. Metadata value null: the limit is **disabled** (Debug event 12). Set: Debug event 11. No branch throws: **the framework fails open** | same | verified |
| Kestrel `IsReadOnly` = `HasStartedConsumingRequestBody || IsUpgraded || IsExtendedConnectRequest` | `src/Servers/Kestrel/Core/src/Internal/Http/HttpProtocol.FeatureCollection.cs` | verified |
| HTTP/1.1 chunked: `AddAndCheckObservedBytes` counts chunk-size digits with their CRLF, chunk extensions with their CRLF, the decoded data, the CRLF after each chunk and the final CRLF; trailer fields are not counted. **Decoded JSON bytes are therefore fewer than the counted bytes**; the §8.2 inference is confirmed by source | `Http1ChunkedEncodingMessageBody.cs`, `MessageBody.cs` | verified |
| Over the limit: keep-alive disabled (`MaxRequestBodySizeExceeded`), then a `BadHttpRequestException` with `RequestBodyTooLarge` | `Http1MessageBody.cs` | verified; the 413 status itself is verified empirically (R4, K-runs), not from source |
| `Content-Length` above the limit is rejected when reading starts (`OnReadStarting`), not at header parsing | `Http1ContentLengthMessageBody.cs` | verified |
| HTTP/2 and HTTP/3 streams inherit the feature and check both the declared length and observed bytes | `Http2MessageBody.cs`, `Http3MessageBody.cs` | HTTP/2 verified; HTTP/3 **partial** (tail summarized); neither **exercised** in this evidence |
| IIS in-process and HTTP.sys implement the feature; TestServer does not register it | IIS `IISHttpContext.FeatureCollection.cs`, HttpSys `RequestContext.FeatureCollection.cs`, TestHost `HttpContextBuilder.cs` | verified (TestServer also observed: event 9) |
| `WebApplication.CreateBuilder` web defaults: `UseKestrel`, then `UseIIS` (takes over only on Windows with the ASP.NET Core Module loaded) and `UseIISIntegration` (out-of-process, Kestrel stays the server) | `src/DefaultBuilder/src/WebHost.cs`, IIS `WebHostBuilderIISExtensions.cs` | verified in part (the `CreateBuilder` → `ConfigureWebDefaults` chain not read) |
| The minimal-API binder catches `BadHttpRequestException`, sets its status and returns without running filters or the handler; logs at Debug | `RequestDelegateFactory.cs` | **empirical only** (R4, R5; the source section was not retrieved verbatim) |

### 17.5 OD-B-3: what the existing composition guarantees

| Owner's requirement | Finding |
|---|---|
| 1. A supported Kestrel hosting configuration | `Program.cs` uses `WebApplication.CreateBuilder` without a server override; the SAD's target is Linux containers (ECS Fargate candidate), where only Kestrel applies; IIS in-process (Windows only) also implements the feature. **Not enforced in code** |
| 2. Effective enforcement of the intended per-route limit | yes, on Kestrel, once routing has set the feature (K-runs, R4, boundary runs) |
| 3. Limit applied before body consumption | yes: routing sets it before the endpoint delegate; nothing in the pipeline reads the body before routing (SEC-CSRF-01 made CSRF header-only). Guarded only by convention and tests |
| 4. No silent fallback to an unrestricted or the host-wide limit | **not guaranteed.** If the feature is missing (another server) or read-only (a future middleware that reads the body before routing, or an upgraded request), routing logs one Warning and the request proceeds with the previous limit (30 MB) or none |

A read-only feature is not a failure in itself: the case where the effective value is already at or below the intended
limit is safe. The unsafe cases are a missing feature, and a read-only or unapplied feature whose effective value is
null or larger than the limit.

**Conclusion:** the composition cannot guarantee requirement 4. Under OD-B-3 the smallest fail-closed correction is
proposed below. It is a new pipeline mechanism with a failure contract, so it needs targeted architect review and
**renewed owner approval (OD-B-10) before implementation**.

### 17.6 Proposed fail-closed correction G1 (for renewed approval; not implemented)

- **What:** an effective-limit check, active on an endpoint when **any** `RequestBodyLimit` metadata is present, and
  only then (not for every `IRequestSizeLimitMetadata`). Its bound is the **minimum** of the endpoint's `RequestBodyLimit`
  values. Routing applies the *last* `IRequestSizeLimitMetadata`, which may be another type that disables or raises the
  limit, so G1 compares against its own bound, never against what routing chose. It never reads the body.
  - **It passes when:** `IHttpMaxRequestBodySizeFeature` is present and its effective `MaxRequestBodySize` is non-null
    and at most that bound. This covers a read-only feature whose bound is already effective.
  - **Otherwise it refuses:** 500 `INTERNAL_ERROR` (existing code; a server that cannot enforce the contract is a
    server fault, not the client's). It writes one content-free Error event (event id in the BuildingBlocks range;
    route pattern only).
  - **The quota, the validator and the handler are never reached.**
- **Where:** one small middleware registered in `UseDocRelayApi` **immediately after `UseAuthorization`**. Placed
  there, the existing precedence (415 → 429 → 403/401) is unchanged, and the check still runs before the endpoint
  delegate, so before any body read by the binder.
- **Bypasses closed by construction:** G1 decides from the endpoint and the feature value, so these all fail closed with
  500: a missing feature; a read-only feature with a larger effective value; routing's match-skipped path (an endpoint
  already set, so routing does not apply the limit); a later re-execution into a guarded route; a later framework
  metadata that disables or raises the limit. HTTP/2 and HTTP/3 are covered because G1 checks the feature, not the
  protocol (not exercised; SEC-CSRF-01 residual).
- **Logging:** the Error event fires only in a misconfigured deployment and is bounded per client by the per-replica
  limiter, which runs first; it carries the event id and the route pattern only. (Optional owner choice: Error for the
  first occurrence per endpoint, Debug afterwards; not proposed.)
- **Size:** about 30 lines and one `LoggerMessage`. No dependency, no options, no generic framework. It shares one
  metadata type with the routes, so a route without the metadata is not affected.
- **Precedence after G1:** 415 → 429 → 403/401 → **500 (only when the limit cannot be effective)** → [413 | 400
  binding] → shared quota → validation → handler.
- **Tests (additional):**

  | Id | Scenario | Expected |
  |---|---|---|
  | T-B27 | Kestrel; a test-only pre-routing middleware removes the feature (guard active); sentinels in the body and headers | 500 `INTERNAL_ERROR`; exactly one G1 Error event carrying only its event id and the route pattern (no sentinel, body, address or token); body not read; no permit; no handler |
  | T-B28 | Kestrel; a test-only pre-routing middleware reads one byte (feature read-only, effective 30 MB) | 500; no permit; no user |
  | T-B29 | Kestrel; read-only feature whose effective value is already ≤ 8 192 | passes; normal outcome |
  | T-B30 | a later null `IRequestSizeLimitMetadata` (limit disabled) on a guarded route (test-only composition) | 500 |
  | T-B30b | a later larger `IRequestSizeLimitMetadata` on a guarded route | 500 |
  | T-B31 | Kestrel, feature removed (G1 would fire): a request without a token; a rate-limited request; a non-JSON media type | 403; 429; 415 (G1 does not pre-empt the earlier outcomes) |

  Controls:

  | Control | Tests that must fail |
  |---|---|
  | NC-G1: the guard removed | T-B27, T-B28, T-B30, T-B30b (the request proceeds unbounded: 400 or 200 after a full read) |
  | NC-G2: the comparison inverted, or `null` treated as pass | T-B29 or T-B30 |
  | NC-G3: G1 registered before `UseRateLimiter` or before CSRF | T-B31 |

- **TestServer consequence (test environment only):**
  - TestServer has no `IHttpMaxRequestBodySizeFeature`, so without a shim every TestServer request to the four routes
    would get 500.
  - `TestApiHost` therefore installs a **test-only** startup filter that provides the feature and enforces it. It mirrors
    Kestrel's semantics:
    - the default is 30 000 000;
    - `IsReadOnly` becomes true on the first read;
    - setting the value while read-only throws;
    - a declared length above the limit fails on the first read;
    - reads past the limit raise `BadHttpRequestException(413)`.
  - The shim enforces on every read path the binder may use, both `Request.Body` and `Request.BodyReader` (verified in
    the implementation, because TestHost may supply its own pipe feature). It is an emulation for functional tests only.
  - **Shim self-test:** on TestServer, an 8 193-byte body → 413, with the bytes consumed within the bound. Its control:
    the shim's enforcement switched off → the self-test fails.
  - Transport enforcement evidence stays on real Kestrel (T-B3 – T-B9, T-B23, T-B24, T-B27 – T-B29, T-B31). The shim
    cannot reach production code, because it lives in the test project.
  - **NC-TestServer redefined:** with the shim, parts of the Kestrel suite could pass on TestServer, so that control
    would prove nothing. It is replaced by transport-only discriminators that the shim does not emulate:
    - a T-B4 case "an 8 190-byte payload chunked in three writes → 413" (Kestrel counts the framing; the shim counts
      decoded bytes and would accept it);
    - T-B23 (connection close);
    - an assertion in the Kestrel fixture that its server is Kestrel.
- **Rejected alternatives:**
  - **A startup check that the server is Kestrel:** it does not cover the read-only case.
  - **Treating routing's Warning as a signal:** logging is not enforcement.
  - **A handwritten bounded reader:** OD-B-3 prefers the framework mechanism.

### 17.7 Contract and generated artifacts (implementation plan, unchanged by G1 except §8.1)

- **API Specification §10** (four operations), **`openapi.yaml`** (413 and 415 responses on the four paths, using the
  existing problem schema and codes) and **`docs/api/endpoint_catalog.csv`** (rows 3, 5, 7, 8): the 413 rule of §8 item 2
  and the existing 415.
- **Generated artifacts:** `packages/api-types/src/schema.d.ts` is generated from `openapi.yaml` (`pnpm --filter
  @docrelay/api-types generate`) and has a drift check, so it is regenerated. This puts the change in the frontend scope as
  well. Change-aware CI is expected to select **backend + frontend + contract** (`ci_scope.py` maps `openapi.yaml` to
  every scope); the actual classification will be verified, not assumed.
- **OpenAPI gate:** `scripts/check_openapi_breaking.sh` (pinned oasdiff) runs on the contract scope. Added non-success
  responses are expected to be non-breaking. If the gate reports a breaking change, the established exception process
  (`openapi_exception_controls.py`) is followed with owner approval; the check is not weakened.
- **ADR-014:** one narrow clarification:
  - the four bootstrap operations carry an 8 192-byte request-body limit enforced by the transport, answered with 413;
  - with G1, the §3 middleware order becomes "… → authorization → **body-limit guard** → endpoints";
  - the guard acts only on endpoints with `RequestBodyLimit` metadata, and a guarded route whose limit cannot be
    effective answers 500.

  No other ADR-014 decision changes.

### 17.8 Open owner decision

| Id | Decision | Recommendation |
|---|---|---|
| **OD-B-10** | approve G1 (§17.6): the effective-limit guard after authorization, 500 `INTERNAL_ERROR` with one content-free Error event when the limit cannot be effective, and the test-only TestServer feature shim; or choose another correction | approve G1 |

### 17.9 Matrix amendments and architect round 3

**Matrix amendments in revision 5** (they apply to §12; nothing has been run as an acceptance test):

- **T-B1:** also asserts quota preservation: exactly +1 permit for each legitimate request, and +1 for an in-limit body
  that fails validation (O2). With per-route NC1 this proves OD-B-8 by observed side effects.
- **T-B16:** requires the `RequestBodyLimit` **type** on the four routes, not just any `IRequestSizeLimitMetadata`.
  - **NC3c:** a route given a framework metadata type with the same value → T-B16 fails.
- **NC8 (log-flood control), primary form:** a temporary post-routing middleware throws `BadHttpRequestException(413)`
  into the exception handler. The handler logs Error in .NET 10, as the A and R2 runs show, so T-B22 must fail; this
  control is therefore non-vacuous. `ThrowOnBadRequest = true` is optional.
- **Second non-vacuity check for T-B22:** with the feature removed, G1's Error event makes T-B22 fail.
- **NC-TestServer:** redefined in §17.6.

**Round 3: revision 4 (`0df47ec`), 2026-12-13 (`architect-reviewer`, Opus, read-only, owner-mandated focused
confirmation).**

**Verdict: confirmed, ready for renewed owner approval of G1. No Blocker, no Major.** The reviewer found:
- G1 is the smallest correct fail-closed correction, and it is **material**: it adds a shared-pipeline middleware, a new
  500 path on four contract operations, a new log event and a change to `TestApiHost`;
- the placement is correct;
- 500 is the truthful outcome;
- the flood risk is bounded by the per-replica limiter;
- the bypasses fail closed;
- §17 is not overclaimed.

| Finding | Disposition (revision 5) |
|---|---|
| Minor 1: G1's comparison target underspecified (routing applies the last metadata) | G1 active on any `RequestBodyLimit`, bound = their minimum; T-B30 specified, T-B30b added; T-B16 requires the type; NC3c |
| Minor 2: G1 precedence untested | T-B31 and NC-G3 |
| Minor 3: shim soundness unproven; NC-TestServer vacuous with the shim | shim semantics mirror Kestrel on `Body` and `BodyReader`; shim self-test with its control; NC-TestServer redefined by transport-only discriminators; T-B27 – T-B29 on Kestrel |
| Minor 4: OD-B-8 preservation not proven | T-B1 asserts exact permit counts, including O2 |
| Minor 5: ADR-014 clarification incomplete | middleware order and guard scope added (§17.7) |
| Minor 6: G1 event content unchecked | T-B27 sentinel assertions |
| Minor 7: log-flood control vacuity | NC8 primary form = exception-handler path; second check via G1 |
| Nits | HTTP/3 "partial"; web-fetch provenance stated; "will be verified" |

Remaining for the owner: **OD-B-10** (§17.8). Implementation starts only after it is decided.

## 18. Owner approval of G1 (OD-B-10), 2026-12-13

Instruction "SEC-BOOTSTRAP-01 — OD-B-10 Final Design Approval and Implementation Authorization", 2026-12-13.

- **OD-B-10 accepted:** G1 as specified in §17.6 of design revision 5
  `b44fbec9bb74b1f3bf2b351d818f4f9f7568db58`; reviewed baseline `main` `92cfd4c516ef603bba30925cedcf62bcd55ed188`;
  baseline automatic CI 49038907318. The architect's round-3 verdict and its seven Minor and three Nit corrections are
  accepted. OD-B-1 – OD-B-9 and their conditions are unchanged.
- **Authorized:** test-first implementation of SEC-BOOTSTRAP-01 including G1, the contract changes of OD-B-2 and OD-B-7,
  the T-B1 – T-B31 matrix with NC-G1 – NC-G3 and the shim self-test, independent reviews, one PR, CI. No further design
  round unless a material design change or a new unresolved security invariant is found.
- **Boundaries set by the approval:**
  - G1 verifies effective enforcement **at its position**; it does not prevent or reverse a body read performed before
    it runs. The convention that nothing reads the body before routing and the security checks stays, with its
    regression coverage; G1 does not replace it.
  - Route metadata completeness is verified independently of G1: marker removal, limit-metadata removal and wrong values
    are covered by tests and controls.
  - Protocols: the guard's design is protocol-independent; only the Kestrel HTTP/1.1 behaviour actually exercised is
    claimed; HTTP/2, HTTP/3 and reverse proxies stay unverified.
  - The TestServer feature shim is test code only, has its self-test, and is never transport evidence; every
    body-limit enforcement claim rests on real Kestrel.
  - Scope: the four routes only; every limit, check and semantic listed in §2 is preserved; the server's response and
    what the uploading client receives are reported separately.
- **Residuals kept open:** the slow-body timeout reported as 400 (O6); duplicate JSON members (O1); the missing
  control-database configuration behaviour (O4); Contacts' error semantics (O8); connection draining and occupancy (O7);
  HTTP/2, HTTP/3 and proxy behaviour; the SEC-CSRF-01 residuals; every T02 SR-m1, SR-m2 and D5 obligation.
- **Preserved:** T02 at `3d4f296ec899d2780fbc770b04b891889e039a07`; ADR-021 Proposed; the diagnostic branch, the raw
  evidence archive, the design exports and the owner's primary checkout.

## 19. Implementation and verification (2026-12-13)

Implemented on `task/SEC-BOOTSTRAP-01-public-auth-resource-protection` from the approved design `b44fbec` (§18). All
numbers below come from runs on this branch; raw logs and result XML are in the session scratch directory
(`secboot-impl/`), not committed.

### 19.1 What changed

| Area | Change |
|---|---|
| `src/BuildingBlocks/Endpoints/Http/RequestBodyLimit.cs` (new) | the marker `RequestBodyLimit : IRequestSizeLimitMetadata` (positive byte count) and `WithRequestBodyLimit(...)` |
| `src/BuildingBlocks/Endpoints/Http/RequestBodyLimitGuard.cs` (new) | G1: active only when the endpoint carries `RequestBodyLimit`; bound = the smallest marker; passes when the server's effective `MaxRequestBodySize` is non-null, ≥ 0 and ≤ the bound (a read-only feature already that strict passes); otherwise 500 `INTERNAL_ERROR` through `ApiProblem` and one Error event 42103 whose only field is the route pattern. Never reads the body; no try/catch |
| `src/BuildingBlocks/Endpoints/ApiPipeline.cs` | `UseMiddleware<RequestBodyLimitGuard>()` immediately after `UseAuthorization` |
| `IdentityEndpoints.cs`, `Sessions/SessionEndpoints.cs` | `PublicBootstrapBodyLimit = 8_192`; `.WithRequestBodyLimit(...)` on `POST /auth/register`, `/auth/email/verify`, `/auth/email/resend`, `/auth/session` only |
| contract | `openapi.yaml` (413 and 415 on the four operations; the rule in their descriptions), API Specification §10, `endpoint_catalog.csv` (four rows), regenerated `packages/api-types/src/schema.d.ts`, ADR-014 §3 clarification |
| tests (test project only) | `Api/BodyLimit/*`: the kit (outermost counting-stream recorder, pre-routing seams, counting dispatcher, database snapshots), the Kestrel host on a disposable database, the TestServer feature shim, and the T-B tests; `TestApiHost` installs the shim |

No other production behaviour changed: no new error code, dependency, option, route exemption or admission mechanism;
the host-wide limit, C-9, Contacts, CSRF, Origin/HTTPS, rate limits, shared quota, sessions and enumeration safety are
untouched.

### 19.2 Test-first record

| Stage | Tree | Command | Result |
|---|---|---|---|
| Baseline | `e353e66` (src = `main`) | existing RequestQuota, ApiHost, FormBodyCsrf*, ApiPipeline, OpenApiRouteContract, EnumerationEquivalence, Redaction tests | **178 / 178 passed** |
| Red | tests + shim; marker type and constant only (not applied), no guard | `Api.BodyLimit` namespace | 207 tests, **116 failed**: every limit, guard and coverage test, as expected; precedence (T-B10, T-B11), T-B2, T-B15, T-B17, T-B19 and the shim unit tests passed (they hold on `main` already) |
| Green 1 | marker on the four routes + G1 | same | 17 failed, all test-side defects (below); no production defect |
| Green 2 | test fixes | same | **207 / 207** |
| Final | review follow-ups (§19.6) | same | **210 / 210** (`db206e9`) |

Test-side defects fixed after the red stage (none changed an expectation of the design):
- VerifyEmail's legitimate-shaped request (a never-issued token) is 400, not 401;
- T-B25's CSRF bootstrap needs the trusted proxy's `X-Forwarded-Proto: https`, like the other Kestrel tests;
- T-B13: the problem `type` is the URN `urn:docrelay:problem:payload-too-large`;
- T-B7 "31 MB declared, 16 KB sent": `HttpClient` aborted its own short request (server 499 before reading); the case now
  keeps the connection open, and the server answers 413;
- large bodies now open with a member the route binds (`"email"` was unknown to VerifyEmail, so the binder correctly
  stopped early with 400, the documented chunked early-malformed case);
- T-B27: routing's own fail-open Warning 9 accompanies G1's Error event (now asserted as the only other event);
- T-B29: with `Content-Length` 5 000 > 4 096 the seam's own one-byte read triggered Kestrel's 413 before the
  application; the oversized case is chunked, and the recorder records a status thrown past it.

### 19.3 Results (real Kestrel HTTP/1.1, healthy disposable PostgreSQL, synthetic data)

| Test | Result |
|---|---|
| T-B1 | each route, `Content-Length` and chunked: unchanged outcome (register/resend 200, verify 400, sign-in 401); **exactly +1 permit** of the route's operation each; an in-limit invalid body: 400 and +1 permit (O2). TestServer part: same outcome through the shim, effective limit 8 192 |
| T-B2 | worst cases re-derived and asserted exactly: 1 560 / 1 560 / 2 337 / **5 198** bytes; each processed (dispatch +1, permit +1) |
| T-B3 | 8 192 processed; 8 193 → server 413 `PAYLOAD_TOO_LARGE`, client 413, application read 0, no permit, no dispatch, no row |
| T-B4 | worst case in 1 and in 64 chunks processed; 9 000 chunked → 413; **8 190 payload bytes in three chunks → 413** (framing counted: the transport-only discriminator) |
| T-B5 – T-B7 | 29 MB and 40 MB declared, 29 MB chunked, 31 MB declared with 16 KB sent: server 413 on every route, application read 0, no side effect; the client saw a transport error after 1.9 – 3.7 MB (OD-B-9) |
| T-B8 | below the limit: today's outcomes (malformed and unknown member 400; duplicate member binds, O1); above: 413 with `Content-Length`; chunked above: 413 in every run (400 allowed and not claimed impossible); never a permit or a 500 |
| T-B9 | four over-limit variants per route: no permit, user, token, session, consent or outbox row; no dispatch (no validation, use case or credential check) |
| T-B10 – T-B12 | 1 MB bodies: no token / forged token / foreign Origin / plain HTTP → 403; `text/plain` → 415; rate limited → 429; application read 0 in every case |
| T-B13 | 413 problem: code, URN type, `application/problem+json`, `no-store`, `Content-Language` en/tr, localized TR and EN titles from the catalog |
| T-B14 | every category at Debug: no body sentinel, address or CSRF token in any event or response |
| T-B15 | Kestrel: an unmarked probe route reads 20 KB and 1 MB (both transfer modes) at the host-wide 30 000 000; TestServer: an authenticated route answers 201 after reading 20 000 bytes; the C-9 probe suite (RequirementFieldTransportTests, TM-70) passes unchanged |
| T-B16 | the anonymous body-accepting production endpoints are exactly the reviewed four, each with exactly one `RequestBodyLimit` of 8 192 that is also the last size metadata routing applies; no other endpoint carries the marker; no guarded endpoint short-circuits routing |
| T-B17 | client cancellation (5 MB declared, 5 MB chunked, in-limit chunked): server 499, never 500; application read ≤ 3 000; no permit, no dispatch |
| T-B19 | 10 bytes then a 20 s stall: server 400 after 6.0 s (O6, unchanged), no permit, no user; control 200, 1 user, 1 permit |
| T-B20 | shared quota exhausted by a second replica: 20 KB body → 413 (no permit); control in-limit → 429 `RATE_LIMITED` |
| T-B21 | quota store failing (`REVOKE INSERT`): 20 KB body → 413 and no Warning or Error; control in-limit → 500 with an Error event |
| T-B22 | 413 via `Content-Length` and via chunked at the shipped log levels: zero Warning/Error events. Non-vacuity: G1's Error is seen by the same filter (feature removed), and NC8 below |
| T-B23 | 403 with a small body: connection reused; with 1 MB unread: connection closed, next request on a new one (O7 for 403/429) |
| T-B24 | 8 concurrent 1 MB chunked bodies released together: 413 each, total application read 80 bytes |
| T-B25 | the shipped `DocRelay.Api.dll` (`Program`), started as a process with the API's own content root: `Server: Kestrel`; 8 193 bytes → 413 before the shared quota |
| T-B26 | `Expect: 100-continue`, 20 000 bytes: server 413, client wrote 0 bytes |
| T-B27 | feature removed before routing: 500 `INTERNAL_ERROR`; application read 0; no dispatch, no row; exactly one event 42103 (Error, no exception, fields `RoutePattern` = the route and `{OriginalFormat}` only); the only other Warning+ event is routing's Warning 9; no body, header or query sentinel, address, token or peer address in any event or the response |
| T-B28 | one byte read before routing (feature read-only at 30 000 000): 500; application read 1 (the seam's); no permit, no row |
| T-B29 | feature lowered to 4 096 then read-only: legitimate request processed (+1 permit); 5 000 bytes chunked → 413 (the lower limit is effective) |
| T-B30 / T-B30b | a later null (disabled) or 1 000 000 framework size metadata on a guarded probe route: 500, handler not reached; control route with only the marker: 200 and 413 |
| T-B31 | feature removed: no token → 403, rate limited → 429, `text/plain` → 415 (G1 pre-empts none) |
| shim self-test | TestServer: 8 192 → 200; 8 193 → 413 with 0 bytes read; 20 000 chunked → 413 with 12 288 bytes pulled (limit + one read); unit tests on both `Body` and `BodyReader`: 413 past the limit, read-only after the first read, setter refused, declared length checked on the first read, default 30 000 000, null unlimited |
| RR-A (security review) | chunk trailers are **not** counted toward the 8 192 bytes (framework source, §17.4): 5 KB and 26 KB of trailers after a 7 000-byte body → 200; 41 KB → 400 by Kestrel's request-header limits, no permit. The contract texts now say so |
| RR-B (security review) | `Connection: Upgrade` POST streaming 1 MB: 400, application read 0, no dispatch, no row |
| RR-C (security review) | 1 MB `text/plain`: 415, application read 0; the 415 endpoint keeps the host-wide limit, so Kestrel drained the unread body and reused the connection (pre-existing; recorded under O7) |

### 19.4 Negative controls (each a temporary edit, a fresh build, the suite, then restore; tree verified clean after each)

| Control | Edit | Detected by (failed tests) |
|---|---|---|
| NC1-register / -verify / -resend / -session | marker removed from one route | 28 / 25 / 25 / 25 failures, **only on that route** (T-B3 – T-B9, T-B13, T-B14, T-B20 – T-B24, T-B26) plus T-B16; no other route failed |
| NC2 | constant 30 000 000 | 91 (T-B3, T-B5 29 MB, T-B8 above, …) |
| NC-low | constant **5 197** (the design's 5 198 is now the exact VerifyEmail worst case, which a limit of 5 198 accepts) | T-B2 and T-B4 VerifyEmail; T-B2 for the other routes passed |
| NC3 | an extra anonymous JSON route without a limit | T-B16 (only) |
| NC3b | register given 16 384 | T-B16, T-B3 register, … (10) |
| NC3c | register given a framework size metadata (8 192) instead of the marker | T-B16, and G1 then inactive on register: T-B27, T-B28, T-B31 register |
| NC3d | a later null size metadata on register (marker kept) | T-B16, and G1 refuses every register request (38) |
| NC4 | 413 mapping removed from `ProblemCatalog` | 72 (T-B13 and every 413 assertion) |
| NC5 | TR `PAYLOAD_TOO_LARGE` text removed | T-B13 (4) |
| NC6 | the marker on the C-9 probe | RequirementFieldTransportTests TM-70/71/92 (6 of 9) |
| NC7 | body buffered after routing, before CSRF | T-B10 (byte oracle), T-B11, T-B21 – T-B23, T-B27 (42). T-B3 did **not** fail: routing had already applied the limit, so the buffering read itself got 413 |
| NC7b | body buffered **before routing** | 161: the feature is read-only at 30 000 000 and G1 refuses every guarded request (T-B3, T-B1, T-B10, …) |
| NC8 | a post-routing middleware throws `BadHttpRequestException(413)` into the exception handler | T-B22 (the exception handler's Error event; the log-flood control is non-vacuous), T-B14, T-B21 |
| NC9 | `Program` composes a server that never listens | T-B25 |
| NC-G1 | guard not registered | T-B27, T-B28, T-B30, T-B30b, T-B31, T-B22 non-vacuity |
| NC-G2a | comparison inverted | T-B28, T-B29, T-B30 |
| NC-G2b | a null limit treated as a pass | T-B27, T-B30 (disabled), T-B31, T-B22 non-vacuity |
| NC-G3 | guard registered right after routing (before the rate limiter and CSRF) | T-B31 (403 and 429 cases, 8) |
| shim-off | test-only: the shim stops enforcing | both shim self-tests |

Two control patches first failed to build under the production analyzers (CA1506, CA1050). Only the temporary control
code was adjusted and they were rerun; no analyzer was changed.

### 19.5 Compatibility

| Check | Result |
|---|---|
| Full backend, Release, `dotnet test --solution DocRelay.slnx --filter-not-trait Category=RemoteAws` (on `fbdb66a`) | 3 436 tests: integration, unit, architecture and remote-storage projects passed; 11 StorageScanner browser tests failed only because Playwright Chromium was not installed locally; after installing it, StorageScanner **374 / 374** |
| Frontend `pnpm verify` (lint, typecheck, build, test; portal 156 tests including the identity gateway) | passed |
| `@docrelay/api-types` regenerate, test (80), typecheck | passed; `schema.d.ts` committed |
| `scripts/check_openapi_breaking.sh 92cfd4c` (oasdiff 1.41.0) | no breaking change at ERR level; exception controls passed |
| hygiene, script tests (300), backlog validate, dependency plan, problem resources | passed |
| local `ci_scope.py` classification | backend, frontend, contract (full cross-stack); the CI classification on the PR is recorded in the PR |

### 19.6 Independent reviews (Opus, read-only)

- **Code review: no Blocker or Major.**
  - Minor 1 (T-B15 TestServer asserted only "not 413/500") is fixed: 201 and the bytes read are asserted.
  - Nit 1 (pipeline comment) and Nit 2 (contract caveat for chunked early-malformed 400) are fixed.
- **Security review: no Blocker or Major.**
  - Minor 1 (trailers not counted; "as received" overpromised) is measured (RR-A) and stated in the contract texts.
  - Nit 1 (415 drains up to 30 MB) is measured (RR-C) and recorded as a residual.
  - Nit 2 (short-circuit endpoints) is now asserted in T-B16.
  - Nit 3 (this section) is present.
  - Nit 4 is fixed: "before it is bound".
  - Nit 5 (G1 event volume in a misconfigured deployment) is accepted as designed (§17.6).
  - The reviewer's caveat that files changed while it read them was the negative controls running in the worktree. The
    committed `fbdb66a` carries the marker on all four routes and registers the guard once.

### 19.7 Limits of the evidence and residuals (open)

- G1 verifies enforcement at its own position; it cannot undo a body read before it. The convention "nothing reads the
  body before routing" stays, guarded by T-B10, T-B28 and NC7/NC7b.
- **Protocols:** only Kestrel HTTP/1.1 was exercised. The guard checks the feature regardless of protocol, but HTTP/2,
  HTTP/3 and reverse-proxy behaviour are **unverified**.
- The TestServer shim supplies feature semantics only; no enforcement claim rests on it.
- Chunk trailers are outside the 8 192 bytes; Kestrel's request-header limits bound them (RR-A).
- **Residuals kept open:**
  - O6: the slow-body timeout is reported as 400;
  - O1: duplicate JSON members;
  - O4: missing control-database configuration gives 500 (oversized bodies now get 413 first);
  - O8: Contacts semantics;
  - O7: connection draining and occupancy, now including the 415 drain (RR-C);
  - the SEC-CSRF-01 residuals;
  - every T02 SR-m1, SR-m2 and D5 obligation.

