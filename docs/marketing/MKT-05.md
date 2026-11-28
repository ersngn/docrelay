# MKT-05 — Founding Customer interest program (NO payment)

Requires MKT-01 merged. Read `CLAUDE.md`, `docs/marketing/MARKETING_PRD.md`, `docs/billing/FOUNDING_CUSTOMER_PROGRAM.md`, `docs/marketing/FOUNDING_COPY_TR_EN.md` and the compliance checklist.

Deliver a clearly labelled founding-customer interest CTA with TR/EN copy, a mock-only form by default, a statement that no payment is taken and signup is not guaranteed, and an opt-in UI separate from request-for-access. Do not publish real prices or claim lifetime access/discount. Add browser tests proving no live Paddle checkout, personal IBAN, deposits, fake email confirmations or persisted leads in preview.

If actual lead submission is proposed, stop and obtain product owner privacy approval, provider/processors and retention decision, consent evidence, plus `check-leads` review. Do not have the agent approve the gates itself. No real sales implementation in MKT-05. Use a feature branch, tests, review and draft PR; never merge or deploy without human approval.
