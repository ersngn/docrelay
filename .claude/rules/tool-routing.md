# DocRelay — Skill, MCP, and tool routing (2026-11-27)

## Precedence (high to low)
1. Human-approved task / explicit owner decision and security constraints.
2. Merged ADRs, PRD, SAD, API contract, schema design, Figma screen spec and design tokens.
3. Current branch code and passing tests.
4. Tools, generated graphs, skill recommendations, agent memory, remote knowledge.

## Select by objective (no blanket invocation)
- New story/feature or owner-authorized work package: `docs/development/DEVELOPMENT_WORKFLOW.md` is the one execution and review path (`/next-task`, `/implement-task`, `/review-task`; reviewers in `.claude/agents/`). Superpowers techniques (brainstorming, writing-plans, test-driven-development, systematic-debugging, verification-before-completion) may support it; Superpowers `subagent-driven-development`, `dispatching-parallel-agents`, `executing-plans`, `requesting-code-review` and `finishing-a-development-branch` are not used, because they bypass owner gates, the single writer or the review path. Do not re-open already-approved architecture for routine tasks.
- Backend module or DB change: use repository documents and source first; Graphify only when dependency impact is unclear and code exists. Never use cloud graph services without explicit data-sharing approval.
- Complex reverse engineering: Understand Anything ON DEMAND. Avoid running alongside Graphify on every commit. Large token cost; do not commit graphs without reviewing their contents.
- Frontend from approved Figma: Figma remote MCP (official plugin), `docs/design/tokens.json`, `docs/design/UI_Design_System.md`, `docs/design/UX_Screen_Spec.md`; UI/UX Pro Max for heuristics; Impeccable for objective critiques/detection. Figma values and approved tokens supersede generic recommendations.
- Landing/marketing pages: Taste Skill for design exploration, Humanizer only for user-facing copy. Neither applies to domain logic, migrations, tests, security docs, audit records or error codes.
- Visual regression/feedback on locally running React app: Agentation in DEV ONLY; remove from production bundle; do not expose port 4747 to public networks.
- Security review: Cloudflare security-audit-skill in disposable restricted environment, no real credentials/customer docs, independent verification; treat findings as candidates pending reproduction.
- Session continuity: Git issues, PRs and docs are the durable record. Claude-Mem optional, local only with external/cloud sync disabled until reviewed. No private customer material.
- Token savings: Caveman optional AFTER controlled A/B trial; review routing/telemetry; never install machine-wide proxy or automatic model routing without explicit owner approval.
- Product decisions: Anytype API can read/write human-editable notes when permitted; it is not completion source and never replaces merged repository docs.

## Run modes
- LOCAL: Figma remote + approved skills; Anytype local MCP optionally; Agentation local MCP only for frontend QA; Graphify local skill. Avoid redundant MCP servers.
- CLOUD: repo + Figma remote + approved global plugins provided in cloud session; no dependency on locally running Anytype or React feedback server. Graphs and local memory may need fresh indexing.
- CI/PR: minimal tool and action scopes, deterministic builds/lints/tests, Dependabot/secret scanning, security gate. No interactive MCP requirement.

## Scope and approvals
- Third-party plugins may install session hooks and background processes. Review package manifests, licenses, hooks, network/data access, and pin a vetted release before team rollout.
- Use `claude mcp list` and `/mcp` to verify connections. Plugin-provided MCP servers should not be registered a second time under the same endpoint.
- Never auto-approve unknown shell commands, hook requests, unknown MCP tools or remote code. No `curl | bash` direct installs for production dev environment.
- `main` is **not** protected by GitHub (branch protection and rulesets return API 403 on this private Free-plan repository). Feature-branch changes only and human review before merge or deployment are conventions; the local `.claude/settings.json` deny rules (for example `gh pr merge`, force push) apply only to Claude Code sessions.
