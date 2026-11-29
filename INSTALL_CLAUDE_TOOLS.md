# DocRelay — Claude Code integration runbook (2026-11-27)

This extends `README_SETUP.md` from Starter Kit v0.1. It does not install any external code automatically. Review each repository, requested hooks, permissions, and data flow before executing commands. Commands prefixed with `/` belong in the **Claude Code interactive prompt**, not a shell. Others run in a terminal.

## 0. Prerequisites and baseline

- Latest supported Claude Code; GitHub authenticated; DocRelay repo on a clean feature branch. A repo belonging to the current GitHub account was not modified for this kit.
- Local: .NET 10 SDK, Node 22+, Python 3.11+, `uv`, Git, browser, Docker/Podman. F01 should pin these versions for CI.
- Take a copy of `.claude/settings.json`, local user Claude config and `.mcp.json` before new plugin installs; plugins may add hooks.
- Do not put Anytype API key, other tokens, access cookies or production data into committed files or shell command history.

## 1. Install core: Superpowers and Figma

Run inside Claude Code:

```text
/plugin install superpowers@claude-plugins-official
/plugin install figma@claude-plugins-official
```

If Figma plugin installation is unavailable, **alternative** in shell (NOT both):

```bash
claude mcp add --transport http --scope user figma https://mcp.figma.com/mcp
```

Then in Claude Code run `/mcp`, authorize via Figma OAuth, verify access to `https://www.figma.com/design/VjVePU52x4HyvX7rohWSNe`. Actual write access depends on seat and file permissions.

## 2. Frontend skills and auditing

Inside Claude Code:

```text
/plugin marketplace add nextlevelbuilder/ui-ux-pro-max-skill
/plugin install ui-ux-pro-max@ui-ux-pro-max-skill
```

**Impeccable (owner decision, F05 tooling preflight):** do **not** run `npx impeccable install`, the CLI, or the plugin, because they add SessionStart, PostToolUse and Stop hooks and a native-binary download. A reviewed, manual-only skill copy (v4.12.0, without the engine) is committed at `.claude/skills/impeccable/`; invoke it with `/impeccable audit <target>`. Frontend component and browser-test tooling (Storybook, shadcn MCP, Playwright MCP) is documented in `docs/development/FRONTEND_TOOLING.md`.

## 3. Security audits

Terminal, after reviewing the skill:

```bash
npx skills add https://github.com/cloudflare/security-audit-skill --skill security-audit
```

Use sandboxed synthetic fixtures; first run after F02 RLS/Auth implementation and repeat before launch. Execute destructive security probes only in an OS-enforced isolated environment.

## 4. Code graph (opt-in after F01)

Terminal:

```bash
uv tool install graphifyy
graphify install --project
```

Then in Claude Code: `/graphify .` when codebase has enough code to analyze. Don't enable strict read/grep guards at first. Avoid sending proprietary source to hosted Graphify services without approval.

An optional **alternative** is Understand Anything in Claude Code:

```text
/plugin marketplace add Egonex-AI/Understand-Anything
/plugin install understand-anything
```

Then `/understand` manually for a module; review `.ua/` data before committing. No always-on post-commit graph in phase 1.

## 5. Anytype local MCP (optional)

Official source: `https://github.com/anyproto/anytype-mcp`.

1. In Anytype Desktop: App Settings > API Keys > Create key. Limit it to a dedicated DocRelay space if your Anytype setup supports permissions.
2. `config/mcp-local.optional.example.json` demonstrates a shared config with environment-based credentials, but do **not** blindly commit an active project `.mcp.json`: cloud sessions cannot reach your localhost Anytype API.
3. **Recommended:** register the local MCP with an environment-variable reference (not a literal credential). Start the shell in which you will launch Claude Code and source the optional prompt script below. It prompts for your key without saving it to disk.

```bash
source config/anytype-environment.example.sh
claude mcp add-json anytype '{"type":"stdio","command":"npx","args":["-y","@anyproto/anytype-mcp"],"env":{"OPENAPI_MCP_HEADERS":"${ANYTYPE_MCP_HEADERS}","ANYTYPE_API_BASE_URL":"${ANYTYPE_API_BASE_URL:-http://127.0.0.1:31009}"}}' --scope user
claude mcp list
```

Alternatively, follow Anytype's official CLI example after considering that passing a literal key in command arguments can appear in shell history or config. The registered `~/.claude.json` entry above holds a variable reference only. Official default API base URL is `http://127.0.0.1:31009`; use `ANYTYPE_API_BASE_URL` only for a custom API instance.

Anytype use cases: PRD drafts, ADR discussion notes, release notes, product questions. The merged docs under `docs/` remain authoritative. Do not expose Anytype desktop API to the public Internet just for remote cloud access.

## 6. Agentation for local frontend feedback

After a Next.js app exists (from repository root or frontend package directory, according to workspace layout):

```bash
npm install agentation -D
```

Example dev-only mounting (not shipped to production):

```tsx
import { Agentation } from 'agentation';
// Render only when process.env.NODE_ENV === 'development',
// and preferably lazy-load for production tree shaking:
{process.env.NODE_ENV === 'development' ? <Agentation /> : null}
```

For live MCP feedback (optional, local machine):

```bash
claude mcp add --scope local agentation -- npx -y agentation-mcp server
```

Use `<Agentation endpoint="http://localhost:4747" />` when connecting to the local feedback server. Avoid exposing port 4747 to public networks. Use only synthetic data. Agentation expects React 18+ and desktop browser.

## 7. Optional tools (install selectively)

Claude-Mem (session memory and hooks; check telemetry/provider):

```bash
npx claude-mem install
npx claude-mem telemetry disable
```

Review installer account/provider prompts, cloud sync and any analytics before agreeing. **Never** use its output as authoritative acceptance evidence.

Caveman: do not install its full routing CLI by default. Optional isolated trial:

```text
/plugin marketplace add JuliusBrussee/caveman
/plugin install caveman@caveman
```

Check current telemetry/routing terms, output fidelity, security and interactions with other hooks; disable online routing by default. Full CLI has additional behavior beyond a simple skill.

Taste Skill (marketing pages, terminal):

```bash
npx skills add https://github.com/Leonxlnx/taste-skill --skill design-taste-frontend
```

Humanizer (only help pages and landing copy, in Claude Code):

```text
/plugin marketplace add blader/humanizer
/plugin install humanizer@humanizer
```

Do not apply Humanizer to legal notices, customer data, specs, JSON API outputs, security findings or audit trails.

## 8. Validate installed tools

In terminal:

```bash
claude --version
claude mcp list
python3 scripts/doctor_claude.py
```

Within Claude Code: `/mcp`, `/plugin`, and prompt: 'List active skills and MCP servers; do not invoke them.'

## 9. Day-to-day flow

1. GitHub backlog selects next dependency-ready story (from merged default branch).
2. Superpowers plans and implements with tests and isolated branch.
3. Backend: Graphify on demand; frontend: Figma + UI/UX Pro Max + Impeccable; security: Cloudflare review in sandbox.
4. GitHub Actions runs deterministic build/test. Claude reports evidence and opens draft PR if permitted; you approve merge. Update Anytype notes after merging, never instead of Git evidence.

### Suggested prompt

'Implement only the next dependency-ready DocRelay backlog story. Read CLAUDE.md and approved docs. Follow Superpowers planning/TDD. Call Figma only for frontend stories. Run relevant checks, keep sensitive data inside the repo sandbox, and open a draft PR from your feature branch. Do not merge, publish, deploy or modify architecture without approval.'

## 10. Known integration constraints

- Cloud sessions do not inherit your localhost Anytype daemon, Agentation feedback server, user-scoped claude-mem state, or local Graphify index. Reinstall/rehydrate only as needed; never pretend it is shared.
- Installing plugins globally on your desktop does not automatically install them in Claude Code's cloud container. Verify tools in each execution environment.
- Every third-party installation can change with releases; pin tested versions/tags for reproducibility when you choose a stable baseline.
- Figma source file from v0.1 was generated using editable layers but not every alternate state was finished. Confirm approved states before coding.
