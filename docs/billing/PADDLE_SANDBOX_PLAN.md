# Paddle sandbox implementation plan (no real charges)

## Preconditions
- F01 repository/CI exists; B01 entitlement and plan base exists or work is scoped as an isolated B02 feasibility spike.
- Paddle sandbox developer account available; vendor docs reviewed and *separate* sandbox credentials provided through local secret manager/environment. Never commit secrets.
- Upstream provider account and Turkish taxpayer acceptance are NOT assumed.

## Environment
- Sandbox API base URL: `https://sandbox-api.paddle.com`.
- Browser Paddle.js sandbox mode configured only in sandbox deployment.
- Use **test_** client-side token for sandbox checkout; server-side API token and webhook notification secret held server-side.
- Distinct live/sandbox price IDs and webhook notification destinations; never silently switch endpoint based on caller request.
- Sample non-secret environment variable keys: see `config/billing.env.example`.

## Steps
1. Define subscription plans/prices in sandbox with provisional USD and country-specific TRY overrides; no copy to live catalog until price approval.
2. Explore pricing preview for Turkey vs other buyer countries and compare server selected price. Country is independently verified, not merely browser language.
3. Implement B02 provider seam behind `IBillingProvider` with fake provider for tests.
4. On B03, implement sandbox hosted checkout and secure webhook ingestion. Use Paddle signature and **raw body** verification; normalize provider events, persist once, retry safely.
5. Test subscription activated, trialing, updated, canceled, past_due, refund, failure, duplicate/reordered webhook, invalid signature, timeout, wrong-env key and replay.
6. Verify entitlement and access rules against server-side provider state; never grant access solely on `?success=true` redirect.
7. Produce runnable test scripts and evidence in `docs/evidence/`; any unresolved case blocks live readiness.
8. Run `python3 scripts/check_commercial_readiness.py check-live` to see remaining human gates. Exit code 2 means **not live-ready**, not build failure.

## Go live later (separate, owner controlled)
- Provider merchant/identity/domain/payout approval; accountant written review, user terms, privacy, beta fitness, security checks and owner authorization.
- Provision dedicated live account keys / IDs / destinations; verify provider merchant domain.
- Validate MoR buyer invoice and Turkish accounting route with adviser before first real charge.
- Production deployment controlled by environment secrets and explicit approval; not by a prompt or local JSON switch alone.

Official docs: https://developer.paddle.com/build/go-live-checklist/ ; https://developer.paddle.com/webhooks/about/signature-verification/ ; https://developer.paddle.com/sdks/sandbox/ ; https://developer.paddle.com/build/products/offer-localized-pricing/ .
