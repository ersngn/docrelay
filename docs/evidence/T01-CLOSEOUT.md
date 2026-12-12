# T01-CLOSEOUT — Final acceptance coverage (evidence)

- **Story:** T01 "Universal requirement config". Risk: HIGH at story level. This is an owner-authorized test-only work
  package: not a new product story, not a canonical backlog ID, and not authorization for T02 or K01.
- **Authority:**
  - owner instruction "T01-CLOSEOUT — Final Acceptance Coverage" (2026-12-12);
  - "T01-CLOSEOUT — Phase 0 Unblock Authorization" (2026-12-12), which removes the requirement that the primary
    checkout's local `main` equal `origin/main` for this package.
- **Scope:** close the three partial T01 acceptance rows left by PR #60:
  - TM-06 (numeric bounds);
  - TM-35 (TR/EN Storybook accessibility);
  - TM-57 (Contracts property getters).

  Allowed changes are tests, stories and evidence only: no production code, API, schema, permission, RLS, dependency,
  workflow or visual-baseline change.
- **Branch:** `task/T01-acceptance-closeout`, in the isolated worktree `/Users/eg/docrelay-t01-closeout`, created from
  the verified `origin/main`.

## 1. Phase 0 (post-merge prerequisites), 2026-12-12

| Check | Result |
|---|---|
| PR #60 merged | yes, merge commit `947342e8806dcaaadee732c1f261de70d0973abb`; reviewed head `345b1e3` is in `main` |
| PR #60 automatic CI 48970579852 | success |
| Post-merge `main` CI 48971888519 on `947342e` | CI gate success, every job green |
| `origin/main` = remote `main` | yes (`947342e`) |
| Primary checkout `/Users/eg/docrelay` | stale local `main` (`05af87f`) with the owner's uncommitted `.claude/settings.json`; **left untouched** per the unblock authorization (not stashed, committed, reset, switched or copied) |
| Overlapping PR or claim | none (only Dependabot #31, #35) |
| `python3 scripts/backlog.py next` (fresh worktree) | `NEXT` **T01**, source `default-branch` `refs/remotes/origin/main` at `947342e` (equals the baseline) |
| T01 completion record | none |
| ADR-020 | Accepted |
| SEC-FE-01 overrides | `cross-spawn@^7` 7.1.1 and `minimatch@^11` 11.0.10 intact |
| Issue #58 / OD-6 | open / `GATE-OD6` Proposed |

## 2. Plan and risk

| Row | Gap (T01-T03 §7.2) | Approach |
|---|---|---|
| TM-06 | numeric bounds past their limits not tested | a parameterized unit test against the accepted OpenAPI bounds and ADR-020 |
| TM-35 | English axe only on `EnglishCopy` | every story derives its copy from the locale global; an EN variant of every story |
| TM-57 | property getters skipped by the Contracts scan | inspect accessor IL; allow only compiler-generated accessors and constant getters |

All three are test-only. None required a design or production change; if one had, the package would have stopped.

## 3. TM-06 — numeric bounds (`733917f`)

**Bounds.** The verified bounds are the accepted `openapi.yaml` schemas:

| Schema | Member | Bounds |
|---|---|---|
| `FileConfig` | `maxFiles` | 1–10 |
| `FileConfig` | `maxBytes` | 1–25 000 000 |
| `ShortTextConfig` | `minLength` | 0–200 |
| `ShortTextConfig` | `maxLength` | 1–200 |
| `LongTextConfig` | `minLength` | 0–5000 |
| `LongTextConfig` | `maxLength` | 1–5000 |
| `NumberConfig` | `scale` | 0–6 |

ADR-020 makes a value past a schema bound a value error: 400 `OUT_OF_RANGE` at the member path, before relations (C-5).
The production codec matched both in every case; **no discrepancy** was found.

**Test.** `tests/DocRelay.UnitTests/Templates/RequirementFieldNumericBoundaryTests.cs`:
- **Past the limit, 14 cases** (`A_value_past_a_numeric_bound_is_one_400_out_of_range_at_its_path`):
  - maxFiles 0 and 11; maxBytes 0 and 25 000 001;
  - short_text minLength −1 and 201, maxLength 0 and 201;
  - long_text minLength −1 and 5001, maxLength 0 and 5001;
  - scale −1 and 7.

  Each asserts exactly one problem, of class `InvalidRequest` (HTTP 400, not a 422 relation), at path
  `fields[0].config.<member>` with code `OUT_OF_RANGE`, plus `Succeeded` false, no fields and no truncation.
- **At the limit, 12 cases** (`A_value_at_a_numeric_bound_is_accepted`): maxFiles 1/10, maxBytes 1/25 000 000,
  minLength 0/200 and 0/5000, maxLength 200/5000, scale 0/6. Each succeeds with one field.
  `The_lowest_max_length_is_accepted_for_both_text_types` adds maxLength 1.
- **Precedence** (`A_bound_violation_hides_the_relation_it_also_breaks`): minLength 201 also breaks
  minLength ≤ maxLength, yet only the 400 is reported. An in-range min > max is the 422 relation.

**Run.**
```
dotnet tests/DocRelay.UnitTests/bin/Release/net10.0/DocRelay.UnitTests.dll -class DocRelay.UnitTests.Templates.RequirementFieldNumericBoundaryTests
```
Result: 28 total, 28 passed.

**Negative controls.** Each control moves one bound in `RequirementFieldCodec.cs` by one; the source was restored
byte-for-byte and `git status -- src` was clean. Every control is **detected**, by exactly the intended cases:

| Control | Failing cases |
|---|---|
| maxFiles 1→0 | 1 |
| maxFiles 10→11 | 1 |
| maxBytes 1→0 | 1 |
| maxBytes 25 000 000→25 000 001 | 1 |
| minLength 0→−1 | 2 (both text types) |
| short_text upper 200→201 | 3 (minLength 201, maxLength 201, precedence) |
| long_text upper 5000→5001 | 2 |
| maxLength 1→0 | 2 |
| scale 0→−1 | 1 |
| scale 6→7 | 1 |

## 4. TM-35 — Turkish and English accessibility (`f412e49`)

**Changes** (`packages/ui/src/components/forms/FieldConfigEditor.stories.tsx`, stories only):
- Every story takes its copy from the story's `locale` global (TR by default) in render and play (`messagesFor`), so
  each story is rendered and checked in the copy of its locale.
- Each story, `Matrix` included, gains an English variant: 12 exports `…En`. Each reuses the story's render and play
  with `globals.locale = "en"`. Before the original play it asserts that:
  - the TR and EN titles differ;
  - `<html lang>` is `en` (set by the preview decorator);
  - the English heading is present and the Turkish one absent.
- `EnglishCopy` is unchanged and EN-only by design.
- All six field types and every existing state story are covered in both locales.
- axe runs on every story through the unchanged `a11y: { test: "error" }` preview parameter. No rule was suppressed and
  no story excluded.

**Visual matrix intact.**
- The variants carry the existing `no-visual` tag, written literally on each export. A first attempt set the tag inside
  a helper. Storybook indexes tags statically, so the baseline preflight then reported 12 stories as missing baselines;
  that attempt was replaced, not committed.
- After the fix: `node visual/check-baselines.ts` reports **544 present / 544 expected, 0 missing, 0 orphaned**. Only
  `Matrix` is visual, as before. No baseline, selection rule or localization resource changed. The visual matrix
  already renders `Matrix` in both locales from its own locale axis.

**Runs.**
- `pnpm --filter @docrelay/ui test:stories`: 33 files, **128 tests passed** (116 before; +12 EN variants). The verbose
  run lists all 25 FieldConfigEditor stories, 13 TR and 12 EN, as passed.
- `pnpm exec eslint` on the stories file: clean. `pnpm --filter @docrelay/ui typecheck`: clean.

**Negative controls.** Each mutates `FieldConfigEditor.tsx` temporarily; the file was restored byte-for-byte.

| Control | axe rule | Failing stories |
|---|---|---|
| an option "move down" icon button with an empty accessible name | `button-name` | 12: 6 TR stories and their 6 EN variants, including `Matrix` and `Matrix En`, which have no play function, so the failure is axe's |
| the `maxFiles` input without a label | `label` | 11: 5 TR stories and their 5 EN variants, plus `EnglishCopy` |

## 5. TM-57 — Contracts property getters (`0cd8eee`)

**Change** (`tests/DocRelay.ArchitectureTests/RequirementFieldArchitectureTests.cs`,
`Contracts_types_hold_no_logic_and_outcomes_have_no_public_constructor`; every existing rule kept):
- Every non-abstract special-name member of the Templates.Contracts types must be one of:
  - compiler-generated (auto-property accessors, record plumbing);
  - a getter whose IL only loads one constant and returns it (`IsConstantBody`; the Release shape `ldc; ret` and the
    Debug shape with `stloc.0; br.s; ldloc.0` and `nop`s). These are the permitted constant `Type` getters.
- Non-vacuity: exactly the six config `get_Type` getters must take the constant path, and more than 20
  compiler-generated accessors must be inspected.
- No new framework or IL infrastructure; the check is one local helper next to the existing operand scanner.

**Runs.** The architecture tests in Release: 9/9 in the class. The class in a Debug build: 9/9. The full architecture
assembly is in §6.

**Negative controls.** Each control is a temporary edit to `RequirementFieldTypes.cs`. Each was run against the
original test (from `HEAD` before the change) and the strengthened one; the source was restored and `git status -- src`
was clean.

| Control | Original test | Strengthened test |
|---|---|---|
| none | pass | pass |
| computed getter `ProblemCount => Problems.Length` | **pass (missed)** | **fails** (`RequirementFieldListOutcome.get_ProblemCount`) |
| branching getter `IsFile => TypeWireValue == "file"` | **pass (missed)** | **fails** (`ValidatedRequirementField.get_IsFile`) |
| `Type` getter turned into logic | **pass (missed)** | **fails** (`FileFieldConfig.get_Type`) |

## 6. Final verification (local, macOS Arm64, .NET SDK 10.0.405 / runtime 10.0.16)

| Suite | Total | Passed | Failed | Skipped |
|---|---|---|---|---|
| .NET (`dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait "Category=RemoteAws"`) | 3 155 | 3 150 | 0 | 5 |
| Architecture tests (in the .NET run) | all | all | 0 | 0 |
| Storybook story tests (`test:stories`, axe) | 128 | 128 | 0 | 0 |
| Script tests (`python3 -m unittest discover -s scripts/tests -p 'test_*.py'`) | 297 | 297 | 0 | 0 |
| Frontend (`pnpm verify`) | api-types 80, ui 175, portal 156, marketing 64, design-tokens 5 | all | 0 | 0 |

- **.NET:** +28 from TM-06 against `main`'s 3 127. The 5 skips are the 3 ENT-00 N/A cases and the 2 opt-in
  characterizations.
- **Also passing:** `check_repo_hygiene.py`, `backlog.py validate`, `check_dependency_plan.py`,
  `generate_problem_resources.py --check`, `openapi_exception_controls.py`, and `node visual/check-baselines.ts`
  (544/544).
- **Not run locally:** the full visual matrix (the PR CI's UI job runs it when the PR is ready for review) and `oasdiff`
  (no contract change; the PR CI decides whether it applies).
- **Disk-space incident.** The first script-test run reported 5 errors. All were `OSError: [Errno 28] No space left on
  device` while a test copied the repository to a temporary directory; this was environmental, not a test failure.
  Space was reclaimed from this session's own artifacts only: the merged T01-T03 worktree (its branch is kept) and
  regenerable scratch build copies. Docker volumes and images and the primary checkout were not touched. The rerun
  passed 297/297.
- **Scope check against `origin/main`.** Five files changed: three test/story files and two evidence files. There is no
  change under `src/`, `docs/api/`, `.github/`, the `FieldConfigEditor` component, any `package.json`, lock file,
  `.csproj` or visual baseline.

## 7. Independent reviews

_Recorded after the reviews._

## 8. Preserved, unchanged

- Stage A's development-only memory acceptance and Stage B's cancellation.
- The final TM-81 bounds and 4% margin.
- NC-B 18/21.
- The TM-56 element-write scan limitation.
- The golden-corpus provenance and finite-equivalence claim.
- The production-readiness restrictions.
- The binding SR-m1 and SR-m2 obligations.
- Issue #58 and OD-6, open.
- The never-merge diagnostic branch `diagnostic/t01-t03-native-x64-calibration`, not touched.
- No production code changed. No T02 or K01 work. No T01 completion record.
