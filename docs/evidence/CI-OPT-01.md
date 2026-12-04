# CI-OPT-01 — Change-aware CI execution

- **Authorization:** the owner authorized CI-OPT-01 on 2026-12-03.
- **Branch:** `task/CI-OPT-01-change-aware-ci`, based on main `c7fd489` (PR #24 merged).
- **PR:** draft PR #25.
- **Policy:** `docs/development/CI_EXECUTION_POLICY.md`.
- **Non-goals respected:**
  - no P1-D or other P1 work;
  - no product, API, database, infrastructure, deployment or package change;
  - no third-party path-filter action;
  - no branch-protection or ruleset change.

## 1. Preflight
- Main was at `c7fd489`. PR #24 was merged at 2026-12-03T14:06:38Z (merge commit `c7fd4890255561780afa5c50ddcdec68ad244770`), and main CI run 47122961116 had succeeded.
- The only other open PR was Dependabot #4. The working tree was clean.
- The P1 plan still said P1-E was "in a draft PR". It now records the merge, using the GitHub evidence above.

## 2. Dependency inventory (what each scope really consumes)

**Backend:** the `dotnet test` suite reads these files outside `src/` and `tests/`:

| File | Read by |
|---|---|
| `docs/api/openapi.yaml` | route-contract test |
| `docs/api/error_catalog.json` | problem catalog test, unit tests |
| `docs/development/RAW_SQL_INVENTORY.md` | architecture test |
| `docs/architecture/storage-remote-validation-matrix.md` | D01 harness |
| `infra/db/bootstrap-roles.sql` | PostgreSQL fixture |
| `infra/docker/compose.yaml` | PostgreSQL fixture |
| `.github/workflows/ci.yml` | D01 harness test: asserts the RemoteAws exclusion, no OIDC or AWS |
| `DocRelay.slnx`, `Directory.*.props` | architecture tests |

- The StorageScanner browser tests use the pinned Playwright from `packages/ui`.
- The D01 offline regression resolves `@playwright/test` from `apps/portal`.
- The backend job therefore installs both trees.

**Frontend:**
- `packages/api-types` is generated from and tested against `docs/api/openapi.yaml`. `packages/ui` consumes it (status enums).
- `packages/design-tokens` is tested against `docs/design/tokens.json`, `tokens.css` and `tailwind.css`.
- The visual baselines live in `tests/fixtures/synthetic/ui-visual/`.
- There is no root tsconfig, eslint or prettier configuration, and `.editorconfig` is not used by the frontend.

**Contract:**
- inputs: `docs/api/openapi.yaml` and `docs/api/compatibility-exceptions/**`;
- implementation: `scripts/check_openapi_breaking.sh`, `scripts/openapi_compat_exceptions.py` and `scripts/openapi_exception_controls.py`.

**Always-on hygiene:**
- inputs: every repository script and its tests, the backlog, the dependency plan, and the generated problem resources;
- guards: secret and test-data rules.

## 3. Implementation

| Part | What changed |
|---|---|
| `scripts/ci_scope.py` | Classifier: Python standard library and git only, no shell. Explicit ordered rules (policy §2). `git diff --name-status -z -M` lists both paths of a rename and handles additions, deletions and mode/type changes. Ranges: PR merge commit `HEAD^1..HEAD` (or merge-base when the head is checked out); push `before..after`; manual auto merge-base(`origin/main`, HEAD). Fail closed: unknown paths, unresolvable or failing ranges, unrelated histories and empty diffs select every scope, with the reason. Invalid manual inputs exit 2 |
| `scripts/ci_gate.py` | Aggregate gate from `toJSON(needs)`. Requires a successful classification with a known status, hygiene, and every selected job to have succeeded (skipped, cancelled or failed fails). Tolerates irrelevant skips. Fails on missing entries. Candidate rendering is reported separately and never passes the merge gate |
| `.github/workflows/ci.yml` | `classify` job; scoped `if:` on every job; `hygiene` always runs; dispatch input `scope` (auto, backend, frontend, contract, full); `gate` job with `if: always()` and check name `CI gate` (narrowed runs and candidates get other names); per-commit concurrency for pushes to main; D01 regression moved into `backend`. All pins, `contents: read`, `persist-credentials: false`, timeouts and artifact policies kept |
| Docs | New policy document. `CLAUDE.md`, `.claude/rules/backend.md` and `frontend.md`, `BACKEND_ENGINEERING_STANDARDS.md` §17, `FRONTEND_TOOLING.md` and the P1 plan now carry the required sentence instead of "full-tier CI". P1-E is recorded as merged. Historical evidence is not rewritten |

**D01 relocation (unchanged behaviour):**
- The step text, the 4-minute timeout and the command `node tests/DocRelay.Spikes.StorageRemote/Browser/origin-evaluation.mjs` are identical.
- It now runs in `backend`, after the `@docrelay/ui...` and `@docrelay/portal...` installs and a Chromium install for both pins.
- The `Test` step runs even if the D01 step fails (`!cancelled() && steps.build.outcome == 'success'`), so one failure never hides the .NET results.
- Real run 47128930409: the D01 step printed `{"passed":true,…}` in the backend job.

## 4. Tests (`scripts/tests`, standard library, temporary git repositories)

- `test_ci_scope.py` (44 tests): literal expectations for brief cases 1–30. The ranges run against real temporary repositories:
  - multi-commit PR merge commit;
  - PR head checkout;
  - foreign head;
  - main merge commit;
  - deleted, renamed and cross-scope renamed files;
  - missing, zero and invalid `before`;
  - empty diff;
  - unrelated histories;
  - missing `origin/main`;
  - hostile file names (`$(touch pwned)`, backticks, pipes).

  Two completeness guards:
  - every tracked file matches an explicit rule;
  - repository paths referenced by backend or frontend code select the consuming scope. The scan covers literal paths, segment-built paths and template helpers. 17 reviewed pointer exceptions (comments and messages) are listed in `DOCUMENT_POINTERS`.
- `test_ci_gate.py` (12 tests): the gate truth table.
  - Required and successful passes. Required and failed, cancelled or skipped fails.
  - Irrelevant and skipped passes.
  - Hygiene is always required.
  - Classification failed, cancelled, empty or `candidates` fails.
  - Fallback requires every job.
  - An unrequired job that ran and failed fails.
  - Missing entries fail. Invalid JSON fails.
  - Candidate rendering is reported separately.
- `test_ci_workflow.py` (14 tests): structural agreement between the workflow and the gate table.
  - exact job conditions;
  - the gate `needs`, `if: always()` and the exact name expression;
  - concurrency;
  - no `pull_request_target`, secrets or OIDC; every action SHA-pinned; every checkout without credentials; every job with a timeout;
  - inputs passed only through the environment;
  - RemoteAws excluded and D01 in the backend;
  - every pre-existing check command still present;
  - visual tiers unchanged.
- **Totals:** the full script suite runs 160 tests (90 pre-existing plus 70 new), all passing. `actionlint` 1.7.12 is clean on the new workflow; it was also clean on main's.

## 5. Mutation and negative controls (each mutant applied, suite run, file restored)

| Mutant | Result |
|---|---|
| CM1 openapi not a backend input | killed |
| CM2 unknown paths select nothing | killed |
| CM3 empty diff counts as docs-only | killed |
| CM4 missing `before` trusted | **survived at first** (equivalent: the later git diff failed and fell back too). Killed after the test began asserting the explicit `'before' revision` reason |
| CM5 PR diff from `HEAD~1` only | killed |
| CM6 gate treats skipped as success | killed (4 failures) |
| CM7 gate ignores classification | killed |
| CM8 backend job on the wrong scope | killed |
| CM9 design tokens shadowed as docs | killed (first attempt was a malformed mutant; rerun) |
| CM10 RAW_SQL_INVENTORY rule removed | killed |
| CM11 same, after the review (caught by the scan) | killed |
| CM12 candidates always green | killed |
| CM13 range errors not caught | killed |
| CM14 shared main concurrency | killed |
| CM15 gate skipped in candidates | killed |
| CM16 `.gitattributes` unscoped | killed |
| SC1 `infra/db` unscoped | killed (segment-built read) |
| SC2 token files unscoped | killed (template read) |
| SC4 segment scan removed | killed |

SC3 was not a real mutation (`set() or {…}` is unchanged), so it is discounted.

## 6. Real CI runs on this branch

| Run | Event / mode | Commit | Result |
|---|---|---|---|
| 47128930409 | `pull_request` (draft) | `5e81904` | success. The workflow changed, so every scope was selected (`classified`). Backend: 1587 tests, 0 failed. D01 passed in the backend job. Visual matrix "not run (draft PR)". `CI gate` passed |
| 47130203742 | dispatch `scope=backend` + candidates (invalid) | `5e81904` | cancelled by the next same-ref dispatch (concurrency) |
| 47130210821 | dispatch `scope=backend` | `5e81904` | success. Only classify, hygiene and backend ran; frontend, E2E, Storybook and contract were skipped. Check name `CI gate (manual narrowed run, not merge evidence)` |
| 47131148709 | dispatch `scope=backend` + candidates (invalid) | `5e81904` | failure, as intended: classification rejected the inputs and nothing else ran. The gate was skipped there (old `if:`), and GitHub showed the unevaluated name expression, which confirmed the review's Major 1. Fixed in `9eb1e4e` |
| 47132005819 | `pull_request` (draft) | `9eb1e4e` | success; every scope; `CI gate` passed |
| 47132037137 | dispatch candidates, `visual_grep='Forms/Button'` | `9eb1e4e` | failure: "No tests found", because the grep matched no title (input error; titles are `Actions/Button / Matrix`). The gate ran as `Visual candidates (not merge evidence)` and failed, so no `CI gate` check was created |
| 47133198725 | dispatch candidates, `visual_grep='Actions/Button / Matrix'` | `9eb1e4e` | success: only classify and ui-components (rendering) ran; hygiene and every other job were skipped; the gate ran as `Visual candidates (not merge evidence)`; no `CI gate` check was created |
| final | `pull_request` and dispatch `scope=full` on the final commit | final | see §12 |

**Not observable before merge:** an automatic docs-only, backend-only or frontend-only skip on a PR. This PR changes the workflow, and that alone selects every scope. Those paths are proven by the classifier and range tests with synthetic repositories, and by the narrowed real run 47130210821. They are not claimed as real automatic runs.

## 7. Cost evidence (measured durations, not billing)

Measured as the sum of job wall-clock durations (`started_at` → `completed_at`, GitHub API), in minutes. GitHub billing data was not read; none is invented.

| Run type (before CI-OPT-01, every PR ran everything) | Runs | Total |
|---|---|---|
| Draft PR (reduced visual tier) | 47118245233, 47105934110, 47090499794 | 12.9, 12.6, 12.6 |
| Ready PR or manual full (visual matrix) | 47118250579, 47105934199, 47099677531 | 19.8, 17.9, 17.4 |
| Push to main | 47122961116, 47111061047 | 24.5, 19.6 |

Typical job durations from these runs:

| Job | Minutes |
|---|---|
| hygiene | 0.2–0.3 |
| contract | 0.1–0.3 |
| backend | 3.1–4.5 |
| frontend | 1.3–1.7 |
| marketing-e2e | 1.9–2.4 (one 6.3) |
| portal-e2e | 2.5–3.6 |
| ui-components, draft | 1.6–1.8 |
| ui-components, full matrix | 7.2–9.4 |

Measured on this branch:
- classify: 0.1–0.3 min;
- gate: 0.1–0.2 min;
- backend including D01: 3.8–4.6 min;
- narrowed backend run: 4.6 min in total.

Projection per change type: the sum of the measured job durations above, plus classify and gate.

| Change | Before (draft / ready / main) | After (draft / ready / main) |
|---|---|---|
| Docs only | 12.6–12.9 / 17.4–19.8 / 19.6–24.5 | ≈0.5–0.8 in every case |
| Backend only | same | ≈4–5 (no visual matrix, even when ready) |
| Frontend only | same | ≈7–9 / ≈13–17 / ≈13–17 |
| Contract scripts or exceptions only | same | ≈0.5–1 |
| Both stacks, CI config, openapi.yaml, unknown | same | same as before, plus ≈0.3 |

Billing rounds each job up to whole minutes. That makes small jobs relatively more expensive, and each skipped job saves at least one rounded minute.

## 8. Independent review (read-only agent; diff `c7fd489..5e81904`, re-verified at `9eb1e4e`)

| Finding | Resolution |
|---|---|
| **Major 1:** a candidates dispatch created a skipped `CI gate` check, and GitHub counts skipped as passing | Fixed: the gate always runs; candidates use their own check name; exact name test; real run 47132037137 |
| **Major 2:** with `cancel-in-progress`, a later main push could cancel the run that validates an earlier `before..after` | Fixed: per-commit concurrency for pushes. Policy: no `[skip ci]` on main; every push run must be green |
| **Minor 3:** git failures during range resolution crashed without outputs | Fixed: falls back to every scope with the reason; unrelated-histories test |
| **Minor 4:** D01 imports portal's Playwright, but Chromium came from ui's pin | Fixed: portal pin's Chromium installed too (no-op while the pins are equal) |
| **Minor 5:** wildcard docs rules hide new test inputs | Fixed: consumer-reference scan (literal, segment, template) with reviewed exceptions. The re-review found the first controls anchored on comments; they are now anchored on real read expressions. Literal-free dynamic paths remain a documented limit |
| **Minor 6:** documentation did not match the code | Fixed (including this evidence file and the "full cross-stack" meaning) |
| **Nits:** `--visual-grep=`; exact `if:` equality; Test runs after a D01 failure; candidates summary heading | Fixed |
| **Nit:** P1 plan status edit out of scope | Kept: the owner's brief required it |
| **Re-review at `9eb1e4e`** | Both majors resolved; no new defect. Checked: cancelled runs, classify failure in candidates mode, the Test step condition, the concurrency expression |

## 9. Security
- **Unchanged guarantees:** no `pull_request_target`; `permissions: contents: read`; every checkout has `persist-credentials: false`; no secrets, AWS or OIDC; every action is SHA-pinned; every job has a timeout.
- **Untrusted input handling:**
  - Dispatch inputs and event SHAs reach the classifier only through environment variables.
  - File names are never passed to a shell: `subprocess` argument lists with NUL-separated output.
  - `GITHUB_OUTPUT` values are JSON-escaped (no newline injection).
  - Summary table cells are sanitized.

## 10. Residual risks and limitations
- `CI gate` is not enforceable as a required check on this private Free-plan repository: the branch protection and rulesets APIs return 403. Merging stays a human gate. Making `CI gate` required later is an owner decision.
- "Every main push run green" and "no `[skip ci]` on main" are policy, not enforced.
- The consumer scan sees literal, segment-built and simple template paths only. A new file read through other dynamic construction needs its author to add a rule.
- The portal-pin Chromium install has no `--with-deps`: if the pins ever diverge, missing system packages would make the step fail, never pass falsely.
- The cost projection is arithmetic on measured durations, not a billing statement.

## 11. Local verification (final tree)

| Command | Result |
|---|---|
| `python3 -m unittest discover -s scripts/tests -p 'test_*.py'` | 160 tests, OK |
| `python3 scripts/check_repo_hygiene.py` | passed |
| `python3 scripts/backlog.py validate` | OK (71 stories; 168 technical tasks; 5 completion records) |
| `python3 scripts/check_dependency_plan.py` | OK |
| `python3 scripts/generate_problem_resources.py --check` | OK |
| `actionlint .github/workflows/ci.yml` | clean |
| `git diff --check` | clean |

## 12. Final-commit CI (round 1, head `5d2d281`)
- Full manual run 47133752327: success. Backend 1587 tests, 0 failed. UI: 103 story tests plus 755 visual tests,
  matching main.
- PR run 47133769720: success.
- Recorded in the PR description at that time.

## 13. Owner final targeted review (round 2, reviewed head `5d2d281`)

### 13.1 Confirmed findings

| # | Finding | Where (before the fix) | Effect |
|---|---|---|---|
| F1 | The gate read a missing, empty or malformed flag as "not selected" (`required = flag is None or outputs.get(flag) == "true"`). Output `{status: classified}` with no flags passed on hygiene alone | `scripts/ci_gate.py` | **Fail-open:** an unexpectedly skipped job could pass |
| F2 | The status was only checked against a set. A `fallback` without every scope, a `candidates` flag contradicting the status, and a status or selection inconsistent with the event or manual inputs were all accepted | `scripts/ci_gate.py` | Inconsistent selections could pass |
| F3 | Manual `auto` and `full` runs produced the check name `CI gate` | `.github/workflows/ci.yml` (gate `name:`) | A manually tested branch head could stand in for a PR merge-revision verification |
| F4 | A push with a missing or zero `before` fell back to `origin/main`, which is the candidate itself on a push to `main` | `.github/workflows/ci.yml` (contract step) | **False pass:** a commit compared with itself |
| F5 | Every manual run fell back to `origin/main`. On `main` that is the candidate itself; on a branch it is main's tip, not the merge base the classifier uses | contract step | False pass on main; inconsistent ranges elsewhere |
| F6 | The PR baseline was the event's `pull_request.base.sha`, while the classifier used the merge commit's first parent; they differ when the payload is stale | contract step vs `scripts/ci_scope.py` | Inconsistent revisions |
| F7 | `check_openapi_breaking.sh` accepted a base equal to the checked-out commit, so it compared an unmodified spec with itself | `scripts/check_openapi_breaking.sh` | Defence in depth missing |

Exit 2 for a base that is not a commit was already correct. "Base has no spec → exit 0" is the legitimate
"spec introduced" case and is kept.

### 13.2 Corrections

- **Gate** (`scripts/ci_gate.py`):
  - `validate()` requires all four flags to be exactly `"true"` or `"false"` and a supported status.
  - `fallback` must select every scope, and `candidates` must agree with the status.
  - The status and selection must match the request passed by the workflow (`GATE_EVENT`, `GATE_SCOPE`,
    `GATE_VISUAL_MODE`), per policy §6.
  - Requirements are evaluated only after validation; `outputs[flag] == "true"` now runs on validated values.
  - Candidate requests are reported under the candidates heading even when classification fails.
- **Check names** (`.github/workflows/ci.yml`, gate `name:`):
  - `CI gate` only for events other than `workflow_dispatch`;
  - `CI gate (manual <scope>)` for every manual run;
  - `Visual candidates (not merge evidence)` for candidate rendering.
- **Contract baseline** (`scripts/ci_scope.py` `contract_baseline`, outputs `contract_base` and `contract_base_status`;
  `.github/workflows/ci.yml` contract job):
  - one baseline, resolved from the classifier's ranges (policy §3.1), never the candidate;
  - an unresolved baseline fails the comparison step explicitly;
  - an identical spec is labelled a legitimate no-change comparison;
  - the exception controls run even after a failed comparison;
  - `check_openapi_breaking.sh` resolves and validates the base before fetching oasdiff, and exits 2 when the base is
    the unmodified candidate.
- **Unchanged:** the exception semantics, the pinned oasdiff and controls C1–C7.
- **Policy:**
  - `CI_EXECUTION_POLICY.md` §3.1, §4, §6, §8, and new §9 (owner decisions, with what is enforced automatically and
    what is convention) and §10 (post-merge acceptance cases);
  - `CLAUDE.md` CI line.

### 13.3 Tests and negative controls

- **Totals:** 93 CI tests:
  - `test_ci_scope.py`: 54, including 11 contract-baseline tests;
  - `test_ci_gate.py`: 23, including 10 strict-validation tests;
  - `test_ci_workflow.py`: 16.

  The full script suite runs 183 tests: OK. `actionlint` is clean.
- **New cases:**
  - every flag missing; 11 malformed values per flag; 7 malformed statuses; outputs absent or not an object;
  - partial `fallback`; contradictory `candidates`; manual or candidate status on automatic events;
  - manual inputs on automatic events; unknown events, scopes and visual modes;
  - manual `full`, narrowed and `auto` mismatches;
  - legitimate documentation-only passes on PR, push and manual auto runs.
- **Gate check-name test:** evaluates the expression with GitHub's `&&`/`||` operand semantics for every event and
  input combination. No manual combination yields `CI gate`.
- **Contract-baseline tests** (real temporary repositories):
  - a PR merge commit on a moved base (the first parent wins over a stale event base);
  - PR head checkout; a multi-commit push;
  - missing, zero, invalid and self `before`; a foreign PR head;
  - manual branch, manual on `main` (first parent), parentless, unrelated histories;
  - candidates (not applicable).
- **Script tests** run `check_openapi_breaking.sh` with a fake `curl` that records any call:
  - refused without fetching: self base (`HEAD`, own SHA) and a non-commit;
  - "spec introduced": exit 0;
  - accepted: a distinct base, or a modified working tree against `HEAD`.
- **Mutants: 15 of 15 killed.**

  | Area | Mutants |
  |---|---|
  | Gate | G1 old fail-open flags, G2 partial fallback, G3 candidates/status, G4 manual selection, G5 manual status on automatic events, G6 manual inputs on push, G7 loose status set (equivalent at first; killed after asserting the specific reason) |
  | Baseline | C1 self baseline, C2 event base instead of first parent, C3 no first parent on main, C4 script self-guard removed |
  | Workflow | W1 manual run named `CI gate`, W2 status unchecked, W3 controls skipped after failure, W4 event base restored |

### 13.4 Check identities

| Run | Gate check name | Evidence for |
|---|---|---|
| `pull_request`, `push` | `CI gate` | the PR merge revision or the pushed range (future required check) |
| dispatch `auto`, `full`, `backend`, `frontend`, `contract` | `CI gate (manual <scope>)` | that exact commit and scope; `manual full` is release evidence |
| dispatch candidates | `Visual candidates (not merge evidence)` | nothing (rendering only) |

### 13.5 Independent focused review (read-only agent, commit `2178d35`)

**Verdict:** no blocker or major. All five requested areas were verified:
- **Fail-closed gate:** including API dispatches without inputs, where the gate and the classifier agree on
  auto/compare.
- **Check identities:** the gate is never skipped, and an unevaluated name is never `CI gate`.
- **Baseline:**
  - every range case is correct, and an unresolved baseline can never pass;
  - the exception controls C1–C7 pass unchanged after the script reorder;
  - the CR-I01-05 semantics are untouched.
- **Coverage:** every pre-existing step of `c7fd489` is present.
- **Selection:** `RULES`, the path functions and the range resolution are byte-identical to `5d2d281`.

| Finding | Resolution |
|---|---|
| Minor: the first-parent reason said "run on main" also for a branch with no commits of its own | Reason reworded; policy §3.1 and §8 updated |
| Minor: a baseline that predates the spec passed with no label | The step now emits a `Contract introduced` notice |
| Minor: the test's name evaluator compared case-sensitively, unlike GitHub | Context values now compare case-insensitively; case added |
| Nit: narrowed manual runs said a contract check would fail on an unresolved baseline | Note added only when contract is selected |

### 13.6 Final CI for round 2
- Recorded in the PR description once the runs complete.
- The final commit is the one that adds this section.

## 14. Automatic skip acceptance observations (post-merge)

| Case | Status |
|---|---|
| Documentation-only PR | not yet observed; fixtures and manual runs only |
| Backend-only PR (P1-D, PR #26) | **observed** on 2026-12-03, details below |
| Backend-only PR becoming ready | **observed** on 2026-12-04 (P1-D, PR #26), §14.2 |
| Frontend-only PR | not yet observed; fixtures only |

### 14.1 First automatic backend-only PR (P1-D, PR #26)

- **Run:** [47200722390](https://github.com/ersngn/docrelay/actions/runs/47200722390), event `pull_request` (draft),
  commit `67b5065` (the tested merge commit's range `8d7678a..73236de`).
- **Classification:** `classified`; backend `true`, frontend `false`, contract `false`. The diff touches only `src/**`,
  backend `tests/**` and documentation, and contains no OpenAPI input.
- **Jobs:**

  | Job | Result | Measured minutes |
  |---|---|---|
  | Change classification | success | 0.10 |
  | Repository hygiene and backlog scripts | success | 0.27 |
  | .NET build, unit, architecture and integration tests | success (1631/1631) | 4.27 |
  | Frontend lint, typecheck, build and tests | skipped | — |
  | Marketing browser E2E | skipped | — |
  | Portal browser E2E | skipped | — |
  | UI components (Storybook and visual regression) | skipped | — |
  | OpenAPI breaking-change check | skipped | — |
  | `CI gate` | **success** (gate table: backend and hygiene required, the rest "not required, skipped, ok") | 0.15 |

- **Runner minutes:** 4.78 measured, as the sum of job durations from the GitHub API, not billing data. This compares
  with 12.6–12.9 for draft PR runs before CI-OPT-01 (§7), and matches the ≈4–5 projected for a backend-only change.
- **Still not observed (at the time):** the ready-for-review event of a backend-only PR, a documentation-only PR and a
  frontend-only PR. The ready-for-review case was observed later (§14.2).

### 14.2 Backend-only PR becoming ready for review (P1-D, PR #26), and its post-merge push

- **Ready-for-review run:** [47292324010](https://github.com/ersngn/docrelay/actions/runs/47292324010), event
  `pull_request` (ready for review), head `0ab83b7`, 2026-12-04.
  - **Classification:** `classified`; backend `true`, frontend `false`, contract `false`.
  - **Jobs:**
    - change classification: success, 0.12 min;
    - hygiene and backlog scripts: success, 0.25 min;
    - .NET build and tests: success (1665/1665), 3.82 min;
    - frontend, both E2E suites, Storybook/visual and OpenAPI: skipped (**no visual matrix**);
    - `CI gate`: success, 0.17 min.
  - **Runner minutes:** 4.35 measured (sum of job durations from the GitHub API).
- **Post-merge push to main:** [47295028957](https://github.com/ersngn/docrelay/actions/runs/47295028957), event `push`,
  merge commit `d49521a`.
  - **Classification:** backend `true`, frontend `false`, contract `false`.
  - **Jobs:**
    - classification 0.13 min;
    - hygiene 0.20 min;
    - .NET build and tests 4.63 min (1665/1665);
    - `CI gate` success 0.13 min;
    - the rest skipped.
  - **Runner minutes:** 5.10 measured.
- **Still not observed:** a documentation-only PR and a frontend-only PR.
