# SEC-CSRF-01 — Pre-authentication form-body processing: confirmation and remediation design

- **Kind:** owner-authorized HIGH-risk security work package (owner instruction "SEC-CSRF-01 — Pre-Authentication
  Form-Body Processing Remediation", 2026-12-12). Not a backlog story; it does not override the selector (`NEXT T02`).
  T02 is suspended while this package is active.
- **Authorization:** investigation confirmation and design (2026-12-12); then the owner's "SEC-CSRF-01 — Owner Decisions
  and Scoped Implementation Authorization" (2026-12-12, §19) approved implementation of **A1 + A1v only**, test-first.
- **Branch / base:** `task/SEC-CSRF-01-form-body-csrf` from `main` `9893b1a695da1d512ec685dd16d146d217ffe500`.
- **Status:** design **revision 5**, the **approved-scope design**: revision 3 (`28f1d38`, architect rounds 1–2 applied, §18),
  the owner decisions (§19, revision 4 `074952e`) and the focused architect confirmation (§18, applied in revision 5). §19 records the approved scope and supersedes earlier text where they differ.

## 1. Preflight (2026-12-12)

| Item | Result |
|---|---|
| `origin/main` = remote `main` | `9893b1a` both; push run 49000368682 `CI gate` success on that revision |
| Selector | `NEXT T02` (unchanged); T01 complete (`mergedCommit` `07d4dfb`) |
| Open PRs | Dependabot only (#31, #35, #64–#67); no development claim |
| T02 design preserved | branch `task/T02-template-library-draft` at `3d4f296ec899d2780fbc770b04b891889e039a07`, worktree clean; export `/Users/eg/docrelay-t02-design-export-3d4f296` verified (`SHA256SUMS` OK; exports byte-equal to `3d4f296`); nothing of T02 is in this package |
| Checkout | a separate clean worktree of `9893b1a`; the owner's primary checkout untouched |
| Runtime | SDK 10.0.405 (`global.json`), ASP.NET Core shared runtime 10.0.16 |

## 2. Scope and non-goals

**In scope:** confirmation against the production pipeline; root cause; affected endpoint categories; the smallest
supported remediation; the error-contract and behaviour matrix; invariants; the programming contract; a test-first
matrix with negative controls.

**Non-goals:** implementation; any change to the header-token contract, HTTPS or `Origin` enforcement, cookies,
sessions, authorization, rate limits, the middleware order or public bootstrap access; new dependencies or
infrastructure; the public-bootstrap JSON body size (§14, a separate item); T02 work.

## 3. The existing pipeline

| Element | Fact | Source |
|---|---|---|
| Accepted contract | every unsafe method needs HTTPS, an exact allowed `Origin` and "a valid `X-CSRF-Token`, checked by ASP.NET Core antiforgery … with cookie `__Host-dr-csrf`"; webhooks opt out with `DisableCsrf()` and verify a provider signature | ADR-014 :81–:88; API §2 :14; API-04 :77 |
| Contract per operation | `openapi.yaml` declares `X-CSRF-Token` on **106 of 108** unsafe operations (including the multipart `uploadContactCsv`); the two without it are `receiveEmailWebhook` and `receiveBillingWebhook` | `openapi.yaml` |
| Accepted order | rate limiter → authentication → CSRF → authorization → endpoints | ADR-014 :61; `ApiPipeline.cs:144–147` |
| Antiforgery configuration | `HeaderName = X-CSRF-Token`, `FormFieldName = "__dr_csrf"`, cookie `__Host-dr-csrf` (HttpOnly, Secure, SameSite=Strict, Path=/); `SuppressReadingTokenFromFormBody` not set (framework default `false`) | `ApiPipeline.cs:59–69` |
| Session binding | tokens carry the session id as additional data | `ApiDataProtection.cs:111–132`; ADR-015 A8.5 |
| Middleware | `CsrfProtectionMiddleware`: skips safe methods and `DisableCsrf` endpoints; for every other request **with a matched endpoint** requires HTTPS, an allowed `Origin`, then `IAntiforgery.IsRequestValidAsync` (`ApiSecurity.cs:120`); failure → 403 `CSRF_INVALID`. An unmatched path has no endpoint and is not checked | `ApiSecurity.cs:103–141` |
| Token bootstrap | `GET /api/v1/auth/csrf` (public, 30/min per replica) issues an anonymous-bound token | `IdentityEndpoints.cs:94`; ADR-015 :783 |
| Exception mapping | only `BadHttpRequestException` is mapped to its status; any other exception → 500 | `ApiPipeline.cs:115–122` |
| Problem writing | `ApiProblem` does not log; the only CSRF-related logs are the framework's antiforgery events | `ApiProblem.cs` |
| Pre-endpoint body readers | none in `src` (no `ReadFormAsync`, `EnableBuffering`, request logging or decompression); only the framework antiforgery token store | repository search; architect round 1 |
| Framework antiforgery middleware | the app registers `IAntiforgery` and never calls `UseAntiforgery`, so `WebApplication` inserts the framework middleware ahead of the app's routing, where it sees no endpoint and does nothing today | RR-3 (§4) |

**Affected surface today (every route the CSRF middleware checks):**

| Category | Routes | Authentication |
|---|---|---|
| Public bootstrap writes | `POST /auth/register`, `POST /auth/email/verify`, `POST /auth/email/resend`, `POST /auth/session` | `AllowAnonymous` (CSRF still required) |
| Authenticated business writes | `DELETE /auth/session`, `POST /workspaces`, `POST /workspaces/{w}/contacts`, `PATCH …/contacts/{c}`, `POST …/contacts/{c}/archive`, `POST …/contacts/{c}/restore` | business session |
| **Unsafe method on a mapped path that does not accept it** | e.g. `POST /auth/csrf`, `PUT /workspaces`, `POST /health/live`: routed to the framework's 405 endpoint, which has no `CsrfExemptMetadata`, so the CSRF check (and today's form read) runs | – |
| Recipient writes, Ops writes | none implemented; they would use the same middleware and options | – |
| Safe methods | no CSRF check | – |
| Webhooks | none implemented (`DisableCsrf` unused) | – |

## 4. Confirmation (isolated local tests; bounded; synthetic)

**Environment:** `TestApiHost` (TestServer) built with `ApiHost.Build` and the real `ApiModuleCatalog.Endpoints`
(production middleware and the production `/auth`, Workspaces and Contacts routes); bodies through a byte-counting
`HttpContent`. "Bytes consumed" are bytes accepted by the TestServer request pipe; **49 152** is that pipe's buffer when
the application reads nothing (a TestServer property, not production transport behaviour). Two modes: **baseline**
(unchanged) and **prototype** (test-host-only `SuppressReadingTokenFromFormBody = true`). Temporary test classes were
used and deleted; nothing was committed; production code unchanged.

| Case | Baseline | Prototype |
|---|---|---|
| anonymous urlencoded 4.1 MB → contacts, sign-in, register, verify, sign-out (`DELETE`), workspaces | 403 `CSRF_INVALID`; **whole body read** on every route | 403; not read |
| anonymous **multipart, one 4 MiB file part** → contacts, register | 403; **whole body read** | 403; not read |
| anonymous urlencoded → `POST /auth/csrf`, `POST /health/live` (405 routes) | 403; **whole body read** | 403; not read |
| anonymous urlencoded, one 8 MiB value | **500 `INTERNAL_ERROR`** (≈ 4.2 MB read) | 403; not read |
| anonymous urlencoded, 1 100 small pairs (`ValueCountLimit` 1 024) | **500** | 403 |
| anonymous multipart **without boundary** | **500** | 403 |
| anonymous JSON 8 MiB; form without `Origin`; form over HTTP | 403; not read | 403; not read |
| session + valid header, form or JSON → contacts | passes CSRF → endpoint 400 | same |
| session + **form-field token only** | **passes CSRF** → endpoint 400 | **403** |
| session + invalid header + 4.1 MB form | 403; not read | same |
| **RR-7:** anonymous client with a valid anonymous token, 20 MB JSON → `POST /auth/register` | whole body read (endpoint JSON binding), then **500** | not affected by this package |
| **N5 check:** same host, small JSON body to `POST /auth/register` | 400 `VALIDATION_FAILED` (the request is answered without reaching the host's unreachable database) | – |
| **RR-3:** minimal host, `AddAntiforgery` without `UseAntiforgery`, an endpoint with an `IFormFile` parameter | `InvalidOperationException: … contains anti-forgery metadata, but a middleware was not found that supports anti-forgery` (a 500 in a real host) | – |

**Not completed at design stage:** chunked (no `Content-Length`) variants (the attempt failed in the test harness itself
with `ObjectDisposedException`, so no result is claimed); RR-4 (non-generating replica without a usable key) and RR-5
(real Kestrel). All three move to the implementation tests (T3, T17, K1 in §12).

**Root cause (confirmed).** For a request without a header token and with a form content type (`HasFormContentType`:
`application/x-www-form-urlencoded` or `multipart/form-data`), the framework's antiforgery token store reads and parses
the whole form (`ReadFormAsync`) to look for the form field, unless `SuppressReadingTokenFromFormBody` is set. Both
`IsRequestValidAsync` and `ValidateRequestAsync` use that store, and `IsRequestValidAsync` reads the tokens before it
checks for the cookie, so anonymous requests without a cookie trigger the read. Multipart file parts above the memory
threshold are buffered to temporary files. Form-limit violations (value > 4 194 304, key > 2 048, > 1 024 values,
missing or long boundary, multipart header limits, and on Kestrel a declared length above `MaxRequestBodySize`) throw
`AntiforgeryValidationException` wrapping `InvalidDataException`/`IOException` from `ApiSecurity.cs:120`, which the
global handler maps to 500. The accepted order is not the defect; the form fallback is an unintended framework default
outside the accepted contract.

## 5. Alternatives

| Option | Assessment |
|---|---|
| **A1. `SuppressReadingTokenFromFormBody = true` (recommended)** | supported option (present in the 10.0.16 reference assembly); the store reads only the header; covers both form types and both validation APIs; independence from length and chunking is expected and verified by T3; one line |
| **A1v. startup options validation (recommended)** | an `IValidateOptions<AntiforgeryOptions>` with `ValidateOnStart` that fails startup if the option is `false` (standards §12); enforces the configuration at runtime start |
| A2. catch `AntiforgeryValidationException` around `IsRequestValidAsync` only → 403, with one stable `LoggerMessage` event carrying only the exception type | unreachable with A1 (`DefaultAntiforgery` already turns deserialization and cryptographic failures into `false`; only the form read throws); defense in depth against drift. **Excluded by the owner (OD-SEC-1, §19); not implemented** |
| A3. content-type gate before antiforgery | changes observable behaviour beyond CSRF; rejected |
| A4. authenticate before CSRF | contradicts ADR-014 :61 and public bootstrap; rejected |
| A5. custom token store | more code for A1's effect; rejected |
| A6. lower form limits | still parses; keeps 500 paths; rejected |

## 6. Proposed remediation (approved scope: items 1, 2, 4 and 5; item 3 excluded, §19)

1. `ApiPipeline.cs` `AddAntiforgery`: `options.SuppressReadingTokenFromFormBody = true`.
2. Startup validation (A1v): fail fast when the option is `false` (exact scope in §19).
3. **Excluded by the owner (OD-SEC-1, §19); not implemented.** The reviewed alternative A2 is described in §5.
4. `FormFieldName`: keep with the OD-SEC-2 comment (§19: form-body token extraction is intentionally disabled; the
   supported contract requires `X-CSRF-Token`); it cannot be unset, and removing the line only restores the framework
   default name.
5. Nothing else changes (cookie, session binding, `Origin`/HTTPS, order, bootstrap, codes, localization); no new
   dependency.

## 7. Error-contract and behaviour matrix (before → after)

| Category / situation | Accepted (contract) | Observed (baseline) | Proposed | Application body read by CSRF | Contract change |
|---|---|---|---|---|---|
| Bootstrap write, valid header, JSON | passes CSRF → endpoint | as accepted | unchanged | none (the endpoint reads its JSON, §14) | no |
| Bootstrap write, no header, form (urlencoded or multipart) | 403 | 403 after reading the form | 403 | **none** (was all) | no |
| Authenticated write, valid header, JSON | passes → authorization → endpoint | as accepted | unchanged | none | no |
| Authenticated write, no header, form (anonymous or session) | 403 | 403 after reading the form | 403 | **none** | no |
| 405 route (unsafe method on a mapped path), form | 403 (CSRF runs first) | 403 after reading the form | 403 | **none** | no |
| Form exceeding framework limits or malformed multipart, no header | 403 | **500** | 403 | **none** | no (corrects unintended 500s) |
| Form-field token only (cookie, no header) | header required | **accepted** | 403 | none | no (aligns with the contract; OD-SEC-3) |
| Invalid / malformed header token | 403 | 403, not read | unchanged | none | no |
| Missing header, JSON | 403 | 403, not read | unchanged | none | no |
| Missing, foreign or list `Origin`; plain HTTP | 403 | 403, not read | unchanged | none | no |
| Anonymous with a valid anonymous token on an authenticated route | CSRF passes, then 401 | as accepted | unchanged | none | no |
| Expired session | the token was bound to the old session → 403 before 401 | as accepted | unchanged | none | no |
| Unsupported content type with a valid header | endpoint behaviour (typed JSON binding → 415; Contacts' reader → 400) | as accepted | unchanged | the endpoint's own read | no |
| Key ring cannot unprotect the token on a write (non-generating replica) | – | 403 `CSRF_INVALID` before any 503 (`DefaultAntiforgery` swallows the failure); sign-in's 503 comes from inside the endpoint, after CSRF | unchanged (pre-existing; characterization T17) | none | no |
| Safe methods; unmatched paths | no CSRF check | as accepted | unchanged | none | no |
| Recipient / Ops writes | same contract | not implemented | inherit the fix (enforced by T1's enumeration) | none | no |

**Precedence:** 429 → 403 `CSRF_INVALID` → 401 → endpoint (415/400/…) is unchanged. The only status changes are 500 →
403 for oversized or malformed forms, and accepted → 403 for the unsupported form-field token transport.

## 8. Security invariants

| # | Invariant | Mechanism | Tests |
|---|---|---|---|
| 1 | CSRF validation never parses form bodies | A1, A1v | T1–T4 |
| 2 | an anonymous request to a route that requires authentication cannot trigger application body reads or parses before 401/403 | A1 (CSRF rejects before any read; JSON was never read) | T1–T5, T9a |
| 3 | public bootstrap keeps CSRF protection | unchanged | T7, T8 |
| 4 | valid authenticated requests keep working | header path unchanged | T8, REG |
| 5 | invalid tokens stay rejected | unchanged | T7, T10 |
| 6 | `Origin` and HTTPS intact | unchanged, before antiforgery | T11 |
| 7 | tenant and recipient authorization unchanged | no change after CSRF | T12 |
| 8 | no antiforgery-related 500 from form data | A1 (no read), A1v (A2 excluded, §19) | T6 |
| 9 | no token, body or PII in errors or logs | unchanged problem writer; no new log statement | T13 |
| 10 | contributes to T02 SR-m2 #1 and #2 **for routes that require authentication**; not compliance with either, and no other SR-m2 item (corrected 2026-12-13, §21.2) | removes the CSRF form read before authentication on those routes | T1–T5 |

**Residual (not changed here):** public bootstrap writes bind JSON with no application-level size bound (only the host
default of about 30 MB applies) before their shared quota; anyone can obtain an anonymous token. See §14 and OD-SEC-6.

## 9. Compatibility

| Client | Transport | Evidence |
|---|---|---|
| Contract | `X-CSRF-Token` declared on 106 of 108 unsafe operations; never a form field | `openapi.yaml` |
| Portal browser code | header from `GET /auth/csrf`, kept in memory | `identityApi.ts:10, :88, :98`; `contactApi.ts:76–97, :141–156`; `workspaceApi.ts:32–52` |
| Portal gateways | forward only `x-csrf-token` and the API cookies; refuse non-JSON bodies with 415 before calling the API | `identityGateway.ts:39, :147` (+ test "a body that is not JSON … is refused before the API is called"); `workspacesGateway.ts:173–176` (Contacts and Workspaces; archive and restore send no body) |
| Portal forms | `<form method="post" onSubmit=…>` without an API `action`; submitted by script | `SignInForm.tsx:106`, `SignupForm.tsx:117`, `AccountCompletionForm.tsx:191, :308`, `ContactFormDrawer.tsx:334`, `OnboardingForm.tsx:177` |
| E2E and .NET tests | header (`CreateBrowserClientAsync`); no `__dr_csrf`, `FormUrlEncodedContent` or `FormData` client use | repository search; architect round 1 |
| Marketing | no API calls | repository search |
| Recipient, Ops, third parties | none exist | – |

**Threat model:** the API may be reachable directly, not only through the portal, so the gateways are not a mitigation
for invariant 2; the fix is in the API. **No legitimate client depends on the form field**; a client outside the
repository (none is known) would now get 403 (OD-SEC-3).

## 10. Programming contract

| Rule | Enforced by |
|---|---|
| The token store never reads forms | A1 + A1v (startup fails otherwise) + T1–T4 |
| Every unsafe production endpoint is covered | T1 enumerates unsafe endpoints from the production `EndpointDataSource` (`ApiModuleCatalog.Endpoints`, synthetic route values), so new recipient and Ops routes are covered automatically |
| No production endpoint uses framework form binding (`IFormFile`, `IFormCollection`, `[FromForm]`), which would require `UseAntiforgery` (today a 500, RR-3) or `.DisableAntiforgery()`, and would parse forms with the framework reader | T16: no `IAntiforgeryMetadata` of any value, no form media type in `IAcceptsMetadata`, no unreviewed `CsrfExemptMetadata`, against an owner-reviewed empty allow-list |
| No pre-CSRF body reader is added | **convention** (code review); T1's oracle detects a read in tests |
| A future multipart endpoint (e.g. `uploadContactCsv`) reads its body only after CSRF and authorization, with its own bounded reader | **convention**, recorded as an obligation for the story that adds it |
| No code mutates the cached `AntiforgeryOptions` instance after startup or replaces its options services (`IOptions<AntiforgeryOptions>`, `IOptionsFactory<AntiforgeryOptions>`), which would bypass A1v's creation-time check | **convention** (code review); T1–T4 on the shared production composition detect it |

## 11. Failure modes

| Situation | After the remediation |
|---|---|
| Anonymous form body of any size or shape, no header | 403 before any application read; no temporary files; the transport discards or drains the unread body under its own limits (verified on Kestrel, K1) |
| Client aborts mid-body | the request ends; nothing was read by CSRF |
| Header present but invalid | 403; body not read (as today) |
| Configuration drift re-enables form reading | startup fails (A1v); if the framework itself changes behaviour, T1–T6 fail in CI (A2 is excluded, so no runtime catch exists; an exception would surface unchanged through the existing handler) |
| Key ring cannot unprotect tokens on a non-generating replica | unchanged: 403 `CSRF_INVALID` on writes (pre-existing, characterized by T17; any truthfulness change is a separate owner item) |

## 12. Acceptance criteria

1. On every unsafe production endpoint, an anonymous (and a session-only) request with a form body (urlencoded or
   multipart, with or without `Content-Length`) and no header token gets 403 `CSRF_INVALID`, and the application does
   not read or parse the body (`IFormFeature.Form` stays null; bytes consumed stay below a fixed ceiling).
2. No antiforgery-related 500 for any form shape or size.
3. Header-token requests behave exactly as before; all existing suites pass unchanged.
4. A form-field-only token is rejected with 403.
5. `Origin`, HTTPS, invalid-token and order behaviour unchanged.
6. TR/EN problem responses unchanged.
7. No token, cookie, body content or PII in logs or problem bodies.
8. The host refuses to start with the form fallback enabled (A1v).

## 13. Test-first matrix (permanent tests only after design approval)

Integration tests on `TestApiHost` with the production pipeline; oracles: a byte-counting request body (assert ≤ a fixed
256 KiB ceiling against bodies of at least 4 MiB; wait for the sender to finish through a `TaskCompletionSource` with a
bounded timeout, no sleeps) and an outermost test `IStartupFilter` that records `IFormFeature.Form is null` at the end
of the request. Session cases use `realAuthentication: true`. **Principal negative control:** the test host restores
the fallback (`SuppressReadingTokenFromFormBody = false`); the control bodies stay under the framework form limits so the
control reads the whole body (rather than throwing), and T1–T5 must then fail.

**Control-host rules (N1):** the A1v validator is a named internal type; the control host removes **only that
registration** through the `afterComposition` seam (`TestApiHost.cs:94`), never every
`IValidateOptions<AntiforgeryOptions>`; the control configuration is test-only and unreachable from `src`; each control
run asserts that the resolved `AntiforgeryOptions.SuppressReadingTokenFromFormBody` is really `false`, so a control that
failed to apply cannot pass. The validator is `internal` in `DocRelay.BuildingBlocks.Endpoints` (no `InternalsVisibleTo`): the
control host finds it with `typeof(ApiPipeline).Assembly.GetType(<full name>, throwOnError: true)`, removes descriptors with
`ServiceType == typeof(IValidateOptions<AntiforgeryOptions>)` and that `ImplementationType`, and asserts **exactly one** was
removed (a rename throws; a zero match fails). The "really false" check resolves `IOptions<AntiforgeryOptions>`, the instance
`DefaultAntiforgeryTokenStore` uses.

**Enumeration rules for T1 (N3, fail closed):** production endpoints are selected **positively** (the modules of
`ApiModuleCatalog.Endpoints`, by module tag), never by excluding the probe modules the test host also maps; a route
parameter the value generator cannot fill fails the test (never skipped); endpoints without HTTP-method metadata count
as unsafe; the test asserts a minimum of the 10 unsafe endpoints mapped today.

**Determinism (N4):** each case uses a distinct peer address (`PeerAddressHeader`) or raised test limits, so the
bootstrap routes' tight per-client limits (Register 5 per 15 min) never answer 429 before CSRF; T8's header-token
bootstrap successes run on the real-PostgreSQL identity harness (the default host's database is unreachable); the
completion wait treats the sender's `ObjectDisposedException` or cancellation as "the server stopped consuming", not as
a test error.

| # | Invariant | Setup | Expected | Negative control (must fail) |
|---|---|---|---|---|
| T1 | 1, 2 | every unsafe production endpoint enumerated from `EndpointDataSource`; anonymous, HTTPS, allowed `Origin`, no cookie or header; urlencoded 1 000 × 4 KiB | 403; `Form` null; bytes ≤ ceiling | fallback restored: body read, `Form` non-null |
| T2 | 1, 2 | as T1 with multipart: (a) one 4 MiB file part, (b) many small fields | same | same |
| T3 | 1, 2 | T1/T2 chunked (no `Content-Length`) | same | same |
| T4 | 1, 2 | 405 routes (`POST /auth/csrf`, `PUT /workspaces`, `POST /health/live`) with a form body | 403; not read | same |
| T5 | 2 | real session cookie, no header, 4 MiB urlencoded and multipart → contacts and workspaces | 403; not read | same |
| T6 | 8 | no header: value > 4 MiB, key > 2 048, > 1 024 pairs, multipart without boundary, boundary > 128 | 403, never 500; no Error-level log | fallback restored → 500 (A2 is not implemented) |
| T6b | 1 | no header: malformed urlencoded encoding (decoded leniently by the framework) | 403; body not read | fallback restored → body read (a 500 is not expected here, so "body read" is the control) |
| T7 | 5, contract | cookie + valid token in `__dr_csrf`, no header: anonymous → `/auth/register`; session → contacts | 403 | fallback restored → passes CSRF (endpoint 415/400) |
| T8 | 3, 4 | header-token JSON: register, verify, resend, sign-in; workspace create; contacts create, update, archive, restore; sign-out | existing outcomes and codes unchanged | header removed → 403 |
| T9 | precedence | (a) anonymous with a valid anonymous token + form → authenticated route; (b) valid header + form → register; (c) valid header + form → contacts | (a) 401, not read; (b) 415; (c) 400 | CSRF and authorization swapped, or a forced form read → statuses or bytes differ |
| T10 | 5 | forged, other-session or pre-sign-in token + 4 MiB form | 403; not read | `IsRequestValidAsync` stubbed true → accepted |
| T11 | 6 | no, foreign, list, duplicate or `null` `Origin`; plain HTTP; with form and with JSON | 403; not read | `Origin` or HTTPS check removed → passes |
| T12 | 7 | existing tenant and authorization suites (API-02, API-03) | unchanged | existing |
| T13 | 9 | Trace-level log capture (including `Microsoft.AspNetCore.*`) over T1, T6, T7 with a unique body canary and the issued token and cookie values | none of them in logs or problem bodies | a test log statement that echoes the canary |
| T14 | i18n | TR and EN on T1 and T7 | localized title; `Content-Language` set | resource removed |
| T15 | config, effective value | (a) `PostConfigure(SuppressReadingTokenFromFormBody = false)` through `afterComposition`, after `ApiHost.ConfigureServices`; (b) the same as a late `Configure`; (c) `Configure(false)` registered **before** composition | (a), (b): `StartAsync` throws `OptionsValidationException` naming the option, before any request; (c): host starts and the resolved `IOptions<AntiforgeryOptions>` value is `true` | validator removed (exactly one descriptor) → (a) starts; production assignment removed → (c) fails to start |
| T16 | contract | endpoint metadata scan over production endpoints | no `IAntiforgeryMetadata` of any value; no form media type (`application/x-www-form-urlencoded`, `multipart/form-data`) in any `IAcceptsMetadata`; no unreviewed `CsrfExemptMetadata`; each against an explicit, currently empty allow-list whose change needs owner review | test-only `IFormFile`, `IFormCollection`, `[FromForm]` endpoints, and the same with `.DisableAntiforgery()`, are each detected |
| T10b | 8, no-throw (architect D4) | two `X-CSRF-Token` headers; two `__Host-dr-csrf` cookies; empty header; non-base64url header; a header token near the header limit; cookie token in the header slot and the reverse; each with and without a 4 MiB form | 403, never 500; `Form` null; bytes ≤ ceiling | fallback restored → the variants without a usable header token read the form |
| T17 | characterization; **stop trigger** | non-generating replica without a usable key; `POST /auth/session` with a valid-looking token | records the actual status (expected 403, pre-existing); any 500 or unhandled exception stops implementation (OD-SEC-1) | – |
| K1 | transport | real Kestrel on loopback, prototype configuration: anonymous 25 MB urlencoded with and without `Content-Length`; a declared 40 MB length | 403 quickly, no parse; connection drained or closed within Kestrel's limits; memory delta recorded | baseline: the 40 MB case gives 500 |
| REG | – | `ApiPipelineTests` CSRF cases, `IdentityHttpTests`, `BusinessSessionTests`, `ContactApiTests`, `ContactHardeningTests`, workspace tests, portal gateway tests and E2E | pass unchanged | – |

## 14. Relationship to T02 (SR-m2) and the public-bootstrap residual

- **Corrected 2026-12-13 (owner, §21.2).** An earlier revision of this item said that T02-T01 could claim SR-m2 #1, #2
  and #7. That was wrong: #7 is "a process-wide resource envelope covering the combined relevant endpoints", which
  SEC-CSRF-01 does not implement. The accurate disposition:
  - SEC-CSRF-01 removes the identified antiforgery form-body parsing defect before endpoint authorization;
  - it **contributes** to the future satisfaction of SR-m2 #1 and #2 for T02's routes, which all require authentication
    (T02 design §19 condition), but does not by itself establish full compliance with either for those routes;
  - SR-m2 #3 to #8 stay open, **#7 included**;
  - T02 must implement and verify every applicable SR-m1, SR-m2 and D5 obligation itself, against its actual routes.

  T02 stays suspended until its own authorization.
- **Not claimed:** public bootstrap writes still read their JSON body (up to the host default) before the shared quota,
  and RR-7 observed a 20 MB JSON body to `/auth/register` being read fully and ending in a 500. On the same host a small
  body was answered with 400 `VALIDATION_FAILED`. Per the owner (§19) these are **observations, not a proven root
  cause**: the small 400 does not establish that the large request failed solely because of its size. The cause of that
  500 and any body bound on the four bootstrap routes are the separate follow-up SEC-BOOTSTRAP-01 (OD-SEC-6); this
  package does not widen to it.

## 15. ADR and contract

No ADR or API contract amendment is required: ADR-014, API §2 and `openapi.yaml` already specify the header. Optional
clarification (OD-SEC-4): one sentence in ADR-014's CSRF section, "the token is read from the header only; form-body
token transport is not supported", recorded with the implementation.

## 16. Implementation plan (after approval) and effort

One PR on this branch: A1 and A1v only (A2 excluded, OD-SEC-1, §19), the §13 tests written first (T1–T7 failing on the current code),
negative controls on fresh builds, K1 on real Kestrel, T17, full backend and portal verification, independent code and
security reviews, automatic CI. Estimate: 10–16 h.

## 17. Owner decisions (decided 2026-12-12; outcomes in §19)

| Id | Decision | Recommendation (outcome in §19) |
|---|---|---|
| OD-SEC-1 | include A2 (scoped catch → 403 with a type-only warning) in addition to A1 and A1v | optional; approve as low-cost defense in depth. **Outcome: not approved (§19)** |
| OD-SEC-2 | `FormFieldName`: keep with a comment (it cannot be unset) | keep |
| OD-SEC-3 | acknowledge the behaviour changes (form-limit and malformed-multipart 500 → 403; form-field-only token → 403) as contract-conforming | acknowledge |
| OD-SEC-4 | one-sentence clarification in ADR-014 with the implementation | approve |
| OD-SEC-5 | A1v startup validation | approve |
| OD-SEC-6 | public-bootstrap JSON body bound (and the RR-7 500) as a separate follow-up work package | authorize separately; not part of SEC-CSRF-01 |

## 18. Architect review

### Round 1: revision 1 (`d3b3446`), 2026-12-12 (`architect-reviewer`, Opus)

**Verdict: revise.** No Blocker; A1 confirmed as the right and smallest fix. 2 Major, 7 Minor, 5 Nit; all applied:

| Finding | Disposition |
|---|---|
| M1 multipart, chunked and other 500 triggers untested | multipart and the other triggers reproduced (§4: RR-1, RR-6, no-boundary); chunked moved to T3 (the design-stage attempt failed in the harness, no result claimed); T2, T3, T6 |
| M2 "only pre-authentication read" overclaimed | invariant 10 and §14 re-scoped to routes that require authentication; public-bootstrap JSON read named as a residual; RR-7 run (full read, 500); OD-SEC-6 |
| m1 405 routes; enumeration | §3 row; RR-2 reproduced; T1 enumerates endpoints; T4 |
| m2 A2 under-specified | scoped to `IsRequestValidAsync`, unreachable with A1, warning event, 403 justified; A1v added (OD-SEC-5) |
| m3 key-ring row inaccurate | corrected (§7, §11); T17 |
| m4 TestServer-specific transport claims | criterion phrased as no application read or parse; `IFormFeature` oracle; K1 on Kestrel |
| m5 oracle robustness | ceiling, completion wait, control bodies under limits, real authentication, Trace capture (§13) |
| m6 compatibility citations; threat model | `workspacesGateway.ts`, the OpenAPI requirement, threat model (§9) |
| m7 programming contract; framework form-binding hazard | §10; RR-3 reproduced; T16 |
| n1 `FormFieldName` cannot be unset | keep with a comment (OD-SEC-2) |
| n2 "existing problem logging" | corrected (§3) |
| n3 framework guarantee is implementation behaviour | tests are the guarantee (§13) |
| n4 line number | `ApiSecurity.cs:120` |
| n5 SEC-13 | dropped (cancellation covered by §11) |

### Round 2: revision 2 (`8c44853`), 2026-12-12

**Verdict: ready for the owner design-approval gate.** All 14 round-1 findings confirmed; no Blocker or Major. Five new
Minors and two Nits, all applied in revision 3:

| Item | Disposition |
|---|---|
| N1 how the control host disables A1v | named validator type, removal of only that registration, test-only, an assertion that the control applied (§13) |
| N2 T16 narrower than its rule | any `IAntiforgeryMetadata`, form media types in `IAcceptsMetadata`, owner-reviewed empty allow-list, `.DisableAntiforgery()` control (§10, §13) |
| N3 T1 enumeration must fail closed | positive selection, unfillable parameters fail, method-less endpoints unsafe, minimum count 10 (§13) |
| N4 determinism | distinct peer addresses or raised limits; real-PostgreSQL harness for T8; sender-completion handling; T6 malformed-encoding row split into T6b with a "body read" control (§13) |
| N5 RR-7 500 likely the host | checked: a small body on the same host gives 400, so the 500 is size-related; kept as an open item under OD-SEC-6 (§4, §14). **Superseded by §19 OD-SEC-6:** an observation, not a proven root cause |
| N6 chunking stated as settled | reworded: expected, verified by T3 (§5) |
| N7 A2 should log the inner type | inner exception type only (§6) |

These edits were applied as the reviewer specified them; no third review round was run on them.

## 19. Owner decisions and approved implementation scope (2026-12-12)

- **Instruction:** "SEC-CSRF-01 — Owner Decisions and Scoped Implementation Authorization", **2026-12-12**.
- **Reviewed design:** revision 3, `28f1d38d5344c6dce0bc29073140edd444c0205a`.
- **Reviewed baseline:** `main` `9893b1a695da1d512ec685dd16d146d217ffe500` (automatic push run 49000368682, `CI gate`
  success).
- **Approved direction: A1 + A1v only.** T02 stays suspended; ADR-021 stays Proposed.

| Id | Owner decision |
|---|---|
| OD-SEC-1 | **A2 is not implemented.** No new exception-catching mechanism to turn unexpected failures into 403. The root cause is addressed by A1. If A1 leaves a reproducible antiforgery-related failure, implementation stops and reports the exact failure, its exception classification and a proposed narrow correction. Cancellation, infrastructure failures and framework defects are not hidden behind a 403 |
| OD-SEC-2 | **Accepted.** `FormFieldName` stays, with a concise English comment: form-body token extraction is intentionally disabled; the supported contract requires `X-CSRF-Token` |
| OD-SEC-3 | **Accepted:** (1) missing-header form requests are rejected without antiforgery reading or parsing their bodies; (2) form-field-only tokens are no longer accepted. All other authentication, CSRF, `Origin`, HTTPS and authorization behaviour is preserved |
| OD-SEC-4 | **Accepted** only as a narrow clarification in ADR-014 of the existing header-token requirement and of the suppressed form-body extraction; no change to idempotency, fingerprinting or any other decision |
| OD-SEC-5 | **Accepted:** a minimal fail-closed startup invariant on the effective antiforgery configuration; no generic startup-policy framework |
| OD-SEC-6 | **Accepted as a separate follow-up investigation**, suggested name **SEC-BOOTSTRAP-01 — Public Authentication Request Resource Protection**, only after SEC-CSRF-01 is merged and its automatic `main` CI passes, under its own narrowly scoped HIGH-risk authorization. Not implemented here: no endpoint body limits, no bootstrap contract change. The RR-7 20 MB read and its 500 are **observations, not a proven root cause**; the small-body 400 does not establish that the large request failed solely because of its size. The evidence and its uncertainty are preserved (§4, §14) |

**Exact A1 scope.** One assignment in `AddDocRelayApi` (`ApiPipeline.cs`):
`options.SuppressReadingTokenFromFormBody = true`, next to the existing `HeaderName`, with the OD-SEC-2 comment on
`FormFieldName`. Nothing else in the antiforgery, cookie, `Origin`, HTTPS, order, rate-limit, authentication or
authorization configuration changes; no endpoint body limit changes.

**Exact A1v scope.** One named internal validator in `BuildingBlocks/Endpoints/Security`,
`IValidateOptions<AntiforgeryOptions>`, failing when `SuppressReadingTokenFromFormBody` is `false`, registered in
`AddDocRelayApi` with `AddOptions<AntiforgeryOptions>().ValidateOnStart()` and
`AddSingleton<IValidateOptions<AntiforgeryOptions>, …>()`, the repository's existing pattern
(`SessionOptionsValidator`, `IdentityModule.cs:95–96`). The options factory runs validators on the **effective** options,
after every `Configure` and `PostConfigure` registered anywhere in composition (including the framework's own setup and
any later override), and `ValidateOnStart` makes the host refuse to start. The production registration path has no
parameter or seam to skip it; only the isolated control host removes that one registration (N1, §13). It checks only this
option (no generic policy framework).

**Why excluding A2 leaves no unmitigated failure in scope.** With A1 the token store reads only the cookie collection and
the `X-CSRF-Token` header. The remaining `IsRequestValidAsync` steps do not throw on request data: token
deserialization and cryptographic or key-ring failures return `false` (403), and the session-bound additional-data check
is an ordinal comparison; the claim UID is computed from the server-authenticated principal, not request data. The
framework's automatically inserted antiforgery middleware sits in the outer pipeline before the app's routing, sees no
endpoint (RR-3) and would use the same suppressed store anyway. The framework's SSL check (it throws when the cookie requires HTTPS on a plain-HTTP request) is
unreachable because the middleware rejects plain HTTP first (`ApiSecurity.cs:117`). No body read means no client-abort
`IOException` from CSRF. T3, T6, T6b, T10b, T17 and K1 verify this empirically; if any of them shows an
antiforgery-related exception or a 500, implementation stops (OD-SEC-1). The key-ring-unavailable → 403 outcome is
pre-existing framework behaviour (no exception is caught by this package), recorded by T17; its truthfulness is a separate
owner item, and SEC-CSRF-01 neither introduces nor fixes it.

**Test-matrix adjustment for the A2 exclusion.** T6's control is "fallback restored → 500" only; no A2 case and no A2 log
event exist. The focused confirmation added T10b, the T15 variants (a)–(c), T17 as a stop trigger, and the control-host
lookup rules (§13). A review check confirms the diff adds no catch around `IsRequestValidAsync` and no `LoggerMessage`.

**Design-stage cases not executed (completed in the implementation):** the chunked (no `Content-Length`) variants (T3;
the design-stage harness failed with `ObjectDisposedException`); RR-4, the non-generating replica without a usable key
(T17); RR-5, real Kestrel (K1).

**Scope of the claim.** SEC-CSRF-01 removes the identified pre-admission antiforgery form-parsing defect only. It does
not prevent network reception or transport buffering of request bytes, does not bound bodies that authorized endpoints
parse after the security checks, does not close OD-SEC-6, and does not establish all T02 SR-m2 invariants (T02's
admission, fairness, bounded-reading and resource-lifetime obligations stay open).

### Focused confirmation of revision 4 (`074952e`), 2026-12-12 (`architect-reviewer`, Opus)

**Verdict: confirmed.** No Blocker, no Major; excluding A2 leaves no unmitigated failure in the approved scope (each
`IsRequestValidAsync` step checked; the only infrastructure-to-403 path is the pre-existing key-ring outcome, T17). No
material design change, new mechanism or renewed approval is required. Applied in revision 5:

| Item | Disposition |
|---|---|
| M1 §16 still planned A2 | "A1 and A1v only" |
| M2 §18 N5 asserted the size-only conclusion | marked superseded by §19 OD-SEC-6 |
| M3 stop rule omitted T17; key-ring 403 not tied to OD-SEC-1 | T17 is a stop trigger; the pre-existing key-ring outcome stated (§19) |
| M4 header and cookie shapes untested | T10b added (§13) |
| M5 T15 did not prove the effective value | T15 variants (a)–(c) with controls |
| M6 control-host lookup not specified | full-name lookup, exactly-one removal, `IOptions<>` check (§13 N1) |
| N-a – N-f | §13 → §14 references; `FormFieldName` comment aligned; A2 item reduced to a pointer; §17 outcome; §19 mentions the framework middleware and claim UID; §10 convention row |

## 20. Implementation (2026-12-13)

**Approved-scope design:** revision 5, `0b1dcb63adf1d61fa1cfac1b83215bc0205e840d` (recorded before any implementation
code was written). Baseline `9893b1a`.

### 20.1 Production change (A1 + A1v only; A2 not implemented)

| File | Change |
|---|---|
| `src/BuildingBlocks/Endpoints/ApiPipeline.cs` | A1: `options.SuppressReadingTokenFromFormBody = true` with the OD-SEC-2 comment (`FormFieldName` kept, never read). A1v: `AddOptions<AntiforgeryOptions>().ValidateOnStart()` and one `IValidateOptions<AntiforgeryOptions>` registration |
| `src/BuildingBlocks/Endpoints/Security/AntiforgeryHeaderOnlyOptionsValidator.cs` | new `internal sealed` validator: fails when the effective `SuppressReadingTokenFromFormBody` is `false` |
| `docs/decisions/ADR-014-…md` | OD-SEC-4 clarification under the CSRF bullet (header only; no other change) |

Nothing else in `src` changes: no catch around `IsRequestValidAsync`, no new log statement, no change to the middleware
order, `Origin`/HTTPS checks, cookies, sessions, authorization, rate limits, public bootstrap access, endpoint body limits,
error codes or resources; no dependency.

### 20.2 Tests (`tests/DocRelay.IntegrationTests/Api/Csrf/`, written first)

| File | Rows |
|---|---|
| `FormBodyCsrfKit.cs` | oracles (byte-counting body that stops measuring when the server stops consuming; outermost `IStartupFilter` recording `IFormFeature.Form` and the server status), production-endpoint enumeration (positive, fail-closed, `guid` values only), the test-only control switch `DOCRELAY_SEC_CSRF_01_CONTROL` (`fallback`, `accept-tokens`), the exactly-one validator removal |
| `FormBodyCsrfTests.cs` (TestServer, production pipeline and routes) | T1 enumeration (≥ 10, the 10 known routes, no probe routes); T1–T3 every unsafe production endpoint × urlencoded, multipart file, multipart fields, and the three chunked; T4 405 routes; T6 (5 shapes); T6b; T7 anonymous; T9a0 (4 variants), T9a (JSON 401; form 415), T9b; T10 forged; T10b (7 shapes × form/JSON); T11 (6 shapes × form/JSON); T13; T14 TR/EN; T15a/b/c + validator-removal control + production registration; T16 + its detection control; a permanent oracle self-check |
| `FormBodyCsrfSessionTests.cs` (real sessions, PostgreSQL) | T5 (5 routes × 3 bodies), T7 session, T8 (register, resend, verify, sign-in, workspace create, contact create/update/archive/restore, sign-out; each also without the header → 403), T9c, T10 other-session and pre-sign-in, T17 |
| `FormBodyCsrfKestrelTests.cs` (real Kestrel, loopback) | K1: 25 MB with `Content-Length`, 25 MB chunked, 40 MB declared |

The design-stage chunked harness defect is resolved: the counting body ends its measurement on
`ObjectDisposedException`, `IOException`, cancellation or an HTTP send failure instead of failing the request, and the
oracle waits (bounded, no sleeps) for the sender to finish.

### 20.3 Test history (corrected 2026-12-13, §21.3)

The suite grew between runs, so the runs below did not execute the same set of tests. In particular, **neither the
71-test nor the final 74-test suite was executed against the unchanged baseline `9893b1a`**. The closest run of the final
suite to the baseline is the fallback negative control (stage 5), which restores the form read by configuration on the
shipped code; it is not identical to the original baseline. Source: the saved local run logs (console output,
`--output Detailed`). The test source of stages 1 to 3 was not committed separately; it entered with the fix in
`74a3591`.

| Stage | Production code | Tests | Result |
|---|---|---|---|
| 1. Test-first baseline | unchanged `9893b1a` | **65** | **32 failed**, 33 passed. **29** failures show the defect or the absent invariant: T1–T3 (6 shapes: form read), the three 405/health requests (form read), T5 (form read), T6 (5 shapes: **500**), T6b, the no-header T10b form variants (2), T7 (2: the form-field token accepted, so the request went on to 415 anonymous and 400 session), T14 (2: the form-field token accepted, 415 instead of 403), T9 (case (a0): form read), K1 25 MB with and without `Content-Length` (2: forms read on Kestrel), T15, T15a, T15b, T15c (startup invariant absent; the T15 registration test fails with `TypeLoadException`, because the missing validator type is the missing invariant). **3** failures are test artefacts: the oracle self-check and the T15 control remove the validator by type name, which does not exist before the fix (`TypeLoadException`); and K1 40 MB, whose first version asserted the client's status, which is a transport error (0) on every run because Kestrel closes the connection. In that case the form was not read; the assertion was moved to the server-side status before stage 2 |
| 2. First run with A1 + A1v (the same 65 test names; K1 already asserts the server-side status) | A1 + A1v | 65 | 1 failed: T9 case (a) expected 401 and got 415 (the precedence finding below). T9 was then split into T9a0, T9a (JSON), T9a (form) and T9b |
| 3. After the T9 split | A1 + A1v | 68 | 68 passed (namespace run). The first fallback and accept-tokens control runs used this suite (§20.4: 26 and 42 failures) |
| 4. Intermediate corrected suite | A1 + A1v, the code committed as `74a3591` | 71 | T9a0 became four variants after the first order-swap control run (§20.4). These 71 tests ran **only inside the full backend suite** (§20.7: 3 226 tests, the only failures the 11 local Playwright cases), not as a separate namespace run. The count is derived from the suite totals (3 229 − 3 226 = 3, matching the T10b +2 and T15d +1 added by the review fixes; between `74a3591` and `a2166a7` only `Api/Csrf/*` and `Api/TestApiHost.cs` changed); that log has no per-test entries |
| 5. Final reviewed suite | A1 + A1v; tests after the review fixes (`a2166a7`, unchanged at `b36dee4`) | 74 | **74 passed** (namespace run, and inside the full backend suite: 3 229 tests) |
| 6. Final fallback negative control (§20.4) | `b36dee4` test code with `DOCRELAY_SEC_CSRF_01_CONTROL=fallback` (validator removed, `SuppressReadingTokenFromFormBody` set back to `false`, asserted applied) | 74 | **28 of 74 failed**, every form-read test among them |

**K1 on real Kestrel (A1 + A1v; stages 2, 3 and 5, in that order):** 25 MB with `Content-Length`: server 403, client
403, form not read, 153 / 150 / 147 ms; 25 MB chunked: 403, not read, 59 / 47 / 50 ms; 40 MB declared (above Kestrel's
30 MB `MaxRequestBodySize`): server 403, not read, 38 / 30 / 31 ms. Kestrel then closes the connection, which the
uploading client reports as a transport error after writing about 1.8–2.6 MB.
For the 25 MB cases Kestrel drained the unread body after the response (the client wrote the whole body): transport
behaviour, not an application read. The 40 MB case with the fallback control: **server 500** (the design's expectation).

**Allocation measurements (experimental).** K1 records `GC.GetTotalAllocatedBytes(precise: true)` before the send and
again after the client upload and the server-side record have completed. The difference is the **process-wide cumulative
managed allocation** in that window. It includes the client, the server, Kestrel's draining and any test activity
running concurrently in the same test process, so it cannot be attributed to the request alone. For the 25 MB cases it was about 5.5–6.4 MB with A1 + A1v (stages 2, 3 and 5), against about 75–82 MB with the
fallback control (both control runs) and 67.5 and 84.4 MB on the unchanged baseline (stage 1). These are experimental allocation measurements on a developer
machine, consistent with the token check no longer buffering the form (which the form-read oracle establishes). They are
**not** production
peak-memory, working-set or capacity evidence, and no sizing conclusion is drawn from them.

**T17:** a non-generating replica without a usable key answered 403 `CSRF_INVALID` to both the JSON sign-in and a form,
never 500, form not read (pre-existing outcome; no stop trigger fired).

**Precedence finding (pre-existing, recorded, not changed).** For a body media type an endpoint does not accept,
routing's content-type policy selects the framework 415 endpoint, which carries no authorization requirement. So an
anonymous caller **with a valid token** sending a form to `POST /workspaces` gets 415 before 401 (design §13 T9 (a)
expected 401). A valid header never made the token store read the form, so this is identical with and without A1 (the
fallback control gives the same 415); SEC-CSRF-01 does not change it. T9 was split: T9a with JSON asserts 401; T9a with a
form asserts the actual 415, unread. Without a token, CSRF still answers 403 first on every route (T9a0, T1).

### 20.4 Negative controls (fresh builds; every temporary mutation restored and verified)

| Control | How | Result |
|---|---|---|
| **Fallback restored (principal)** | `DOCRELAY_SEC_CSRF_01_CONTROL=fallback`: exactly-one A1v removal + `PostConfigure(false)`; each host asserts the resolved `IOptions<AntiforgeryOptions>` value is `false` | final tests: **28 of 74 fail**, every form-read test among them; first run (68 tests): 26 failures: T1–T3 (6), T4 (3), T5, T6 (5 × 500), T6b, T7 ×2 (415, 400), T9a0, T10b no-header form variants (2), T14 ×2, K1 ×3 (forms read; 40 MB → server 500); the oracle reported 70 form reads; the control-applied assertion never failed |
| Every token accepted | `DOCRELAY_SEC_CSRF_01_CONTROL=accept-tokens` (`IsRequestValidAsync` → true) | final tests: 48 of 74 fail; first run: 42 failures incl. T10, all T10b, T17, T1–T7; T11 still passes (Origin/HTTPS run first) |
| `Origin`/HTTPS checks removed | temporary edit of `ApiSecurity.cs` | all 12 T11 cases fail (415; plain HTTP → **500** from the framework SSL check, which the HTTPS check normally pre-empts) |
| Authorization before CSRF | temporary swap in `ApiPipeline.cs` | T1–T3 and T6 fail (401 before 403); T9a0 JSON and no-body-metadata variants fail (added after the first swap run showed that the form variant alone is routed to the 415 endpoint) |
| TR resource removed | temporary removal of `CSRF_INVALID` from `ProblemMessages.tr.resx` | T14 TR fails (English title) |
| A1 assignment removed | temporary edit of `ApiPipeline.cs` | every host refuses to start (`OptionsValidationException` from A1v) — T15 (c) control and proof that A1v guards A1 |
| A1v removed (permanent) | T15 control test | the same late `PostConfigure(false)` host starts |
| `ValidateOnStart()` removed (reviewer R2) | temporary edit of `ApiPipeline.cs` | before the review fix T15a/b still passed (the pipeline build validates anyway: fail-closed, but the named mechanism was untested); after it, **T15d fails** |
| T13 scan (permanent) | a log statement echoing the canary | detected |
| T16 scan (permanent) | test-only `IFormFile`, `IFormCollection`, `[FromForm]` endpoints, each also with `.DisableAntiforgery()`, and a `DisableCsrf()` endpoint | each detected; a JSON endpoint is not |

### 20.5 Independent reviews (Opus, read-only, on `74a3591`)

**Code review: changes requested, Minor only (no Blocker, no Major). Security review: no Blocker, no Major.** All findings
were resolved in the follow-up commit (or are recorded for the owner); the reviewers' reproduction requests were run.
In this table, CR-m*n* and SR-m*n* label the code and security reviewers' Minor findings; "SR-m1" and "SR-m2" here are
**not** the T01 §12 consumer obligations of the same names.

| Finding | Disposition |
|---|---|
| CR-m1 T9 (a) deviates from the approved matrix (415, not 401) | reasoning confirmed by the reviewer (no hidden regression; order still proven by T9a JSON and T9a0 JSON / no-body variants, which fail under the swap control). **OD-SEC-7: accepted by the owner on 2026-12-13 (§21.1)** |
| CR-m2 / SR-m2 `ValidateOnStart` not proven; test name overclaimed | R2 reproduced (T15a/b green without it). Added **T15d**: the host's `IStartupValidator` rejects a late `PostConfigure(false)` before any pipeline is built and accepts the shipped composition; it fails when `ValidateOnStart()` is removed. Test renamed |
| CR-m3 host lifetime on failure paths | `TestApiHost.StartAsync` disposes the app and its owned key directory when start fails, then rethrows; T16 control app `await using`; K1 `DisposeAsync` null-guarded |
| CR-m4 empty method metadata enumerated as nothing | an empty `HttpMethods` list now counts as every unsafe method |
| CR-m5 session-only coverage narrower than criterion 1 | T5 iterates every enumerated unsafe production endpoint (plus the owner's real contact routes, incl. restore) |
| SR-m1 endpoints outside modules invisible to T1/T16 | one shared production selection (module-tagged **or** untagged host-level endpoints; probe modules carry their own tags); T1 asserts the host-level set equals the owner-reviewed list `{ /health/live }`; T16 scans the same set; its control adds a module-tagged and an untagged `IFormFile` endpoint (detected) and a probe-tagged one (excluded) |
| Nit: oracle wording | the kit states that a throwing read never sets `Form` and is visible as its 500 (T6) or the byte count |
| Nit: T13 statuses not asserted; values printed on failure | every T13 request asserts 403 `CSRF_INVALID`; the scan reports labels only |
| Nit: T10b shapes | swapped tokens split into two cases; "near the limit" renamed "16 KiB header token" (TestServer has no header limit) |
| Nit / R3: `/health/live` is not a 405 route | correct: `MapHealthChecks` maps every method, so unsafe methods reach the health endpoint itself (still CSRF-checked). T4 now asserts the endpoint kind (405 endpoint for the two others, the health endpoint for `/health/live`). §3 and §13 T4 call it a 405 route; this record supersedes that label |
| Nit: ADR wording | "the antiforgery token check never reads or parses a request body" (framework form binding stays excluded by T16) |
| Nit: dead parameter, null-forgiving | removed; `!` replaced by explicit exceptions or justified (`throwOnError`) |
| Nit: K1 10 s bound | kept (generous; observed 30–153 ms) |
| R1 scope | `git diff --name-status 9893b1a..74a3591`: the 8 expected files; `src`: `ApiPipeline.cs` (+9) and the validator only; no `catch`, `LoggerMessage`, body limit, `DisableCsrf` or package change; design §1–§19 unchanged since `0b1dcb6` (no removed lines) |
| R4 untagged endpoints | addressed by SR-m1's control |

### 20.6 Residuals and owner items (not changed by this package)

| Id | Item |
|---|---|
| **OD-SEC-7** (**accepted** by the owner, 2026-12-13, as pre-existing framework behaviour; §21.1) | T9 (a) as implemented: an anonymous caller with a valid token sending a body media type the endpoint does not accept gets **415 before 401** (routing selects the framework 415 endpoint, which has no authorization). Pre-existing, identical with the fallback control, not an authorization bypass or data oracle (security review). Design §7 "Precedence" and §13 T9 (a) read "401"; this record supersedes them for unaccepted media types |
| OD-SEC-6 → SEC-BOOTSTRAP-01 | public bootstrap writes still bind JSON (host default ≈ 30 MB) before their shared quota; RR-7 (20 MB → 500) remains an observation without a root cause |
| Transport | network reception, Kestrel draining (25 MB drained after the 403) and connection occupancy are not prevented; K1 covers HTTP/1.1 on loopback only (no HTTP/2/3, no real proxy) |
| T02 SR-m1, SR-m2 and D5 (corrected 2026-12-13, §21.2) | SEC-CSRF-01 removes the antiforgery form-body parsing defect before endpoint authorization and **contributes** to SR-m2 #1 and #2 for routes that require authentication; it establishes full compliance with neither. SR-m2 #3 to #8 stay open, **#7 (process-wide resource envelope) included**, as do SR-m1 (permit lifetime) and D5 (request-level memory budget). T02 must implement and verify every applicable obligation itself against its actual routes. A future multipart endpoint must read only after CSRF and authorization, with its own bounded reader (convention + T16) |
| Key-ring truthfulness | a replica without a usable key answers 403 `CSRF_INVALID` to writes (T17), not 503; pre-existing; a possible separate owner item (answer 503 when the key ring is not ready) |
| 405/415 framework endpoints (residual observations, **not remediated**) | (a) missing rate-limit metadata: these endpoints carry none, so such requests skip per-endpoint limits (cheap now: 403/415 without a read); (b) route-shape observability: an anonymous holder of a valid token can tell 415 or 405 from 401 per route, and so learn which media types and methods a route accepts. Both pre-existing; OD-SEC-7 accepts the precedence, not these observations as fixed |
| Conventions | no code mutates `AntiforgeryOptions` after start or replaces `IOptions`/`IOptionsFactory`/`IAntiforgery`; no pre-CSRF body reader (review + T1–T4). Post-start mutation and service replacement are not guarded by code |

### 20.7 Verification

- `dotnet build DocRelay.slnx -c Release`: 0 warnings, 0 errors.
- Full backend suite (`dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait "Category=RemoteAws"`),
  run on `74a3591` and again on the review-fix code `a2166a7` (which changes the shared `TestApiHost`): final run 3 229
  tests, 3 213 passed, 5 skipped (opt-in characterizations and N/A contract rows), **11 failed: all
  `DocRelay.Spikes.StorageScanner.BrowserCorsTests`, "Playwright is not installed"** in this local worktree (CI's backend
  job installs it); no other failure (first run: 3 226 / 3 210 / 5 / the same 11). SEC-CSRF-01 namespace: 74/74.
- Repository checks: hygiene, script unit tests, `backlog.py validate`, `check_dependency_plan.py`,
  `generate_problem_resources.py --check`, `openapi_exception_controls.py`: all pass.
- CI classification (`ci_scope.py`): **backend** only (documentation paths need no scope).
- Not run locally: portal unit/E2E suites (frontend not affected and not selected by the classifier). The design (§16)
  lists portal verification, so it is run as supplementary CI with `scope=frontend` on the final PR revision (§21.4).

## 21. OD-SEC-7 acceptance and evidence correction (owner, 2026-12-13)

**Reviewed revision.** PR #68 at `b36dee4162c1ed627690378b94bf14a4761dd967`; approved-scope design `0b1dcb6`; baseline
`9893b1a`. Automatic CI passed on that revision in run 49027814379 (`pull_request`, draft) and run 49028470909
(`pull_request`, ready for review). The owner accepted the A1 + A1v production implementation in principle and did not
authorize the merge. Only the documentation and evidence corrections below were authorized. Production code, test source,
dependencies, authorization behaviour and CI are unchanged.

### 21.1 OD-SEC-7: accepted

Accepted as **pre-existing framework behaviour**. An anonymous caller presenting a valid CSRF token and an unsupported
media type may receive 415 before 401, because routing selects the framework rejection endpoint.

Preserved, unchanged by this package:

- 403 for missing or invalid CSRF tokens;
- 401 for otherwise valid anonymous requests to protected JSON endpoints;
- 415 for unsupported media types where the existing framework routing behaviour applies;
- the existing authentication and authorization enforcement.

Routing, middleware order and authorization are **not** redesigned to force a uniform 401. Two residual observations stay
open and are not claimed as remediated (§20.6):

- the route-shape observability (415 or 405 versus 401 per route);
- the missing rate-limit metadata on the framework 405/415 endpoints.

### 21.2 SR-m2 disposition corrected

The canonical requirement is `docs/evidence/T01.md` §12, which is not modified. Earlier text in §14 and §20.6, and the PR
description, claimed SR-m2 #1, #2 and #7. The claim on #7 was wrong: #7 is "a process-wide resource envelope covering the
combined relevant endpoints", and SEC-CSRF-01 does not implement one. The accurate disposition:

- SEC-CSRF-01 removes the identified antiforgery form-body parsing defect before endpoint authorization.
- It **contributes** to the future satisfaction of SR-m2 #1 and #2. It does not by itself establish full compliance with
  either requirement for the future T02 routes:
  - **#1:** T02's own admission and buffering order are not implemented yet.
  - **#2:** only the CSRF check is addressed. The rate-limit ordering for T02's routes is T02's to verify, and the
    framework 405/415 endpoints carry no rate-limit metadata.
- SR-m2 #3 to #8 stay open, **#7 included**.
- T02 must implement and verify every applicable SR-m1, SR-m2 and D5 obligation itself, against its actual routes.

Corrected in place: §8 row 10, §14, §20.6. The suspended T02 design is not changed by this PR.

**Precedence over §19 and §20.5.** §19 "Scope of the claim" says the package "does not establish all T02 SR-m2
invariants". This section governs that sentence: SEC-CSRF-01 establishes **no** SR-m2 item, and contributes only to #1
and #2. §1 to §19 now differ from `0b1dcb6` only in §8 row 10 and §14. Both are owner-authorized evidence corrections, not
design changes, and the approved-scope design remains `0b1dcb6`. The §20.5 R1 statement ("design §1–§19 unchanged since
`0b1dcb6`") was true at `74a3591` and is superseded by this paragraph.

### 21.3 Test history clarified

§20.3 now separates the runs. While it was being corrected, the saved run logs showed that the earlier record was itself
inaccurate. **The test-first baseline ran 65 tests, not 68**; 68 was the size of the suite after the T9 split, which
first ran with the fix in place. The verified history:

- **Test-first baseline:** 65 tests on the unchanged `9893b1a`; 32 failed. 29 show the defect or the absent invariant.
  3 are test artefacts: two tests remove a validator type that did not exist yet, and the first K1 40 MB version
  asserted the client's transport-error status (the form was not read).
- **First run with the fix:** the same 65 test names (K1 already asserting the server-side status); 1 failed (T9 (a):
  415, not 401). This led to the T9 split and OD-SEC-7.
- **After the T9 split:** 68 tests passing. The first control runs used this suite.
- **Intermediate corrected suite:** 71 tests passing, executed only inside the full backend suite (count derived from
  the suite totals).
- **Final reviewed suite:** 74 tests passing.
- **Final fallback negative control:** 28 of 74 failing.

Neither the 71-test nor the 74-test suite was executed against the unchanged baseline. The K1 allocation values are recorded as process-wide,
experimental allocation measurements, not production peak-memory or capacity evidence. The K1 timings and allocation
figures were re-traced to the saved runs and corrected where the earlier record did not match them.

### 21.4 Portal compatibility verification

The approved design (§16) includes portal verification. The automatic PR CI selected the backend scope only, which is
correct for the change. So the portal unit and E2E suites had not been executed. The owner authorized supplementary CI on
the final PR revision through an existing supported scope. This is a manual `workflow_dispatch` run with
`scope=frontend` (`CI_EXECUTION_POLICY.md` §4). The workflow, the classifier and the gate are not modified.

The run executes:

- `pnpm verify` (lint, typecheck, build and unit tests, including the portal identity and workspace gateway tests that
  forward only `x-csrf-token` and refuse non-JSON bodies);
- the portal browser E2E;
- **"Portal end-to-end with the Identity API"**: the API built from this revision, PostgreSQL, the Worker and Mailpit,
  with Playwright driving registration and account completion through the portal's header-token flow;
- the marketing E2E and the UI component jobs that the frontend scope also selects.

The repository hygiene job always runs as well. Its result is reported as `CI gate (manual frontend)`. A dispatch tests
the branch head, not the PR merge revision, so it does **not** substitute for the automatic `CI gate` on the PR.
It runs on the commit that contains this section, so its run id and result are recorded in the PR description and the
owner report, not here.

### 21.5 Residuals preserved (none remediated by this correction)

- Transport draining and connection occupancy.
- HTTP/2, HTTP/3 and proxy verification limits (K1 is HTTP/1.1 on loopback).
- Key-ring 403 versus 503 truthfulness.
- Missing rate-limit metadata and route-shape observability on the framework 405/415 endpoints.
- Post-start options mutation and service replacement, which are guarded by convention only.
- OD-SEC-6 → SEC-BOOTSTRAP-01: separate, and only after this PR is merged and the automatic `main` CI passes.
- Every outstanding T02 resource-protection requirement: SR-m1, SR-m2 #3 to #8 (#7 included), D5, and full #1 and #2
  compliance on T02's routes.

### 21.6 Focused confirmation (2026-12-13, `architect-reviewer`, Opus, read-only)

**Scope:** the evidence correction and the OD-SEC-7 disposition only. This is not a repeat of the HIGH-risk review,
because no material change was found.

**Round 1: changes required, Minor only (no Blocker, no Major).** Findings and how they were applied:

- **m1:** the allocation measurement is described as process-wide.
- **m2:** §21.2 now governs §19 "Scope of the claim" and supersedes the §20.5 R1 statement.
- **m3:** the PR test heading no longer implies that 74 tests were written first.
- **Nits:**
  - 405 added to the route-shape observation;
  - the dispatch is described as testing the branch head;
  - the review summary wording is corrected;
  - n2 and n3 led to the log check that found the 65-test baseline.

**Round 2, against the raw run logs.**

- **Confirmed:**
  - the 65-test baseline with 32 failures;
  - the 65 → 68 and 68 → 74 transitions, from the test-name lists;
  - the derived 71.
- **Changes required, Minor only:**
  - the baseline K1 40 MB failure is a test artefact, not a form read, so the split is 29 + 3;
  - stage 2 had to be confirmed from the session record. Its K1 already asserted the server-side status, and T9 was its
    only failure;
  - the allocation and timing figures had to be re-traced to the saved runs.
- **Result:** all applied in §20.3, §20.5 and §21.3.

**No overclaim remains** on SR-m1, SR-m2, D5 or OD-SEC-7. **All residuals are preserved.**

