# BACKLOG-TEST-01 — Completion-independent selector test fixtures

- **Kind:** owner-authorized work package (owner instruction "BACKLOG-TEST-01 — Completion-Independent Selector Test
  Fixtures", 2026-12-12; option B of the T01 formal-completion stop report). Not a backlog item, a product story or a
  plan change, and it gets no `progress.json` entry.
- **Base:** `main` `07d4dfb23d9b53cc2c475d2b8d18fbcd4765c5e8` (PR #61 merge); automatic push run 48980373645 `CI gate`
  success.
- **Scope:** `scripts/tests/test_backlog_selection.py` and this file. The selector (`backlog.py`,
  `execution_plan.py`, `check_dependency_plan.py`), the plan, ADRs, records, gates and CI are unchanged.

## 1. Root cause

`Fixture` copied **today's** working-tree records, including `progress.json` and `amendment_progress.json`, into every
scenario fixture ("a copy of today's records"). About 20 scenario tests were written for the state at the plan's
activation, where T01 is the first selection, and assert it (`T01` next, `T02 is ordered before its hard prerequisite
T01`, queue walks that start at T01, and so on). OV15 read the real records directly and required the plan to equal
the *incomplete* MVP stories plus D01-T04 and G01-T04, but a completed entry stays in the approved plan.

So the first baseline completion recorded after BACKLOG-REPLAN-01 makes the suite fail, although the selector is
correct. A T02 completion would do the same again.

## 2. Reproduction (before the fix)

| State | Result |
|---|---|
| clean `main` `07d4dfb` | 297 tests, OK |
| the valid T01 candidate record applied to the working tree (temporarily) | 297 tests, **26 failures, 3 errors** in 20 test methods (T05: 10 subtests) |
| selector on that candidate tree, real ancestry against `origin/main` | `NEXT T02`; `validate` OK |
| active selector (`origin/main`) | `NEXT T01` |

The selector makes the expected transition and the active selection ignores the unmerged record. The failures are
fixture assumptions only; no selector defect is hidden.

## 3. Fixture correction

- `Fixture.__init__` copies the inputs as before, then replaces the two progress records with their bytes at the
  design baseline `BASELINE` (`a6789f759b09d24f80fe3df4aea65d2c5844e00f`, the PR #54 merge, read with `git show`).
  Both story and amendment completions, blockers, `ownerApprovedGates` and `approvedGates` therefore come from that
  commit. No later real approval, blocker or gate closure enters a scenario fixture.
- **Provenance.** These records are byte-identical at `a6789f7`, at the plan activation `b258546` (PR #55 merge) and
  at `07d4dfb`:
  - completed `C01, F01, F02, F03, F04, F05, I01, I02, W01`;
  - `blocked` `{}`; `ownerApprovedGates` `[]`;
  - amendment completions `ENT-00, F04-T04, I01-T04, W00`;
  - `approvedGates` `GATE-ADR015`.

  On today's data the fixtures are therefore unchanged.
- `Fixture` gains an optional `source` root (default `ROOT`), used only by test I2.
- The full-clone requirement is unchanged: `BASELINE` was already read from git history (T-01, T-27).
- **Still live in fixtures:** the plan (including any plan `blockers`), stories, amendments, decisions and evidence.
  - Gate approvals cannot leak through them. A gate counts only with its record in the pinned
    `amendment_progress.json` (or `ownerApprovedGates`), and `approve_od6()` writes ADR-019 itself.
  - A later change to those inputs is a governance change: a plan revision, a blocker, an amendment row, or a decision
    status such as ADR-019's. Such a change can still alter scenario fixtures and requires revisiting these tests. For
    example, the exact approved-order test fails on any plan change.
  - Pinning them as well would exceed the minimal correction; that is recorded here, not done.

**Tests that keep reading the real records (`ROOT`), unchanged:**
- T-01 parity, T-03b, OV05, OV15, `the_repository_candidate_validates`;
- B4 (the legacy F01/F02/F03 shape of the real records);
- B5 (real `mergedCommit` ancestry).

## 4. OV15 correction

Before:

```python
remaining = {r["id"] for r in state.stories if r["phase"] == "MVP" and r["id"] not in state.complete}
self.assertEqual(remaining | {"D01-T04", "G01-T04"}, set(order))
```

After (the 49-item, uniqueness and OV16 non-MVP checks and the exact approved-order test are untouched):

```python
mvp = {r["id"] for r in state.stories if r["phase"] == "MVP"}
amendments = {"D01-T04", "G01-T04"}
at_activation = set(json.loads(at_baseline("docs/backlog/progress.json"))["completed"])
self.assertEqual((mvp - at_activation) | amendments, set(order))  # the approved plan, completely
remaining = {s for s in mvp if s not in state.complete}  # the real records
completed_since = {s for s in mvp & state.complete if s not in at_activation}
self.assertEqual(remaining | completed_since | amendments, set(order))  # every required item planned, the rest complete
```

Both expected sets come from `stories.csv` and the progress records, never from the plan under test. Both checks are
equalities. With no completion since activation, `completed_since` is empty and the second equality is exactly the old
assertion.

- **The first equality** pins historical completeness: the plan is exactly the MVP stories that were open at
  activation, plus the two authorized amendment items.
- **The second equality** pins the present:
  - every currently incomplete MVP story is planned;
  - every other entry is verifiably complete since activation;
  - no historical completion has disappeared.

## 5. Added tests (3)

| Test | State | What it proves |
|---|---|---|
| `FixtureIsolationTests.test_I1_the_pinned_records_are_the_baseline_records` | provenance | `BASELINE` resolves to the full SHA above; the baseline records are exactly those listed in §3; a fixture's records equal them byte for byte |
| `FixtureIsolationTests.test_I2_live_completions_and_approvals_never_reach_a_scenario_fixture` | A | a live source with a T01 completion, a GATE-OD6 approval and a blocker; non-vacuity: that source selects T02. A fixture built from it has none of them and selects T01 |
| `BaselineAncestryTests.test_B8_completed_T01_and_T02_select_T03` | B, C, E | synthetic merged T01, then T02, completions in a temporary repository select T02, then T03, from the default-branch commit. A T02 record citing an unmerged commit fails closed first, so T03 is never selected on it |

**States already covered by existing tests, now isolated from live progress:**
- **A:** T08/OV18, B4.
- **B:** B1.
- **D**, an unmerged completion that is ignored by `next` and effective in the working tree: T05 "progress (unmerged
  completion)" and T26.
- **E**, unreachable, malformed or missing `mergedCommit`: B2, B3, B6, plus the legacy exceptions in B4.
- **F**, dependencies, checkpoints, non-bypassable gates and G06: T09–T19, H01–H13, A1–A6, C1.

`test_B5_the_repository_records_verify` also runs `next` on the **real** records and plan with real ancestry. It asserts
only that a valid result is produced (fail-closed errors would raise), so it holds whatever has been completed.

No test was deleted, skipped or marked expected-to-fail, and no assertion was removed or loosened.

**Review (code-reviewer):** no Blocker or Major.
- **Fixed:**
  - Minor-1: docstrings;
  - Minor-2: the live inputs documented above;
  - Minor-3: the unmerged T02 case in B8;
  - Minor-4: real-records `next` in B5;
  - Minor-5: a T29 comment, with the identifier kept.
- **Kept:**
  - Nit-1: the short `BASELINE` is existing code, and I1 fails closed if it ever becomes ambiguous;
  - Nit-2: `baseline_bytes` is separate so that the records are copied byte for byte.

**Focused confirmation at `2faa9a5`:**
- Minor-1 to Minor-5 and both Nit dispositions are confirmed.
- No new Blocker or Major was found.
- Its two cosmetic nits are fixed in the following commit:
  - the line length in the module docstring;
  - this record of the confirmation.

## 6. Verification

| Run | Result |
|---|---|
| full script suite, current records | **300 tests, OK** (297 + 3) |
| full script suite, T01 candidate record applied temporarily | **300 tests, OK** |
| NC-1: the pin removed (live-progress dependency restored), candidate applied | 27 failures, 3 errors in 21 methods: the original 20 minus OV15, plus I1 and I2. **Detected** |
| NC-2: plan entry W02→C01 (completed at activation), W02→`X01X` (unknown), G01-T04→F04-T04 (completed amendment) | OV15 fails at the first equality (3 of 3). **Detected** |
| NC-3: plan entry T01→C01, candidate applied | OV15 fails at the first equality. **Detected** |
| NC-4: C01's completion removed from the real records (a lost historical completion) | the first equality holds, **the second fails**: the second equality is not vacuous |
| `check_repo_hygiene.py`, `backlog.py validate`, `check_dependency_plan.py` | pass |
| `backlog.py next` (`origin/main`) | `NEXT T01` |

Every mutation was restored exactly (checksums compared); the candidate record never entered this branch.
