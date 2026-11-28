# MKT-01 — Bilingual marketing site: evidence

- **Branch:** `task/MKT-01-marketing`, based on `main` @ 2d03f9d (F01 merged). Draft PR only.
- **Track:** marketing workstream (`docs/backlog/marketing_stories.csv`). Not recorded in
  `docs/backlog/progress.json`; MKT-01 is tracked separately from the 71-story product backlog.
- **Toolchain:** macOS arm64, Node v26.13.1, pnpm 9.15.9, Next.js 16.4.6, Playwright 1.65.1
  (Chrome for Testing 159, headless shell). All data synthetic; no credentials, no network calls
  from the form, no deployment.

## Scope delivered
| Page | TR | EN |
|---|---|---|
| Home | `/tr` | `/en` |
| Features | `/tr/ozellikler` | `/en/features` |
| How it works | `/tr/nasil-calisir` | `/en/how-it-works` |
| Use cases | `/tr/kullanim-alanlari` | `/en/use-cases` |
| Security | `/tr/guvenlik` | `/en/security` |
| Early access | `/tr/erken-erisim` | `/en/early-access` |

Also: `/` bilingual language chooser (hreflang `x-default`), translated global 404, `robots.txt`
(disallow all), `sitemap.xml` (12 URLs with alternates), per-locale OG image placeholder
(`/{locale}/og-image`), favicon.

## Acceptance criteria (MARKETING_PRD / MKT-01)
| Criterion | Evidence |
|---|---|
| TR/EN routes, no untranslated UI strings | `content/en.ts` defines the shape; `tr.ts` is typed against it. `test/unit/content.test.ts`: identical key structure, no empty strings, no copied EN prose in TR, Turkish characters present. |
| Responsive 320/390/768/1200/1440 | `e2e/smoke.spec.ts` "no horizontal overflow" × 5 widths × 12 pages; 1199/1200 nav breakpoint test; screenshots below. |
| Keyboard, semantic headings, visible focus, WCAG 2.2 AA target | axe-core 4.14.1 (`wcag2a/aa`, `wcag21a/aa`, `wcag22aa`, `best-practice`) on 14 URLs × 2 widths: 0 violations. Skip link, mobile menu (Escape + focus return; closes when focus leaves, WCAG 2.4.11), FAQ via keyboard, error-summary focus and links. Post-build test: exactly one `h1`, `main`/`header`/`footer` on every page. |
| Canonical, hreflang, sitemap, robots, OG, per-page metadata | `test/unit/seo.test.ts` (6) and `test/app.test.mjs` (12 per-page checks on built HTML: lang, canonical, `tr`/`en`/`x-default`, `og:locale`, localized `og:image:alt`, description). |
| Preview non-indexed | `INDEXING_APPROVED = false`; `<meta name="robots" content="noindex, nofollow">` + `X-Robots-Tag` on every response, 404s included (e2e) + `robots.txt` `Disallow: /`. |
| No unsupported social proof, false security claims, fake stats, unapproved prices | 9 forbidden-pattern tests over every TR/EN string (prices/currencies, 399/499/$19/$24, ISO/SOC2, "GDPR/KVKK compliant", testimonials/customer counts, numeric stats/percentages, uptime, IBAN/deposit/checkout, guarantee language). Features and security items carry a visible "Planned for first beta" chip; Security page has a "What we do not claim" section. |
| No payment, deposit or live third-party form | No checkout/payment UI. CSP `form-action 'none'`, `connect-src 'self'`, no third-party origins; post-build test asserts no external script, iframe or `paddle\|stripe\|iyzico`. |
| Mock form, no false success | `lib/early-access.ts` `submitPreview()` never touches the network (unit test stubs `fetch` to throw). e2e: zero network requests during submit, nothing in local/session storage or cookies, success text "nothing was submitted … not sent or stored", fields cleared. Consent optional and unticked. Honeypot. |
| Approved tokens and Inter | Colours only via `var(--dr-*)`, `dr-*` utilities or `tokens.json`; `test/unit/tokens-only.test.ts` fails on any literal hex/rgb/hsl in app source. Inter self-hosted by `next/font` (latin + latin-ext). |

## Commands and results (final run)
```
pnpm install --frozen-lockfile                 → exit 0
CI=true pnpm verify                            → exit 0
  lint: marketing OK, portal OK
  typecheck: marketing OK, portal OK
  build: marketing OK (20 static routes), portal OK
  test: design-tokens 5/5, portal 2/2, marketing 55/55
        (unit 34: routes 4, early-access 9, content 14, seo 6, tokens-only 1;
         post-build 21: headers/CSP 2, pre-render/404 2, per-page 12, form, third-party,
         robots/sitemap, chooser, token CSS)
pnpm --filter @docrelay/marketing exec playwright test   → 47 passed, 0 failed
python3 scripts/check_repo_hygiene.py          → passed
python3 scripts/check_commercial_readiness.py check-leads → BLOCKED (2/2 lead gates pending), as expected
```

## Mutation checks (all reverted)
| Injected change | Result |
|---|---|
| Hero status copy → "Founding price $19/month." | 2 content tests failed (currency, speculative price) |
| `submitPreview()` calls `fetch("/api/leads", { method: "POST" })` | "preview submission never sends or stores data" failed |
| `#ff0000` added to `components/Layout.tsx` | tokens-only test failed |
| Post-build test before the OG fix | caught missing `og:image` on all 10 sub-pages (real bug, fixed) |

## Independent review
A reviewer subagent read the uncommitted diff (read-only) and reported 0 critical, 3 important and
9 minor findings. Fixed: global 404 untranslated/no `lang`; open mobile menu could obscure focus;
"scoped" mistranslated as *kapsamlı*; other Turkish wording; present-tense security claims on Home;
unsubscribe/consent wording; duplicate live-region announcements; duplicate heading; English-only OG
alt; hand-copied hex values (now from `tokens.json`, guarded by a test). Not changed, listed as owner
decisions: CSP `script-src 'unsafe-inline'` and `MARKETING_SITE_URL` default.

## Screenshots
39 full-page PNGs: all 13 pages at 390 and 1440 px; TR/EN home and EN early access at 320, 768 and
1200 px; plus mobile-menu-open, form-errors, form-preview-result and skip-link-focus states.
Captured with `SCREENSHOTS=1 pnpm --filter @docrelay/marketing exec playwright test e2e/screenshots.spec.ts`.

**Not committed:** `scripts/check_repo_hygiene.py` blocks images outside `apps/*/public/` and
`tests/fixtures/synthetic/`, and this story does not weaken that guard. The files are kept locally in
the gitignored `docs/evidence/MKT-01/screenshots/`, and their SHA-256 hashes are committed in
`docs/evidence/MKT-01/screenshots.sha256`. Owner decision: allowlist a reviewed evidence-image path, or
attach the images to the PR manually. Full-page captures show the sticky header partway down the page
when the capture began scrolled; this is a capture artifact, not a layout bug.

## Not run, and why
- Lighthouse: not installed; axe and Playwright cover the accessibility and SEO structure. Run it on
  the preview deployment once one exists.
- Real devices, VoiceOver/NVDA and Safari/Firefox: Chromium only. Required before public release (UI_Design_System §07).
- E2E in CI: not added. CI needs a Playwright browser install step, which is a CI/owner decision.
- Impeccable / Figma MCP: not available in this session. The existing Figma frames are product UI, not marketing.

## Deviations and decisions to record
- Marketing type scale (display ≤ 3.75rem, h1, h2, lead) extends the app scale (display 32px) for
  landing-page hierarchy. Inter, weights and rem units unchanged; colour tokens unchanged.
- Navy bands reuse the approved **dark** semantic tokens (`data-theme="dark"`) for text, links and focus on Midnight Navy.
- New devDependencies: `@playwright/test` 1.65.1 (Apache-2.0) and `axe-core` 4.14.1 (MPL-2.0, already
  in the lockfile transitively). See `docs/development/FRONTEND_LICENSES.md`.
- `experimental.globalNotFound` is enabled: the documented Next.js 16 mechanism for apps with multiple root layouts.
- The build downloads Inter from Google Fonts at **build** time; visitors never contact Google.
