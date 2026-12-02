# D01 test infrastructure reliability: investigation and test-only remediation

**Status and scope.**
- **Owner-authorized** separate work item, with no backlog id. It is evidence only: no completion record changes,
  and `progress.json` and `amendment_progress.json` are unchanged. D01 stays incomplete; ADR-017 stays Proposed.
- **Branch:** `task/D01-test-infrastructure-reliability`, from merged `main` `7e7b51078f318456678be2e0501067a880682310`.
  It contains none of the PR #21 remote-harness code.
- **Frozen PR #21** (head `adc1550`) was used only as a read-only comparison baseline, run with its ordinary
  offline filter. Its proposal (`docs/development/TEST_INFRASTRUCTURE_RELIABILITY_PROPOSAL.md`) and evidence were
  read from that branch.
- **Test infrastructure only:** no production code, dependency, schema, API contract or ADR changed. ADR-016's
  global dispatch-queue claim is preserved and guarded by a test.
- **No AWS:** no credentials, profiles, requests, resources or spending. The PR #21 credential-resolver incident
  was not reproduced.

## 0. Final review corrections (CR-TIR-01 to CR-TIR-03)
The first version of this document (commit `711c1a4`) explained the historical messaging failures by "parallel
messaging test classes sharing one database". That explanation was **wrong**, and its clock-skew measurement was
**invalid**. Both are corrected below; the original text is superseded.

| Item | Finding | Outcome |
|---|---|---|
| CR-TIR-01, execution semantics | All five messaging classes are in `[Collection(RegistryDdlCollection.Name)]` (no `DisableParallelization`; no runner configuration file; xUnit v3 defaults). A TRX run showed **0** overlapping tests between classes of that collection, so they never ran concurrently | Cross-class claiming could not have caused the historical failures |
| CR-TIR-01, actual mechanism | `available_at` comes from the application clock and eligibility from the database's `now()`. A database (Docker VM) clock behind the host leaves a just-queued pointer unclaimable. With the application clock set 2 s ahead, **every** historical failure recurred (18/18 and 22/22, same errors); the isolation change did not prevent it | **Fixed (test-only):** the harness clock is aligned to the database clock (§4.2) |
| CR-TIR-01, lifecycle | xUnit creates a new test-class instance per test, so `InitializeAsync` creates a database **per test**, not per class. Measured: databases created per class equal its test count (21, 8, 33, 14, 9) | Comments and evidence corrected |
| CR-TIR-02, cleanup | Partial initialization could dereference unassigned fields; a database created whose grants then failed leaked; a failed harness disposal skipped the database drop; a failed container disposal hid the start error; a fixture whose container never started hit a null reference on disposal | **Fixed**, with regression tests that failed against the previous code (§4.3) |
| CR-TIR-03, clock and expiry | The earlier "0.4–0.9 s lag" came from busybox `date +%s.%N`, which ignores `%N` (`1796222305.`): whole-second truncation. The re-measured offset is +18 ms ± 25 ms (PostgreSQL `clock_timestamp()`) and −4…+2 ms ± 3–6 ms (provider fixture). Run-3 data show the provider accepted grants 1.5–3 s after the host's expiry. Neither signer can extend expiry that far, which points to a provider clock behind the host at that time; that lag was not measured then | **Fixed (test-only):** expiry tests wait on the measured provider clock, and their old retry-until-403 loop is removed (§4.4). The run-3 lag episode itself is **unproven** |

## 1. Failure inventory (Stage 0)
| # | Commit | Run | Test / fixture | Category | Sanitized error | Established fact | Corrected attribution |
|---|---|---|---|---|---|---|---|
| A1 | PR #21 branch (pre-`6d847f7`) | local full suite | `Messaging.JobRuntimeTests`, `ReviewRegressionTests` | messaging, clock | 15 × `Sequence contains no matching element` | only those two classes failed; the project alone passed 293/293 | DB clock behind app clock (reproduced; lag not measured at the time) |
| A2 | PR #21 branch | local full suite | same | messaging, clock | 23 failures, same error | same | same |
| A3 | `15a1fc7` follow-up | local full suite | same | messaging, clock | 23 failures | same | same |
| A4 | `95575a1` | local full suite | same | messaging, clock | 18 failures (16 `Sequence…`; `Expected 1, Actual 0`; `Expected "dead", Actual "queued"`) | the pointer stayed **`queued`** (never claimed by anyone) | same; all 18 recur under a +2 s clock |
| A5 | `adc1550` | local full suite | same | messaging, clock | 22 failures (19 `Sequence…`, 1 null reference, 2 assertions) | frames in `MessagingHarness.ClaimAsync` and `ParentWithQueuedDeliveryAsync` | same; all 22 recur under a +2 s clock |
| B1 | PR #20 | CI 46761233122, attempt 1 | `ClamAvFixture.InitializeAsync` (spike) | Docker port publication | `failed programming external connectivity on endpoint <name>: failed to listen on TCP socket: address already in use` | 370 of 838 failed in fixture setup; random host port bound to 127.0.0.1; attempt 2 passed | unknown |
| B2 | PR #21 `6d847f7` | CI 46872483217, attempt 1 | `PostgresFixture.InitializeAsync` | Docker port publication | same message | all 293 integration tests failed in fixture setup; random host port; attempt 2 passed | unknown |
| C1 | `711c1a4` | local full suite, post-fix run 3 | spike `UploadBoundsTests`, `GrantSecurityTests` expiry checks | provider clock | expired POST policy accepted (204); expired PUT stored 2 versions before a 403 | provider accepted 1.5–3 s after host-side expiry | provider clock behind host at that time (most consistent; not measured then) |

**Runner for B1 and B2:** ubuntu-24.04, runner image version 20261122.23, Testcontainers 4.17.0.

## 2. Messaging: execution semantics and mechanism
**Execution semantics (verified, not assumed):**
- **One shared server:** `PostgresFixture` is an assembly fixture: one PostgreSQL container for the assembly.
- **Collections:** the five messaging classes (`JobRuntimeTests`, `ReviewRegressionTests`,
  `DispatchQueueSecurityTests`, `UnitOfWorkAndIdempotencyTests`, `PostgresIdempotencyStoreContractTests`) share
  `RegistryDdlCollection` with `WorkspaceRegistryTests` and `CatalogInvariantTests`. Tests of one collection run
  one at a time. That collection runs in parallel with other collections; `RoleDriftCollection` disables
  parallelization.
- **Configuration:** xUnit v3 4.0.3 on Microsoft Testing Platform, with no `xunit.runner.json`, no `.runsettings`
  and no assembly-level `CollectionBehavior`, so defaults apply.
- **Measured (TRX, full integration run):**
  - 0 overlapping test pairs across the classes of `RegistryDdlCollection`;
  - 209 overlaps between messaging tests and tests of other collections.
- **Other collections don't use the queue:** no class outside the messaging set creates or claims dispatch
  pointers. `CatalogInvariantTests` only reads the catalog. `WorkerHostTests` starts a host without a connection
  string (fail-closed). No production module writes to the outbox yet.
- **Nothing outlives a test:**
  - no hosted service is started;
  - the orchestrator only runs through awaited `RunOnceAsync` calls;
  - harness disposal cancels its workspaces' `queued` and `running` pointers.
- **Instance lifetime:** xUnit creates one test-class instance per test; `IAsyncLifetime.InitializeAsync` and
  `DisposeAsync` run per test.

**The mechanism of the historical failures:**
- **Two clocks:** `Outbox` and the delivery path write `available_at` from the application `TimeProvider`.
  `DispatchQueueClient.ClaimEligibleAsync` compares it with the database's `now()`.
- **Why tests fail:** when the database clock runs behind the application clock, a just-queued pointer is not yet
  eligible. The helpers claim immediately, so `.Single(…)` throws `Sequence contains no matching element`, drains
  claim nothing, and pointers stay `queued`.
- **Experiment** (uncommitted, reverted afterwards): with the harness application clock set **2 s ahead**, the
  messaging namespace had **25 failures**. Every failure recorded in the historical logs A4 (18) and A5 (22)
  recurred, with the same errors; the 3 extra are clock-sensitive tests that a smaller real lag would spare.
- **Isolation doesn't cover it:** that experiment ran **with** the per-test database isolation in place.
- **Root cause, corrected confidence:**
  - **Established:** the mechanism reproduces every historical failure.
  - **Not established:** that the Docker VM clock actually lagged during those sessions. It wasn't measured then;
    it is ~0 now (§4.4).
  - **Fits the pattern:** the failures were systematic within a session (15–23 per run) and absent in others.
    That fits a session-level clock lag better than a scheduling race.
- **Production observation (unchanged; for the owner):** in production, app/DB clock skew delays a job's
  eligibility by the skew; it never makes a job run early or twice. It is not treated as a defect here.

**Test-context interference (kept, re-scoped).** Two `MessagingHarness` contexts on one database **can** lease
each other's pointers, because the claim is global by design. The deterministic reproduction with an explicit
eligibility barrier failed 5/5. It is not the historical cause, since the five classes never overlapped. The
per-test database still protects against any test, in any collection, leaving claimable pointers behind.

## 3. Comparison runs (identical machine)
**Environment:**
- macOS 26.3, 8 CPU and 16 GB on the host;
- Docker Desktop 29.3.1 (linux/arm64 VM, 6 CPU, 11.7 GB, kernel 6.12.76-linuxkit);
- .NET SDK 10.0.404, Testcontainers 4.17.0;
- xUnit v3 on MTP, default parallelism.

| Configuration | Runs | Result |
|---|---|---|
| `main`, messaging namespace (85 tests) | 10 | 10 of 10 passed |
| `main`, full backend suite (838) | 3 | 0 messaging failures. 11 `BrowserCorsTests` failures per run: "Playwright is not installed" (fresh worktree without `node_modules`; an environment artifact, fixed afterwards by linking the existing install) |
| PR #21 `adc1550`, full suite (1214), ordinary offline filter | 2 | 2 of 2 passed |
| Earlier record: PR #21 branch, full suite | 6 | 5 of 6 had 15–23 messaging failures |
| `711c1a4`, full suite (847) | 3 | 847, 847, 845 (C1) |
| Messaging namespace, app clock +2 s, **before** clock alignment | 1 | 25 failures (all historical ones included) |
| Messaging namespace, app clock +2 s, **after** clock alignment | 1 | 90 of 90 passed |

## 4. Remediation (test-only) and before/after
**4.1 Per-test isolated databases** (`Database/IsolatedDatabase.cs`).
- **Template, once:** `PostgresFixture` builds a template database at startup, before any test runs: bootstrap
  with the existing passwords, all migrations, probe schema. Running the role-global bootstrap per test would
  interleave with `RoleDriftTests`' deliberate cluster-wide drift.
- **Per test:** each messaging test creates `CREATE DATABASE … TEMPLATE` plus exactly the bootstrap's
  **database-level** grants (a template does not copy the database ACL). It drops the database `WITH (FORCE)` on
  disposal.
- **Harness:** `MessagingHarness` takes `IDatabaseEndpoints` (the fixture or an isolated database).
- **Unchanged:** the production claim and orchestrator, leases, fencing, ADR-016 and every assertion. No mocks,
  nothing disabled, no retries around assertions, global parallelism untouched.
- **Cost:** the integration assembly takes about 16.5 s, up from 13.4–14.7 s on `main`.

**4.2 Database-aligned harness clock** (`Messaging/DatabaseAlignedClock.cs`).
- **Measurement:** once per harness, `clock_timestamp()` is read three times, each read bracketed by host time;
  the best round trip is kept.
- **Clock:** the host clock plus that offset, leaning behind the database by half the round trip. A value written
  "now" is therefore never in the database's future.
- **Bound:** a difference beyond **5 s** fails the harness with a diagnostic naming the measured difference. It is
  never compensated silently.
- **Unchanged:** production code. The harness registers the clock through the existing `TimeProvider` seam.

**4.3 Cleanup and partial initialization** (CR-TIR-02).
- **Test classes:** `TestCleanup.DisposeAllAsync(_h, db)` disposes the harness, then the database.
  - A null item (never created) is skipped.
  - The database is dropped even if harness disposal fails.
  - One failure is rethrown as is; several are reported together.
  - xUnit reports a cleanup failure in addition to the test's own result.
- **`IsolatedDatabase.CreateAsync`:** if setup fails after `CREATE DATABASE`, only that database is dropped and
  the setup error surfaces. If the drop fails too, both errors surface.
- **Fixtures:** `PostgresFixture`, `ClamAvFixture` and `SeaweedFsFixture` skip disposing a container that never
  started, so the start error is reported instead of a null reference. ClamAV always disposes its network.
- **`TransientPortPublicationRetry`:** if disposing the failed container fails, both errors surface (start error
  first) and no further attempt is made.

**4.4 Provider-clock-aware expiry tests** (`Fixtures/ProviderClock.cs`; CR-TIR-03).
- **Provider clock:**
  - It is measured on the running SeaweedFS fixture from its whole-second `Date` header.
  - The instant the header advances lies between the previous request's send time and the next response's
    arrival time on the host, so request latency becomes the stated uncertainty. Polling is every 5 ms, bounded
    at 3 s.
  - Measured at rest in 3 runs: provider minus host between −4 and +2 ms, uncertainty 3–6 ms.
- **Effective expiry:**
  - Presigned PUT/GET: `X-Amz-Date` (whole seconds) plus `X-Amz-Expires`, as actually signed. The test uses the
    later of that and the grant's reported `ExpiresAt`.
  - POST policy: its exact millisecond `expiration`.
  - **Observed:** presigned URLs sometimes encode expiry later than the reported `ExpiresAt` (for example
    reported 14:48:38.267, signed 14:48:39.000; rounding of `X-Amz-Expires`). This used up most of the old
    host-side 1 s margin. Not changed; recorded for D01.
- **Waiting:** each test sends **one** request once the provider clock has certainly passed the effective expiry
  plus the original margin (1 s for PUT/GET, 1.5 s for POST).
  - A difference beyond **5 s** fails with a diagnostic and is never compensated.
  - Each attempt logs reported and signed expiry, host send time, the measured offset and the status.
- **Retry loop removed:** `GrantSecurityTests.AfterExpiryAsync` previously re-sent an expired grant up to 5 times
  until it got a 403. Now the first use after expiry must already be refused. This is stricter: a download grant
  accepted once after expiry was previously hidden.
- **Assertions kept:** the positive before-expiry control, the 403 after expiry, and the no-stored-version
  assertions are all unchanged. Grant TTLs are unchanged.
- **Limitation:** the run-3 lag episode could not be reproduced on demand, and the provider clock can't be changed
  without a host-wide change. So there is no before/after on a live lag. The mechanism is covered offline (offset
  bracketing, the bound, effective-expiry parsing), and live by three targeted runs (7/7 each).

**4.5 Docker port publication (B1, B2).**
- **Investigation:**
  - all three fixtures use **random** host ports;
  - ClamAV and SeaweedFS bind 127.0.0.1 only;
  - both incidents are the same daemon error during random-port publication, on the same runner image.
- **Local experiment:** 20 labelled start/stop cycles (5 batches of 4 in parallel), cleaned by label only. 20 of
  20 started. This is a negative result, and macOS Docker Desktop isn't representative of a Linux runner.
- **Root cause: not established (unresolved).** Hypothesis: a randomly chosen host port is held by another
  socket when Docker binds it.
- **Mitigation (unchanged in this review):** `tests/Shared/TransientPortPublicationRetry.cs`.
  - It retries container **start** only, and only for that exact Docker API error.
  - At most 3 attempts in total.
  - Each failed container is disposed before another is built.
  - One sanitized `[fixture-retry]` record per retry.
  - Any other error propagates on the first attempt.
  - No host-wide Docker change, no prune, no upgrade.

**4.6 Tests added (19 backend tests over `main`'s 838; 857 in total).**

| Test | Guards | Watched failing before |
|---|---|---|
| `TestContextIsolationTests` (3) | separate contexts don't claim each other's pointers; claim stays global within one database (ADR-016); isolated database role layout and drop | first test: 5/5 on shared wiring |
| `DatabaseClockAlignmentTests` (2) | host clock 2 s ahead still finds just-queued pointers; difference > 5 s fails with a diagnostic | yes: `Sequence contains no matching element` / no exception |
| `TestCleanupTests` (3) | later items disposed after an earlier failure, errors surfaced; nulls skipped; setup failure drops the database | setup test: database leaked (count 1) |
| `TransientPortPublicationRetryTests` (7, counting theory cases) | only the exact conflict retried; bounded budget; other errors not retried; non-Docker text not matched; dispose failure surfaces the start error | dispose test: start error hidden |
| `ProviderClockTests` (4) | offset bracketing; bound fails with diagnostic; effective expiry parsing; live provider measurable within bound | new helper |

## 5. Verification (local, 2026-12-02, final head)
| Check | Result |
|---|---|
| Locked restore | OK, no lockfile change |
| Release build (`--no-incremental`) | 0 warnings, 0 errors |
| Unit tests | 107/107 |
| Architecture tests | 68/68 |
| Messaging namespace | 90/90 |
| Cleanup and retry tests | 10/10 |
| Expiry and provider-clock tests (targeted, 3 runs) | 7/7, 7/7, 7/7; every expired request refused on the first attempt, nothing stored |
| Full backend suite (one run) | **857/857**; integration 16.5 s; 0 `[fixture-retry]` records |
| Python script tests | 79 OK |
| Backlog, dependency plan, hygiene, `git diff --check` | OK |

No failure was rerun to obtain a green result. Every failure seen during this work is recorded above (A1–A5,
B1–B2, C1, and the `main` Playwright artifact).

## 6. Remaining risks and limitations
1. **Docker port publication:** root cause unresolved. Only the exact error is retried (bounded); any other port
   failure still fails the run.
2. **Docker VM clock lag episodes:**
   - they are the most consistent explanation for A1–A5 and C1, but none was measured while it happened;
   - the tests now tolerate up to 5 s and fail clearly beyond that;
   - other clock-sensitive tests not covered here could still be affected.
3. **Load-dependent failures** can't be shown absent by passing runs. The deterministic tests guard the mechanisms.
4. **Future production outbox producers:** any test that creates dispatch pointers must use an isolated database
   and the aligned harness clock.

## 7. CI
- **Draft tier:** CI run 46902390334 for `711c1a4` passed all 7 jobs on attempt 1, with 847 backend tests.
- **Full tier:** the final head's run is recorded in the PR.
