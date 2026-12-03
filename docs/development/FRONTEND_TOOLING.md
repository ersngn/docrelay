# Frontend tooling (F05 preflight)

This document covers the component-development and browser-test tooling for `@docrelay/ui`, and the Claude Code tools for frontend work. F05-T01 added the shared component library (see `packages/ui/README.md`); layouts, route guards and i18n belong to F05-T02/T03.

## Design constraints the tooling enforces
- **One token source:** `@docrelay/design-tokens`, a drift-checked copy of `docs/design/`, provides Relay Blue `#2459D9`, Inter and the semantic light/dark tokens. `packages/ui/src/styles.css` imports `theme.css` and nothing else.
- **shadcn/ui:** components are *copied and adapted*.
  - The adapted components use `dr-*` utilities (`bg-dr-primary`, `text-dr-text`, `rounded-dr-md` …).
  - shadcn's default variables (`--background`, `--primary`, `--ring` …), Tailwind palette colours (`bg-zinc-900`, `text-primary` …) and colour literals are rejected by `packages/ui/test/token-guard.test.mjs`.
- **Accessibility:**
  - Every story is an axe test (`a11y.test: "error"`, WCAG 2.0/2.1/2.2 A and AA tags).
  - The visual suite also runs axe, and checks for horizontal overflow at every width.
- **Review matrix:** widths 320, 390, 768 and 1440 px × themes light and dark × locales `tr` and `en`. The Storybook toolbar sets `<html data-theme lang>` exactly as the apps do.
- **Data:** synthetic UI fixtures only. Storybook and Playwright bind to `127.0.0.1`; never expose them publicly.

## Package layout (`packages/ui`)
| Path | Purpose |
|---|---|
| `components.json` | shadcn/ui configuration: style `new-york`, RSC, `src/styles.css`. Aliases point to `@docrelay/ui/…`. `registries: {}` means no third-party registries |
| `src/lib/cn.ts` | `cn()` (`clsx` + `tailwind-merge`); unit-tested with `dr-*` classes |
| `src/foundations/Foundations.stories.tsx` | Tooling smoke story (tokens, Inter, focus). Not a product component |
| `src/components/<group>/<Name>.tsx` + `.stories.tsx` | F05-T01 components, one package export per component (`@docrelay/ui/button`, …). Each has a visual `Matrix` story and `no-visual` interaction stories (keyboard, ARIA, focus) |
| `src/status/statuses.ts` | Typed status dictionary (UI_Design_System.md §06), checked against `tokens.json` and the OpenAPI enums by `test/status.test.ts` |
| `src/fonts.css` | Registers Inter (Latin + Latin Extended) from `@fontsource-variable/inter` under the token family name `Inter`. Apps import `@docrelay/ui/fonts.css` once |
| `test/library.test.mjs` | Inventory contract: every approved component is exported and has a `Matrix` story |
| `.storybook/` | Storybook 10 (`@storybook/nextjs-vite`), telemetry disabled, addons `a11y` and `vitest`, theme/locale toolbar, approved viewports |
| `vitest.config.ts` | Runs every story in headless Chromium (Vitest browser mode, Playwright provider) |
| `visual/` | Playwright spec against the static Storybook. It reads `storybook-static/index.json` at collection time and generates one bounded, separately reported test per story × theme × locale × width (overflow, axe on the whole document including portals, screenshot). For every `Matrix` story it also checks ≥ 44×44 px targets at 320/390 px, no overflow or clipped text at 200 % text size, and no running animation/transition under `prefers-reduced-motion`; plus keyboard-focus tests per theme and locale. `serve-static.mjs` serves the build on 127.0.0.1, with path-boundary checks covered by `test/serve-static.test.mjs` |
| `../../tests/fixtures/synthetic/ui-visual/` | Committed Linux baselines. This is the only image location the hygiene guard allows |

## Commands
```bash
pnpm install --frozen-lockfile
pnpm --filter @docrelay/ui storybook          # http://127.0.0.1:6006 (local only)
pnpm --filter @docrelay/ui test               # cn + token guard (also part of `pnpm verify`)
pnpm --filter @docrelay/ui test:stories       # story play tests + axe in Chromium
pnpm --filter @docrelay/ui build-storybook    # → packages/ui/storybook-static (gitignored)
pnpm --filter @docrelay/ui test:visual        # visual/axe/overflow; needs build-storybook first
```
- **Local Chromium:** `test:stories` needs Chromium for Playwright 1.65.1. Install it with `pnpm --filter @docrelay/ui exec playwright install chromium`.
- **Local visual runs:** run on macOS, they only report differences. The canonical baselines are Linux renders, see below.

## Visual baselines (Linux, CI-generated)
- **Environment:** baselines and comparisons both run in the CI job `ui-components`. It uses the pinned image `mcr.microsoft.com/playwright:v1.65.1-noble@sha256:1507cbfc…f525579`. The job asserts that the container's Playwright equals the locked `@playwright/test` 1.65.1.
- **Expected set:** `visual/matrix.ts` derives it from the built Storybook index: every story not tagged `no-visual`, at every theme, locale and width (`<story-id>--<theme>-<locale>-<width>.png`). The spec and the preflight share this module, and no count is hard-coded.
- **Fast preflight:** `node visual/check-baselines.ts` (run from `packages/ui` after `build-storybook`). It takes seconds and starts no browser. It lists missing, orphaned and malformed baselines and incomplete stories, and exits 1 on any of them.
- **CI tiers (`ci.yml`, `ui-components`):** the job runs only when change-aware CI selects the frontend scope (or for
  candidates; `docs/development/CI_EXECUTION_POLICY.md`). A backend-only PR that becomes ready renders no matrix.
  | Event | Story tests + axe | Preflight | Visual matrix |
  |---|---|---|---|
  | Draft PR commit | ✔ | ✔ (fails the job on gaps) | **not run**: the job summary says so explicitly; drafts cannot be merged |
  | PR opened/ready for review/updated while ready, push to `main`, manual run | ✔ | ✔ | one pass over **every existing** baseline (`UI_VISUAL_SCOPE=existing`); missing ones fail via the preflight instead of being rendered just to fail |
  | Manual `visual_mode=candidates` | n/a | n/a | one render pass into an artifact for review only; other jobs are skipped |
- **CI never writes baselines.** On a comparison failure, only renders, diffs and `error-context.md` are uploaded (`ui-visual-failures`, 7 days). No traces, HTML report or `test-results` tree.
- **Branch protection:** this private repository's plan has no required checks or rulesets (the API returns 403). Merging is a human gate, so confirm that the full visual matrix ran and passed on the reviewed HEAD. A draft-tier run is **not** that evidence.
- **Adding or changing a baseline:**
  1. Push the branch. The preflight names the missing or orphaned files; a comparison failure uploads `ui-visual-failures`.
  2. Render candidates once: `gh workflow run ci.yml --ref <branch> -f visual_mode=candidates [-f visual_grep='Forms/Select']`. Then download `ui-visual-candidates` (PNGs only).
  3. Inspect every candidate.
  4. Copy only the approved renders to `tests/fixtures/synthetic/ui-visual/`, delete orphaned files, and run the preflight locally.
  5. Commit with the review noted in the PR.
- **Runtime (measured, run 46402578974):** setup + story tests take about 1.5 min, and one full matrix pass about 11.5 min with Playwright's default workers. More workers were slower (16.6 min). The job timeout is 25 min. If the suite grows further, shard the visual step rather than dropping matrix entries or loosening thresholds.
- Never weaken thresholds (`maxDiffPixelRatio` 0.002) or accessibility rules to get a green build.

## Claude Code tools for frontend work
| Tool | Status | Scope / safeguards |
|---|---|---|
| Superpowers 7.0.2 (`superpowers@claude-plugins-official`) | Enabled in committed `.claude/settings.json` (`enabledPlugins`), so it is active in every worktree | Development discipline and TDD |
| Figma 2.2.211 (`figma@claude-plugins-official`) | Enabled the same way. **The single authoritative Figma MCP** (`https://mcp.figma.com/mcp`) | Read-only use of `https://www.figma.com/design/VjVePU52x4HyvX7rohWSNe`. The owner authenticates with OAuth through `/mcp`. No token is ever stored in the repository |
| Duplicate `plugin:brand-voice:figma` | To be **toggled off** in `/mcp` per project (owner). The rest of brand-voice stays enabled | Same endpoint as the official plugin (tool-routing: no duplicate registrations) |
| Impeccable skill 4.12.0 | Vendored in `.claude/skills/impeccable/` (tag `skill-v4.12.0`, commit `fa1bee0`, blob-hash verified, Apache-2.0) | **Manual `/impeccable` only.** No `scripts/` engine, no native binary download, no hooks, no background process. Its Setup loads the DocRelay design docs, and an equivalents table maps every launcher verb to Storybook/Playwright or to "unavailable". `scripts/tests/test_vendored_skills.py` guards this. Advisory: findings never override Figma or tokens |
| shadcn MCP (`shadcn` 4.23.1) | Project `.mcp.json`; pinned root devDependency (lockfile integrity) | Browses the shadcn registry only (`registries: {}`). Components are added by a person with `pnpm exec shadcn add <c> -c packages/ui` and then adapted to `dr-*` tokens. The token guard fails until that is done. The CLI reads `.env` files for registry auth; keep none in the repository |
| Playwright MCP (`@playwright/mcp` 0.0.86) | Project `.mcp.json`; pinned root devDependency | `--headless --isolated --browser chromium`, local dev origins only (`127.0.0.1` / `localhost` ports 3000, 3001, 6006), output in gitignored `.playwright-mcp/`. `--allowed-origins` is a convenience, not a security boundary: never point it at production or real customer data. It pins its own Playwright (1.66.0-alpha-2026-11-18), separate from the test Playwright 1.65.1; if that Chromium build is missing, the server's error names the install command. Only the MCP handshake and tool listing were verified in the preflight; a live browsing session is verified after the owner approves the server in `/mcp` |
| UI/UX Pro Max | Not installed (optional) | Recommendations only; never overrides Figma or tokens |
| Agentation, Caveman, Claude-Mem, Anytype, Graphify, Understand Anything | Not installed in this task | See `INSTALL_CLAUDE_TOOLS.md` |

Project `.mcp.json` servers need a one-time approval per user (`/mcp`). `claude mcp list` shows them as pending until approved.

## Package / version / license matrix (F05-T01 runtime additions, owner-approved 2026-11-30)
| Package | Version | License | Where |
|---|---|---|---|
| radix-ui (and its `@radix-ui/*`, `@floating-ui/*`, `aria-hidden`, `react-remove-scroll*`, `use-*` tree) | 1.8.1 | MIT | ui (runtime) |
| class-variance-authority | 0.7.1 | Apache-2.0 | ui (runtime) |
| lucide-react | 1.84.0 | ISC | ui (runtime) |
| @fontsource-variable/inter | 5.3.0 | OFL-1.1 (font) / MIT | ui (runtime; moved from dev) |
| @docrelay/api-types | workspace | private | ui (types only, status enums) |

## Package / version / license matrix (new in this preflight)
| Package | Version | License | Where |
|---|---|---|---|
| storybook, @storybook/nextjs-vite, @storybook/addon-a11y, @storybook/addon-vitest | 10.6.9 | MIT | ui (dev) |
| vitest, @vitest/browser, @vitest/browser-playwright | 5.1.2 | MIT | ui (dev) |
| vite | 8.4.0 | MIT | ui (dev) |
| playwright, @playwright/test | 1.65.1 (same as marketing) | Apache-2.0 | ui (dev) |
| axe-core | 4.14.1 (same as marketing) | MPL-2.0 (unmodified, test-only) | ui (dev) |
| @fontsource-variable/inter | 5.3.0 | OFL-1.1 (font) / MIT | ui (dev; Storybook preview only) |
| clsx | 2.1.1 | MIT | ui |
| tailwind-merge | 3.7.1 | MIT | ui |
| next, react, react-dom, tailwindcss, @tailwindcss/postcss, typescript, eslint, eslint-config-next | the repository's existing versions | MIT / Apache-2.0 | ui (dev / peer) |
| shadcn | 4.23.1 | MIT | root (dev; MCP + CLI) |
| @playwright/mcp | 0.0.86 | Apache-2.0 | root (dev; MCP) |

- **Compatibility:**
  - `@storybook/nextjs-vite` 10.6.9 supports Next 16, React 19 and Vite 8.
  - `@storybook/addon-vitest` supports Vitest 5.
  - Vitest 5 supports Node ≥26.
- **Peer exception:** one narrow exception was added, `tsconfck>typescript: 6.0.3` (`vite-tsconfig-paths` declares `typescript@^5`). It follows the existing `openapi-typescript` exception.
- **Install scripts:** the only new install script is `esbuild`'s `postinstall` (the platform binary from npm).
