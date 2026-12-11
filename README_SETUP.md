# DocRelay — Claude Code starter kit v0.4

Configuration/handoff kit, not implemented application. Copy these files into an empty private repository or merge carefully with existing files. Do not overwrite existing config blindly. Review all changes before first push.

1. Create a private GitHub repository `docrelay`. Clone locally; copy the contents of this folder (including hidden `.claude` / `.github`) into it. Commit the configuration and reference docs once; use human-approved initial push. No credentials are included. Verify `git status`, `python3 scripts/backlog.py validate`, `python3 scripts/backlog.py next` (it follows the approved execution plan on the default branch; see `docs/backlog/EXECUTION_PLAN.md`).
2. In repo root authenticate `gh auth login`, then `claude` (official install/login). Run `/status`, `/memory`, `/permissions` to inspect project settings. Confirm the CLI version supports the skills. Read `.claude/settings.json`: push and PR creation request approval by default. Permission patterns are not a security sandbox; do not use bypass mode. Keep production credentials/data absent. Review user-level permissions too.
3. Set default branch `main` and protect it: require PR + CI, block force pushes/deletion, no bypass for agent; admin checks depend on GitHub plan. If solo, do not set a reviewer count that prevents yourself from merging; review manually. CI should run on feature PRs with least privilege, and production deployment uses separate human approval. Enable checks after F01 creates and runs CI, never allow Claude to disable them.
4. For local remote: `claude remote-control --name DocRelay --spawn session` (or `/remote-control` inside existing CLI); scan QR/open the displayed link in Claude app or https://claude.ai/code. Host stays awake/online. Start with `/next-task`. If syntax unavailable update Claude or use basic `claude remote-control`.
5. For cloud: connect GitHub in https://claude.ai/code and grant only this repo, create single-repo environment named DocRelay-dev. Paste reviewed `scripts/cloud-setup.sh` into setup script. It provisions the .NET SDK required by the clone's `global.json` and fails clearly if it cannot find the clone or satisfy the requirement. Environment variables are not yet set while the setup script runs, so if the clone is not found, add `export DOCRELAY_GLOBAL_JSON=<clone>/global.json` at the top of the pasted script. Allow required package/SDK registries only (NuGet, npm, official Microsoft .NET install endpoints; resolve redirects with allowlist), use synthetic data. Check Python, Node, .NET, Docker, gh/PR capabilities; F01 pins SDK/package versions; if missing exact SDK install it using official instructions. Start DB/storage per session using F01 compose files (background processes do not survive cached environment snapshot). If Docker unavailable, run integration on GitHub CI/local runner; do not pretend tests passed. User/local settings do not carry into cloud; project settings may not apply in multi-repo/project threads. Use single repo session, verify controls, rely on server-side protections.
6. Optional GitHub Actions: use Claude Code `/install-github-app` after GitHub CLI auth and repo admin access. Review generated workflow PR, secret placement and repository scope. No automatic workflow included in this kit. Restrict triggers to authorized maintainers/explicit @claude request, no untrusted fork code or production secrets, minimize token permissions; use official action and pin reviewed version. Configure costs/concurrency and disable unattended merge. API or supported subscription auth follows official workflow setup; don't paste tokens into prompts or files.

## Daily usage
- On fresh latest default branch: `/next-task` (one eligible MVP story); `/implement-task F01` (specific story); `/review-task F01` (read-only review). If slash skill unavailable, send its instructions as ordinary text. Authorize feature branch push and PR creation when needed; cloud UI can create PR if CLI access unavailable.
- One task/session initially; do not use an unmerged branch's progress to pick another story. Check open PRs for active work. `progress.json` in merged default branch is authoritative. Source CSVs remain baseline; GitHub Issues are optional mirrors. A human reviews and merges. If partially done, draft PR and no completed entry. For genuinely automatic queue/parallelism, add server-side atomic claims/locking and audit later; current selector is read-only, not an orchestrator.
- F01 is first; F02 cannot start until F01 completion is merged. Do not create identity/domain features during bootstrap. Human gates G04/G05/G06 require owner approval; B02/D01 external/legal checks may also require owner input; no live financial/production operations.

## Docs and verification
Prior markdown specs and selected machine-readable artifacts are included unchanged; unresolved gaps remain. SQL and C# are references only (not compiled/executed). `scripts/backlog.py` is a read-only local helper; no automatic push, issue import, deployment or account connection. The package does not create a GitHub repository or install Claude Code.

Official docs: https://code.claude.com/docs/en/remote-control ; https://code.claude.com/docs/en/claude-code-on-the-web ; https://code.claude.com/docs/en/cloud-environments ; https://code.claude.com/docs/en/settings ; https://code.claude.com/docs/en/permissions ; https://code.claude.com/docs/en/skills ; https://code.claude.com/docs/en/github-actions ; https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-rulesets/available-rules-for-rulesets


## v0.2 external Claude Code tools
See `INSTALL_CLAUDE_TOOLS.md`, `docs/integrations/TOOL_REGISTRY.md`, and `.claude/rules/tool-routing.md`. Optional MCP examples in `config/` are not active or installed by default.

## v0.3 development kickoff and marketing track
- Start from `FIRST_DAY_START.md`, then `docs/marketing/MKT-01.md` after F01 is merged.
- Marketing stories in `docs/backlog/marketing_stories.csv` are intentionally separate from product backlog selection.

## v0.4 early revenue and Paddle architecture update (2026-11-28)
- The **first development story is still F01**. No product code exists yet.
- Paddle Billing preferred for **sandbox** implementation; merchant acceptance, local invoicing/tax treatment and owner live approval pending. iyzico is fallback only after ADR.
- Founding customer interest can be marketed without collecting money, but **actual lead storage/marketing** requires privacy notice, data-provider review and approved consent controls. Until then use a truthful mock form.
- Paid early beta can be considered **after** a working beta and verified business/tax/provider/consumer terms and security gates; never assume GVK 20/B applies. No personal IBAN/deposit shortcuts.
- Read `docs/decisions/ADR-011-paddle-billing-and-founding-customer.md`, `docs/billing/`, `docs/compliance/`.
- `python3 scripts/check_commercial_readiness.py status` shows pending conditions; `check-leads`/`check-live` exit **2** while pending. These scripts are planning safeguards, not platform security controls.
- Existing PRD/SAD/API/Database docs preserved unchanged as v0.1 references. New changes require targeted ADR, migrations, OpenAPI updates and owner review.
- Updated marketing stories in `docs/backlog/marketing_stories.csv`; extra workstream in `docs/backlog/commercial_workstream.csv`. The original 71 stories and 168 tasks are unchanged.
