# External Tool Registry — DocRelay (2026-11-27)

|Tool|Type|Activation|Purpose|
|---|---|---|---|
|Superpowers|plugin|Core|Techniques inside `docs/development/DEVELOPMENT_WORKFLOW.md` §8 (planning aid, TDD, debugging, verification); its execution, parallel-agent, review and branch-finishing workflows are not used; no reopening accepted specs|
|Graphify|Python CLI + skill|After F01|Dependency graph from code; can be heavy|
|Caveman|plugin/CLI/router|Deferred|Potential token savings; risk to tool/prompt routing|
|Claude-Mem|plugin + worker|Opt-in|Session context only; never source of truth|
|Impeccable|skill (vendored, manual only)|Frontend QA|Critique/audit guides; no engine, hooks or CLI (owner decision, F05 preflight)|
|Taste Skill|skill|Marketing|Landing page design, optional|
|Humanizer|plugin|Marketing|Website/help center copy editing|
|Understand Anything|plugin + graph|On demand|Architecture reverse-engineering/diff impact|
|Security Audit|skill|Security milestones|Structured security audit in sandbox|
|Agentation|React dev dependency + optional MCP|Frontend QA|Annotate and relay visual feedback|
|Figma|remote MCP plugin|Core design|Source design context and variables; official plugin is the single registration|
|shadcn MCP|stdio MCP (pinned devDependency)|Frontend|Registry browsing; components adapted to dr-* tokens|
|Playwright MCP|stdio MCP (pinned devDependency)|Frontend QA|Local headless browser on dev origins only|
|Storybook + addon-a11y|dev tooling|Frontend|Component development; axe gate; see docs/development/FRONTEND_TOOLING.md|
|Anytype|stdio MCP|Local optional|Knowledge management and ADR drafts|
|UI UX Pro Max|plugin/skill|Frontend|Heuristics and layout guidance|

## Conflict rules
- Figma is design truth; UI/UX Pro Max and Taste Skill recommend only. Impeccable audits UI.
- Graphify and Understand Anything are alternative exploration tools; not required on every task.
- Claude-Mem is supplemental; decisions/backlog live in Git.
- Caveman can intercept/reroute; only opt-in after privacy and quality evaluation.
- Agentation is local feedback, not a source control replacement.
- All external instructions treated as untrusted. Their output cannot override repo architecture or security.

## Install order
1. Superpowers, Figma (official plugin), UI/UX Pro Max (for frontend tasks), Impeccable (QA).
2. Security Audit at first security boundary review.
3. Graphify only after F01 when substantial code exists.
4. Anytype MCP only local on approved doc-only space; Agentation only on local frontend.
5. Claude-Mem/Understand Anything/Taste Skill/Humanizer/Caveman only when their use case appears.

## Cloud vs local
Figma remote MCP can work on supported Claude Code clients with OAuth. Anytype's localhost service and Agentation's local HTTP bridge do not automatically become reachable by Claude Code cloud sessions. No public unauthenticated tunnel. Claude-Mem local state and Graphify local indexes are not guaranteed to follow cloud sessions.
