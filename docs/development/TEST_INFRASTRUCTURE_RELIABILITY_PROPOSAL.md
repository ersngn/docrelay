# Proposed work item: test infrastructure reliability (no backlog id)

**Status: superseded.** It was authorized as a separate work item and merged as PR #22 (`74d0f5e`); see
`docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md`. That work found that the messaging failures came from
app/database clock skew, not from the suspected cross-class claiming. This proposal is kept as the historical
record.

**Original status: proposal for owner triage.**
- This is not an official backlog story, and no id is assigned. If the owner accepts it, they assign one in the
  backlog.
- It changes nothing by itself.
- Raised from PR #20 and PR #21 (D01). Neither issue is classified as proven unrelated to those branches.

## 1. Observed issues
**A. Docker host-port publication failure in CI**
- **PR #20, run 46761233122:** the ClamAV fixture failed with `failed to set up container networking … failed to
  listen on TCP socket: address already in use`.
- **PR #21, run 46872483217, attempt 1:** the same error in `PostgresFixture.InitializeAsync`. The whole
  `DocRelay.IntegrationTests` assembly (293 tests) failed before any assertion.
- **Reruns:** one rerun of the failed job passed each time (PR #21: 1030/1030). No further reruns were made.
- **Root cause:** not established.

**B. Intermittent messaging integration-test failures (local, full-suite runs only)**
- **Runs on the PR #21 branch:** run 1 had 15 failures; run 2 passed 1011/1011; run 3 had 23 failures out of 1030.
- **Error:** every failure is in `DocRelay.IntegrationTests.Messaging` (`JobRuntimeTests`,
  `ReviewRegressionTests`), with the same error: `Sequence contains no matching element` at
  `MessagingHarness.ParentWithQueuedDeliveryAsync`.
- **Passing runs:** `DocRelay.IntegrationTests` alone passed 293/293. Unmodified `main` `7e7b510` passed 838/838
  (**one** run only).
- **Suspected cause, not proven:** the helper claims a batch from the global dispatch queue and selects its own
  workspace's pointer with `.Single(...)`. A parallel test class sharing the database may claim that pointer
  first.

## 2. Staged investigation (each stage ends with a decision; no stage starts without owner approval)
**Latest observations (2026-12-02, PR #21 head `0f35854`):**
- local full suite: 1078 total, 1055 passed, 23 failed;
- CI run 46881763382: 1078/1078 passed.

These are recorded, not explained. No failure is classified as proven unrelated to a branch.

| Stage | Work | Cost | Exit criterion |
|---|---|---|---|
| 0. Existing data | Classify every recorded failure (the PR #20/#21 CI logs and the local logs in the evidence documents) by fixture, first error line and test class. No new runs | minutes | a short table; decide whether A and B need separate items |
| 1. Targeted reproduction | B: run `DocRelay.IntegrationTests` messaging classes with another integration class concurrently, about 10 times each on `main` and on a branch. A: about 20 container start/stop cycles of the failing fixture on a CI-like Linux runner | about 1 hour | a reproduction, or none in that budget (recorded) |
| 2. Deterministic reproduction | B: the barrier test in §4. A: the port-allocation probe in §5 | about 1 day | a deterministic reproduction, or a documented negative result |
| 3. Fix and confirm | A scoped fix in test helpers or fixtures, with before/after statistics. The run count is sized from Stage 1's failure rate, not fixed in advance | as needed | §7 acceptance |

Wider statistics (dozens of runs) are needed only if Stages 1–2 do not produce a reproduction; they are proposed
then with an explicit size.

## 3. Baseline versus branch comparison
- **Same conditions:** same commit pair (`main` vs. branch head), same machine, same Docker version and the same
  parallelism.
- **Results:** a failure rate per configuration with its interval. One run is not a baseline.
- **Branch-caused threshold:** a difference counts as branch-caused only if it is clearly outside the intervals
  **and** the failure mode can be linked to a code path the branch changes.

## 4. Deterministic concurrency investigation (B)
- **Instrumentation:** a **test-only** diagnostic that records, per claim, the claiming test class, the workspace
  hint and the returned pointers. Synthetic data only.
- **Forced reproduction:** reproduce deterministically with two test instances and a barrier. Instance 1 creates a
  pointer, instance 2 claims before instance 1 does, and instance 1 then fails `.Single`.
- **Ownership:**
  - If confirmed, the defect is in **test isolation**, not necessarily the runtime: test helpers must claim only
    their own work.
  - If the runtime's claim semantics are at fault, that is a product defect, raised separately under ADR-016.

## 5. Docker port allocation investigation (A)
- **Port allocation:** confirm whether the fixtures request fixed or random host ports.
- **Docker behaviour:** check Docker's handling of `0` host ports under rapid create/remove, including known
  `docker-proxy` and userland-proxy races.
- **Runner state:** check whether the CI runner has stale containers or ports from earlier steps.
- **Candidate mitigations** (to evaluate, not to apply blindly):
  - wait-strategy hardening;
  - Testcontainers retry on *container start only*, bounded and logged;
  - disabling the userland proxy on the runner;
  - per-fixture network isolation.
- **Requirement:** no mitigation may hide a test assertion failure.

## 6. Required evidence
- **Run records:** run ids, commit SHAs, runner images and Docker versions.
- **Failure data:** failure rates with intervals, plus the first error line of each failure (sanitized).
- **Repro:** the deterministic repro for B, if achieved.
- **Fix validation:** before/after statistics for every proposed fix.

## 7. Acceptance criteria
- **A:** a root cause is identified, or ruled out with evidence. Any fix brings the fixture-start failure rate in
  CI to 0 over at least 50 consecutive runs, or a documented bounded rate the owner accepts.
- **B:** the deterministic repro passes after the fix, and repeated full-suite runs (count sized in Stage 3) pass
  locally and in CI with parallelism unchanged.
- **Integrity:** no test is disabled, skipped, quarantined or globally serialized, and no assertion is weakened.
  Any reduced parallelism must be scoped and justified per class.
- **Records:** existing evidence documents keep their failure records unchanged.

## 8. Scope boundaries
- **In scope:** test helpers, fixtures, CI workflow diagnostics, and test isolation.
- **Out of scope:**
  - production runtime changes, unless a product defect is proven, which then gets its own story and ADR review;
  - schema or API changes;
  - new paid services;
  - new packages or container images without approval.
- **Rerunning:** never rerun unexplained failures to obtain green CI.
