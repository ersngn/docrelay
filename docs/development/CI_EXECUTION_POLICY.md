# CI execution policy (change-aware CI)

- **Status:** mandatory since CI-OPT-01 (owner-authorized 2026-12-03; evidence `docs/evidence/CI-OPT-01.md`).
- **Implementation:**
  - `.github/workflows/ci.yml`;
  - classifier `scripts/ci_scope.py`;
  - aggregate gate `scripts/ci_gate.py`;
  - tests `scripts/tests/test_ci_scope.py`, `test_ci_gate.py`, `test_ci_workflow.py`.

**The rule:** all applicable checks selected by change-aware CI must pass. Full cross-stack CI is required when both
scopes are affected, when the CI classification requires it, or when it is explicitly authorized. Change-aware CI
saves runner time by **not running irrelevant scopes**. It never reduces the tests inside a selected scope.

**What "full cross-stack CI" means here:**
- every check of every affected stack runs, with `CI gate` green;
- an automatic run whose classification selects backend and frontend (with contract where the contract is affected)
  satisfies it;
- `scope=full` is the explicit manual form: it also runs `contract`, and the owner may require it, for example before a
  release.

## 1. Jobs and scopes

| Job | Scope | Runs when |
|---|---|---|
| `classify` (Change classification) | — | always |
| `hygiene` (repository hygiene and backlog scripts) | always on | every run except visual-candidate rendering |
| `contract` (OpenAPI breaking-change check) | `contract` | the contract is selected |
| `backend` (.NET build, unit, architecture, integration; D01 offline browser regression) | `backend` | the backend is selected |
| `frontend`, `marketing-e2e`, `portal-e2e`, `ui-components` | `frontend` | the frontend is selected (`ui-components` also for candidates) |
| `gate` (`CI gate`) | — | always, after every other job; check name per §4 and §6 |

**Always-on repository checks** (`hygiene`), on every change including documentation:
- the secret and test-data guard;
- the script unit tests (including these classifier tests);
- backlog validation;
- the dependency-plan check;
- the generated problem-resource drift check.

## 2. Classification rules (first matching rule wins; `scripts/ci_scope.py` `RULES`)

| Paths | Scopes | Why |
|---|---|---|
| `.github/workflows/*`, `scripts/ci_scope.py`, `scripts/ci_gate.py` | all | CI orchestration (conservative) |
| `docs/api/openapi.yaml` | contract + backend + frontend | contract check; backend route-contract test; `api-types` and `ui` consume it |
| `docs/api/compatibility-exceptions/*`, `scripts/check_openapi_breaking.sh`, `scripts/openapi_compat_exceptions.py`, `scripts/openapi_exception_controls.py` | contract | compatibility check inputs and implementation |
| `docs/api/error_catalog.json` | backend | problem catalog and resource tests (the drift check is always on) |
| `docs/architecture/storage-remote-validation-matrix.md`, `docs/development/RAW_SQL_INVENTORY.md` | backend | Markdown read by backend tests |
| `docs/design/tokens.json`, `tokens.css`, `tailwind.css` | frontend | design-token drift test |
| `package.json`, `pnpm-lock.yaml`, `pnpm-workspace.yaml`, `.npmrc`, `.nvmrc`, `packages/{ui,api-types,design-tokens}/package.json`, `apps/portal/package.json` | backend + frontend | the backend job installs these dependency trees for its browser tests (pinned Playwright) |
| `.gitattributes` | backend | checkout normalization of the hash-pinned migration SQL |
| `DocRelay.slnx`, `global.json`, `Directory.*.props/targets`, `NuGet.config`, `.config/dotnet-tools.json`, `.editorconfig` | backend | .NET build, SDK, packages, analyzers |
| `infra/db/*`, `infra/docker/*` | backend | database bootstrap |
| `src/*` (except `*.md`) | backend | backend source |
| `tests/fixtures/synthetic/ui-visual/*` | frontend | visual baselines |
| `tests/*` (except `*.md`) | backend | backend tests, harnesses, fixtures |
| `apps/*`, `packages/*` (except `*.md`) | frontend | frontend apps and packages |
| Documentation: `docs/*` Markdown and images, reference data (`docs/api` catalogs, `docs/database/*`, `docs/backlog/*`, `docs/compliance/*`, `docs/integrations/*`, `docs/evidence/*`), root `*.md`, `.claude/*`, `config/*`, `.github` metadata, `scripts/*` | none | not a build or test input; the always-on checks still run |
| **anything else** | **all** | unknown: conservative |

- **No blanket `docs/**` exclusion.** Executable inputs under `docs/` are listed explicitly. Unknown file types under
  `docs/` fall to "anything else".
- **Completeness is enforced by two tests:**
  - `test_every_tracked_file_is_classified_by_an_explicit_rule` fails when a tracked file matches no rule.
  - `test_files_referenced_by_code_classify_into_the_consuming_scope` scans backend and frontend code for literal
    repository paths (`docs/`, `infra/`, `config/`, `scripts/`, `.github/`). It fails when such a file does not
    select the consuming scope, unless the reference was reviewed and listed in `DOCUMENT_POINTERS` (comments and
    messages that only point a reader at a document).
- **Limits:**
  - The documentation rules are wildcards, so the first test cannot detect a new *input* under them; the scan can.
  - The scan sees only literal paths: a path built from separate segments (`Path.Combine("docs", …)`) needs a rule
    added by its author.
  - When code starts reading a new file, add or adjust a rule and a literal test case in the same PR.
- **Every change is covered:** renames classify both the old and the new path; additions, modifications and deletions
  are all classified.

## 3. Comparison ranges (fail closed)

| Event | Range |
|---|---|
| `pull_request` | The tested PR merge commit: first parent → merge commit, which is the cumulative effect of every PR commit. If the head itself is checked out: merge-base(base, head) → head |
| `push` to `main` | `before` → `after`; it covers multi-commit pushes and merge commits |
| `workflow_dispatch`, `scope=auto` | merge-base(`origin/main`, ref) → ref |

- **Fail closed:** in every case, an unresolvable range or an empty diff selects **every scope**, with the reason in
  the summary. Uncertainty never skips a check. Examples:
  - a missing, zero or invalid `before`;
  - a revision that is neither the merge commit nor the head;
  - a missing `origin/main`;
  - unrelated histories (no merge base);
  - any failing git command.
- **Pushes to `main` never cancel each other:** each push has its own concurrency group (`ci-<sha>`). The reason is
  that a push run covers only `before..after`: a later push, or a run dispatched on `main`, must not cancel the run
  that validates an earlier merge.
  - Every push run on `main` must end green, not only the tip's.
  - Do not use `[skip ci]` on `main`: the skipped push's range would never be validated after integration.
  - Branch and PR runs still cancel superseded runs of the same ref.
- **Git invocation:** without a shell, with NUL-separated output; file names are never interpreted.

## 4. Manual runs (`workflow_dispatch`)

| `scope` | Runs | Check name |
|---|---|---|
| `auto` (default) | change-aware, relative to `origin/main` (on `main` itself: the empty diff selects every scope) | `CI gate` |
| `full` | every scope | `CI gate` |
| `backend` / `frontend` / `contract` | that scope only | `CI gate (manual narrowed run, not merge evidence)` |

- **Visual candidates:** `visual_mode=candidates` (with `scope` `auto` or `frontend`, optional `visual_grep`) renders
  UI baseline candidates only.
  - Every other job is skipped.
  - The gate job runs under the check name `Visual candidates (not merge evidence)` and reports only whether
    rendering succeeded.
  - No `CI gate` check is created, not even a skipped one: GitHub counts a skipped check as passing.
  - It is never merge evidence.
- **Invalid combinations fail the classification:**
  - candidates with `backend`, `contract` or `full`;
  - `visual_grep` without candidates;
  - unknown values.
- A narrowed manual run is **not** merge evidence for a change that affects other scopes.

Examples:
```sh
gh workflow run ci.yml --ref <branch>                         # auto
gh workflow run ci.yml --ref <branch> -f scope=full           # explicit full cross-stack run
gh workflow run ci.yml --ref <branch> -f scope=backend        # backend only (diagnostic)
gh workflow run ci.yml --ref <branch> -f visual_mode=candidates -f visual_grep='Actions/Button / Matrix'
python3 scripts/ci_scope.py --classify src/Foo.cs docs/README.md   # local dry run of the rules
python3 scripts/ci_scope.py --event workflow_dispatch --mode auto  # local: HEAD vs origin/main
```

## 5. Visual regression tiers (unchanged inside the frontend scope)

The `ui-components` job runs only when the frontend scope is selected. Then:
- draft PR commits run story tests, axe and the baseline preflight;
- ready PRs, pushes to `main` and manual runs run the full visual matrix.

A backend-only PR that becomes ready does **not** render the visual matrix.

## 6. CI gate

- **What it does:** `gate` (`CI gate`) always runs after every job, even when jobs were skipped or the run was
  cancelled; it is never skipped. It passes only if:
  - the classification succeeded (`classified`, `fallback` or `manual`);
  - every job it selected ran and succeeded (skipped, cancelled or failed fails the gate);
  - `hygiene` succeeded;
  - no job that ran unselected failed.
- **The summary** lists the scopes, the reasons, the selected and skipped jobs, and the result.
- **The future required check is `CI gate`.** Making it required is an owner decision about repository protection,
  which this plan cannot enforce today. Workflow-level path filters are not used, so a required check never stays
  pending.

## 7. Required coverage within a scope (unchanged)

| Scope | What runs |
|---|---|
| Backend | the full `dotnet test` of the solution: real PostgreSQL with restricted roles, RLS, tenant isolation, transactions and concurrency, Identity, outbox, inbox, jobs, idempotency, architecture and offline storage tests; the D01 offline browser regression. `RemoteAws` stays excluded and operator-gated |
| Frontend | `pnpm verify` (lint, typecheck, build, unit tests, including `api-types` and design-token drift); marketing and portal E2E; Storybook story tests with axe; the visual preflight and tiers |
| Contract | pinned, checksum-verified oasdiff; the narrow exception matching (CR-I01-05 semantics); negative controls C1–C7 |

## 8. Release-level validation

Before a release, or when the owner asks, run `scope=full` on the release commit. Pushes to `main` stay change-aware.
A full run is the explicit cross-stack evidence.
