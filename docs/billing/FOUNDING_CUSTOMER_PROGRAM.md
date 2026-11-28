# Founding Customer Program — product and marketing brief

**Status:** Unpaid interest program is proposed for first marketing release; paid beta is gated.

## Audience and purpose
B2B companies collecting documents from customers, suppliers and employees. Capture willingness to pay and product feedback before general launch in TR and international markets. Sector-neutral messaging. Do not pretend an unbuilt feature exists.

## Two distinct offerings

### A. Founding interest / non-paid reservation (pre-beta)
- CTA: `Join the founding customer waitlist` / `Kurucu müşteri listesine katıl`.
- Clear statement: **No payment now. No service reservation guarantee.** Acceptance is not a contract or entitlement.
- Explain planned benefits with conditional language (e.g. priority invitations, opportunity to give feedback). Avoid invented scarcity, automatic seat guarantee, fabricated demand.
- Capture email (required); company name, country, role/use-case optional. Send marketing communications **only** when separately consented and with unsubscribe mechanism.
- Actual collection blocked until `check-leads` gates pass: verified notice/controller/processor/retention and operational consent storage. Use mock UI before that.
- Keep interest leads separate from `billing.subscriptions` and from tenant/recipient documents.

### B. Paid beta / Founding subscription (future)
- Only sell an **existing usable beta**, not a promised future build; show features available today, limitations, uptime expectations, data retention, support, billing period, tax, cancellation and refunds.
- Use Paddle-hosted checkout after all live gates; no personal account transfers, pre-order deposits or pseudo-donations.
- Price and benefits must be approved. Past illustrative hypotheses: **499 TRY/month and $24/month**, which are **not final or published** and are notably higher than historic proposed Starter 399 TRY / $19; clarify value and positioning before using them.
- Founding price duration must be contractually defined (e.g., first 12 months) if offered; no automatic promise of lifetime discount.
- Founder program is neither legal company ownership nor equity. Do not call participants investors.
- Re-solicit acceptance of paid terms and current privacy policy at checkout; do not treat waitlist registration as approval to charge.

## Program acceptance criteria
- `Join waitlist` does not charge, open Paddle checkout or create a subscription.
- Success state is accurate: saved only when actual provider confirms; mock never claims a real registration.
- TR/EN accessibility; data minimization; explicit optional email marketing choice; consent version/timestamp where appropriate.
- Separate end-to-end test showing paid checkout blocked without all legal/provider/owner gates.
- Truthful feature status and availability messaging.
