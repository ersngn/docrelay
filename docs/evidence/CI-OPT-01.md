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

## 12. Final-commit CI
Recorded in the PR description after the runs complete. The final commit is the one that adds this file.
