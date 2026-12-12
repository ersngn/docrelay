# SEC-BOOTSTRAP-01 — Public Authentication Request Resource Protection: investigation and design

- **Kind:** owner-authorized HIGH-risk security work package (owner instruction "SEC-CSRF-01 Final Acceptance and
  SEC-BOOTSTRAP-01 Investigation", 2026-12-13). Not a canonical backlog story; no progress record.
- **Status:** design **revision 1**, proposed. Stops at the owner design-approval gate. No production code is changed by
  this document.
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
connection string**.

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

Exception (A6, synthetic small body): `InvalidOperationException: ConnectionStrings:DocRelayControl is not configured.`,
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
| K9 / K15 10 bytes, then an 8 s / 20 s stall, then the rest | 400 (no timeout) | 400 | all | 0.1 / 0.4 |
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
- **Uncertainty kept:** the slow-body stalls (8 s, 20 s at ≈ 1 B/s) were not timed out although the per-request
  minimum data rate was 240 B/s with a 5 s grace period. The reason is not established by this evidence; no claim is
  made about Kestrel's slow-body protection on these routes.

**Secondary observation (not in scope):** the quota filter resolves `RequestQuota` before `RequestQuota` checks its
readiness, so an unconfigured control-plane connection answers 500, not the 503 that a missing key gives. Production
configuration supplies the connection; recorded for the owner, not changed.

## 5. The defect that remains

### 5.1 Statement

**F1 — anonymous bootstrap bodies are read and materialized up to the host-wide 30 MB limit before validation, the shared
quota and any field bound applies.** Any caller can obtain an anonymous CSRF token. For each of the four routes a single
request with one oversized field is read completely and turned into a string, with about 3.9× the body size in
process-wide allocation on Kestrel (112 MiB for a 29 MB body), although no legitimate body exceeds 5 199 bytes (§6). The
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
| O3 | Slow bodies were not timed out (§4.3 uncertainty). A body limit bounds the memory a slow client can hold to the limit, not the connection time |
| O4 | An unconfigured control-plane connection gives 500 rather than 503 (§4.3) |
| O5 | The portal gateway already refuses bodies above 8 KiB with its own 413 for these operations (I01-T02, `identityGateway.ts` `MAX_BODY_BYTES`); the API, which can be reached directly (SEC-CSRF-01 threat model), has no such bound |

### 5.4 Transport facts measured (relevant to the design)

- An endpoint's `IRequestSizeLimitMetadata` is applied by routing to `IHttpMaxRequestBodySizeFeature` on Kestrel
  (prototype below): the per-request value becomes the endpoint's limit.
- **On a server without that feature (TestServer) the limit is not applied**; routing logs warning event 9 "A request
  body size limit could not be applied. This server does not support the IHttpMaxRequestBodySizeFeature." and the request
  is processed unbounded (prototype B run: 20 MB still read, 400). The mechanism fails open on such servers.
- The value cannot be changed after the body has started to be read (`IsReadOnly`); CSRF no longer reads bodies
  (SEC-CSRF-01), and nothing before routing reads them.
- For chunked requests Kestrel appears to count chunk framing toward the limit (§8.2), so the usable chunked payload is
  slightly below the configured value.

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
| Binding interaction | none; an over-limit read surfaces as `BadHttpRequestException(413)` | binding rewritten by hand | none | none | – |
| Status / code | 413 `PAYLOAD_TOO_LARGE` through the existing exception handler and `ProblemCatalog` | 413 by the endpoint | 413 | 413 | 400 above 5 KB, 413 above 30 MB |
| TR/EN | existing `PAYLOAD_TOO_LARGE` resources | same | same | same | – |
| Compatibility | portal unaffected (≤ 8 KiB); direct clients above 8 KiB get 413 | same | **breaks** C-9 (16 MiB) and future uploads | chunked bypass | – |
| Security / resource | per-request memory bounded at the transport; fails **open** where the server lacks the feature (TestServer) | works on every server; more code to get right (the T01 probe needed several review rounds) | wrong scope | incomplete | F1 remains |
| Testability | needs real Kestrel for enforcement; TestServer proves metadata only | TestServer and Kestrel | – | – | – |
| New mechanism | no (framework metadata, one record type) | yes (a reader per route) | no | partial | no |

**Recommended: A**, with the fail-open property handled by enforcement tests rather than new runtime machinery (§9,
OD-B-3): the production host is Kestrel, which supports the feature for HTTP/1.1, HTTP/2 and HTTP/3.

## 8. Proposed remediation (for owner approval; not implemented)

1. **One metadata record** in `BuildingBlocks.Endpoints` (for example `RequestBodyLimit(long MaxRequestBodySize) :
   IRequestSizeLimitMetadata`) and one Identity constant `PublicBootstrapBodyLimit = 8_192`, applied with `.WithMetadata`
   to `POST /auth/register`, `/auth/email/verify`, `/auth/email/resend` and `/auth/session`. Nothing else in the pipeline
   changes: same middleware order, same binder, same validators, quota, handlers and error mapping.
2. **Contract amendment (API Specification §10 and `openapi.yaml`):** add `413 PAYLOAD_TOO_LARGE` to the four
   operations, with the rule "request bodies above 8 KiB are refused before they are parsed". Whether to document the
   existing 415 at the same time is OD-B-2. The `PAYLOAD_TOO_LARGE` TR/EN texts already exist.
3. **Tests** from §12, including real-Kestrel enforcement tests and a coverage test.

### 8.1 Error contract and precedence (before → after)

| Request | Today | After |
|---|---|---|
| non-JSON media type | 415 (routing) | 415 (unchanged; no body read) |
| per-replica limit exceeded | 429 | 429 (before any read) |
| missing or invalid `X-CSRF-Token`, bad `Origin`, plain HTTP | 403 | 403 (before any read, any size) |
| JSON ≤ 8 192 bytes | 200 / 204 / 400 / 401 / 429 / 503 as today | unchanged |
| JSON 8 193 bytes – 30 MB, valid token | 400 or 200 after a full read; 1 permit | **413**, at most limit + 1 bytes read, no permit, no validation, no database use |
| JSON > 30 MB | 413 (host limit) | 413 (endpoint limit, earlier) |
| a body larger than the limit still being uploaded | – | the server answers 413 and closes the connection; a client still sending may see a transport error instead of the 413 (outcome truthfulness: the server-side outcome is 413) |

Precedence stays **415 → 429 (per replica) → 403 → 413 → 400 (binding) → 429/503 (shared quota) → 400 (validation) →
handler**. 413 newly sits between CSRF and binding for sizes that were 400 or 200 before; nothing else moves.
Enumeration safety is unchanged: the limit depends only on the byte count, never on an account.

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
| TestServer with the same metadata | limit **not** applied; warning event 9; 20 MB read, 400 |

**Exact boundary (second prototype, 8 192 bytes on `register`, real Kestrel):**

| Body | Transfer | Result |
|---|---|---|
| 8 190, 8 191, 8 192 bytes | `Content-Length` | 200 (the limit itself is accepted) |
| 8 190, 8 191, 8 192 bytes | chunked (3 writes) | **413** |
| 8 100 bytes | chunked, 1 chunk | 200 |
| 8 180, 8 190, 8 192 bytes | chunked, 1 chunk | 413 |
| 8 100 bytes | chunked, 100 chunks | 413 |
| 7 000, 7 500 bytes | chunked, 100 chunks | 200 |

The chunked results are consistent with Kestrel counting the chunk framing (chunk-size lines and CRLFs, about 5–13
bytes per chunk) toward `MaxRequestBodySize`; this is inferred from these seven data points, not from the framework
source. Consequence: for a chunked request the usable payload is the limit minus its framing. The earlier 16 383-byte
chunked 413 (first prototype, 16 384 limit) fits the same explanation. The `+1` boundary with `Content-Length` (8 193)
was not run; T-B3 covers it.

## 9. Security invariants

| # | Invariant | Mechanism | Tests |
|---|---|---|---|
| I1 | No anonymous bootstrap request causes the application to read or materialize more than the limit (+ one read buffer) of its body | A on each of the four routes | T-B3 – T-B8 (Kestrel) |
| I2 | An over-limit request reaches no shared quota, validator, handler or database | 413 raised during binding, before the quota filter | T-B9 |
| I3 | Legitimate requests up to the derived maximum (all-escaped worst case) keep working | limit ≥ 5 199 | T-B1, T-B2 |
| I4 | CSRF, `Origin`, HTTPS, per-replica rate limits and their precedence over 413 are unchanged | no pipeline change | T-B10 – T-B12 |
| I5 | 413 is a stable, localized problem response; no token, body or PII in it or in logs | existing exception handler and catalog | T-B13, T-B14 |
| I6 | The limit applies only to the four routes; T01 probe C-9 and every other route keep their limits | per-endpoint metadata | T-B15 |
| I7 | Every anonymous body-binding production endpoint carries a limit ≤ 8 192 | coverage test over production endpoint metadata | T-B16 |
| I8 | No 500 for any size, shape or transfer mode on a configured host | – | T-B5 – T-B8 |

## 10. Failure-mode table

| Situation | Who owns what | Outcome told to the caller |
|---|---|---|
| declared length > limit | Kestrel refuses on the first read; the binder never sees data | 413; connection may close while the client is still sending |
| chunked body crosses the limit | Kestrel throws at limit + 1 during the binder's read; partial buffers are the binder's and are released with the request | 413 |
| client sends less than declared, then stalls | Kestrel's timeouts (O3, uncertain); memory bounded by the limit | 400 or a connection timeout; never 500 |
| client disconnects mid-body | request aborted (`RequestAborted`); no quota or handler | no response (server 499 in logs) |
| server without `IHttpMaxRequestBodySizeFeature` | limit **not** applied (warning event 9) | as today (fail open) — production is Kestrel; OD-B-3 |
| feature read-only (body already being read) | limit not applied | as today; nothing before routing reads the body (I7 + SEC-CSRF-01 T16) |
| concurrent oversized requests | each bounded by the limit; no admission or fairness added (T02 scope) | 413 each |
| a legitimate body at exactly the limit | accepted | normal outcome (T-B3) |

## 11. Programming contract

- **Enforced by tests:** the four routes carry the metadata with the shared constant (T-B16); any new anonymous
  body-binding endpoint without a limit fails T-B16; Kestrel enforcement (T-B3 – T-B9).
- **Conventions:** nothing reads the request body before routing; the production host is Kestrel (not IIS out-of-process
  or another server without the feature); a future public operation chooses its own derived limit in its own design.

## 12. Acceptance and test matrix (proposed; nothing here has been run as an acceptance test)

| Id | Kind | Scenario | Expected |
|---|---|---|---|
| T-B1 | regression | each route, legitimate body, TestServer and Kestrel, `Content-Length` and chunked | as today (200/204/400/401) |
| T-B2 | boundary | each route, a valid all-escaped worst-case body (§6), Kestrel | accepted (validated normally) |
| T-B3 | boundary | each route, body of exactly 8 192 and 8 193 bytes, `Content-Length` | 8 192 processed; 8 193 → 413 |
| T-B4 | boundary | chunked: the worst-case legitimate VerifyEmail body in 1 and in 64 chunks; a chunked body whose payload alone exceeds the limit | worst case accepted; over-limit payload → 413 (the framing semantics of §8.2 asserted only through these cases) |
| T-B5 | resource | 29 MB and 40 MB declared, all routes | server 413; ≤ limit + one buffer consumed by the application (server-side byte oracle); no 500 |
| T-B6 | resource | 29 MB chunked | server 413 |
| T-B7 | resource | declared larger than sent | server 413 |
| T-B8 | shape | malformed, unknown member, duplicate member, whitespace padding — each below and above the limit | below: today's outcome; above: 413 |
| T-B9 | side effects | over-limit requests: `request_quotas`, `identity.users`, outbox, account quotas, audit/log events | unchanged; no handler or credential check reached |
| T-B10 | precedence | over-limit body without a token, with a forged token, bad `Origin`, plain HTTP | 403, body not read |
| T-B11 | precedence | over-limit body with a non-JSON media type | 415 |
| T-B12 | precedence | over-limit body while rate limited (per replica) | 429 |
| T-B13 | contract | 413 problem shape, TR and EN titles, `no-store` | stable code `PAYLOAD_TOO_LARGE`, localized |
| T-B14 | leakage | sentinel values in the oversized body; capture all logs | no sentinel, token or address in logs or the response |
| T-B15 | scope | the T01 probe (16 MiB budget) and an authenticated route accept bodies above 8 KiB as before | unchanged |
| T-B16 | coverage | every production endpoint that is anonymous and binds a body carries `IRequestSizeLimitMetadata` ≤ 8 192 | passes; detects a missing limit |
| T-B17 | client | slow body, cancellation and disconnect on Kestrel | no 500; memory bounded; timing outcome recorded, not asserted (O3) |
| T-B18 | compatibility | portal unit, portal E2E and identity E2E through the gateway | unchanged (CI frontend scope) |

**Negative controls (each must make the named tests fail):**

| Control | Tests that must fail |
|---|---|
| **NC1 (principal):** the metadata removed from one route at a time (restores unbounded processing) | T-B3 – T-B9 for that route; T-B16 |
| NC2: the constant raised to 30 000 000 | T-B3, T-B4, T-B5 |
| NC3: a test-only anonymous JSON endpoint without a limit | T-B16 |
| NC4: 413 mapping removed from `ProblemCatalog.ForFrameworkStatus` | T-B13 |
| NC5: `PAYLOAD_TOO_LARGE` TR resource removed | T-B13 (TR) |
| NC6: the metadata applied to the T01 probe as well | T-B15 |
| NC7: the CSRF middleware moved after an early body read (temporary) | T-B10 |

Bounded workloads only (largest body 40 MB, a few requests per case); no stress test.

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
| OD-B-2 | contract amendment: add 413 to the four operations; also document the pre-existing 415 there | add 413; document 415 too (it is already returned; documenting it changes no behaviour) |
| OD-B-3 | fail-open on servers without the feature: accept (production is Kestrel; enforcement proven by Kestrel tests) or add a fallback bounded reader | accept, with Kestrel tests and the hosting convention |
| OD-B-4 | slow-body timeout uncertainty (O3): characterize in the implementation tests only, or open a separate follow-up | characterize only; separate follow-up if the owner wants a timeout policy |
| OD-B-5 | observations O1 (duplicate members), O4 (500 versus 503 when unconfigured): no change here | no change; separate items if wanted |

## 15. Effort

One PR: the record, the constant, four `.WithMetadata` calls, the contract amendment, the tests in §12 (Kestrel harness
reused from SEC-CSRF-01 K1), negative controls, code and security reviews. Estimate 6–10 h.
