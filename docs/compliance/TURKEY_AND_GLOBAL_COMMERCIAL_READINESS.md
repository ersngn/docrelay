# Turkey and global commercial readiness — NOT legal/tax advice

**Status as of 2026-11-28:** no business registered, no production merchant approval, no written tax opinion, no live sales authorization known. All assumptions must be checked by qualified Turkish accountant/tax adviser and counsel before charging.

## What can proceed without forming a company now?
- Software development, private demo and free pilots with adequate terms/privacy/security.
- Non-paid founding customer **interest** after required personal data processing controls/notice are approved.
- Paddle sandbox integration using test data; no real buyer payment.

## What must NOT be assumed?
- Paddle accepting individual seller or sole trader for business verification **does not** establish exemption from Turkish taxes, invoicing or registration obligations.
- Merchant of Record reduces buyer-side VAT/sales tax administration under provider contract, **not** developer's local income tax, social security or payout accounting duties.
- GVK **mükerrer 20/B** includes some digital services under conditions. It is **not conclusively established that a subscription to this B2B browser-based SaaS falls within it**. Do not market as eligible or instruct collecting customer money as exempt before written qualified opinion or GIB private ruling where appropriate. Exemption requires defined qualifying activity, conditions including designated bank account and reported income thresholds; fact-specific review essential.
- Calling payment a donation, refundable deposit, pre-order or person-to-person transfer does not eliminate commercial/tax/consumer obligations.
- A paid early beta is not automatically compliant simply because the product is unfinished; promised scope, terms, cancellation/refunds, statutory rights (B2B vs B2C), security and data processing must be reviewed.

## Written questions for adviser and Paddle
1. For Turkish resident individual offering sector-neutral B2B SaaS via Paddle MoR, what Turkish registration/income-tax/invoice/e-archive/VAT treatment applies? Is a personal tax regime incl. GVK 20/B legally available for **this exact activity**, and for amounts paid by MoR?
2. If not eligible, which registration path (sole trader/tax registration vs company) must be completed before the **first actual payment or advance**? Any mandatory SGK/BAĞ-KUR implications?
3. How should Paddle statements, settlement currency, fees, taxes, FX conversion, payouts/refunds and buyer invoices be booked? What should a Turkish enterprise receive as a legal invoice/document?
4. May Paddle onboard and pay out this seller and website category in Turkey? Required identity/KYC, domain approval, supported TRY pricing and currency/payout options, acceptable beta terms?
5. What TR/EN privacy/terms, cross-border data flow, processor/subprocessor, retention, IYS marketing permissions where applicable, cancellation/refunds and B2B disclosures are necessary?
6. Should the founding member program sell currently available beta service or could a future pre-order ever be offered? What separate deposit/advance contracts and taxes would be required?

## Controls
- `docs/compliance/commercial_gates.json` tracks pending/approved with evidence and human approval. Starting state is all pending.
- `scripts/check_commercial_readiness.py` validates metadata and **only advises** whether stated evidence is complete. It is **not authoritative enforcement** and can be modified by developers. Production deployment policy, secret isolation, protected branch and human approvals remain mandatory.
- Real marketing leads have **separate** privacy/processor/consent gate (`check-leads`) from live payments (`check-live`).
- Tax/contract documents may contain sensitive personal data: store in approved private systems, not repo or memory plugins. Repo holds only references and redacted decisions.

## Official references (verified 2026-11-28; recheck)
- GIB GVK 20/B: https://istanbul.gib.gov.tr/mevzuat/kanun/433
- Paddle individuals / business verification: https://www.paddle.com/help/start/account-verification/what-is-business-verification
- Paddle MoR: https://www.paddle.com/help/start/intro-to-paddle/how-paddle-is-able-to-take-on-your-vat-and-tax-responsibilities
- Paddle go-live: https://developer.paddle.com/build/go-live-checklist/
