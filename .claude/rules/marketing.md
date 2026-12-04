---
paths:
  - "apps/marketing/**/*"
  - "docs/marketing/**/*"
  - "docs/billing/**/*"
---
# Marketing implementation rules (apps/marketing/**)
- Marketing is a separate Next.js App Router app with isolated public-host deployment, independent from authenticated `apps/portal` and .NET API.
- Read `docs/marketing/MARKETING_PRD.md` before any marketing story; `docs/marketing/MKT-01.md` is the first marketing implementation prompt.
- `DocRelay` is a provisional project name. Do not acquire domains, assert trademark rights, or release an indexed public site until approval.
- Design: reuse approved tokens and Inter; create genuine high-fidelity marketing layouts. Figma's existing 36 frames are *application* frames, not marketing specifications. Impeccable and Taste may suggest refinements but may not silently replace brand constraints.
- Pages support TR/EN, mobile, accessibility and SEO; provide per-locale metadata/hreflang. Do not invent paying customers, security certification, product uptime or unbuilt functionality.
- No real lead collection until privacy notice, processing purpose/provider/retention, spam controls and consent are reviewed; a demonstrative form must not claim it submitted live data.
- Track MKT-01 independently from original 71-story MVP backlog. It becomes selectable only after F01 is merged and owner adds/approves it; existing `scripts/backlog.py next` intentionally continues to choose product stories.
- No production deployment or public indexing without owner approval.

- `Founding Customer` is initially a **non-paid interest program**, separate from billing subscriptions; no claims of guaranteed access, price, equity or lifetime terms. Read `docs/marketing/FOUNDING_COPY_TR_EN.md` and `docs/billing/FOUNDING_CUSTOMER_PROGRAM.md`.
- No live leads until `check-leads` evidence, real data provider, privacy and consent review. No real payments until all `check-live` gates, owner approval and backend/infrastructure fail-closed live controls.
- Do not display speculative 399 TRY/$19 Starter or 499 TRY/$24 founding prices as approved public offers. No personal IBAN, deposit, fake donation or self-approving gates.
