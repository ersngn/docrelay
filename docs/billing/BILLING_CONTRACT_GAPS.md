# B02/B03 contract and migration gap review

Before adding code that assumes new columns or endpoints, compare `docs/api/openapi.yaml`, `docs/database/model.json`, `docs/database/schema.reference.sql`, `docs/backlog/stories.csv` and ADR-011.

| Area | Required review | Approval |
|---|---|---|
| Provider ID mapping | external Paddle customer/subscription/transaction/price references; unique per provider and environment | ADR + EF migration |
| Price model | Turkey TRY override vs global USD; country not locale; versioned prices and tax display | Commercial approval |
| Checkout intent | one-time intent, scoped workspace, expiry, audit, idempotency, no client trusted amount | OpenAPI + data model |
| Webhook intake | raw-signature auth, idempotent event ID, event inbox and replay handling | Security/API review |
| Subscription history | out-of-order updates, cancellation at period end, grace period and trial | Domain owner |
| Refund/chargeback | refund record, entitlement rollback, support escalation | Legal + billing |
| Invoices and payout | MoR buyer document vs Turkish founder business accounting; payout records | Accountant + provider |
| Founding customer | interest list vs paid beta; consent and contract version; never conflate with subscriptions | Marketing + legal |
| Data retention | minimizing payment identifiers, webhook payload redaction and event retention | Privacy review |

No migration or OpenAPI edit in this kit. New contracts must be versioned and explicitly approved in development PRs. No speculative `PaymentTransaction` entity is claimed to already exist.
