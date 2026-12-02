# D01 test infrastructure reliability: investigation and test-only remediation

**Status and scope.**
- **Owner-authorized** separate work item, with no backlog id. It is evidence only: no completion record changes,
  and `progress.json` and `amendment_progress.json` are unchanged.
- **Branch:** `task/D01-test-infrastructure-reliability`, from merged `main` `7e7b51078f318456678be2e0501067a880682310`.
  It contains none of the PR #21 remote-harness code.
- **Frozen PR #21** (head `adc1550`) was used only as a read-only comparison baseline. Its proposal
  (`docs/development/TEST_INFRASTRUCTURE_RELIABILITY_PROPOSAL.md`) and its harness evidence were read from that
  branch.
- **Test infrastructure only:** no production code, dependency, schema, API contract or ADR changed. ADR-016's
  global dispatch-queue claim is preserved and now guarded by a test.
- **No AWS:** no credentials, profiles, requests, resources or spending. Every run used the ordinary offline
  filters; the PR #21 credential-resolver incident was not reproduced.

## 1. Failure inventory (Stage 0)
| # | Commit | Run | Test / fixture | Category | Sanitized error | Established fact | Hypothesis (before this work) |
|---|---|---|---|---|---|---|---|
| A1 | PR #21 branch (pre-`6d847f7`) | local full suite 1 | `Messaging.JobRuntimeTests`, `ReviewRegressionTests` | messaging isolation | 15 × `Sequence contains no matching element` | only messaging classes failed; the project alone passed 293/293 | global claim across parallel classes |
| A2 | PR #21 branch | local full suite 3 | same | messaging isolation | 23 failures, same error | same | same |
| A3 | `15a1fc7` follow-up | local full suite | same | messaging isolation | 23 failures | same | same |
| A4 | `95575a1` | local full suite | same | messaging isolation | 18 failures (16 `Sequence…`, 2 assertions) | same | same |
| A5 | `adc1550` | local full suite | same | messaging isolation | 22 failures (19 `Sequence…`, 1 null reference, 2 assertions) | stack frames in `MessagingHarness.ClaimAsync` and `ParentWithQueuedDeliveryAsync` | same |
| B1 | PR #20 | CI 46761233122, attempt 1 | `ClamAvFixture.InitializeAsync` (spike) | Docker port publication | `failed programming external connectivity on endpoint <name>: failed to listen on TCP socket: address already in use` | 370 of 838 failed in fixture setup; random host port bound to 127.0.0.1; attempt 2 passed | unknown |
| B2 | PR #21 `6d847f7` | CI 46872483217, attempt 1 | `PostgresFixture.InitializeAsync` | Docker port publication | same message | all 293 integration tests failed in fixture setup; random host port; attempt 2 passed | unknown |

**Runner for B1 and B2:** ubuntu-24.04, runner image version 20261122.23, Testcontainers 4.17.0.

## 2. Messaging: mechanism and deterministic reproduction (Stage 1)
**Code facts:**
- **One database for everything:** `PostgresFixture` is an assembly fixture, so one PostgreSQL container and one
  database serve every test class.
- **Parallel classes:** xUnit runs test classes in parallel; tests inside one class run sequentially.
- **Who uses the queue:** only the five messaging classes create or claim dispatch pointers.
  `JobRuntimeTests`, `ReviewRegressionTests`, `DispatchQueueSecurityTests`, `UnitOfWorkAndIdempotencyTests` and
  `PostgresIdempotencyStoreContractTests` all use `MessagingHarness` on the shared fixture database. No production
  module writes to the outbox yet. `WorkerHostTests` starts a host without a connection string (fail-closed; it
  claims nothing).
- **The claim is global by design:** `DispatchQueueClient.ClaimEligibleAsync` (ADR-016) leases up to
  `ClaimBatch` = 20 eligible pointers of **every** workspace. It sets `running`, a new lease token and
  `attempt_count + 1`.
- **Helpers filter afterwards:** `MessagingHarness.ParentWithQueuedDeliveryAsync` and `ClaimAsync` claim
  globally, then select their own pointer with `.Single(…)`. Foreign pointers in the batch stay leased under a
  discarded token for 2 minutes, with an incremented attempt count. `DrainAsync` and orchestrator cycles are
  global too.
- **Clock comparison:** `available_at` is written from the application clock and compared with the database
  server's `now()`.

**Deterministic reproduction** (test-only; explicit ordering, no sleeps; run on unmodified `main` code):
1. Context A and context B are two `MessagingHarness` instances on the shared fixture database, exactly how two
   messaging test classes got their contexts.
2. A creates a parent, which queues a publish pointer.
3. **Eligibility barrier:** a fixture update makes A's pointer eligible now.
4. B runs the helpers' global claim.
5. A runs the exact helper expression `ClaimEligibleAsync(…).Single(p => p.WorkspaceHintId == wa)`.

| Run | Variant 1 (B must not claim A's pointer) | Variant 2 (A's helper expression) |
|---|---|---|
| without the barrier, 3 runs | failed 1 of 3 | **`Sequence contains no matching element`** 3 of 3 |
| with the barrier, 5 runs | **failed 5 of 5** (`DoesNotContain` matched) | **failed 5 of 5** (`Sequence contains no matching element`) |

- **Why the barrier matters:** without it, the result depended on clock skew. Locally the container clock reads
  roughly 0.4–0.9 s **behind** the host (§4.3), so a just-queued pointer is sometimes not yet eligible when B
  claims. That skew is also part of why the natural failure is intermittent.
- **Root cause (established): a test-isolation defect, not a production defect.** Parallel test classes shared
  one database while the queue is global by design, and the test helpers claim globally before filtering.
  - The production semantics are as ADR-016 specifies and are unchanged.
  - Helper behavior made the effect visible, but the defect is the shared database between parallel classes.
- **Observation for the owner (not changed):** `available_at` uses the application clock while eligibility uses
  the database clock. App/DB clock skew only delays eligibility by the skew; it never makes a job run early or
  twice. This is reported for awareness, not as a defect.

## 3. Comparison runs (Stage 2, identical machine and conditions)
**Environment:**
- macOS 26.3, 8 CPU and 16 GB on the host;
- Docker Desktop 29.3.1 (linux/arm64 VM, 6 CPU, 11.7 GB, kernel 6.12.76-linuxkit);
- .NET SDK 10.0.404, Testcontainers 4.17.0;
- xUnit v3 on MTP, default parallelism (classes in parallel; test modules in parallel under `dotnet test --solution`).

| Configuration | Runs | Result |
|---|---|---|
| `main`, messaging namespace only (85 tests) | 10 | 10 of 10 passed (natural failure not reproduced) |
| `main`, full backend suite (838) | 3 | 0 messaging failures. 11 `BrowserCorsTests` failures in each run: "Playwright is not installed", because this fresh worktree had no `node_modules`; an environment artifact, fixed afterwards by linking the existing install |
| Earlier record: `main`, full suite | 1 | 838/838 (PR #21 evidence) |
| PR #21 `adc1550`, full suite (1214), ordinary offline filter | 2 | 2 of 2 passed |
| Earlier record: PR #21 branch, full suite | 6 | 5 of 6 had 15–23 messaging failures |

**Interpretation:**
- The natural failure is **load-dependent**: frequent in the earlier, busier PR #21 sessions, and absent in these
  quieter runs.
- The deterministic reproduction proves the mechanism exists identically on `main` and PR #21; the messaging
  test code is the same on both.
- Not observing the failure in a run is not evidence of absence.

## 4. Remediation (test-only) and before/after
**4.1 Messaging test isolation.** Each messaging test class now gets its own database (`IsolatedDatabase`).
- **Template, once:** `PostgresFixture` builds a template database once at startup, before any test runs:
  bootstrap with the existing passwords, all migrations, probe schema.
- **Per class:** `CREATE DATABASE … TEMPLATE` plus exactly the bootstrap's **database-level** grants. A template
  copies objects, object grants and default privileges, but not the database ACL.
- **Why a template:** running the role-global bootstrap per class would interleave with `RoleDriftTests`, which
  deliberately creates cluster-wide role drift. The template avoids that, so no new cross-test interference is
  introduced.
- **Disposal:** pools are cleared and the database is dropped `WITH (FORCE)`.
- **Harness:** `MessagingHarness` takes `IDatabaseEndpoints` (the fixture or an isolated database).
- **Unchanged:** tests inside a class still share their database sequentially. The production claim and
  orchestrator, leases, fencing, ADR-016 and the assertions are all unchanged. No mocks, nothing disabled, no
  retries around assertions, and global parallelism untouched.

**4.2 Regression tests** (`Messaging/TestContextIsolationTests`; each test uses its own isolated databases):
- `Separate_test_class_contexts_never_claim_each_others_pointers`: the reproduction above with contexts created
  as classes now get them. **Before:** the identical body on the shared wiring failed 5/5. **After:** passes.
- `Within_one_database_the_dispatch_queue_claim_stays_global_as_ADR_016_requires`: guards production semantics.
  A test-motivated tenant filter in the queue would fail it.
- `An_isolated_database_has_the_production_role_layout_and_is_dropped_afterwards`: the runtime and scheduler
  roles have CONNECT only (no CREATE or TEMP); the migrator has CREATE; the schemas are present; the runtime role
  connects; the database is gone after disposal.

**4.3 Clock skew (new, separate finding; not remediated).**
- **Measurement:** throwaway labelled containers show the container clock about 0.4–0.9 s behind the host. The
  measurement includes container start latency; the sign was consistent in 3 of 3 samples.
- **Consequence:** in post-fix full run 3, two spike expiry checks failed locally:
  - `UploadBoundsTests.An_expired_post_policy_is_rejected_and_stores_nothing` (204 instead of 403);
  - `GrantSecurityTests.An_upload_grant_works_before_expiry_and_is_rejected_after_it` (an object was stored).
  SeaweedFS evaluates expiry with the container clock, so a lagging clock accepts a grant the host already
  considers expired.
- **Not caused by the fixture change, but not proven unrelated:** the fixture change alters no container
  configuration or timing, the same tests passed in post-fix runs 1–2 and in all `main` baselines, and CI's Linux
  containers share the host clock.
- **Recommended next bounded step:** measure the skew in-test and widen those spike expiry margins only with that
  evidence. That is out of this work item's scope.

**4.4 Docker port publication (B1, B2).**
- **Investigation:**
  - all three fixtures (PostgreSQL, ClamAV, SeaweedFS) use **random** host ports;
  - ClamAV and SeaweedFS bind 127.0.0.1 only, while PostgreSQL uses the default (local Docker Desktop binds
    `0.0.0.0` and `[::]`);
  - no fixed ports;
  - fixtures start once per assembly and dispose their own containers; the ClamAV network is per run;
  - the wait strategies are internal TCP checks.
  - Both incidents are the same daemon error during random-port publication, on the same runner image.
- **Bounded local experiment:** 20 container start/stop cycles, 5 batches of 4 in parallel, random host ports,
  labelled and removed by label only. **20 of 20 started**; ports were allocated sequentially from the dynamic
  range. **Negative result.** macOS Docker Desktop's port publishing differs from a Linux runner's, so this does
  not establish the absence of the race.
- **Root cause: not established.** Hypothesis: on the Linux runner, a randomly chosen host port is already held
  by another socket (for example a client socket of the concurrently running test modules) when Docker's port
  publication binds it. The ClamAV case shows that IPv4-only binding does not avoid it.
- **Remediation:** the bounded mitigation the owner described, applied in `tests/Shared/TransientPortPublicationRetry.cs`
  and linked into both test projects:
  - it retries only container **start**, and only for that exact error (Docker API exception type plus both
    message fragments);
  - at most 3 attempts in total; the last error propagates;
  - every failed test container is disposed (only that container);
  - one sanitized `[fixture-retry]` line per retry goes to stderr: fixture name and attempt; no id, port or
    message;
  - any other error propagates on the first attempt;
  - no host-wide Docker change, no prune, no dependency or image change.
  - It is applied to `PostgresFixture`, `ClamAvFixture` and `SeaweedFsFixture`. SeaweedFS had no incident but
    uses the same random-port path.
- **Tests:** `TransientPortPublicationRetryTests` (offline, synthetic containers):
  - the identified conflict is retried, with each failed container disposed and a sanitized record written;
  - the budget is bounded and the last error propagates;
  - other Docker errors (fixed-port "port is already allocated", missing image, a different message) are not
    retried;
  - the same text in a non-Docker exception is not matched.
- **Limitation:** it mitigates the identified failure mode; it does not explain it. If a retry happens in CI,
  its record is the data for the next investigation.

## 5. Verification (local, 2026-12-02)
| Check | Result |
|---|---|
| Locked restore | OK, no lockfile change |
| Release build | 0 warnings, 0 errors |
| Unit tests | 107/107 |
| Architecture tests | 68/68 |
| New regression and retry tests | 9/9 |
| Messaging namespace (post-fix) | 88/88 (85 existing + 3 new) |
| Full backend suite, post-fix, run 1 | 847/847 |
| Full backend suite, post-fix, run 2 | 847/847 |
| Full backend suite, post-fix, run 3 | 845/847: 2 spike expiry failures (§4.3); 0 integration or messaging failures |
| `[fixture-retry]` records in the 3 runs | 0 (no port conflict occurred) |
| Integration assembly duration | `main` 13.4–14.7 s; post-fix 16.2–17.7 s (template creation and per-class databases) |
| Python script tests | 79 OK |
| Backlog, dependency plan, hygiene, `git diff --check` | OK |

**Counts:** `main` baseline 838 backend tests. This branch has 847: +3 isolation regression tests and +6 retry
tests (counting theory cases). The PR #21 baseline (1214) is a different branch and is not compared directly.

## 6. Remaining risks
1. **Docker port publication:** root cause unproven. It is mitigated by bounded retry for the exact error only; a
   different port failure still fails the run.
2. **Clock skew on local Docker Desktop (§4.3):** spike expiry tests can fail locally. This is not addressed here.
3. **Load-dependent natural failures** cannot be shown absent by passing runs. The deterministic test guards the
   mechanism.
4. **Future production outbox producers:** once production modules write to the outbox, any test class that
   creates dispatch pointers must also use an isolated database.

## 7. CI
Recorded in the PR (draft-tier only).
