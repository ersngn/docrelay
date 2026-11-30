---
name: impeccable
description: "Use to design, redesign, critique, audit, polish or animate a frontend: websites, landing pages, dashboards, app UI, components, native iOS/Android screens, or a design system (DESIGN.md)."
version: 4.12.0
user-invocable: true
disable-model-invocation: true
argument-hint: "[shape · audit|critique · animate|bolder|colorize|delight|layout|overdrive|quieter|typeset · adapt|clarify|distill · harden|onboard|optimize|polish · init|document|extract|live|generate] [target]"
license: Apache 2.0
---

> **DocRelay vendored copy, read first (owner decision, F05 tooling preflight).**
> - **Source:** `pbakaus/impeccable`, tag `skill-v4.12.0` (commit `fa1bee0b9ca2e54e3b9c06179a771e16ff224588`), path `plugin/skills/impeccable/`. Every file is blob-hash verified. The upstream `LICENSE` and `NOTICE.md` (Apache-2.0) are kept alongside.
> - **Manual invocation only.** This skill runs only when the owner or a developer types `/impeccable …`; `disable-model-invocation` is set.
> - **No native engine.** The upstream `scripts/` directory (the `impeccable` launcher, which downloads and runs a native binary) is deliberately **not** vendored. Never download, install or run the Impeccable engine or CLI, and never use `npx impeccable`. The Setup and command sections below were rewritten for the manual-only path. Where a `reference/*.md` file mentions `scripts/impeccable <verb>`, use the **DocRelay equivalents** table in Setup instead.
> - **No hooks.** `/impeccable hooks …` is not approved. Do not add SessionStart, PostToolUse or Stop hooks or background processes.
> - **Advisory only.** Findings must not override the approved Figma file, `docs/design/tokens.json`, Relay Blue `#2459D9`, Inter, or `docs/design/UI_Design_System.md`. Propose deviations in the PR; never apply them silently.
> - **Changes to this copy:** this notice, the `disable-model-invocation` line, the Verify principle, the Setup section, and the Routing, Pin, Hooks, Doctor and Foundations notes differ from upstream (upstream blob of this file: `skill-v4.12.0:plugin/skills/impeccable/SKILL.md`). `reference/*.md` is unmodified.

This skill gives you the tools and permission to make design that earns the name out-of-distribution craft. Work as an award-winning design director would: production-grade code, a clear POV, a deep grasp of what the client and its users need, and exceptional craft.

Core principles:
- Finish the job. No hedging, no shortcuts: the deliverable is complete, except assets the user must provide.
- Scale ambition to the surface's mode (see Modes). Persuade and Experience get full commitment: bold, distinct work with a point of view. On Operate and Read, ambition shows as precision and restraint, and patterns the visitor already knows earn their place.
- Verify by looking at the rendered result at the sizes it ships at (DocRelay: the Storybook stories and Playwright renders at 320/390/768/1440 px, light/dark, TR/EN; see Setup), and batch the checks: fix what one look shows before looking again.

## Setup

1. **Load DocRelay design context manually** (no launcher). DocRelay has no PRODUCT.md or DESIGN.md. These repository documents serve that role and are authoritative; read the sections your task needs:
   - `CLAUDE.md` (product invariants, TR/EN, design constraints) and `.claude/rules/marketing.md` for marketing surfaces;
   - `docs/design/UI_Design_System.md`, `docs/design/tokens.json` (Relay Blue `#2459D9`, Inter, semantic light/dark tokens) and `docs/design/UX_Screen_Spec.md` (screen IDs AUTH/BUS/REC/ADM);
   - `docs/design/FIGMA_IMPLEMENTATION.md`, with frames read through the official Figma MCP when it is authenticated;
   - `docs/development/FRONTEND_TOOLING.md` (Storybook, token guard, visual baselines).

   Mode: portal surfaces (Business, Recipient, Admin) are **Operate**; `apps/marketing` is **Persuade**.

   **DocRelay equivalents** for every `scripts/impeccable <verb>` mentioned here or in `reference/*.md`:

   | Upstream verb | Use instead |
   |---|---|
   | `context` | This step: read the documents above |
   | `shot <page>` / visual verification | `pnpm --filter @docrelay/ui storybook` (local, 127.0.0.1) or `build-storybook` then `test:visual`. Review renders in `packages/ui/test-results` or the CI `ui-visual-review` artifact. Use the Playwright MCP on local dev origins after the owner has approved it. For marketing: `pnpm --filter @docrelay/marketing test:e2e` |
   | `detect` / anti-pattern scan | `pnpm --filter @docrelay/ui test` (token guard), `test:stories` (axe on every story), then a manual review against `reference/craft-floor.md` and the audit/critique references |
   | `first-viewport`, `motion-capture`, `component-review` | The same Storybook and Playwright renders, plus a manual review against the cited reference's checklist |
   | `audit-storage`, `critique-storage`, `surface-brief`, `design-compact`, `signals`, `ignores` | Not used: report findings in the conversation or PR. Nothing is persisted to Impeccable files |
   | Any other verb (`live*`, `generate*`, `build-phase`, `comp-*`, `concept-seed`, `embed-prompt`, `font-fetch`, `generate-image`, `serve-question`, `detect-csp`, `pin`, `hooks`, `foundations`, `doctor`) | **Unavailable** in DocRelay (engine, network fetch or hooks). Say so and offer the manual review instead. Fonts come only from the approved tokens (Inter) |

   Never write PRODUCT.md, DESIGN.md, surface briefs or Impeccable config files. `init`, `document` and `extract` produce a **proposal in the conversation or PR** only; design-system changes go through the approved docs, Figma and an ADR or design change.
2. Load the request's playbook: its Commands-table reference for an explicit/implied sub-command, or [reference/new-work.md](reference/new-work.md) for a new surface, a replacement visual world, or a build from an approved comp. Some playbooks come in parts; read the part this request needs in the same step: [reference/new-work-world.md](reference/new-work-world.md) when a visual world is created or replaced (a redesign, a new look, or no established world), [reference/new-work-comp.md](reference/new-work-comp.md) for a build from an approved comp or on a comp-led build path, and [reference/critique-rubric.md](reference/critique-rubric.md) for a critique whose Assessment A runs in this context (a native platform, or no sub-agent tool); a delegated Assessment A gets the rubric's path in its prompt instead. Inspect target and incumbent visual truth before editing. When the app cannot run, start with committed visual-regression goldens or screenshot fixtures; verify target and freshness against current tokens, CSS, components, or assets, resolve conflicts, and compare theme/variant captures.
3. After resolving analysis and direction, read [reference/craft-floor.md](reference/craft-floor.md) immediately before any UI edit, including small refinements. It carries the quality floor, the absolute bans, and the reflexes no detector catches. Do not load it for planning-only work.

**No launcher in this repository:** never attempt to run, locate, download or install it, and do not report a "failure". Setup step 1 is the complete context load.

## How to design

- **The brief wins.** Honor pinned aesthetics, eras, materials, fonts, and palettes even when they conflict with a saturated-pattern warning. Redirecting a clear brief toward your taste is failure.
- **Refinement preserves; redesign replaces.** Refinement keeps the incumbent identity, behavior, copy, and everything outside scope. Ask before replacing factual copy or adding claims. Redesign keeps product truth, content, function, native affordances, and constraints, but treats the old look as evidence and anti-reference; choose a replacement world in new-work and replace DESIGN.md. Never split the difference into polish on the discarded look.
- **Loaded symbols stay out of the decoration.** A subject's world does not license emblems tied to militarism, supremacy, or hate movements as motifs, badges, or ornament, such as the Rising Sun flag's rays, the Confederate battle flag, or Nazi-era insignia and their stylised variants; reach for that world's neutral forms instead. Content that documents such a symbol as fact stays as it is.
- **Visual authority is evidence, not a filename.** Missing DESIGN.md alone does not make a project greenfield; new-work decides whether to preserve, expand, or replace the incumbent world.

## Modes

The mode names what the visitor's success looks like on this surface.

- **Persuade:** the visitor decides and acts; design is the product. Landing pages, marketing, campaigns, pricing. Earn attention and action. Ship real imagery when the brief needs it; follow the committed world, not category habit.
- **Operate:** the visitor completes a task. App UI, dashboards, editors, admin, settings, tools. Scanability, consistency, native expectations, and the real usage scene outrank expression. Brand lives in precise details.
- **Read:** the visitor understands something. Docs, articles, guides, help, changelogs. Structure for comprehension, then make the reading experience worth staying in.
- **Experience:** the visitor is inside the work itself. Portfolios, galleries, showcases. Let the artifact lead from the first viewport; the interface recedes.

Choose the mode from the requested surface, not the product, and persist it only in that surface brief. A tool's landing page is still Persuade; a fashion house's documentation is still Read; a docs index is Read, not Persuade. See [new-work.md](reference/new-work.md) for new surfaces and [operate.md](reference/operate.md) for deeper Operate/Read guidance.

## Commands

| Command | Category | Description | Reference |
|---|---|---|---|
| `craft [feature]` | Build | Deprecated alias for an ordinary new-work request | [reference/craft.md](reference/craft.md) |
| `shape [feature]` | Build | Plan UX/UI before writing code | [reference/shape.md](reference/shape.md) |
| `init` | Build | Capture durable product context in PRODUCT.md | [reference/init.md](reference/init.md) |
| `document` | Build | Generate DESIGN.md from existing project code | [reference/document.md](reference/document.md) |
| `extract [target]` | Build | Pull reusable tokens and components into design system | [reference/extract.md](reference/extract.md) |
| `critique [target]` | Evaluate | UX design review with heuristic scoring | [reference/critique.md](reference/critique.md) |
| `audit [target]` | Evaluate | Technical quality checks (a11y, perf, responsive) | [reference/audit.md](reference/audit.md) · native: [reference/audit.native.md](reference/audit.native.md) |
| `polish [target]` | Refine | Final quality pass before shipping | [reference/polish.md](reference/polish.md) |
| `bolder [target]` | Refine | Amplify safe or bland designs | [reference/bolder.md](reference/bolder.md) |
| `quieter [target]` | Refine | Tone down aggressive or overstimulating designs | [reference/quieter.md](reference/quieter.md) |
| `distill [target]` | Refine | Strip to essence, remove complexity | [reference/distill.md](reference/distill.md) |
| `harden [target]` | Refine | Production-ready: errors, i18n, edge cases | [reference/harden.md](reference/harden.md) |
| `onboard [target]` | Refine | Design first-run flows, empty states, activation | [reference/onboard.md](reference/onboard.md) |
| `animate [target]` | Enhance | Add purposeful animations and motion | [reference/animate.md](reference/animate.md) |
| `colorize [target]` | Enhance | Add strategic color to monochromatic UIs | [reference/colorize.md](reference/colorize.md) |
| `typeset [target]` | Enhance | Improve typography hierarchy and fonts | [reference/typeset.md](reference/typeset.md) |
| `layout [target]` | Enhance | Fix spacing, rhythm, and visual hierarchy | [reference/layout.md](reference/layout.md) |
| `delight [target]` | Enhance | Add personality and memorable touches | [reference/delight.md](reference/delight.md) |
| `overdrive [target]` | Enhance | Push past conventional limits | [reference/overdrive.md](reference/overdrive.md) |
| `clarify [target]` | Fix | Improve UX copy, labels, and error messages | [reference/clarify.md](reference/clarify.md) |
| `adapt [target]` | Fix | Adapt for different devices and screen sizes | [reference/adapt.md](reference/adapt.md) · native: [reference/adapt.native.md](reference/adapt.native.md) |
| `optimize [target]` | Fix | Diagnose and fix UI performance | [reference/optimize.md](reference/optimize.md) |
| `live` | Iterate | Visual variant mode: pick elements in the browser, iterate on alternatives | [reference/live.md](reference/live.md) |
| `generate [n] [action] [element]` | Iterate | Variants, versions, or alternatives of a named element to choose from in the live browser; no manual picking | [reference/generate.md](reference/generate.md) |

Routing:

- **No argument:** read [routing.md](reference/routing.md) and present its context-aware menu; never auto-run a command.
- **Explicit or clearly implied request to run a command:** load its reference (native variant on native platforms) and follow it. Ask once if two commands fit.
- **Workflow or command-selection question:** read [Workflow questions](reference/routing.md#workflow-questions).
- **Otherwise:** treat the request as general design work. Missing PRODUCT.md routes a new surface or replacement world through init, then new-work; a narrow refinement of existing code proceeds on the incumbent implementation as the DocRelay design documents direct (Setup step 1). In DocRelay, missing PRODUCT.md never routes to init: the repository documents are the product context.
- `teach` aliases `init`. `craft` is a deprecated alias for ordinary new-work and adds nothing. `shape` owns task discovery, then enters new-work only for visual-world and surface-concept decisions.

`live` and `generate` need the browser engine and are unavailable in DocRelay; propose variants as code or Storybook stories instead.

**Pin / Unpin, Hooks, Doctor, Foundations:** unavailable in DocRelay. They need the native engine, or they install hooks that the owner has not approved. Do not load `reference/hooks.md`, `reference/doctor.md` or `reference/foundations.md` to act on them; tell the user they are disabled by owner decision.

**Never repair drift as a side effect of a design task.** A `CONTEXT_STALE` finding is reported, not acted on, unless the user asks. The one exception is a finding marked `auto`, which the next write to that file performs anyway.