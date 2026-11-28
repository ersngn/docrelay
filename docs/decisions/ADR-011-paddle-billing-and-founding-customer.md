# ADR-011 — Paddle-first billing and founding customer launch

- **Date:** 2026-11-28
- **Status:** Accepted for design and sandbox implementation; **NOT approved for live charges**
- **Owner:** Product Owner (requires explicit live approval)
- **Depends on:** B01 / B02 / B03, G04 / G05 / G06 and commercial readiness gates

## Context
DocRelay is a sector-neutral B2B SaaS for Turkey and international markets. We want to validate willingness to pay before forming a limited company. Legal entity choice, personal Turkish tax treatment, buyer invoice requirements and provider eligibility are unresolved. 63-table reference schema and OpenAPI v0.1 are design inputs; they are **not executable migrations nor proof of billing readiness**.

## Decision
1. **Paddle Billing is the preferred Merchant of Record (MoR) provider** for implementation and sandbox testing, subject to account approval and written review of Turkish tax/payout/invoice treatment. Paddle MoR handling of checkout sales tax does **not** settle the developer's income tax/bookkeeping duties in Turkey.
2. Billing is provider-agnostic at the application boundary; `IBillingProvider`, customer/price mapping, subscription state and entitlements are owned by DocRelay Billing. Avoid hardcoding Paddle IDs into domain entities or user-facing UI.
3. TR gets a separately approved TRY price override; international pricing is USD by default. Use **country/price override and server-validated eligibility**; UI locale must not alone set price or buyer country. Pricing examples (Starter 399 TRY / 19 USD, founding proposal 499 TRY / 24 USD) remain unapproved hypotheses and are **not published or charged** until owner/commercial sign-off.
4. **Phase A — unpaid validation:** founding-customer interest/reservation **without collecting money**. Lead storage and outbound communications require approved privacy/controller/processor/consent controls before real submissions.
5. **Phase B — paid beta after legal gates:** recurring early-access subscription to **already available, expressly disclosed beta functionality**, with clear limits, cancellation/refund terms, seller/invoicing disclosure, and support route. Do not misrepresent future features as already delivered.
6. **No pre-order, deposit, personal IBAN transfer or donation workaround** for commercial access without an explicit separate legal/finance approval, a defined service/delivery promise and accounting treatment.
7. `B02` can research integration and sandbox. `B03` can implement test-mode webhook/checkout as dependencies allow. Production payout credentials, live checkout activation and paid-customer capture are human-governed gates. Gate manifest `docs/compliance/commercial_gates.json` starts entirely pending.
8. **iyzico is a future optional TR provider** only if domestic B2B invoice and commercial requirements justify it; add through a new ADR after verifying onboarding, tax, contracts and APIs. Do not integrate it now.

## Required security properties
- Hosted checkout; never handle/store PAN/CVV. Provider webhook signature on **raw** request body, strict source/secret/environment separation, bounded time tolerance if supported by provider.
- Idempotent event insert, event dedup, eventual consistency reconciliation; subscriptions can change through out-of-order/replayed events. Checkout success redirects do not grant entitlements.
- Store provider IDs/statuses; use current provider subscription state and business rules for scoped entitlements; logs exclude payment secrets and personal payloads.
- Test cancellations, trial expirations, late/replayed events, refunds, fraud/chargeback, plan changes, timezone/currency edge cases, errors, throttling.
- Production checkout is **default-off**; server validates commercial gates and explicit deployment-level production enablement in addition to UI hiding.

## Explicit unresolved questions
- Paddle acceptance of this seller and SaaS business category; bank payout to Turkey, currency/fees, chargebacks and invoicing accepted by local B2B customers.
- Turkish tax/accounting obligation: whether GVK mükerrer 20/B applies to **this specific B2B web SaaS** and Paddle receipts. Do not assume it applies just because 'development' is named in the law. Obtain qualified written opinion and optionally a GIB private ruling (özelge); confirm legal compliance before charging.
- Data processor/subprocessor and cross-border transfer requirements for marketing leads and document-processing tenants; final privacy notice and terms.
- Approved initial plan, founding pricing, seats, trial, retention, refund, service-level promises and billing cutover timeline.

## Reconciliation with existing v0.1 specs
- This ADR supplements, not rewrites, SAD, Database and OpenAPI v0.1. Before implementing B03, produce a scoped migration/contract diff (`docs/billing/BILLING_CONTRACT_GAPS.md`). Do not invent tables/fields, endpoint names or event IDs as if they already exist.
- Existing backlog story IDs B01/B02/B03, G04/G05/G06 remain unchanged. New planning overlays are in `docs/backlog/commercial_workstream.csv` and are NOT fed to `scripts/backlog.py next`.

## Sources (official; recheck at implementation time)
- Paddle Go-live: https://developer.paddle.com/build/go-live-checklist/
- Paddle sandbox: https://developer.paddle.com/sdks/sandbox/
- Paddle localized prices: https://developer.paddle.com/build/products/offer-localized-pricing/
- Paddle webhook signatures: https://developer.paddle.com/webhooks/about/signature-verification/
- Paddle MoR: https://www.paddle.com/help/start/intro-to-paddle/how-paddle-is-able-to-take-on-your-vat-and-tax-responsibilities
- Paddle business verification: https://www.paddle.com/help/start/account-verification/what-is-business-verification
- GVK mükerrer 20/B (GIB): https://istanbul.gib.gov.tr/mevzuat/kanun/433
