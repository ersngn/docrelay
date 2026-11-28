# DocRelay — Marketing Website Product Brief (MKT-01)

**Status:** Draft scope for first marketing release; owner to approve the brand, legal copy, and any pricing/public claims.

## Positioning
- Universal, sector-agnostic B2B client/employee/vendor document request, collection, review, and follow-up.
- Turkey and global launch; Turkish and English content, distinct local pricing logic once approved.
- Value proposition (EN): "Stop chasing documents. Collect everything in one place."
- Value proposition (TR): "Evrak peşinde koşmayı bırakın. Belgeleri tek yerden toplayın."
- Do not present AI document verification, WhatsApp integration, e-sign, or other post-MVP features as already available.
- Founding Customer program initially means **free interest / early-access waitlist**, not paid subscription, equity or guaranteed discount. See `docs/billing/FOUNDING_CUSTOMER_PROGRAM.md`, `docs/marketing/FOUNDING_COPY_TR_EN.md`. No live lead storage until lead gates; no live paid checkout until commercial gates.
- Commercial sales and individual tax classification remain unverified; do not imply 20/B exemption, Paddle account approval, Turkish domestic e-invoice issuance or available beta functionality.
- DocRelay is a *working name*: do not purchase domain or claim exclusive trademark rights without clearance. Use temporary Vercel preview/private staging URL.

## Architecture
- `apps/marketing`: independent Next.js App Router app with TypeScript, Tailwind v4. Prefer Server Components and statically renderable public pages. No direct access to product tenant database.
- `apps/portal`: separate authenticated business and recipient-facing application, shares `packages/ui` and `packages/design-tokens` when appropriate, but uses separate domains, access policies and cookies.
- Reuse the approved Relay Blue #2459D9, Midnight Navy #101C35, Inter typography, 8px layout grid; do not automatically override the design system based on a third-party UI skill.
- Translation resources for `tr` and `en`, locale-specific URLs, metadata, canonical/hreflang, robots, sitemap, OpenGraph and schema where factually appropriate. Avoid duplicate/language-fallback indexed pages.

## Minimum page inventory (first phase)
| Page | tr | en | Priority |
|---|---|---|---|
| Home | /tr | /en | P0 |
| Product features | /tr/ozellikler | /en/features | P0 |
| How it works | /tr/nasil-calisir | /en/how-it-works | P0 |
| Use cases index | /tr/kullanim-alanlari | /en/use-cases | P0 |
| Pricing (provisional) | /tr/fiyatlandirma | /en/pricing | P1; mark pending approval |
| Security & trust | /tr/guvenlik | /en/security | P0; only verifiable claims |
| Contact / early access | /tr/erken-erisim | /en/early-access | P0; founding interest CTA, no payment |
| Founding Customer detail | /tr/kurucu-musteriler | /en/founding-customers | P1; follow-up MKT-05, owner approval |
| Privacy/cookie info | Localized and lawyer-reviewed | Localized and lawyer-reviewed | Pre-public launch |
| Sector use cases | /tr/kullanim-alanlari/{slug} | /en/use-cases/{slug} | P1 SEO |
| Blog / resources | /tr/blog | /en/blog | V2 |

## Homepage sections
1. Hero, value proposition and one primary CTA: `Get early access` / `Erken erisim iste`.
2. Problem: fragmented email/chat uploads and repeated reminders.
3. Three-step workflow: request -> upload -> track/review.
4. Product preview (label as concept/design until working demo is available).
5. Cross-industry examples: accounting, legal, HR, suppliers, real estate, visa, education (examples, not vertical-specific feature claims).
6. Security approach with carefully qualified status; do not claim GDPR/KVKK certification or completed audits.
7. FAQ, privacy links, footer.

## Founding Customer / early-access CTA
- TR: "İlk müşterilerimiz arasında yer alın"; EN: "Join our founding customer list". Use truthful conditional language and **No payment is collected now** statement.
- Before the app has a functioning beta, do not publish a Paddle checkout button. Founding paid beta is a separate task after legal/commercial and provider gates.
- CTA and any pricing examples do not guarantee access, a lifetime discount or a limited numbered seat unless owner has verifiable approved capacity and contracts.

## Early access form
- Required: email.
- Optional: organization name, country, role, document-collection use case.
- Separate optional consent for marketing communications; link to current privacy notice and data controller information before public collection.
- Rate limit, spam/honeypot, secure error reporting, anti-automation measures, explicit success/error states.
- No storage of real client documents; do not request sensitive data.
- Choose a data-processor-reviewed form provider OR a dedicated minimal handler with a separately protected lead datastore. Do not simply write submitted emails to committed JSON or logs. Build a mock form until provider, retention and legal notice are approved.
- Record lawful basis, opt-in state where applicable and unsubscribe mechanism for marketing email.
- Test `python3 scripts/check_commercial_readiness.py check-leads`; do not collect live leads until required human review evidence exists, even if UI is ready.
- Distinguish a preview/mock success from confirmed persisted registration; no fake "we emailed you" notices.

## Acceptance criteria
- TR/EN routes are fully accessible and no hard-coded untranslated interface strings remain in delivered UI.
- Responsive at 320, 390, 768, 1200, 1440px, keyboard accessible, semantic headings, visible focus, meets target WCAG 2.2 AA.
- Lighthouse checks and basic Playwright smoke tests for navigation, locale switch, form states and mobile layouts.
- Proper canonical/hreflang per locale, sitemap.xml, robots.txt, OG tags, per-page metadata.
- No unsupported social proof, false security claims, fictitious customer logos, fabricated ratings, live usage stats, or unapproved prices.
- No pre-order, deposit, money collection, personal IBAN transfer, or disguised paid reservation in MKT-01.
- No embedded live third-party form until privacy/security owner approval. Preview deployment is not indexed until approved.
- Reuse Figma design tokens and check Impeccable/Agentation if available, but Figma of marketing itself requires separate design decision (existing 36 frames cover product UI).
- CI runs `pnpm` checks; `.env` and API keys never committed; project branch PR only.
