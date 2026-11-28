# MKT-01 — Bilingual marketing site: evidence

- **Branch / PR:** `task/MKT-01-marketing`, draft PR #6. Based on `main` @ 2d03f9d. `main` has since
  moved (F02, PR #5) without touching `.github`, `apps`, root `package.json` or the lockfile.
- **Verified commit:** 74788e5. GitHub Actions run 46199803419: all 4 jobs passed. The commit after it
  only updates this evidence file.
- **Track:** marketing workstream (`docs/backlog/marketing_stories.csv`). Not recorded in
  `docs/backlog/progress.json`; MKT-01 is tracked separately from the 71-story product backlog.
- **Toolchain:** macOS arm64 locally and `ubuntu-24.04` in CI. Node v26.13.1, pnpm 9.15.9, Next.js
  16.4.6, Playwright 1.65.1 (Chromium 159). All data synthetic. No credentials, no network calls from
  the form, no deployment.
- **Owner review of PR #6 (2026-11-29):** architecture, routes, design direction, tokens, Playwright,
  axe-core, self-hosted Inter and `globalNotFound` approved. The requested final changes are below.

## Scope delivered
| Page | TR | EN |
|---|---|---|
| Home | `/tr` | `/en` |
| Features | `/tr/ozellikler` | `/en/features` |
| How it works | `/tr/nasil-calisir` | `/en/how-it-works` |
| Use cases | `/tr/kullanim-alanlari` | `/en/use-cases` |
| Security | `/tr/guvenlik` | `/en/security` |
| Early access (form preview) | `/tr/erken-erisim` | `/en/early-access` |

Also included:
- `/` bilingual language chooser (hreflang `x-default`) and a translated global 404;
- `robots.txt` (disallow all) and `sitemap.xml` (12 URLs with alternates);
- a per-locale OG image placeholder (`/{locale}/og-image`) and a favicon.

## Final changes requested in the owner review
| Request | Implementation |
|---|---|
| 1. Browser E2E in CI | `.github/workflows/ci.yml` job `marketing-e2e`, isolated from the backend and database jobs:<br>• no services or secrets; installs Chromium plus system deps with `playwright install --with-deps chromium`, at the version pinned in the lockfile<br>• builds the production app and runs all smoke, accessibility and responsive tests<br>• uploads synthetic screenshots as a 14-day artifact; on failure, uploads the HTML report and traces as a 7-day artifact |
| 2. Hygiene policy kept | Image rules unchanged. Screenshot hashes in `docs/evidence/MKT-01/screenshots.sha256`; review images come from the CI artifact (below). |
| 3. Preview and policy wording | • AI training: EN "We do not plan to use customer documents to train AI models." / TR "Müşteri belgelerini yapay zekâ modellerinin eğitimi için kullanmayı planlamıyoruz."<br>• All six security principles, the Home security points, How-it-works step 3, the reminder text and the activity-history feature are now worded as planned or designed behaviour.<br>• CTAs read "Preview the early-access form" / "Erken erişim formunu önizle"; the submit button is "Check my entry (preview, nothing is sent)".<br>• The Founding block states "The list is not open yet. This preview shows the planned form; nothing is collected." The approved founding heading, body and disclaimer are kept verbatim.<br>• FAQ, use-case closing text, page description and benefits heading no longer imply an open list.<br>• Contract tests: `content.test.ts` (3 new) and `app.test.mjs`. |
| 4. Deployment configuration | `lib/deploy-preflight.mjs`, loaded by `next.config.mjs`:<br>• hosted builds (`VERCEL`, `NETLIFY`, `CF_PAGES` or `MARKETING_HOSTED=1`) fail without an https, non-local `MARKETING_SITE_URL`<br>• `MARKETING_PUBLIC_LAUNCH` is always refused<br>• local and CI builds are unaffected<br>Docs: `docs/marketing/PREVIEW_DEPLOYMENT.md` (required config, access protection, indexing layers) and `apps/marketing/.env.example`. |
| 5. CSP | Unchanged; no directive loosened. `'unsafe-inline'` is documented as a production security blocker in `next.config.mjs`, `PREVIEW_DEPLOYMENT.md` and in the preflight's public-launch refusal. |

## Founding copy decision (owner, 2026-11-29)
The Founding section now describes a future programme rather than an open registration:
- heading: EN "Explore our founding customer programme" / TR "Kurucu müşteri programımızı keşfedin";
- the body states that registration is not open yet and that the form is an interactive preview only;
- the no-payment / no-guarantee disclaimer is unchanged;
- the status line now reads "What you enter in the preview is not sent or stored."

The wording is recorded in `docs/marketing/FOUNDING_COPY_TR_EN.md`. Tests assert the exact headings and
the "not open yet" / "interactive preview" statements, and they now reject "Join our founding customer
list", "ilginizi bırakın" and "arasında yer alın" anywhere in the copy.

## Commands and results (final run, commit 74788e5)
```
pnpm install --frozen-lockfile                                → exit 0
CI=true pnpm verify                                           → exit 0
  lint OK (marketing, portal) · typecheck OK · build OK (marketing 20 static routes, portal)
  tests: design-tokens 5/5, portal 2/2, marketing 64/64
         (unit 43: routes 4, early-access 9, content 17, seo 6, tokens-only 1, deploy-preflight 6;
          post-build 21)
pnpm --filter @docrelay/marketing test:e2e                    → 47 passed, 6 skipped (opt-in screenshot specs), 0 failed
SCREENSHOTS=1 … playwright test e2e/screenshots.spec.ts      → 6 passed, 39 PNGs
python3 scripts/check_repo_hygiene.py                         → passed (413 tracked files)
python3 scripts/check_commercial_readiness.py check-leads     → exit 2, BLOCKED (2/2 lead gates pending), as expected
```
Preflight on real builds (`pnpm --filter @docrelay/marketing build`):
```
VERCEL=1 (no URL)                                   → build fails: "MARKETING_SITE_URL is required for any hosted preview"
MARKETING_HOSTED=1 MARKETING_SITE_URL=http://localhost:3001 → fails: must use https; must not be a local host
MARKETING_PUBLIC_LAUNCH=1                           → fails: "Public launch is not authorized. Unresolved blockers: …"
MARKETING_HOSTED=1 MARKETING_SITE_URL=https://preview.example.test → exit 0; canonical https://preview.example.test/tr/guvenlik
```

## GitHub Actions
| Run | Commit | Hygiene | .NET | Frontend | Marketing E2E |
|---|---|---|---|---|---|
| 46198395757 | 7db32fe | pass | pass | pass | (job not yet added) |
| 46199458229 | 9dcbe2e | pass | pass | pass | **fail**: `/en/use-cases` overflowed by 5px at 320px with Linux fonts |
| 46199803419 | 74788e5 | pass | pass | pass | **pass**: 47 passed, screenshots 6 passed |

The CI failure was real and did not show on macOS. The fix in 74788e5:
- buttons may wrap (the header CTA stays on one line);
- grid items may shrink below min-content;
- the responsive test now also fails on content that is clipped by `overflow:hidden` and therefore
  invisible to the scroll-width check.

That stricter check reproduced the problem locally before the fix (`/tr` Founding block, 2px over).

## Accessibility
axe-core 4.14.1 runs the `wcag2a/aa`, `wcag21a/aa`, `wcag22aa` and `best-practice` rules on 14 URLs
(chooser, 12 pages, global 404) at 390 and 1440px: **0 violations**, locally and in CI.

Other checks:
- keyboard: skip link, mobile menu (Escape returns focus; the menu closes when focus leaves it, WCAG
  2.4.11) and the FAQ;
- the form's error summary receives focus and links to each field;
- exactly one `h1` per page, plus the `main`, `header` and `footer` landmarks.

## Mutation checks (all reverted)
| Injected change | Result |
|---|---|
| Hero status → "Founding price $19/month." | 2 content tests failed |
| `submitPreview()` calls `fetch("/api/leads", { method: "POST" })` | no-network test failed |
| `#ff0000` added to a component | tokens-only test failed |
| Copy contract tests written before the rewording | 3/3 failed, then passed |

## Screenshots (human visual review)
- **CI artifact `mkt-01-screenshots`** from run 46199803419: 39 synthetic full-page PNGs, retained 14
  days (expires 2026-12-12). It contains all 13 pages at 390 and 1440px; TR/EN home and EN early
  access at 320, 768 and 1200px; and the mobile menu, form errors, form preview result and skip-link
  focus states. Every CI run regenerates it.
- **Local copies** live in the gitignored `docs/evidence/MKT-01/screenshots/`. Their SHA-256 hashes
  are in `docs/evidence/MKT-01/screenshots.sha256`; the CI copies render on Linux, so their hashes differ.
- Images are not committed: the hygiene guard is unchanged.
- In full-page captures, the sticky header can appear partway down the page. This is a capture
  artifact, not a layout bug.

## Not run, and why
- **Lighthouse, real devices, VoiceOver/NVDA, Safari/Firefox:** not run. These are public-launch
  blockers (see below); Playwright runs Chromium only.
- **Impeccable / Figma MCP:** not available in this session.

## Remaining public-launch blockers (`docs/marketing/PREVIEW_DEPLOYMENT.md`)
1. Owner approval for indexing; trade name and domain clearance; final OG artwork.
2. CSP `script-src 'unsafe-inline'` replaced by a reviewed nonce/hash strategy; HSTS at the host.
3. Lead gates (`check-leads`): privacy notice, controller, processor, retention and consent storage.
   The form stays mock-only until then.
4. A published security contact and disclosure process.
5. Lighthouse, real-device, screen-reader and cross-browser testing.
6. Owner or legal review of the policy wording.

Any hosted preview additionally needs an owner decision, access protection and `MARKETING_SITE_URL`.

## Deviations recorded
- Marketing type scale (display ≤ 3.75rem) extends the app scale. Inter, weights, rem units and
  colour tokens are unchanged. Navy bands reuse the approved dark semantic tokens.
- New devDependencies `@playwright/test` 1.65.1 and `axe-core` 4.14.1, and the self-hosted Inter font
  (OFL-1.1): approved; see `docs/development/FRONTEND_LICENSES.md`.
- `experimental.globalNotFound`: approved.
