# Portal routes and route guards (F05-T02)

Scope: `apps/portal` application shells and server-side guards. Product screens (BUS/REC/ADM),
login (AUTH-01) and the identity, membership, recipient-access and platform back ends belong to
later stories. F05-T03 owns the translation catalog, locale negotiation and switching, error
boundaries and the remaining accessibility integration.

## Route map
Locale prefixes `/tr` and `/en` (owner decision). Any other first segment is a 404
(`dynamicParams = false`). The layout follows SAD §5 (`app/[locale]/(business|recipient|platform)`);
UX route paths are unchanged below the prefix.

| Route | Shell | Guard | Notes |
|---|---|---|---|
| `/` | scaffold | none | Development page until F05-T03 adds locale negotiation |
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

## Known limitations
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

## Tests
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
