# Billing provider architecture — DocRelay (proposed v0.4 implementation guardrails)

## Non-negotiable boundaries
- Billing domain aggregates: Plans, versioned Prices, Subscriptions, Entitlements, Usage Accounts/Reservations. Map to `docs/database/model.json` and `docs/api/openapi.yaml` **before writing production code**.
- Application abstraction `IBillingProvider`; `PaddleBillingProvider` infrastructure implementation, fake sandbox provider for deterministic tests. Future `IyzicoBillingProvider` requires separate ADR.
- Example interface signatures below are **illustrative**, not an approved addition to API/DB contracts:

```csharp
public interface IBillingProvider
{
    Task<CheckoutSessionResult> CreateCheckoutAsync(
        CheckoutSessionRequest request, CancellationToken cancellationToken);

    Task<ProviderSubscriptionSnapshot> GetSubscriptionAsync(
        string providerSubscriptionId, CancellationToken cancellationToken);

    Task<ProviderWebhookEnvelope> VerifyWebhookAsync(
        ReadOnlyMemory<byte> rawBody, string signatureHeader,
        CancellationToken cancellationToken);
}
```

## Checkout
1. Authorized workspace owner/admin chooses approved plan and **approved, country-appropriate price**; backend validates version, currency, access and quota.
2. Backend creates one-time checkout intent/transaction, with idempotent DocRelay key and provider reference; it does not trust client-submitted amount, plan, country or coupon.
3. Hosted checkout opens using provider-side price ID. Sandbox-only before legal and product gates.
4. Redirect is informational, never activation authority. Verified webhooks plus reconciliation drive subscription/entitlement transitions.

## Webhooks
1. Read original raw body (before JSON reformat); verify Paddle-Signature with **environment-specific notification secret**; reject invalid signatures.
2. Extract stable event/notification IDs; durable deduplication and replay protection; enqueue normalized integration event with transactional outbox/inbox.
3. Apply state updates idempotently, order independently using provider timestamps/version and reconciliation rather than first-arrival-wins.
4. Return successful acknowledgement only after durable acceptance to queue/DB, not after best-effort logging. Dead-letter and monitoring for failures.
5. Limit event payload persistence to necessary fields; redact logs. Never print secrets in tests or CI.

## State and billing policy (confirm with business)
- `trialing` may receive trial entitlements if trial is explicitly enabled; enforce trial expiry in provider and local reconciliation.
- `active`: paid access appropriate to plan.
- `past_due`: defined grace window only if commercially approved; no silent indefinite access.
- `paused`, `canceled`: disable renewal and/or access according to effective date and contract.
- Refunded, disputed and payment failure transitions get explicit tests and audit.

## Release gate
Production execution must be **default deny** even if a front-end button accidentally appears. Separate `sandbox` / `live` configs and secrets, server-side switch guarded by deployment configuration and human approval. `scripts/check_commercial_readiness.py check-live` is planning validation only, **not a security mechanism**. CI and production infrastructure must separately enforce approvals and secrets.

## Payments ledger caveat
Paddle MoR takes responsibility for buyer-side VAT/sales tax according to its terms, not local personal/company income tax or payout reconciliation. Store gross amounts, fees, currency, payout references, refunds and evidence as appropriate to the approved accounting model. Do not write made-up Turkish e-invoicing claims into UI.
