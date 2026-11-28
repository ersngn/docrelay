---
name: commercial-readiness
description: Read-only checklist and risk summary for DocRelay paid beta and founding customer signups; do not approve gates.
---
Read `docs/decisions/ADR-011-paddle-billing-and-founding-customer.md`, `docs/compliance/TURKEY_AND_GLOBAL_COMMERCIAL_READINESS.md` and `docs/compliance/commercial_gates.json`. Run `python3 scripts/check_commercial_readiness.py status` then `check-leads` or `check-live` for the requested route. Report every pending legal/provider/security approval without changing any gate status. Never authorize live payment, lead collection, tax exemptions, deployment or merchant verification based on the script alone. Advise the owner to gather professional written advice and provider confirmations.
