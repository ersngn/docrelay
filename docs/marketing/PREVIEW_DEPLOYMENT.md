# Marketing preview: deployment requirements (MKT-01)

**Status:** requirements only. **No deployment, hosted preview or public launch is authorized** by
MKT-01. A hosted preview needs a separate owner decision; a public launch needs every blocker below
to be resolved in reviewed changes.

## Configuration
| Variable | Local / CI | Hosted preview | Purpose |
|---|---|---|---|
| `MARKETING_SITE_URL` | optional (defaults to `http://localhost:3001`) | **required**: an `https://` origin that is not localhost, loopback, `*.localhost` or `*.local` | Absolute base for canonical, hreflang, sitemap and OG URLs. |
| `MARKETING_HOSTED` | unset | `1` on hosts that do not set `VERCEL=1`, `NETLIFY=true` or `CF_PAGES=1` | Marks the build as hosted so the preflight runs. |
| `MARKETING_PUBLIC_LAUNCH` | unset | unset | Any value other than `0` is always rejected until the launch blockers are cleared. |

Template: `apps/marketing/.env.example` (no values). Never commit a real `.env`.

### Preflight
`apps/marketing/lib/deploy-preflight.mjs` runs from `next.config.mjs` before `next dev`,
`next build` and `next start`. On a hosted environment it fails the build when
`MARKETING_SITE_URL` is missing, invalid, not https, or local. Local development and CI are not
hosted and need no configuration. It always refuses `MARKETING_PUBLIC_LAUNCH`. Tests:
`apps/marketing/test/unit/deploy-preflight.test.ts`.

## Indexing
Indexing stays disabled through three independent layers:
- `INDEXING_APPROVED = false` in `lib/seo.ts`, which produces `noindex, nofollow` meta tags;
- an `X-Robots-Tag: noindex, nofollow` header on every response;
- `robots.txt` with `Disallow: /`.

Changing any of them needs explicit owner approval and a reviewed PR.

## Access protection for any hosted preview
A hosted preview must not be publicly reachable. Indexing headers do not stop people or link
previews from opening it. Use the host's access control and do not rely on obscurity:
- platform deployment protection (for example SSO or password protection on preview deployments), or
- HTTP basic authentication or an IP allowlist at the edge.

Do not use public tunnels to localhost. Do not share preview URLs in public channels. Keep the
preview free of real personal data: the early-access form is mock-only and sends nothing.

## Content Security Policy
`next.config.mjs` sends a strict CSP:
- no third-party origins;
- `form-action 'none'`, `frame-ancestors 'none'`, `object-src 'none'` and `connect-src 'self'`.

The pages are statically generated, so the CSP allows `script-src 'unsafe-inline'` (and
`style-src 'unsafe-inline'`) for the inline bootstrap that Next.js emits.

**This is acceptable only for the access-protected preview, and it is a production security blocker.**
Before a public launch, replace it with a reviewed strategy:
- per-request nonces, which needs dynamic rendering or middleware;
- build-time script hashes; or
- an equivalent approach that removes `'unsafe-inline'` from `script-src`.

Add HSTS at the hosting layer at the same time. Do not loosen any other directive without review.

## Public-launch blockers (all open)
1. Owner approval for public indexing. Trade name and domain clearance. Final OG artwork.
2. CSP `'unsafe-inline'` replaced (see above). HSTS configured.
3. Privacy notice, data controller details, processor, retention and consent storage reviewed, and
   `check_commercial_readiness.py check-leads` gates approved. Until then the form stays mock-only.
4. A security contact and a disclosure process published.
5. Lighthouse, real-device, screen-reader (VoiceOver/NVDA) and Safari/Firefox checks.
6. Owner or legal review of the policy wording (for example AI-training and retention statements,
   which are written as planned policies).
