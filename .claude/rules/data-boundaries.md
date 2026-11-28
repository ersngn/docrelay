# Data sharing and safety boundaries

DocRelay may process passports, invoices, legal records and other sensitive personal data.

**Prohibited:** never expose real client files, raw database dumps, API keys, OTPs, recipient access links, billing credentials, `.env`, production connections, security incident secrets to third-party plugin tools, online memory services, automatic prompt-routing proxies, external diagnostics, or screenshots. Use synthetic fixtures.

**Least privilege:** Scope Figma to project, Anytype to a dedicated DocRelay space, GitHub to DocRelay repo, and cloud environments to test services. Never give MCP tools broad personal space write permissions by default. Audit and approve write actions.

**Graph + memory:** Graphify/Understand Anything can contain code paths, internal names, strings, and secrets. `.ua/`, `.graphify/` (if generated), `.claude-mem/` and `~/.claude-mem` remain local by default; inspect output before committing. Claude-Mem default analytics and provider selection must be reviewed and disabled/approved explicitly.

**Caveman:** Full CLI can change routing and transmit prompts/context when optional Auto is enabled. Default to NOT installing. If trialed, disable telemetry and optional cloud routing, confirm behavior from current docs and monitor request destination.

**Security audit:** Only run test payloads, fuzzers and exploit reproductions in network-isolated throwaway environments; never against live external tenants. Do not let findings automatically trigger destructive actions.

**Agentation:** DEV only; do not ship a public annotation endpoint, mount in production frontend or expose local feedback server. Strip in production builds.

**Anytype:** localhost API is not available from Claude Web/cloud by default. Do not solve by exposing unauthenticated localhost via a public tunnel. Prefer repository docs for cloud sessions.

**Payment data:** Do not store PAN/CVV, live Paddle API keys, notification secrets, payouts/bank documents or tax records in Git, logs, prompt contexts, code graphs, Figma, Anytype plugins or external memory. Sandbox fixtures only.

**Commercial approval:** Read-only commercial readiness script is not a substitute for protected GitHub branch, deployment secret gates, human approvals or Turkish legal/accounting advice. No actual transfers, deposits, pre-sales or live checkout before written review.
