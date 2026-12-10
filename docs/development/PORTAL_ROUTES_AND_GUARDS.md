# Portal routes, guards, i18n and error handling (F05-T02, F05-T03)

Scope: `apps/portal` application shells and server-side guards. Product screens (BUS/REC/ADM),
login (AUTH-01) and the identity, membership, recipient-access and platform back ends belong to
later stories. F05-T03 added the translation catalog, locale negotiation and switching, formatting,
error boundaries and the portal browser/accessibility suite (sections below).

## Route map
Locale prefixes `/tr` and `/en` (owner decision). Any other first segment is a 404
(`dynamicParams = false`). The layout follows SAD §5 (`app/[locale]/(business|recipient|platform)`);
UX route paths are unchanged below the prefix.

| Route | Shell | Guard | Notes |
|---|---|---|---|
| `/` | none | none | `proxy.ts` negotiates the locale and answers 307 → `/tr` or `/en` (see Locale negotiation) |
| `/{locale}` | `PortalFrame` | none | Portal entry; states honestly that sign-in (AUTH-01) is not available yet |
| `/{locale}/w/{workspaceId}/…` | `BusinessShell` (`AppShell` + `SideNav`) | `requireWorkspaceAccess` | `workspaceId` must be a UUID (OpenAPI `WorkspaceId`); it is a selector, never authority |
| `/{locale}/r/{token}` | `RecipientShell` (neutral) | none: fails closed | REC-01 bootstrap. The token is not read on GET; the exchange (POST) is A02 |
| `/{locale}/r/request` (and any future token-free `/r/…` route in the `(session)` group) | `RecipientShell` | `requireRecipientAccess` | Token-free area after the exchange; organisation name only after the grant is verified |
| `/{locale}/ops/…` | `OpsFrame` (`OpsShell`) | `requireOpsAccess` | Separate platform context; metadata only |

Guarded areas send `Cache-Control: no-store`, render dynamically, and inherit `X-Robots-Tag: noindex`,
`X-Frame-Options: DENY` and `Referrer-Policy: no-referrer`.

## Guard model (`apps/portal/lib/guards`)
- **Three contexts, three ports:**
  - `BusinessIdentityPort` (businessCookie)
  - `RecipientAccessPort` (recipientCookie)
  - `OpsSessionPort` (platformCookie)

  Each decision function receives only its own port. A business session therefore never grants
  recipient or ops access.
- **Port results:** `ok` (verified), `none` (verified absence) or `unavailable` (cannot verify). A
  throwing or malformed port counts as `unavailable`. **Default deny.**
- **Layouts and pages both call the request-cached `require…` functions.** App Router renders them in
  parallel, so a layout check alone would not stop a page from loading data.
- **Port values are validated, not trusted by status alone.**
  - Membership needs a string ID and name and a known role.
  - A recipient grant needs a string organisation name.
  - Ops needs `mfa === true` and an array of permissions.
  - Only the fields a shell needs are passed on to client components.
- **Ops always needs `ops.session`.** A page permission is required in addition to it.
- **Navigation filtering is presentation only.** It uses the UX role column: Billing for
  Owner/Admin, Data & retention for Owner. Every page and API call still authorizes.

### Decision matrix
| Context | Input | Decision | Rendered |
|---|---|---|---|
| Business | `workspaceId` not a UUID | not-found | 404 (no port called) |
| Business | no session / expired | unauthenticated | "Your session has ended" (no nav, no data) |
| Business | session, not a member / unknown workspace | not-found | 404, indistinguishable from unknown |
| Business | membership answer for another workspace | not-found | 404 |
| Business | member (any role) | allowed | Shell + role-filtered nav + verified workspace name |
| Business | port unavailable or throws | unavailable | "Access can't be verified right now" |
| Recipient | valid scoped grant | allowed | Shell + organisation name |
| Recipient | no / expired / revoked grant | expired | "This link has expired …" (no organisation) |
| Recipient | port unavailable | unavailable | Neutral, data-free message |
| Ops | session + MFA + `ops.session` | allowed | Ops shell |
| Ops | session without MFA or permission | forbidden | "You can't access this operations area" |
| Ops | no session | unauthenticated | "Operations session required" |
| Ops | port unavailable | unavailable | Data-free message |

Until the back ends exist, the production ports are **unconfigured**, so every guarded route answers
`unavailable`. There is no environment switch, development identity or fixture adapter. Allowed
scenarios are proven only by `apps/portal/test/guards.test.ts` with injected test ports.

## Identity integration seam (later stories)
Implement the three ports server-side in the BFF by forwarding the same-origin cookie:

| Port method | Contract | Mapping |
|---|---|---|
| `business.currentSession` | `GET /api/v1/me` (`getProfile`) | 200 → ok, 401 → none |
| `business.workspaceMembership` | `GET /api/v1/workspaces/{id}` (`getWorkspace`, `WorkspaceView.role`) | 200 → ok, 404 → none |
| `recipient.currentGrant` | `GET /api/v1/recipient/collection` | 200 → ok, 401/404 → none |
| `ops.currentOperator` | platform session (`platformCookie`, `ops.*` permissions, MFA) | contract to be confirmed by the Platform story |

Any other status, timeout or transport error must be `unavailable`. When AUTH-01 exists, the
business `unauthenticated` state may redirect to `/{locale}/login`. If the response status must be
401/403, that needs a decision on Next.js auth interrupts; today denied states render with HTTP 200
and carry no data.

## Recipient token handling: verified evidence (PR #14 review, `next start` production build)
Measured with a synthetic 26-character token on `/tr/r/{token}`:

| Where | Token present? | Detail |
|---|---|---|
| Visible markup (outside scripts) | **no** | 0 occurrences |
| Any attribute (`href`, `src`, `action`, `data-*` …) | **no** | 0 occurrences; asserted in `test/routes.test.mjs` |
| HTML response headers | **no** | `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, `X-Robots-Tag: noindex` |
| Inline `<script>` RSC payload in the HTML | **yes, 2×** | Written by Next.js itself: the dynamic segment key in the router state tree (`{"n":"token","t":"d","k":"…"}`) and the canonical URL segments (`"c":["","tr","r","…"]`) |
| RSC (client-navigation) response | **yes, 1×** | The same router segment key |
| RSC 307 redirect `Location` header | **yes** | Next 16 redirects `RSC: 1` requests to the same path with `?_rsc`; this echoes the requested URL |
| `next start` server log | **no** | 0 occurrences |
| Application logs and telemetry | **no** | The portal code has no `console`, `fetch`, beacons, analytics or env reads; the page reads only `locale`, never `token` |
| Outgoing navigation / referrer | **no** | No link carries it; `Referrer-Policy: no-referrer` |

So the token is **not absent from the entire response**. Next.js embeds route params in its own router payload, which only restates the URL the browser already holds. The application never copies it into links, navigation, logs or telemetry.
- **A02 (exchange):** POST the secret, set the scoped cookie, then replace the URL with the token-free `/r/request` (`history.replaceState` / redirect), so the token leaves the address bar and history.
- **Tracked dependency:** reverse-proxy, CDN, APM and access logs must redact `/r/*` paths (SAD §07 "initial path scrubbed from proxy/APM").
- **Tracked dependency (C01-T02, security review Minor-2):** the contacts search term travels in the gateway's GET query
  string, because the published contract puts `search` in the query (`/api/v1/workspaces/{id}/contacts?search=…`). It
  can hold a name or an email address. The API logs route templates only (C01 D12), and the portal logs no URLs.
  Reverse-proxy, CDN, APM and access logs must therefore drop or redact the `search` query parameter on
  `/api/v1/workspaces/*/contacts` (SAD §12 "no PII in telemetry"). Moving search out of the query string would need a
  contract change and an ADR.

## Known limitations
- **Theme selection is an open decision** (UI_Design_System §Open decisions). The portal renders light
  tokens. The e2e suite proves dark rendering by setting `<html data-theme="dark">`, as Storybook does.
- **Allowed shells in the portal browser suite.** Production ports deny, so the e2e suite sees only
  fail-closed, 404 and error states. The language switch inside the allowed AppShell/OpsShell/RecipientShell
  headers is covered by type-level wiring and the same component's tests, not by a rendered allowed shell.
  Drawer focus trap/restore remain covered by `packages/ui/visual/shell.spec.ts`.
- **Assistive technology.** Automated axe and keyboard checks only. Real VoiceOver/NVDA runs have not
  been done; axe success is not screen-reader proof.
- **For A02 (recipient exchange):** `recipientCookie` must cover both locale prefixes, or a language switch
  ends the recipient session (fail closed). GET on `/r/{token}` must stay side-effect free, because
  "Reload page" re-issues it.
- **Account language preference (FR-005)** is not implemented (Identity). When it exists, it can slot in
  before the cookie in `negotiateLocale`.
- **Stale shell after mid-session revocation.** On client-side navigation, Next can keep a persistent
  layout's earlier render. After a revocation the old shell chrome may stay around the page's own
  denial (or 404) until a full load. No new data is served, because pages re-check. The Identity
  integration should force a full reload on a 401/403 from the BFF.
- **No `server-only` marker yet.** `lib/guards/server.ts` and `ports.ts` lack an `import "server-only"`
  marker, which needs approval of the `server-only` package. Until then, client components must not
  import them.
- **Recipient token in proxy logs.** The token is in the GET path, so reverse-proxy and access logs
  must scrub `/r/*` (A02 / ops configuration).
- **HTTP status of denied states.** They render with HTTP 200 (`no-store`, `noindex`). Experimental Next.js
  auth interrupts (401/403) are not used without approval. The Identity integration decides between a
  redirect to AUTH-01 and status codes.
- **Placeholder navigation.** Business and ops navigation destinations (dashboard, collections, billing,
  ops/workspaces …) are placeholders. Their pages arrive with their own stories; following them today
  reaches the guarded layout and then a 404 for the missing page.
- **Independent boundaries.** Platform permissions and recipient authorization stay separate
  server-side boundaries. Neither is inferred from a business session, and the API remains
  authoritative for every resource.
- **No new dependencies.** `server-only` included; each needs a separate approval.

## Translation catalog (F05-T03)
- **One catalog:** `lib/i18n/messages/{common,shell,access,errors}.ts`. Each namespace holds `tr` and `en`
  with one TypeScript type taken from `en`, so a missing or extra key is a compile error.
  `getMessages(locale)` composes them for Server Components. The F05-T02 interim `shell-copy.ts` strings
  moved in unchanged.
- **Runtime checks (`test/i18n.test.ts`):**
  - identical key sets
  - non-empty, trimmed values with no placeholder markers
  - TR ≠ EN, except the brand
  - matching `{var}` placeholders
  - Turkish characters preserved
- **Browser payload:** Client Components never import the aggregated catalog. `BusinessShell` and
  `OpsFrame` get their labels as props from the server layout. Only the small `common` and `errors`
  namespaces, needed by client error boundaries, are imported directly. A test enforces this.
- **Customer content:** business-authored text never passes through the catalog and is never translated.

## Locale negotiation and switching (F05-T03)
- **Explicit URL locale is authoritative.** `/tr/…` and `/en/…` are never negotiated or rewritten.
- **`/` only:** a valid `dr_locale` preference cookie, then a supported `Accept-Language` (q-ordered, RFC 9110
  q ∈ 0..1), then `en`, the approved public default (API_Specification conventions). The answer is a 307
  to one of two fixed paths, with `Cache-Control: no-store` and `Vary: Accept-Language, Cookie`. No query
  or request value is echoed.
- **Unsupported locales stay 404.** `/de/…` is never redirected to a valid locale.
  - Unmatched URLs get the bilingual `app/global-not-found.tsx`.
  - For `/{x}/(w|r|ops)/…`, the proxy *rewrites* (the URL is unchanged) to a path with no route, so the
    same bilingual page renders. Without this, the `[locale]` root layout's `notFound()` falls to Next's
    unstyled default without `lang`.
  - Every layout and page also validates the param itself (`localeParam`), because segments render in
    parallel.
- **Proxy scope:** registered only for `/` and `/:locale/(w|r|ops)/…`. It never touches `_next` assets, and
  it is never an authorization boundary.
  - Constraint for a future same-origin BFF: a route shaped `/{x}/(w|r|ops)/…` (e.g. `/api/w/…`) would be
    rewritten to the 404. That fails closed, but such BFF routes must use another shape or be excluded
    from the matcher.
- **Switching (`components/LocaleSwitch.tsx`):** a button, not a link, labelled with the other language's
  endonym and `lang`.
  - On activation it writes `dr_locale` (`Path=/; SameSite=Lax; Max-Age=1y`, `Secure` on https).
  - It then loads the same path, query and hash under the other prefix. The destination re-runs every
    guard, so switching grants nothing and changes no tenant, billing, currency or session state.
  - No route data (workspace id, token) is written into the markup or prefetched.
  - It is offered only for exact known shapes: the entry page, `/w/…`, `/ops/…` and the allow-listed
    token-free `/r/{route}`.
  - It is never offered on `/r/{token}`, deeper `/r/` paths, unknown areas or paths with empty segments.
  - Query and hash are kept for business and ops, and dropped on recipient routes.
  - It does nothing before hydration (no-JS fallback would need route data in markup).
- **Formatting (`lib/i18n/format.ts`, `Intl`):**
  - Date-only `YYYY-MM-DD` is formatted in UTC, so it never shifts. Example: TR `30.11.2026`, EN `Nov 30, 2026`.
  - Instants need an explicit IANA zone; date-times show the zone.
  - Numbers and percentages are locale-aware.
  - Money takes integer minor units, and an explicit ISO 4217 currency from domain data. It is exact via
    decimal strings, and the currency is never inferred from the UI language.

## Error boundaries (F05-T03)
| File | Catches | Renders |
|---|---|---|
| `app/[locale]/(business)/w/[workspaceId]/error.tsx` | business page errors | recovery panel inside the verified shell |
| `app/[locale]/(platform)/ops/error.tsx` | ops page errors | recovery panel inside the ops shell |
| `app/[locale]/(recipient)/r/(session)/error.tsx` | recipient session page errors | recovery panel inside the recipient shell |
| `app/[locale]/error.tsx` | surface layout errors and anything else below the locale | neutral `PortalFrame` (recipient: neutral pre-auth frame), no navigation or data |
| `app/global-error.tsx` | root layout errors | own document, same recovery panel |
| `app/[locale]/not-found.tsx` | `notFound()` (malformed ids, unknown and non-member workspaces) | one indistinguishable localized 404, no retry |
| `app/global-not-found.tsx` | unmatched URLs, unsupported locales | bilingual 404 |

- **Recovery panel (`ErrorRecovery`):**
  - localized `role="alert"`; focus moves to the heading
  - "Try again" calls Next 16.4 `retry()`, which re-fetches and re-renders. `reset()` only clears client
    state and would re-render stale server output.
  - "Reload page" is a full reload for persistent failures; neither promises success
  - never renders the thrown value, its message or digest, and the application never logs it. The
    framework still may: React/Next print client-thrown errors with their real message to the browser
    console, and `next start` prints server errors with their message.
- **Expected vs unexpected:** expected outcomes are rendered states and never reach these boundaries. Denials render `AccessState`
  (HTTP 200, documented below), and not-found renders the 404. Runtime exceptions reach the boundaries.
- **Next.js behaviour:**
  - A `notFound()` thrown by a guard before streaming yields HTTP 404 with an empty HTML shell; the
    localized 404 then renders in the browser.
  - No `loading.tsx` is added to guarded segments: a Suspense boundary there would turn page-level 404s
    into HTTP 200.
- **Server error logs:** `next start` prints uncaught server errors with their message (not the URL).
  Application errors must therefore never carry tokens, ids or personal data in their messages.

## Tests
- `apps/portal/test/i18n.test.ts`, `proxy.test.ts`, `boundaries.test.ts` (F05-T03): catalog parity,
  negotiation, switching, formatting, the bundle guard, the proxy, and locale params.
- `apps/portal/e2e/*.spec.ts` (F05-T03; build with `DOCRELAY_PORTAL_E2E_FIXTURES=1`, run with `pnpm test:e2e`):
  - every portal page state × 320/390/768/1440 × light/dark × TR/EN: axe and no horizontal overflow
  - 44 px targets at 320/390, 200 % text reflow at 320/768, reduced motion
  - landmarks and heading outline
  - skip link and Tab/Shift+Tab focus order with a visible indicator
  - negotiation and keyboard switching on business, recipient and ops routes
  - error boundaries (alert, focus, no leak, `retry()` re-fetch, reload), localized 404s and denials in both languages
  - The `e2e-fixtures/error` route exists only in fixture builds; `routes.test.mjs` asserts it is a 404
    otherwise.
- `apps/portal/test/guards.test.ts`: decision matrix, context separation, production ports deny
  even with `DOCRELAY_AUTH_FIXTURES=1`, navigation by role.
- `apps/portal/test/routes.test.mjs` (after `next build`, against `next start`):
  - `lang` per locale; 404 for unknown locales and malformed IDs
  - fail-closed pages with a single h1, no nav and no ID echo
  - the recipient token is never in links
  - ops has no tenant links
  - `no-store` and `noindex` headers
- `packages/ui`:
  - shell Storybook tests (landmarks, skip link, `aria-current`, recipient pre-auth, ops marker)
  - `visual/shell.spec.ts` (drawer at 390/320, rail at 768, sidebar at 1440)
  - Matrix stories in the visual suite
