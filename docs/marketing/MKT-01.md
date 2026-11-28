# MKT-01 — Build DocRelay bilingual marketing site

## Preconditions
- F01 merged to main, monorepo scaffold and CI available. If not, stop and report blocker.
- DocRelay trade name is provisional; public site should use a non-indexed preview domain until cleared.

## Instructions to Claude Code (paste as a user request)

You are implementing story MKT-01 in the DocRelay repository. Read CLAUDE.md, docs/marketing/MARKETING_PRD.md, docs/design/UI_Design_System.md and docs/design/FIGMA_IMPLEMENTATION.md. Use Superpowers for a small plan, test-driven work, code review, and verification. Create a clean task/MKT-01-marketing branch from latest main. Implement a Next.js App Router bilingual marketing application under apps/marketing, using TypeScript, Tailwind v4 and the project's shared tokens. Do not touch domain modules, database migrations, auth, billing or application API contracts unless explicitly required and approved.

Deliver responsive and accessible Home, Features, How It Works, Use Cases, Security and Early Access pages in Turkish and English. Feature a Founding Customer **interest** section (see `docs/billing/FOUNDING_CUSTOMER_PROGRAM.md` and `docs/marketing/FOUNDING_COPY_TR_EN.md`) with switcher, mobile navigation and footer. Include canonical/hreflang metadata, sitemap, robots and OpenGraph placeholders, but keep preview non-indexed. Implement lead-form UI and validation with a safe mock handler until a provider/privacy notice and the `check-leads` human approvals exist; clearly label mocked submission in development and do not claim emails are stored or sent.

Use factual, modest copy; do not claim DocRelay has paying customers, completed security certifications or live features that have not been implemented. Existing product Figma frames are UI references, not a marketing design. Create real marketing layouts that share the approved design tokens. If available, run Impeccable and browser E2E checks, inspect 320/390/768/1440px layouts, and provide screenshots or evidence paths. Run actual lint/build/tests, report results and blocked checks.

Commit only within the feature branch, open a draft GitHub PR if authorized, and stop. Never merge, force-push or deploy to production. Provide changed files, test evidence, screenshots, branch, commit, PR URL and remaining questions.

**Financial restriction:** Do not add Paddle live checkout, payment fields, paid founding subscriptions or any collection of deposits. Payment functionality is separate B02/B03/paid-beta work after gates.
