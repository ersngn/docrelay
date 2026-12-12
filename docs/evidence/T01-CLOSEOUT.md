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
- **Branch:** `task/T01-acceptance-closeout`, in a separate isolated worktree created from the verified `origin/main`.

## 1. Phase 0 (post-merge prerequisites), 2026-12-12

| Check | Result |
|---|---|
| PR #60 merged | yes, merge commit `947342e8806dcaaadee732c1f261de70d0973abb`; reviewed head `345b1e3` is in `main` |
| PR #60 automatic CI 48970579852 | success |
| Post-merge `main` CI 48971888519 on `947342e` | CI gate success, every job green |
| `origin/main` = remote `main` | yes (`947342e`) |
| Primary checkout | stale local `main` (`05af87f`) with the owner's uncommitted local changes; **left untouched** per the unblock authorization (not stashed, committed, reset, switched or copied) |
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

**Negative controls.** Each control moves one bound in `RequirementFieldCodec.cs` by one, loosening or tightening it;
the source was restored byte-for-byte and `git status -- src` was clean. All **17** are **detected**:

| Control | Failing tests |
|---|---|
| loosen maxFiles 1→0 / 10→11 | 1 / 1 (the past-the-limit case) |
| loosen maxBytes 1→0 / 25 000 000→25 000 001 | 1 / 1 |
| loosen minLength 0→−1 | 2 (both text types) |
| loosen short_text upper 200→201 | 3 (minLength 201, maxLength 201, and the C-5 precedence test) |
| loosen long_text upper 5000→5001 | 2 |
| loosen maxLength 1→0 | 2 |
| loosen scale 0→−1 / 6→7 | 1 / 1 |
| tighten maxFiles 10→9 | 1 (at-limit 10) |
| tighten maxBytes 25 000 000→24 999 999 | 1 (at-limit 25 000 000) |
| tighten minLength 0→1 | 9 (every field defaults to minLength 0) |
| tighten maxLength 1→2 | 2 (lowest maxLength; precedence) |
| tighten short_text upper 200→199 | 5 |
| tighten long_text upper 5000→4999 | 5 |
| tighten scale 6→5 | 1 (at-limit 6) |

## 4. TM-35 — Turkish and English accessibility (`f412e49`, `630b939`)

**Changes** (`packages/ui/src/components/forms/FieldConfigEditor.stories.tsx`, stories only):
- Each story body is an internal base definition that takes its copy from the `locale` global (`messagesFor`) in render
  and play. Data and assertions are unchanged.
- Every base is exported twice through one helper (`inLocale`), which pins the locale global and asserts, before the
  story's own play, that `<html lang>` is the pinned locale, that the pinned locale's editor heading is present, and that
  the other locale's heading is absent:
  - its **original export name, pinned to `tr`**. The story ID is unchanged, including the one `visual/date-bounds.spec.ts`
    uses.
  - an **`…En` export, pinned to `en`**.
- `Matrix` keeps no globals, because the visual runner sets its locale through the URL. `MatrixTr` and `MatrixEn` pin it
  for axe.
- `EnglishCopy` is unchanged and EN-only by design.
- **Story counts:** 26 FieldConfigEditor stories:
  - `Matrix` (TR by default);
  - 12 pinned TR stories (11 interaction stories and `MatrixTr`);
  - `EnglishCopy`;
  - 12 pinned EN variants.

  All six field types and every state story run in both locales.
- axe runs on every story through the unchanged `a11y: { test: "error" }`. No rule is suppressed and no story is
  excluded.

**Visual matrix intact.**
- The pinned exports carry the existing `no-visual` tag, written literally on each export.
- A first attempt set the tag inside a helper. Storybook indexes tags statically, so the baseline preflight reported 12
  stories as missing baselines; that attempt was replaced before commit.
- `node visual/check-baselines.ts`: **544 present / 544 expected, 0 missing, 0 orphaned**. Only `Matrix` is visual. No
  baseline, selection rule or localization resource changed.

**Runs.**
- `test:stories`: 33 files, **129 passed** (116 before: +12 EN variants, +`MatrixTr`).
- ESLint and `typecheck`: clean.

**Negative controls.** The component, `preview.tsx` and the stories file were each restored byte-for-byte after use.

| Control | Result |
|---|---|
| an option "move down" icon button with an empty accessible name (component) | axe `button-name` fails 13: 5 TR interaction stories, their 5 EN variants and `Matrix`/`MatrixTr`/`MatrixEn` (no play functions, so axe is what failed) |
| the `maxFiles` input without a label (component) | axe `label` fails 12: 4 TR interaction stories, their 4 EN variants, `EnglishCopy` and the three Matrix stories |
| default locale flipped to `en` (`preview.tsx`) | all 26 still pass: the pinned TR stories stay Turkish (final review m-3) |
| default flipped to `en` **and** the TR pin removed | exactly the 12 pinned TR exports fail on the locale guard, so the guard is not vacuous |

## 5. TM-57 — Contracts logic scan (`0cd8eee`, `23339ea`)

**Change** (`tests/DocRelay.ArchitectureTests/RequirementFieldArchitectureTests.cs`,
`Contracts_types_hold_no_logic_and_outcomes_have_no_public_constructor`). Every existing rule is kept or tightened.
- **Methods.** Record plumbing (`Equals`, `GetHashCode`, `<Clone>$`, `Deconstruct`, `PrintMembers`, `ToString`) is
  accepted only when compiler-generated. The only hand-written methods allowed are `ToString` and `PrintMembers`, and
  both get the callee check: BCL string building and the type's own members only. Before, hand-written `Equals`,
  `GetHashCode`, `<Clone>$` and `Deconstruct` passed by name, and only `ToString`'s callees were checked.
- **Accessors and other special-name members**, which were skipped before:
  - **Marked `[CompilerGenerated]`:** must have the compiler's auto-property IL (`ldarg.0; ldfld <Name>k__BackingField;
    ret`, or `ldarg.0; ldarg.1; stfld …; ret` for a setter or init accessor), on the type's own compiler-generated
    backing field. Otherwise they must be record plumbing (`get_EqualityContract`, `op_Equality`, `op_Inequality`). A
    hand-applied attribute therefore cannot hide logic.
  - **Hand-written:** must be a `get_Type` getter whose IL only loads one constant (`IsConstantBody`, in the Release and
    Debug shapes).
- **Non-vacuity:** exactly six constant getters, all `get_Type`, and more than 20 compiler-generated accessors inspected.
- No new framework: two local IL helpers next to the existing operand scanner.

**Runs.** The class passes 9/9 in Release and in Debug.

**Negative controls.** Each control is a temporary edit to `RequirementFieldTypes.cs`. Each was run against **`main`'s
original test** and the strengthened one; the source was restored and `git status -- src` was clean.

| Control | `main`'s test | Strengthened test |
|---|---|---|
| none | pass | pass |
| computed getter `ProblemCount => Problems.Length` | **pass (missed)** | **fails** (`RequirementFieldListOutcome.get_ProblemCount`) |
| branching getter `IsFile => TypeWireValue == "file"` | **pass (missed)** | **fails** (`ValidatedRequirementField.get_IsFile`) |
| `Type` getter turned into logic | **pass (missed)** | **fails** (`FileFieldConfig.get_Type`) |
| hand-written value `Equals` and `GetHashCode` on `FileFieldConfig` | **pass (missed)** | **fails** (`FileFieldConfig.Equals`) |
| getter with a hand-applied `[CompilerGenerated]` | **pass (missed)** | **fails** (`RequirementFieldListOutcome.get_ProblemCount`) |
| static constant getter `MaxFilesLimit => 10` | **pass (missed)** | **fails** (`FileFieldConfig.get_MaxFilesLimit`) |

An instance constant getter does not compile: analyzer CA1822 is an error in this repository. That is why the
constant-getter control is static.

**Residual limit (recorded).** The `[CompilerGenerated]` attribute is still trusted in two places:
- on any non-accessor method, whatever its name;
- on the three record-plumbing special-name members (`get_EqualityContract`, `op_Equality`, `op_Inequality`).

A deliberately hand-written member carrying a hand-applied attribute would therefore pass, for example an
`EqualityContract` override. Closing this would need IL comparison with the compiler's synthesized bodies, which is
beyond this package's scope. Accessors outside those three names are not trusted by attribute: they must have
auto-property IL.

## 6. Final verification (local, macOS Arm64, .NET SDK 10.0.405 / runtime 10.0.16; rerun after the review fixes)

| Suite | Total | Passed | Failed | Skipped |
|---|---|---|---|---|
| .NET (`dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait "Category=RemoteAws"`) | 3 155 | 3 150 | 0 | 5 |
| Architecture tests (in the .NET run) | all | all | 0 | 0 |
| Storybook story tests (`test:stories`, axe) | 129 | 129 | 0 | 0 |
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
  passed 297/297, and so did the run after the review fixes. Free disk space on the development machine remains low
  (under 0.5 GB); this does not affect the remote CI.
- **Scope check against `origin/main`.** Five files changed: three test/story files and two evidence files. There is no
  change under `src/`, `docs/api/`, `.github/`, the `FieldConfigEditor` component, any `package.json`, lock file,
  `.csproj` or visual baseline.

## 7. Independent reviews (Opus, at `42ec30f`)

**Code reviewer.** No Blocker; one Major, fixed.

| Finding | Disposition |
|---|---|
| **M-1** TM-57 marked complete while hand-written `Equals`/`GetHashCode`/`<Clone>$`/`Deconstruct` passed by name and `PrintMembers` callees were unchecked | **fixed** (`23339ea`): only compiler-generated record plumbing; hand-written `ToString`/`PrintMembers` with the callee check; the hand-written value-equality control is detected (§5) |
| m-1 any constant getter accepted | **fixed**: only the six `get_Type` getters (static-getter control detected) |
| m-2 hand-applied `[CompilerGenerated]` on an accessor trusted | **fixed**: auto-property IL on the own backing field is required (spoof control detected). Non-accessor plumbing names remain a recorded residual limit (§5) |
| m-3 TR stories not pinned; a changed default would silently drop the TR half | **fixed** (`630b939`): TR exports pinned and guarded; controls in §4 |
| n-1 story-count wording | **fixed** (§4) |
| n-2 the TM-06 NC report named 2 of 3 failures | **fixed**: the report names every failing test (§3) |
| n-3 no tightening controls for the at-the-limit cases | **fixed**: 7 tightening controls, all detected (§3) |
| n-4 "full run" pointed at the T01-T03 run | **fixed**: the rows say "full run (T01-CLOSEOUT §6)", and §7 has an update note |
| n-5 meta `args.messages` unused by stories | kept: it types the meta and feeds the Storybook controls panel; harmless |
| n-6 loose `generatedAccessors > 20` floor | kept: the exact six-`get_Type` count is the binding non-vacuity check |

**Security reviewer.** No Blocker, Major or Minor.
- **Nit-1** (accessor `[CompilerGenerated]` trust): **fixed** with code m-2.
- **Nit-2** (local paths in the evidence): **fixed**; this file names no local paths.
- **Confirmed unchanged:** no production, API, permission, RLS, dependency, workflow or baseline change; no weakened
  security check; SR-m1/SR-m2 and the memory limitations preserved.

**Focused confirmation at `d20b5d7`.**
- **Code reviewer:** M-1, m-1, m-2, m-3 and n-1 to n-4 confirmed; it agrees with keeping n-5 and n-6.
- **Security reviewer:** Nit-1 and Nit-2 confirmed, the scope confirmed unchanged and nothing weakened.
- **Documentation nits it raised**, all fixed in the following commit:
  - the TM-35 per-story control breakdown in §4;
  - the residual-limit wording in §5 and in the TM-57 matrix row;
  - this paragraph's own timing.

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
