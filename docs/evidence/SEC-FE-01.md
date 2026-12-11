# SEC-FE-01 — Frontend dependency security remediation

- **Work package:** owner-authorized security maintenance ("Frontend Dependency Security Remediation", 2026-12-11). Not a
  backlog story; no `progress.json` entry; no execution-plan change. T01 implementation is suspended until this package
  is merged and its main CI is green.
- **Prerequisites verified:**
  - PR #56 merged by the owner as `f893bd996d2b1e44822849466fd70abbefc76c31`, a tree identical to the reviewed
    `ac97094`.
  - Main push CI 48836277719 on that commit succeeded, including the job named `CI gate`.
  - No overlapping development PR (open: Dependabot #31 and #35 only).
- **Branch:** `task/SEC-FE-01-frontend-dependency-remediation` from `f893bd9`.
- **Risk:** MEDIUM. A security-relevant development-dependency resolution change, with no application code (precedent:
  `CVE-2026-128145.md`). A `security-reviewer` review is required.

## 1. Advisories before and after (`pnpm audit`, pnpm 9.15.9, the same registry advisory data)

| Advisory | Severity | Package, locked version | Affected range, fixed in | Before | After |
|---|---|---|---|---|---|
| GHSA-w3gc-668g-rf8f / CVE-2026-137197 | High | cross-spawn 7.1.0 | >=7.0.0 <7.1.1, fixed in 7.1.1 | present | **resolved** (7.1.1) |
| GHSA-3924-r96c-gp9w / CVE-2026-141514 | Low | minimatch 11.0.9 | >=11.0.6 <=11.0.9, fixed in 11.0.10 | present | **resolved** (11.0.10) |
| GHSA-g3hv-75wg-m249 / CVE-2026-118764 | Moderate | minimatch 10.2.6 | >=7.0.0 <11.0.1, fixed in 11.0.1 | present | deferred (§4) |
| GHSA-c859-jr93-m5j4 / CVE-2026-140006 | Moderate | minimatch 10.2.6 | >=7.4.0 <=11.0.7, fixed in 11.0.8 | present | deferred (§4) |
| GHSA-qxr8-q827-836c / CVE-2026-137196 | Moderate | glob 13.0.7 | >=13.0.5 <=14.0.5, fixed in 14.0.6 | present | deferred (§4) |
| GHSA-c6wh-w8c3-cv3g / CVE-2026-144291 | Moderate | glob 13.0.7 | <=14.0.5, fixed in 14.0.6 | present | deferred (§4) |

Totals: before 1 High, 4 Moderate, 1 Low; after 4 Moderate. No new advisory was introduced. The repository is **not**
vulnerability-free.

## 2. Dependency paths and resolution

All paths are development-only. `pnpm why -r --prod` finds none of the three packages in any production tree.

| Package | Paths (parent → declared range) | Before → after |
|---|---|---|
| cross-spawn | `shadcn` 4.23.1 (root dev) → `execa` 9.6.1 (`^7.0.6`) and `@dotenvx/dotenvx` 1.75.1 → `execa` 5.1.1 (`^7.0.3`); `eslint` 9.39.5 (`^7.0.6`; marketing and portal lint, `eslint-config-next`) | 7.1.0 → **7.1.1** (61 path instances) |
| minimatch 11 | `shadcn` → `ts-morph` 28 → `@ts-morph/common` 0.29.1 (`^11.0.1`); `@typescript-eslint/typescript-estree` 8.74.0 (`^11.0.1`, portal lint; **a path the T01 §18 triage did not list**, also dev-only) | 11.0.9 → **11.0.10** |
| minimatch 3.1.5, 5.1.9 | eslint and its plugins; `@redocly/openapi-core` | unchanged; outside every advisory range |
| minimatch 10.2.6, glob 13.0.7 | `@storybook/nextjs-vite` 10.6.9 → `@storybook/react-vite` 10.6.9 → `@joshwooding/vite-plugin-react-docgen-typescript` 0.7.0 (`glob ^13.0.1`) → `glob` 13.0.7 (`minimatch ^10.2.2`) | unchanged (deferred) |

**Compatibility:** every parent declares a caret range that already admits the patch version, so no parent changes.
**Licences** are unchanged (cross-spawn MIT; minimatch BlueOak-1.0.0). **Runtime dependencies** of both packages are
unchanged from the previous patch (`which`, `path-key`, `shebang-command`; `brace-expansion`,
`@isaacs/nonrecursive-glob-match`). Newer patch versions exist (cross-spawn 7.1.2, minimatch 11.0.12); the owner-authorized
targets were used, not a refresh.

**Strategy:** `pnpm update -r --depth Infinity --lockfile-only cross-spawn@7.1.1 minimatch@11.0.10` changed nothing,
because pnpm applies versioned updates only to direct dependencies. A resolution override is therefore required. It is
scoped by major version in the root `package.json`:

```json
"overrides": { "cross-spawn@^7": "7.1.1", "minimatch@^11": "11.0.10" }
```

The selectors match only requests within those majors, so minimatch 3.x, 5.x and 10.x are untouched. No direct
dependency was added.

## 3. Package and lockfile diff

`git diff --numstat` against `f893bd9`:

- `package.json`: 4 insertions, 0 deletions (the `pnpm.overrides` block above).
- `pnpm-lock.yaml`: 15 insertions, 11 deletions. These cover the `overrides:` header, the two package entries (version and
  integrity) and the five parent edges (`execa` ×2, `eslint`, `@ts-morph/common`,
  `@typescript-eslint/typescript-estree`).
- The integrity hashes equal the registry's `dist.integrity` for cross-spawn 7.1.1 and minimatch 11.0.10.
- No other package or version changed: the importers section is unchanged; minimatch 3.1.5, 5.1.9 and 10.2.6 keep
  their integrity hashes and edges; there are no new transitive packages or install scripts. The pre-change lockfile
  copy was verified byte-identical to `f893bd9:pnpm-lock.yaml`.

**Override lifecycle (security review M1).** The overrides pin exact versions. Future patch releases therefore do not
arrive through a lockfile refresh, and a parent that later requires a higher `^7` or `^11` minimum would still resolve
the pin. **Removal condition:** remove both overrides at the next owner-authorized dependency refresh, as soon as every
parent resolves a patched version without them; re-check them on any Dependabot or audit alert for these packages.
Widening them to `^7.1.1` / `^11.0.10` would let resolution go beyond the authorized targets, so that is an owner choice
outside this package.

## 4. Deferred advisories (minimatch 10.2.6, glob 13.0.7)

- **Exposure:**
  - Development-only, through the Storybook React docgen plugin.
  - Storybook's preset (`@storybook/react-vite` 10.6.9 `preset.js`) loads that plugin only when
    `reactDocgen === "react-docgen-typescript"`, TypeScript resolves, and `experimentalDocgenServer` is off.
    `packages/ui/.storybook/main.ts` does not set `typescript.reactDocgen`, so Storybook's default
    (`reactDocgen: "react-docgen"`, from the core common preset) applies and the plugin is not loaded.
  - When loaded, the plugin's glob patterns come from the Storybook configuration, not from untrusted input.
  - Not reachable from production, from user input or from CI-supplied data. This is unchanged from T01 §18, and
    severity is unchanged.
- **Why deferred:** the fixes need `glob` 14.0.6 or later and `minimatch` 11.0.1 or later, both major upgrades:
  - The plugin 0.7.0 pins `glob ^13.0.1`, and `glob` 13 pins `minimatch ^10.2.2`.
  - Upstream plugin 0.9.x replaced `glob` with `tinyglobby`, but `@storybook/react-vite` 10.6.9 requires the plugin at
    `^0.7.0` (0.7.x only).
  - Forcing an incompatible major across those ranges is not authorized.
- **Trigger and recommended action:** remediate when a `@storybook/react-vite` / `@storybook/nextjs-vite` release
  accepts plugin 0.9 or later (or drops `glob`). Then update Storybook in a separate maintenance package with the full UI
  checks.
- **Tracking:** this section is the follow-up record. No issue or backlog item was created, because this package
  creates no backlog records; the owner may open a tracking issue.
- Nothing is suppressed, and the audit configuration is unchanged.

## 5. Verification (local, macOS arm64, Node 26.13.1, pnpm 9.15.9)

| Check | Result |
|---|---|
| `pnpm install --frozen-lockfile` | success |
| `pnpm audit` after | 4 Moderate (the deferred ones); High and Low resolved; nothing new |
| `pnpm verify` (lint, typecheck, build, test) | success. Tests: design-tokens 5/5, api-types 2/2, ui 58/58, marketing 64/64, portal 156/156 |
| `pnpm --filter @docrelay/ui build-storybook` | success |
| `pnpm --filter @docrelay/ui test:stories` (Storybook story and a11y tests) | 32 files, 103/103 |
| Visual regression, marketing and portal browser E2E | run by the change-aware CI (lockfile change → frontend scope); Linux baselines |
| Repository hygiene, `backlog.py validate`, script tests, `check_dependency_plan.py` | passed |
| Gitleaks 8.30.1, whole branch | recorded in the PR |

## 6. Independent review

`security-reviewer` (read-only): no Blocker or Major.
- It confirmed: the override selectors cannot reach other majors; the lockfile changes are limited to the intended
  entries; licences, dependencies and install scripts are unchanged; the audit ranges are right; the Storybook loading
  claim and the deferral reasoning hold.
- M1 (override removal condition): added in §3.
- M2 (diff statistics): corrected from `git diff --numstat`.
- N1 (the docgen default made explicit) and N2 (tracking reference) addressed in §4.
- N3 (claims needing a run): R1–R3 were executed. Results:
  - scope: only the 3 expected paths;
  - baseline lockfile byte-identical to `f893bd9`;
  - integrity equals the registry `dist.integrity` for both packages;
  - `pnpm why -r` resolves cross-spawn 7.1.1 only and minimatch 3.1.5, 5.1.9, 10.2.6 and 11.0.10 only;
  - none of them in any production tree.
