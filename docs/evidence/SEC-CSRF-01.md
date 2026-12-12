# SEC-CSRF-01 — Pre-authentication form-body processing: confirmation and remediation design

- **Kind:** owner-authorized HIGH-risk security work package (owner instruction "SEC-CSRF-01 — Pre-Authentication
  Form-Body Processing Remediation", 2026-12-12). Not a backlog story; it does not override the selector (`NEXT T02`).
  T02 is suspended while this package is active.
- **Authorization:** investigation confirmation and **design only**. No production code, permanent test, permission,
  CI, dependency or gate change before the owner's separate design approval.
- **Branch / base:** `task/SEC-CSRF-01-form-body-csrf` from `main` `9893b1a695da1d512ec685dd16d146d217ffe500`.
- **Status:** design **revision 1**, for the architect review and the owner design approval.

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

**In scope:** confirmation of the OD-T02-18 finding against the production pipeline; root cause; affected endpoint
categories; the smallest supported remediation; the error-contract and behaviour matrix; security invariants; a
test-first matrix with negative controls.

**Non-goals:** implementation; any change to the header-token contract, HTTPS or `Origin` enforcement, cookies,
sessions, authorization, rate limits, the middleware order, or public bootstrap access; new dependencies or
infrastructure; T02 work.

## 3. The existing pipeline (sources read)

| Element | Fact | Source |
|---|---|---|
| Accepted contract | every unsafe method on every endpoint needs HTTPS, an exact allowed `Origin` and "a valid `X-CSRF-Token`, checked by ASP.NET Core antiforgery … with cookie `__Host-dr-csrf`"; webhooks opt out with `DisableCsrf()` and verify a provider signature | ADR-014 :81–:88; API §2 :14 ("require `X-CSRF-Token` plus strict Origin check for every browser mutation (also sign-in, token exchange and OTP)"); API-04 :77 (missing/bad CSRF → 403) |
| Accepted order | rate limiter → authentication → CSRF → authorization → endpoints | ADR-014 :61; `ApiPipeline.cs:144–147` |
| Antiforgery configuration | `HeaderName = X-CSRF-Token`, **`FormFieldName = "__dr_csrf"`**, cookie `__Host-dr-csrf` (HttpOnly, Secure, SameSite=Strict, Path=/); `SuppressReadingTokenFromFormBody` not set (framework default `false`) | `ApiPipeline.cs:59–69` |
| Session binding | antiforgery tokens carry the session id as additional data | `ApiDataProtection.cs:111–132`; ADR-015 A8.5 |
| Middleware | `CsrfProtectionMiddleware`: skips safe methods and `DisableCsrf` endpoints; otherwise requires HTTPS, an allowed `Origin`, then `IAntiforgery.IsRequestValidAsync`; failure → 403 `CSRF_INVALID` | `ApiSecurity.cs:103–141` |
| Token bootstrap | `GET /api/v1/auth/csrf` (public) issues the pre-auth token; recipient and platform bootstrap routes are specified but not implemented | `IdentityEndpoints.cs:94`; API :111–:116, §2 :14 |
| Exception mapping | only `BadHttpRequestException` is mapped to its status; any other exception → 500 `INTERNAL_ERROR` | `ApiPipeline.cs:115–122` |
| `DisableCsrf` users | none | repository search |
| Request-body ownership | endpoints own their body reads (typed JSON binding or the module's reader); nothing in `src` calls `ReadFormAsync` or binds forms; only the antiforgery token store reads forms | repository search |

**Mapped unsafe production routes (the affected surface today):**

| Category | Routes | Authentication |
|---|---|---|
| Public bootstrap | `POST /auth/register`, `POST /auth/email/verify`, `POST /auth/email/resend`, `POST /auth/session` (sign-in) | `AllowAnonymous` (CSRF still required) |
| Authenticated business writes | `DELETE /auth/session` (sign-out), `POST /workspaces`, `POST /workspaces/{w}/contacts`, `PATCH …/contacts/{c}`, `POST …/contacts/{c}/archive`, `POST …/contacts/{c}/restore` | business session |
| Recipient writes | none implemented (A01–A03 later); would share the middleware and options | – |
| Ops writes | none implemented; would share the middleware and options | – |
| Safe methods | every GET/HEAD/OPTIONS/TRACE; no CSRF check, no body read by it | – |
| Webhooks | none (`DisableCsrf` unused) | – |

## 4. Confirmation (isolated local tests; bounded; synthetic)

**Environment:** `TestApiHost` (TestServer) built with `ApiHost.Build` and the real `ApiModuleCatalog.Endpoints`, i.e.
the production middleware and the production `/auth`, Workspaces and Contacts routes; anonymous and test-session
clients; bodies streamed through a byte-counting `HttpContent`. "Bytes consumed" are bytes accepted by the server's
request pipe; **49 152** is the pipe buffer when the server reads nothing. Temporary test classes were used and
deleted; nothing was committed. Two modes: **baseline** (unchanged) and **prototype** (test-host-only
`AntiforgeryOptions.SuppressReadingTokenFromFormBody = true`; production code unchanged).

**OD-T02-18 evidence (preserved, probe route `POST /api/v1/probe/workspaces/{w}/items`):** anonymous form 1 000 × 4 KiB
pairs → all 4 100 000 B read, 403; 7 × 4 000 000 B pairs → all 28 000 028 B read, 403; one 8 MiB value → ≈ 4.24 MB
read, **500**; JSON 8 MiB, form without `Origin`, form over HTTP → nothing read, 403 (T02 design §19).

**SEC-CSRF-01 results (production routes):**

| Case | Baseline | Prototype |
|---|---|---|
| anonymous form 4.1 MB → `POST /workspaces/{w}/contacts` | 403 `CSRF_INVALID`, **4 100 000 B read** | 403, 49 152 (not read) |
| anonymous form → `POST /auth/session` (sign-in) | 403, **all read** | 403, not read |
| anonymous form → `POST /auth/register` | 403, **all read** | 403, not read |
| anonymous form → `POST /auth/email/verify` | 403, **all read** | 403, not read |
| anonymous form → `DELETE /auth/session` (sign-out) | 403, **all read** | 403, not read |
| anonymous form → `POST /workspaces` | 403, **all read** | 403, not read |
| anonymous form, one 8 MiB value → contacts | **500 `INTERNAL_ERROR`**, ≈ 4.23 MB read | **403 `CSRF_INVALID`**, not read |
| anonymous JSON 8 MiB → contacts | 403, not read | 403, not read |
| anonymous form, no `Origin` | 403, not read | 403, not read |
| anonymous form over HTTP | 403, not read | 403, not read |
| session + valid header token, form body → contacts | passes CSRF → endpoint 400 `VALIDATION_FAILED` | same |
| session + valid header token, JSON → contacts | passes CSRF → endpoint 400 `VALIDATION_FAILED` (synthetic invalid body) | same |
| session + **form-field token only** (no header) → contacts | **passes CSRF** → endpoint 400 | **403 `CSRF_INVALID`** |
| session + invalid header token, 4.1 MB form | 403, not read | 403, not read |

**Root cause (confirmed).** The middleware calls `IAntiforgery.IsRequestValidAsync` for every unsafe request with HTTPS
and an allowed `Origin`. The framework's token store looks for the request token in the configured header and,
**when the header is absent and the request has a form content type**, reads and parses the whole form body
(`HttpRequest.ReadFormAsync`) to look for the form field, unless `SuppressReadingTokenFromFormBody` is set. DocRelay
never set it, so any client (anonymous included) can make the API buffer and parse up to the host default
(30 000 000 B) of form data before the 403. A form key or value above the framework's limits (2 048 / 4 194 304)
throws `AntiforgeryValidationException("Unable to read the antiforgery request token from the posted form")` wrapping
`InvalidDataException`, raised inside `CsrfProtectionMiddleware.InvokeAsync` (`ApiSecurity.cs:117`); the global
handler maps it to 500. The order (CSRF before authorization) is accepted and is not the defect; the form fallback is
an unintended framework default that the accepted contract never included.

## 5. Alternatives

| Option | Description | Assessment |
|---|---|---|
| **A1. `SuppressReadingTokenFromFormBody = true` (recommended)** | the supported framework switch (documented in the 10.0.16 reference assembly); the token store reads only the header | smallest change (one option); matches the accepted contract exactly; no ordering, status or bootstrap change for header clients |
| A2. defense in depth: catch `AntiforgeryValidationException` in the middleware → 403 `CSRF_INVALID` | maps any remaining antiforgery read failure to the contract's 403 instead of 500 | complementary; with A1 the form path no longer throws, so it guards future framework or configuration drift; small code (OD-SEC-1) |
| A3. reject form content types in the middleware before antiforgery | a content-type gate | changes observable behaviour beyond CSRF (a status for unsupported media types before CSRF); duplicates endpoint responsibilities; rejected |
| A4. authenticate before CSRF | reorder the pipeline | contradicts ADR-014 :61 and breaks public bootstrap (sign-in, register need CSRF without a session); rejected |
| A5. custom `IAntiforgeryTokenStore` | own header-only store | more code for the same effect as A1; rejected |
| A6. lower form limits | smaller `FormOptions` | still parses before authorization; leaves the 500 path; rejected |

## 6. Proposed remediation (design; not implemented)

1. In `AddDocRelayApi` (`ApiPipeline.cs`), set `options.SuppressReadingTokenFromFormBody = true` in the existing
   `AddAntiforgery` configuration. Nothing else in the configuration changes.
2. (OD-SEC-1, recommended) In `CsrfProtectionMiddleware`, treat an `AntiforgeryValidationException` from
   `IsRequestValidAsync` as an invalid token: 403 `CSRF_INVALID`, nothing logged beyond the existing problem logging (no
   token, no body).
3. `FormFieldName = "__dr_csrf"` becomes inert. Keep it (smallest diff) or remove it to avoid implying support
   (OD-SEC-2; recommendation: remove, with a comment that only the header is supported).
4. No change to `CsrfOptions`, the cookie, the session binding, `Origin`/HTTPS checks, the order, bootstrap endpoints,
   problem codes or localization. No new dependency.

**Compatibility (§9) shows no legitimate client sends the form-field token.**

## 7. Error-contract and behaviour matrix (before → after)

| Category / situation | Accepted behaviour (contract) | Observed (baseline) | Proposed | Body bytes read by the CSRF check | Contract change |
|---|---|---|---|---|---|
| Public bootstrap write, valid header token, JSON | passes CSRF → endpoint | as accepted | unchanged | 0 | no |
| Public bootstrap write, no header, form body | 403 `CSRF_INVALID` | 403 after reading the whole form | 403, nothing read | **0** (was all) | no |
| Authenticated business write, valid header, JSON | passes → authorization → endpoint | as accepted | unchanged | 0 | no |
| Authenticated business write, no header, form body (anonymous or session) | 403 | 403 after reading the form | 403, nothing read | **0** | no |
| Form key/value above framework limits, no header | 403 | **500 `INTERNAL_ERROR`** | 403 `CSRF_INVALID` | **0** | no (corrects an unintended 500) |
| Form-field token only (cookie, no header) | not a supported transport (header required) | **accepted** (passes CSRF) | 403 `CSRF_INVALID` | 0 | no (aligns with the contract; owner acknowledgement, OD-SEC-3) |
| Invalid or malformed header token | 403 | 403, nothing read | unchanged | 0 | no |
| Missing header, JSON | 403 | 403, nothing read | unchanged | 0 | no |
| Missing or foreign `Origin` | 403 | 403, nothing read | unchanged | 0 | no |
| Plain HTTP | 403 | 403, nothing read | unchanged | 0 | no |
| Missing or expired session on an authenticated write | CSRF first (403 if the token is not valid for the current principal), then 401 | as accepted | unchanged | 0 | no |
| Unsupported content type with a valid header | endpoint behaviour (typed JSON binding → 415 by the framework; Contacts' reader → 400) | as accepted | unchanged | the endpoint's own read | no |
| Safe methods | no CSRF check | as accepted | unchanged | 0 | no |
| Recipient / Ops writes | same contract | not implemented | inherit the fix | 0 | no |
| Webhooks (`DisableCsrf`) | signature instead | none exist | unchanged | – | no |

**Precedence:** 429 → 403 `CSRF_INVALID` → 401 → endpoint (415/400/…) is unchanged; the only status changes are the
two rows marked in bold in the "Observed" column (500 → 403; form-field token accepted → 403).

## 8. Security invariants

| # | Invariant | Mechanism | Test |
|---|---|---|---|
| 1 | CSRF validation never parses form bodies | A1 | SEC-1, SEC-2 |
| 2 | an anonymous protected write cannot trigger body parsing before rejection | A1 (CSRF rejects before any read); JSON already unread | SEC-1..3 |
| 3 | public bootstrap keeps CSRF protection | unchanged middleware; header still required | SEC-4, SEC-5 |
| 4 | valid authenticated requests keep working | header path unchanged | SEC-6, existing suites |
| 5 | invalid tokens stay rejected | unchanged | SEC-7 |
| 6 | `Origin` and HTTPS enforcement intact | unchanged, checked before antiforgery | SEC-8, SEC-9 |
| 7 | tenant and recipient authorization unchanged | no change after CSRF | existing authorization suites |
| 8 | malformed or oversized form data cannot cause an antiforgery 500 | A1 (no read) + A2 (exception → 403) | SEC-10, SEC-11 |
| 9 | no token, body or PII in errors or logs | unchanged problem writer; A2 logs nothing new | SEC-12 (log scan) |
| 10 | compatible with T02 SR-m2 | removes the only pre-authentication body read for unsafe routes | SEC-1..3 on every mapped unsafe route |

## 9. Compatibility

| Client | Token transport | Evidence |
|---|---|---|
| Portal browser code (identity, contacts, workspaces) | `X-CSRF-Token` header from `GET /auth/csrf`, kept in memory | `identityApi.ts`, `contactApi.ts`, `workspaceApi.ts` |
| Portal server gateway | forwards only `x-csrf-token` and the two API cookies; **refuses non-JSON bodies with 415 before calling the API** | `identityGateway.ts:39`, `:147`; `identityGateway.test.ts` ("a body that is not JSON … is refused before the API is called") |
| Portal forms | `<form method="post" onSubmit=…>` without an API `action`; submitted by script through the clients above | `SignInForm.tsx:106`, `SignupForm.tsx:117`, `AccountCompletionForm.tsx`, `ContactFormDrawer.tsx:334`, `OnboardingForm.tsx:177` |
| Portal E2E (`e2e`, `e2e-identity`) | header through the portal | `signin.spec.ts`, `identity.spec.ts`, `contacts-support.ts`, … |
| .NET integration tests | header (`CsrfOptions.HeaderName`) via `CreateBrowserClientAsync`; no test uses `__dr_csrf` | `TestApiHost.cs:126–160`; repository search |
| Marketing site | no API mutation (founding forms are mocks) | `docs/marketing`, CLAUDE.md |
| Recipient, Ops, third parties | none exist | – |

The repository search is supported by runtime evidence: the gateway test proves form bodies never reach the API, and
the prototype run proves header clients behave identically. **No legitimate client depends on the form field**, so no
compatibility decision is needed. Residual: a client outside the repository (none is known for the MVP API) would now
get 403 (OD-SEC-3 acknowledges this).

## 10. Failure modes

| Situation | After the remediation |
|---|---|
| Anonymous form body of any size, no header | 403 before any read; Kestrel discards the unread body under its normal limits |
| Client aborts mid-body | the request ends; nothing was read by the CSRF check; no resource held |
| Header present but invalid | 403; body not read (as today) |
| Framework or configuration drift re-enables form reading | SEC-1/SEC-2 fail (body read observed); A2 still maps an exception to 403 |
| Antiforgery key ring unavailable | unchanged behaviour (ADR-015 A8.5: 503 on `/auth/csrf` and sign-in) |

## 11. Acceptance criteria

1. Every mapped unsafe route rejects an anonymous form-encoded request without a header token with 403 `CSRF_INVALID`
   after reading no body bytes beyond the transport buffer.
2. No antiforgery-related 500 for oversized or malformed form data.
3. Header-token requests (bootstrap and authenticated) behave exactly as before; all existing CSRF, identity,
   contacts, workspaces and portal suites pass unchanged.
4. A form-field-only token is rejected with 403.
5. `Origin`, HTTPS, invalid-token and order behaviour unchanged.
6. TR/EN problem responses unchanged.
7. No token, body or PII in logs or problem bodies.

## 12. Test-first matrix (permanent tests to be written only after design approval)

Bounded, deterministic; integration tests on `TestApiHost` with the production pipeline and a byte-counting request
body; no volume testing.

| Id | Scenario | Expected | Negative control |
|---|---|---|---|
| SEC-1 | anonymous form (4 MiB, many pairs) to **every** mapped unsafe route, allowed `Origin`, HTTPS | 403 `CSRF_INVALID`; bytes read ≤ transport buffer | **principal control: restore the form-body fallback (`SuppressReadingTokenFromFormBody = false`) → the full body is read and the test fails** |
| SEC-2 | session cookie, no header, form body | 403; body not read | same principal control |
| SEC-3 | anonymous JSON (8 MiB) | 403; not read | – (unchanged path; guards against a future content-type-specific read) |
| SEC-4 | public sign-in and registration with a valid header token (JSON) | unchanged success/validation outcomes (existing identity tests) | the header check removed → existing CSRF tests fail |
| SEC-5 | email verification and resend with a valid header (JSON); password reset when it exists (not implemented today) | unchanged | – |
| SEC-6 | authenticated business writes (contacts, workspaces, sign-out) with a valid header | unchanged | – |
| SEC-7 | invalid, malformed, missing header token (JSON and form) | 403; not read | token validation bypassed → accepted |
| SEC-8 | missing, foreign, list-valued `Origin` | 403; not read | `Origin` check removed |
| SEC-9 | plain HTTP | 403; not read | HTTPS check removed |
| SEC-10 | form key/value beyond the framework limits, no header | 403, never 500 | fallback restored (→ 500); A2 removed with the fallback restored (→ 500) |
| SEC-11 | form-field-only token (cookie + `__dr_csrf` body field, no header) | 403 | fallback restored → accepted |
| SEC-12 | log capture for SEC-1, SEC-10, SEC-11 | no token, body content or form values in logs | a log statement that echoes the token |
| SEC-13 | client aborts during an anonymous form upload | request ends; no exception logged as 500; no resource left (no reservation exists in this pipeline) | – |
| SEC-14 | TR and EN `Accept-Language` on SEC-1 and SEC-11 | localized `CSRF_INVALID` titles | – |
| SEC-15 | recipient session writes and Ops routes | not applicable today (no routes); the same tests are an obligation of A01–A03 and the Ops stories | – |
| REG | existing suites: `ApiPipelineTests` CSRF cases, `IdentityHttpTests`, `BusinessSessionTests`, `ContactApiTests`, `ContactHardeningTests`, workspace tests, portal gateway and E2E | all pass unchanged | – |

## 13. Relationship to T02 (SR-m2)

The fix removes the only pre-authentication body read on unsafe routes. After it is merged and verified, T02-T01 can
claim SR-m2 #1, #2 and #7 for its unsafe routes (T02 design §19 condition). T02 remains suspended until this package
is implemented, reviewed, merged and verified (owner instruction).

## 14. ADR and contract

No ADR or API contract amendment is required: ADR-014 and API §2 already specify the header as the token transport.
Optional clarification (OD-SEC-4): add one sentence to ADR-014's CSRF section, "the token is read from the header only;
form-body token transport is not supported", recorded with the implementation.

## 15. Implementation plan (after approval) and effort

One PR on this branch: the option (and A2 if approved), the SEC-1..SEC-14 tests written first (failing on the current
code where the invariant is new), negative controls on fresh builds, full backend and portal verification, independent
code and security reviews, automatic CI. Estimate: 6–10 h.

## 16. Open owner decisions

| Id | Decision | Recommendation |
|---|---|---|
| OD-SEC-1 | include A2 (antiforgery exception → 403) as defense in depth | approve |
| OD-SEC-2 | remove the inert `FormFieldName` setting | approve (remove) |
| OD-SEC-3 | acknowledge the two behaviour changes (oversized form 500 → 403; form-field-only token → 403) as contract-conforming | acknowledge |
| OD-SEC-4 | add the one-sentence clarification to ADR-014 with the implementation | approve |

## 17. Architect review

Pending (`architect-reviewer`, Opus).
