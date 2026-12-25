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
  satisfies it for a development PR;
- `scope=full` is the explicit manual form. It also runs `contract`, and it is **required for every release candidate**
  on the exact release commit (§8).
- A backend-only PR never needs frontend tests to become ready, and the reverse holds too.

## 1. Jobs and scopes

| Job | Scope | Runs when |
|---|---|---|
| `classify` (Change classification) | — | always |
| `hygiene` (repository hygiene and backlog scripts) | always on | every run except visual-candidate rendering |
| `contract` (OpenAPI breaking-change check) | `contract` | the contract is selected |
| `backend` (.NET build, unit, architecture, integration; the architecture tests once more in Debug; D01 offline browser regression) | `backend` | the backend is selected |
| `frontend`, `marketing-e2e`, `portal-e2e`, `identity-e2e`, `ui-components` | `frontend` | the frontend is selected (`ui-components` also for candidates) |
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
| `docs/api/API_Specification.md` | backend | read by the entitlement-dimension drift test (ENT-00 ARCH-E4: the gated operations must equal `EntitlementDimension`); the always-on dependency-plan validator checks only owning-story reachability |
| `docs/design/tokens.json`, `tokens.css`, `tailwind.css` | frontend | design-token drift test |
| `package.json`, `pnpm-lock.yaml`, `pnpm-workspace.yaml`, `.npmrc`, `.nvmrc`, `packages/{ui,api-types,design-tokens}/package.json`, `apps/portal/package.json` | backend + frontend | the backend job installs these dependency trees for its browser tests (pinned Playwright) |
| `.gitattributes` | backend | checkout normalization of the hash-pinned migration SQL |
| `DocRelay.slnx`, `global.json`, `Directory.*.props/targets`, `NuGet.config`, `.config/dotnet-tools.json`, `.editorconfig` | backend | .NET build, SDK, packages, analyzers |
| `infra/docker/compose.yaml`, `infra/db/bootstrap-roles.sql` | backend + frontend | database configuration; `pnpm dev` (`packages/dev-env`) starts from them and its tests read them (DEVX-01-T02) |
| other `infra/db/*`, `infra/docker/*` | backend | database bootstrap |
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
  that validates an earlier merge. Branch and PR runs still cancel superseded runs of the same ref. The rules for
  `main` are in §9.
- **Git invocation:** without a shell, with NUL-separated output; file names are never interpreted.

### 3.1 Contract baseline (`contract_baseline`)

The OpenAPI compatibility check compares `docs/api/openapi.yaml` against one baseline revision. The classifier resolves
it from the same ranges as the scope decision and passes it to the `contract` job as the outputs `contract_base` and
`contract_base_status`. The event payload's `base.sha` or `before` is no longer used directly, and neither is an
`origin/main` fallback.

| Run | Baseline |
|---|---|
| PR, merge commit tested | first parent of the merge commit: the base the tested revision was built on, even if the event payload's `base.sha` is stale |
| PR, head checked out | merge-base(base, head) |
| Push to `main` | `before`, which covers multi-commit pushes |
| Manual auto, full or contract, on a branch | merge-base(`origin/main`, ref) |
| Manual run whose candidate is already in `origin/main` (the merge base is the candidate: a run on `main`, or a branch with no commits of its own) | the candidate's first parent: the change that commit introduced. Earlier commits are covered by their own push runs (§9) |
| Missing, zero, invalid or unreachable `before`; foreign PR revision; unrelated histories; no `origin/main`; a parentless candidate; any baseline equal to the candidate | **unresolved** |

- **Unresolved means failed, never passed.** When the contract scope is selected and the baseline is unresolved, the
  comparison step fails with "API compatibility was NOT verified". A conservative fallback that selects every scope
  runs the job, but it is not compatibility evidence. The exception controls (C1–C7) still run (`!cancelled()`).
- **The candidate is never its own baseline:**
  - the classifier never returns the candidate as the baseline;
  - the workflow step refuses a baseline equal to `HEAD`;
  - `scripts/check_openapi_breaking.sh` exits 2, before fetching oasdiff, when its base commit is `HEAD` and the spec is
    unmodified.
- **Legitimate no-change:** with a resolved baseline, an identical spec is a real comparison with no change, and the
  step labels it with a notice.
- **Spec introduced:** a resolved baseline that predates `docs/api/openapi.yaml` keeps the existing "nothing to
  compare" result, labelled with a `Contract introduced` notice so it is never mistaken for a comparison.
- **Unchanged:** the approved exception semantics (CR-I01-05: exact base and candidate SHA-256, exactly the listed ERR
  changes) and controls C1–C7.

## 4. Manual runs (`workflow_dispatch`)

| `scope` | Runs | Gate check name |
|---|---|---|
| `auto` (default) | change-aware, relative to `origin/main` (on `main` itself: the empty diff selects every scope) | `CI gate (manual auto)` |
| `full` | every scope | `CI gate (manual full)` |
| `backend` / `frontend` / `contract` | that scope only | `CI gate (manual backend)` / `(manual frontend)` / `(manual contract)` |

- **Check identity:**
  - `CI gate` belongs to automatic `pull_request` and `push` runs only.
  - A manual run never produces a check named `CI gate`, whether it is successful, failed or skipped. This prevents a
    manually tested branch head from standing in for verification of a PR merge revision, which is a different
    commit.
  - `CI gate (manual full)` is release evidence for the exact commit it tested (§8). It is not evidence for a PR merge
    revision.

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

- **What it does:** `gate` always runs after every job, even when jobs were skipped or the run was cancelled; it is
  never skipped. It receives `toJSON(needs)` and the run's request: event, manual `scope`, `visual_mode`.
- **Strict output validation, before any job is evaluated.** It fails if:
  - the classification job did not succeed;
  - any of `backend`, `frontend`, `contract` or `candidates` is missing, empty or not exactly `"true"` or `"false"`;
  - `status` is not one of `classified`, `fallback`, `manual` or `candidates`;
  - `fallback` does not select every scope;
  - `candidates` contradicts the status;
  - the status or selection does not match the request:
    - automatic events: `classified` or `fallback`, with no manual inputs;
    - manual `auto`: `classified` or `fallback`;
    - manual `full`: `manual` with every scope;
    - manual `backend`, `frontend` or `contract`: `manual` with exactly that scope;
    - candidates: `candidates` with no scope.
- **Malformed output is never read as "nothing selected"**, so it never becomes a documentation-only pass. A
  legitimate documentation-only change (`classified`, every scope `"false"`) still passes on hygiene alone.
- **Job requirements:** the gate then passes only if every selected job ran and succeeded (skipped, cancelled or
  failed fails the gate), `hygiene` succeeded, and no job that ran unselected failed.
- **The summary** lists the scopes, the reasons, the selected and skipped jobs, and the result.
- **The future required check is `CI gate`** (§9.A). Workflow-level path filters are not used, so a required check
  never stays pending.

## 7. Required coverage within a scope (unchanged)

| Scope | What runs |
|---|---|
| Backend | the full `dotnet test` of the solution: real PostgreSQL with restricted roles, RLS, tenant isolation, transactions and concurrency, Identity, outbox, inbox, jobs, idempotency, architecture and offline storage tests; the architecture tests once more in Debug, because the module rules read compiled code (ADR019-T01); the D01 offline browser regression. `RemoteAws` stays excluded and operator-gated |
| Frontend | `pnpm verify` (lint, typecheck, build, unit tests, including `api-types` and design-token drift); marketing and portal E2E; Storybook story tests with axe; the visual preflight and tiers |
| Contract | pinned, checksum-verified oasdiff; the narrow exception matching (CR-I01-05 semantics); negative controls C1–C7 |

## 8. Release-level validation

- **Every release candidate** needs an explicit `scope=full` run (`CI gate (manual full)` green) on the exact release
  commit. Its contract baseline (§3.1) is the merge base for a release branch with commits of its own, otherwise the
  commit's first parent (a commit on `main`, or a branch cut from `main` with no commits of its own).
- **Normal development PRs** stay change-aware.
- **Pushes to `main`** stay change-aware.

## 9. Owner policy decisions (2026-12-03) and how they are enforced

| Policy | Enforcement |
|---|---|
| **A. Protection:** the repository stays private, the GitHub plan is not upgraded, protection settings and rulesets are not modified | Owner convention (no automation touches them) |
| **A.** `CI gate` becomes the required check once the repository's capabilities allow enforcement | Owner action later; today the branch-protection and rulesets APIs return 403 on this plan |
| **A.** Until then, owner review is mandatory before every merge | Owner convention (human gate) |
| **B.** Every release candidate requires `scope=full` on the exact release commit | Owner convention; the `CI gate (manual full)` check identifies the evidence |
| **B.** Development PRs stay change-aware; a backend-only PR never needs frontend tests to become ready | **Automatic:** classifier, job conditions and gate |
| **C.** A later push never cancels an earlier `main` run | **Automatic:** per-commit concurrency group (tested) |
| **C.** Every applicable `main` push run is checked and must be green | Owner convention: each push run validates only its own range |
| **C.** No CI-skipping directives (`[skip ci]`, `[ci skip]`, `[no ci]`, `[skip actions]`, `[actions skip]`) on `main` or in PRs meant for merge | Owner convention (not enforced; a skipped push leaves its range unvalidated) |
| Malformed classification output, an unresolved contract baseline, a skipped selected job, or a manual run under `CI gate` | **Automatic:** gate, contract step and check names (tested) |

## 10. Automatic skip acceptance (after merge)

PR #25 changes CI orchestration, so it correctly selects every scope and cannot show an automatic skip. The classifier
was not weakened to demonstrate one.

Until each of the following cases is observed on a real GitHub Actions run after the merge, it counts as tested only
through fixtures (`scripts/tests`) and manual narrowed runs:
- a documentation-only PR: only classify, hygiene and `CI gate`;
- a backend-only PR: no frontend, E2E, Storybook or visual jobs (observed with P1-D, `CI-OPT-01.md` §14.1);
- a backend-only PR becoming ready for review: still no visual matrix (observed with P1-D, `CI-OPT-01.md` §14.2);
- a frontend-only PR, when one occurs: no backend.

Record each observation, with its run URL, in `docs/evidence/CI-OPT-01.md` §14.
