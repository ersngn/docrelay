# Billing B03 acceptance test matrix — staging / fake provider / Paddle sandbox

| Case | Expected behavior |
|---|---|
| Valid subscription activated | Durable event → provider ref mapped → entitlement updates exactly once |
| Duplicate event ID | Ack idempotently; no duplicate side effects |
| Out-of-order canceled after updated | Deterministic provider snapshot reconciliation; no incorrect active state |
| Invalid Paddle-Signature | Reject; no state mutation |
| Body modified after signing | Reject; verification uses original raw bytes |
| Wrong sandbox/live webhook secret | Reject; isolated destinations |
| Empty/malformed JSON | Problem response/no mutation; safe logs |
| Checkout redirect without webhook | No paid entitlement |
| Checkout created with spoofed amount | Reject/ignore client amount; authoritative server plan + provider price |
| UI locale TR but verified country not TR | Appropriate approved country price; no UI locale-only discount |
| Past due and grace policy | Deterministic approved policy, limited access and notification |
| Trial → active | Correct timing, limits and status |
| Cancel at period end | Access according to effective date only |
| Refund/chargeback | Entitlement and audit updated according to approved policy |
| Event processing crash/retry | Durable queue, safe retry without duplicate grant |
| Provider timeout / outage | Graceful failure and reconciliation job |
| Concurrent plan change | Optimistic concurrency and provider reconciliation |
| Founding waitlist submit | Zero checkout calls / zero subscriptions |
| Live endpoint accidentally invoked with gates pending | Default-deny, no charges, explicit audit |

Tests must be coded, executed and evidenced in B03. This table is a test design, not passing test results.
