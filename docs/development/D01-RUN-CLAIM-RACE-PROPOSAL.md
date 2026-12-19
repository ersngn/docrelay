
# D01-T04: D01 run-claim concurrency and liveness fix (`FileRunStore.TryClaim`)

**Registration (owner, 2026-12-10).**
- **Backlog:** `D01-T04` (`docs/backlog/dependency_amendments.csv`, `new_item`). It has no parent target on purpose:
  attaching it to D01 would block every story that depends on D01. Release gating is the `added_dependency` of G01 on
  it. In the amended plan, the only items that gain the prerequisite are G01 and the four that already depend on G01
  (G05, G06, V06, Z03). W01 and the D01 dependents are not affected.
- **Type:** defect.
- **Severity:** Major.
- **Priority:** development Medium; production release High.
- **Owner:** the D01 storage track.
- **Resolution:** required before production release.
- **Status:** approved and registered; implemented in D01-T04 and merged (PR #83, `c96d38e`, 2026-12-19; `docs/evidence/D01-T04.md`).

**Origin.** Found during W01 verification (PR #41, branch `task/W01-workspace-onboarding`). It was first recorded there
as a proposal at commit `46464e79e5b4f6008d96b31fa985360aba54683c`. The analysis below is preserved unchanged from that
record; only this header, which replaces the proposal's triage status, is new. The fix is not part of W01.
- No retry, quarantine, skip or weakened assertion has been added to hide the defect.

# Proposed work item: D01 run-claim race in `FileRunStore.TryClaim` (no backlog id)

**Status: proposal for owner triage.** This is a pre-existing defect in the D01 storage harness. It was found during W01
verification (PR #41) and is recorded here without a fix, as the owner directed (W01 final disposition, 2026-12-09).
- It is not an official backlog story, and no id is assigned. If the owner accepts it, they assign one in the backlog.
- It changes nothing by itself. W01 does not change `tests/DocRelay.Spikes.StorageRemote`.
- No retry, quarantine, skip or weakened assertion has been added to hide it.

## 1. Defect
`tests/DocRelay.Spikes.StorageRemote/Execution/RunStore.cs`, `FileRunStore.TryClaim`, is meant to let exactly one process
claim a run id. Under contention it can let **none** claim it. It then leaves an **empty attempt marker** behind, which
blocks every later claim in that directory until an operator intervenes.

Failing test: `DocRelay.Spikes.StorageRemote.OfflineTests.ReviewFollowUpTests.Concurrent_processes_cannot_both_claim_the_same_run`.
16 parallel claimants run, and `Assert.Single(claims, c => c is not null)` fails because no claim succeeded.

## 2. Reproduction evidence and frequency
- **Full CI-identical backend runs** (`dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait
  "Category=RemoteAws"`, macOS arm64, 2026-12-09):
  - failed once in three local runs on W01 branch revisions: `8fe6ce1` run 1 failed;
  - the other runs passed (`52db432`, and `8fe6ce1` run 2).
  - The failing test is in a project W01 does not modify.
- **The same test in isolation:** 0 failures in 15 runs.
- **A standalone reproduction** of the same open sequence (16 claimants per round, 3000 rounds, run twice, outside the
  repository):
  - zero winners in 33 and 30 rounds (about 1.0–1.1 %);
  - in every zero-winner round, the marker left behind was empty;
  - two winners: never.
- **Frequency** depends on CPU load and scheduling. It is rare in isolation and more likely when the suite runs in
  parallel with others. In mandatory CI it would show up as an intermittent backend failure.

## 3. Root cause
`TryClaim` first scans existing `attempt-*.json` markers with `File.ReadAllText`, then creates its own marker with
`new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)`.

On Unix, .NET implements that open in two steps:
1. an exclusive create (`open` with `O_CREAT | O_EXCL`), which only one claimant wins;
2. an advisory lock (`flock`), which emulates `FileShare.None`.

Between the two steps the new file already exists and is empty. A concurrent claimant's scan can open it for reading and
hold a shared lock at that moment. The creator's `flock` then fails and the constructor throws `IOException`. `TryClaim`
reports it as "already claimed by an earlier or concurrent attempt" and returns null, so the only creator loses.

The other claimants have already refused, either because they could not create the file or because they read the empty
marker and reported it "unreadable". Nobody holds the claim. The empty marker stays, so every later claim reads it,
fails to deserialize it, and refuses with "an earlier attempt marker is unreadable: operator reconciliation required".

## 4. Implications
- **Safety holds:** no two processes ever claim the same run, because the exclusive create still has one winner. No
  double spending of the remote budget was observed or is possible through this path.
- **Liveness fails:**
  - a legitimate run can be refused;
  - the run directory is then blocked for all later runs until an operator removes the empty marker;
  - the operator sees a misleading "already claimed" or "unreadable" reason.
- **CI reliability:** the offline test runs in the mandatory backend job, so the race can fail a mandatory check that
  has nothing to do with the change under review.

## 5. Recommended remediation
1. Do not rely on `FileShare.None` for exclusivity. The exclusive create already guarantees a single creator. Open the
   new marker so that a reader's shared lock cannot make the creator fail after a successful create, or treat a lock
   failure after the creator's own create as a won claim.
2. Publish the marker atomically with its content. Write it to a unique temporary file in the same directory, then link
   or rename it into place without overwriting (for example a hard link, which fails if the name exists). Readers then
   never see an empty or partial marker.
3. Make readers distinguish "claim in progress" (an empty or partial marker younger than a short bound) from "corrupt
   marker". A failed claimant must never leave a marker that blocks the directory; if one does, it is removed by the
   claimant that created it.
4. Keep every failure reason specific, so an operator can tell a lost race from a corrupt directory.

## 6. Regression test requirements (deterministic)
- **A seam** (an internal file-system abstraction or a test hook) that makes the step after a successful exclusive create
  fail on demand. The test asserts:
  - the claimant does not leave a marker that blocks later claims;
  - the next claim in the same directory succeeds, or reports a specific in-progress reason, never "unreadable".
- **A reader holding the marker open** while the creator finishes, through the same seam, to prove the creator still
  wins exactly once.
- **An exactly-one-winner test** over N parallel claimants, started from a barrier and repeated K times in one test
  (for example N = 16, K = 500). It supplements the deterministic tests and is never the only evidence.
- **The existing test stays unchanged.** No retry, skip or quarantine is added. It is only removed if a deterministic
  replacement covers the same claim.

## 7. Suggested priority and ownership
- **Priority: medium.** The harness is an operator-run D01 spike, not production code, and the failure is fail-safe (no
  double run). But it can fail mandatory CI intermittently and block the run directory.
- **Owner:** the D01 storage track (the D01 harness owner). It should be fixed before mandatory CI is relied on for the
  next merges.
- **Interaction with W01:** if this race appears in W01's mandatory CI run, it is reported as a blocking verification
  failure, not rerun until green (owner instruction).
