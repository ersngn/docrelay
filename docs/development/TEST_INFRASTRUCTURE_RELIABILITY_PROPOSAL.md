# Proposed work item: test infrastructure reliability (no backlog id)

**Status: proposal for owner triage.**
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

## 2. Reproduction strategy
- **A (CI):**
  - Collect every CI run of the last N weeks.
  - Classify `.NET` job failures by fixture (ClamAV, PostgreSQL, SeaweedFS) and by first error line.
  - Record runner image version, job start time and the concurrent Docker containers (`docker ps` captured on
    failure by a diagnostic step on a **separate branch**, never on `main`).
- **A (local):**
  - Loop fixture start/stop (Testcontainers with random host ports) N=500 times on Linux with Docker Engine at the
    CI version.
  - Run parallel fixture starts to provoke port-allocation races.
- **B (local and CI):**
  - Run the full suite with a fixed seed and xUnit parallelism unchanged, K=30 times on `main` and K=30 times on a
    branch.
  - Record failures per run.
  - Then run `DocRelay.IntegrationTests` alone K=30 times.

## 3. Baseline versus branch comparison
- **Same conditions:** same commit pairs (`main` vs. branch head), same machine, same Docker version and same
  parallelism.
- **Results:** report the failure rate with a confidence interval (for example a Wilson interval) per
  configuration. One run is not a baseline.
- **Branch-caused threshold:** a difference counts as branch-caused only if the intervals do not overlap,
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
- **B:** the deterministic repro passes after the fix. The full suite then passes 30/30 locally and in CI with
  parallelism unchanged.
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
