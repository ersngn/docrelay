# D01 remote test harness: offline implementation evidence

**Descriptive file name, not a backlog id.** This is evidence for the owner-authorized subtask "D01 — Remote Test
Harness Implementation".
- **Not a completion record.** `progress.json` and `amendment_progress.json` are unchanged.
- **No AWS access of any kind:** no account, credential, login, AWS API call, AWS CLI, resource, remote test,
  presigned URL issued against AWS, or spending.
- **Status:** ADR-017 stays Proposed and D01 stays incomplete.
- **Rounds:**
  - initial implementation `6d847f7`;
  - focused-review follow-up `0f35854` (§11);
  - SDK integration and harness completion (§14), after the owner approved the exact test-only package pins on
    2026-12-02. That approval covers implementation and offline CI only; it does not authorize remote execution.
  - Final offline completion and operator evidence handoff (§15): the offline scope is frozen.
  - Final integration with merged `main` (PR #22) and credential containment (§16).
- **Four separate states** are kept apart throughout:
  1. offline implementation completeness (this PR);
  2. future operator-dependent verification (operator evidence);
  3. actual AWS provider verification (none yet);
  4. full Phase 1 acceptance (not reached).

## 1. Base and scope
- **Branch:** `task/D01-remote-test-harness`, from `main` `7e7b51078f318456678be2e0501067a880682310` (merge of PR
  #20). The post-merge push CI run on `main` is 46855858212: success.
- **Preflight (2026-12-02):**
  - working tree clean;
  - backlog and dependency-plan validation OK;
  - F01–F05 completed; W00 and F04-T04 unchanged; D01 not completed; ADR-017 Proposed;
  - no competing branch or PR (only Dependabot #4 open).
- **Scope:** a test-only harness under `tests/DocRelay.Spikes.StorageRemote/`. Also included:
  - one solution entry (`DocRelay.slnx`), required by the architecture test;
  - one CI filter argument (`--filter-not-trait "Category=RemoteAws"`);
  - a narrow H-14 wording correction in the work package, matching the stricter runbook §6.5 rule;
  - this evidence.
- **Not changed:** production code, contracts, schemas, migrations, dependencies (no new package, no version
  change), accepted ADRs, completion records.

## 2. Architecture (summary; details in the project README)
- **Gate** (H-01/H-02/H-05). `RemoteExecutionGate` reads environment variables by name and two operator-named
  files only, and opens only if ALL of these hold:
  - `DOCRELAY_REMOTE_HARNESS_MODE=phase1-execute`;
  - a valid run configuration (`DOCRELAY_REMOTE_RUN_CONFIG`);
  - an invocation token equal to the run id (`DOCRELAY_REMOTE_INVOCATION`);
  - a valid, in-window manifest;
  - no CI context;
  - no static or environment credentials, endpoint, CA, proxy, credential-file, container or web-identity
    overrides;
  - no conflicting profile or Region.

  A partial opt-in fails closed.
- **Three independent safeguards** keep the remote entry test from running by accident:
  - `[Fact(Explicit = true)]`;
  - the trait `Category=RemoteAws`, excluded by CI;
  - the gate, which skips without opt-in and fails closed on an invalid opt-in.
- **Ordered preflight** (H-03/H-13). `ExecutionPreflight` runs X-00..X-08, aborting at the first gate that does
  not pass; later gates are NOT_REACHED, and nothing is written before X-00..X-07 pass. X-01
  (`GetCallerIdentity`) is normally the first AWS API call; credential resolution may contact sign-in endpoints
  before it.
- **Clients** (H-04/H-05/H-12):
  - `AwsSdkS3Port` is the only AWS-talking adapter, built on AWSSDK.S3 4.1.3.1 within its existing approval;
  - it is constructed only by `AwsRoleClientFactory` after the gate is open, one session per role, with no
    identity fallback;
  - hardened configuration: Region pinned in code, no endpoint override, configured endpoint URLs ignored, HTTPS,
    virtual-hosted addressing, no SDK retries, checksum only when required;
  - every grant or raw URL must be an HTTPS AWS S3 host in eu-central-1.
- **Budget** (H-11): `RequestBudget` and `BudgetedS3Port` enforce the resource-budget §2.1 maxima before each
  request, with probe capacity reserved and stop state. KMS usage is an upper-bound estimate.
  - Each run is one immutable attempt: no resume (`IRunStore`/`FileRunStore`).
  - Every reservation goes to a write-ahead journal before dispatch (§11, CR-RTH-03).
- **Attribution** (H-06): `CaseEvaluator` and `RemoteErrorClassifier` use per-case expectation tables. Transport,
  DNS, TLS, timeout, throttling and credential outcomes are never security evidence. Missing attribution gives
  DENIED_CAUSE_UNPROVEN.
- **Evidence** (H-09/H-10): `EvidenceWriter` holds only allowlisted typed fields and sanitizes before writing. Fake
  results are `OfflineFakeOnly` and can never be labelled `VerifiedRemoteSynthetic`.
- **Stop** (H-14): `StopController` and `StopProbe` follow the stricter runbook rule. StopEffective requires
  `AccessDenied` attributed to an identity-policy explicit deny or an SCP.
- **Ordering:** `RemoteRunCoordinator` enforces the runbook §6.3 plan and stop rule. It does not rely on xUnit
  discovery order.
  - Each case has an explicit continuation rule (`RunScope`).
  - Each case record separates three facts: the subcheck outcome, the implementation completeness and the
    aggregate case outcome (§11, CR-RTH-01/02).
- **Scope validation** (`RunScope`), before any client exists:
  - the gate validates scope structure;
  - the harness validates executability before the run attempt is claimed (§11, CR-RTH-05).

## 3. H-01..H-14 traceability (status after §14)
| Requirement | Implementation | Offline tests | Status |
|---|---|---|---|
| H-01 explicit opt-in | `RemoteExecutionGate` | `GateTests` | Implemented |
| H-02 zero remote requests by default | Explicit + trait + gate; `AwsTransport.ProductionClients` counts every real-network SDK client | default, CI-equivalent and direct runs (§8c); `Offline_tests_never_configure_a_production_transport` | Implemented |
| H-03 ordered checks | gate (structure) → harness readiness → run claim → credential resolution → `ExecutionPreflight` X-01..X-08 | `PreflightTests`; synthetic opted-in run reaching X-03 | Implemented |
| H-04 refuse non-AWS targets | `AwsTransport.Configure` (Region, FIPS/dualstack off, configured endpoints ignored, no proxy or redirects, no retries); `TargetValidator`; manifest-bucket hosts | adapter host assertions; endpoint theories | Implemented |
| H-05 refuse unauthorized accounts and credential sources | `TargetValidator.CheckEnvironment`; `OperatorCredentialResolver` (reviewed, not connected); X-01 identity match; `StsRoleCredentialSource`; `ExplicitCredentials` | profile theories; AssumeRole refusals; `CredentialContainmentTests` | Implemented; the **production operator-credential path is BLOCKED** twice: uncontrolled-flag guard (§15) and an unconditional blocked delegate (§16) |
| H-06 attributable negatives | `CaseEvaluator`, `RemoteErrorClassifier` (+ control-plane codes), paired controls | `BudgetAndResultTests` | Implemented |
| H-07 offline tests of gating | `OfflineTests/*` | 386 tests (376 + 10 containment, §16) | Implemented |
| H-08 no remote in CI | Explicit + trait + `ci.yml` filter; no credentials or OIDC | CI isolation tests | Implemented |
| H-09 caches stay with the operator | the harness never reads `~/.aws` itself; the SDK resolves the operator's sign-in cache; tests use synthetic profile files only | profile tests (temp files) | Implemented (residual: SDK SSO portal client, README) |
| H-10 no secrets in evidence or logs | `EvidenceWriter`, `EvidenceSanitizer`, sanitized `ControlPlane` reasons | sanitizer theories; adapter error tests (no ARN in reasons) | Implemented |
| H-11 limits | `RequestBudget` (+ control-plane class, cap 5,000), `BudgetedS3Port`, `ControlPlane`, `FileRunStore` journal | budget, journal and control-plane accounting tests | Implemented (local accounting, not a billing cap) |
| H-12 production isolation | test-only project and packages; no `src/` reference or lockfile change | isolation tests; lockfile diff (§6) | Implemented |
| H-13 execution preflight | X-00..X-08 with real adapters | adapter tests; synthetic run | Implemented; real-provider behaviour unverified |
| H-14 stop mode and probe | `StopController`, `StopMonitor` (whole run), `ControlPlane`, `StopProbe` | stop tests incl. stop during credential initialization | Implemented |

## 4. X-00..X-08 (status after §14)
| Gate | Implementation | Adapter status |
|---|---|---|
| X-00 offline | gate, configuration, manifest, scope structure | Implemented, offline |
| X-01 identity | `OperatorCredentialResolver` + credential resolution through `ControlPlane` + `StsIdentityVerifier` (GetCallerIdentity) | Implemented and offline-verified with synthetic credentials; **production path BLOCKED before any profile read** (§15.3), and the production delegate is an unconditional blocked result (§16) |
| X-02 Region | by construction (`AwsTransport`) | Implemented |
| X-03 buckets | `StorageInspector` through an `obs` session (`StsRoleCredentialSource` AssumeRole) | **Implemented** |
| X-04 keys | `KmsKeyInspector` (DescribeKey, GetKeyRotationStatus, paginated ListResourceTags, GetKeyPolicy hash) | **Implemented** |
| X-05 inventory | `TagInventoryInspector` (paginated GetResources, CBOR protocol) + S3 bucket listing | **Implemented** |
| X-06 roles | `IamRoleInspector` (paginated ListRoles/ListRolePolicies/ListAttachedRolePolicies, GetRole, GetRolePolicy, GetPolicy, GetPolicyVersion; no `drtest-stop`) | **Implemented** |
| X-07 governance | manifest G-09 record offline + `AccessAnalyzerInspector` (GetAnalyzer ACTIVE, GetAnalyzedResource freshness, paginated ListFindings) | **Implemented** |
| X-08 probe positive control | `StopProbe.RunPositiveControlAsync` with a `upl` session | Implemented |

Every adapter fails closed: no session gives BLOCKED; any deviation or provider error gives FAILED with a
sanitized reason. **All provider behaviour is unverified until an authorized remote run.**

## 5. Case registry and implementation status
`ContractCaseRegistry` holds all **91** matrix §2 rows: 78 Category A (Phase 1) and 13 in Categories B–E. It is
checked offline against the merged matrix:
- **Row drift:** `Registry_matches_the_merged_matrix…` re-parses the matrix and fails on any drift.
- **Dependency drift:** `Case_dependencies_match_the_merged_matrix` checks the "Deps" column and the case-only
  "Positive control" column.
- **Plan coverage:** `Every_category_A_row_is_planned_exactly_once…` checks that all 78 Category A rows are in the
  runbook plan exactly once, and each is in the core groups 1–10 or in one mechanism set.
- **Counts:** `Implementation_counts_reconcile_with_the_registry` fixes the counts below.

**Implementation coverage after §15 (recounted from the generated registry; offline test
`Implementation_counts_reconcile_with_the_registry`):**

| Class | Complete | Complete, operator-dependent | Partial | Blocked: resource or policy | Not yet implemented | Optional or unselected | Not Phase 1 | Total |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Mandatory | 32 | 2 | 1 | 2 | 0 | 0 | 3 | 40 |
| Mechanism-specific | 26 | 0 | 4 | 0 | 0 | 1 | 10 | 41 |
| Optional | 1 | 0 | 0 | 1 | 4 | 4 | 0 | 10 |
| **Total** | **59** | **2** | **5** | **3** | **4** | **5** | **13** | **91** |

- **Operator-dependent (implemented workflow, not a verified prerequisite):** RV-01 and RV-07.3.
- **Partial:**
  - RV-25.1 (M): needs operator-provisioned roles;
  - RV-24e (MS, D8): needs operator-provisioned roles;
  - RV-04.6, RV-24c and RV-36.2a (MS): the missing variant is not expressible with the approved SDK or HTTP stack
    without a custom signer.
- **Blocked:**
  - RV-07.4 (M) and RV-23a (O): operator policy variants;
  - RV-12 (M): never over plaintext HTTP.
- **Not implemented:** RV-23b–e (O; prerequisite RV-23a is blocked, and the mechanism is unselected).
- **Optional:** RV-13.6, 13.7, 14, 28, 30.

**Registry coverage is not executable coverage; implementation is not verification.** With today's registry
**no scope is executable**.
- RV-01 is decisive and still partial.
- Every later case has RV-01 as a prerequisite.
- Its remaining gap needs an owner decision (§14).

**Remaining partial cases:**

| Case | Class | Missing |
|---|---|---|
| RV-01 | M, decisive | the negative "public bucket policy attempted by the setup admin" is an operator control-plane write that the harness must not perform. No runbook step defines it. Anonymous denials and account- and bucket-level BPA (E-cfg) are implemented |
| RV-07.3 | M | the separate H4 simulation without the boundary (SIMULATED_POLICY_EVALUATION) needs the diagnostics permission set. The live no-op-equivalent write denials and E-cfg before/after are implemented |
| RV-15.3 | M | the latest-GET delete-marker response header is not asserted |
| RV-25.1 | M | cross-key uses by `upl`, `sv`, `pe` and `dl` are refused by S3 role scope before KMS evaluates them, so they are not attributable to KMS without new session-policy probes. Designed paths and the `gp`/`kp-nodecrypt` KMS denials are implemented |
| RV-04.6 | MS (D2) | a missing-length body is expressible with HttpClient only as the chunked variant (sent) |
| RV-24c | MS (D8) | empty and foreign copy-source variants are not sent |
| RV-24e | MS (D8) | role layer only; the bucket-policy layer is not isolated |
| RV-36.2a | MS (D4) | the empty version-id variant is not sent |

**Missing (no code):**
- RV-07.4 and RV-23a (operator policy mutation);
- RV-10.1–10.3, 11.1, 11.2 and 21.1 (browser, §12/§14);
- RV-12 (BLOCKED by design, §12);
- RV-23b–e (depend on RV-23a);
- optional or unselected: RV-13.6, 13.7, 14, 28, 30.

**Notes:**
- The registry authorizes nothing.
- No case has run. Every expected provider code is a hypothesis.
- **Partial cases can never establish their whole row** (§11, CR-RTH-01).
- The case logic of RV-01, 02.1, 04.2, 04.3, 05.2 and 13.1 was exercised against an in-memory fake
  (`FakeS3World`), which models a small subset of S3. The rest is compile-checked only.
- **Passing offline tests are not provider evidence.**

## 6. Dependencies: approval scope and resolved graph (§14)
**Owner approval (2026-12-02):**
- **Scope:** the exact pins below, for test-only implementation and offline CI in
  `tests/DocRelay.Spikes.StorageRemote`.
- **Not authorized:** login, credentials, AWS requests, remote execution, spending, production references,
  framework upgrades, provider selection or gate closure.
- **Deferred:** AWSSDK.CloudTrail.

**Re-verification before integration** (public nuget.org metadata and the GitHub Advisory Database; downloads to
a scratch directory outside the repository):
- each pin is listed, not deprecated, and Apache-2.0 (MIT for System.Formats.Cbor);
- each has a `lib/net10.0` build;
- `dotnet nuget verify --all` passes. The AWS packages carry the nuget.org repository signature (owner
  `awsdotnet`); System.Formats.Cbor also carries a Microsoft author signature;
- no advisory affects any pinned version;
- the net10.0 dependency ranges are as in the approval packet.

**Resolved graph** (`tests/DocRelay.Spikes.StorageRemote/packages.lock.json`, after integration):

| Package | Resolved | Lock type | Approval |
|---|---|---|---|
| AWSSDK.SecurityToken | 4.1.2 | Direct | approved (direct) |
| AWSSDK.SSO | 4.1.0.4 | Direct | approved (direct) |
| AWSSDK.SSOOIDC | 4.1.0.4 | Direct | approved (direct) |
| AWSSDK.KeyManagementService | 4.1.1.2 | Direct | approved (direct) |
| AWSSDK.IdentityManagement | 4.1.4 | Direct | approved (direct) |
| AWSSDK.ResourceGroupsTaggingAPI | 4.1.0.3 | Direct | approved (direct) |
| AWSSDK.AccessAnalyzer | 4.1.0.3 | Direct | approved (direct) |
| AWSSDK.S3Control | 4.1.2.1 | Direct | approved (direct) |
| AWSSDK.Extensions.CborProtocol | 4.1.0.3 | CentralTransitive | approved (transitive, pinned centrally) |
| System.Formats.Cbor | 11.0.0 | CentralTransitive | approved (transitive, pinned centrally) |
| AWSSDK.S3 | 4.1.3.1 | Direct | existing approval, unchanged |
| AWSSDK.Core | 4.1.1.3 | Transitive | existing, **unchanged** (no silent upgrade) |

**Graph checks:**
- **No other changes:** no other package was added or changed; the harness lockfile diff is exactly the 10
  approved additions.
- **No target-framework change.**
- **Shared file:** `Directory.Packages.props` gains a labelled test-only group.
- **No other lockfile changed:** `dotnet restore DocRelay.slnx --locked-mode` passed, and only the harness
  lockfile differs.
- **No production package references.**
- **Vulnerabilities:** `dotnet list package --vulnerable --include-transitive` reports none.
- **Deprecation:** `--deprecated` lists only `Microsoft.Testing.Platform` 2.5.2 ("Legacy"), a pre-existing
  transitive of xunit.v3 that this change did not introduce.
- **No suppressed warnings.**

**Earlier corrections** (unchanged):
- ResourceGroupsTaggingAPI brings CborProtocol and System.Formats.Cbor;
- S3Control is required for RV-01.

## 7. Request and resource limits
- **Maxima as specified:** 40,000 PUT-class (LIST counted as PUT); 100,000 GET-class; 200 objects (10 reserved
  for probes); 5,000,000,000 stored bytes; 10,000,000,000 downloaded bytes; 100,000 estimated KMS requests;
  48-hour deadline.
- **Enforcement:** before each request, atomically (a lock). Retries are separate attempts, because SDK retries
  are disabled. Overflow is checked. Unknown request classes are refused. After stop, only probe reservations are
  possible.
- **Not a billing cap.** The journal and counters are local accounting only; AWS enforces none of them.
- **Upload size:** the 25,000,000-byte application limit is unchanged. 25,000,001-byte payloads are possible only
  through `Payloads.Synthetic` for the RV-04 boundary cases.

## 8. CI isolation and test results (local, 2026-12-02)
| Command | Result |
|---|---|
| `dotnet restore DocRelay.slnx --locked-mode` | OK (new project lockfile; approved packages only) |
| `dotnet build DocRelay.slnx -c Release --no-restore` | 0 warnings, 0 errors |
| Harness project, default invocation | 193 total: **192 passed**, 0 failed, 1 skipped (the Explicit remote test, "not run due to explicit test filtering") |
| Harness project with `--filter-not-trait "Category=RemoteAws"` (CI-equivalent) | 192 passed, 0 skipped |
| Harness project with `--filter-trait "Category=RemoteAws" --explicit only` (direct, not opted in) | 1 skipped: "remote AWS execution is not authorized in this invocation (no opt-in); zero AWS requests were made" |
| Full backend suite on this branch, `CI=true dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait "Category=RemoteAws"` | three runs: (1) 1010 total, 995 passed, **15 failed**; (2) **1011/1011 passed**; (3) final code: 1030 total, 1007 passed, **23 failed**. Every failure was in `DocRelay.IntegrationTests.Messaging` (`JobRuntimeTests`, `ReviewRegressionTests`) |
| `DocRelay.IntegrationTests` alone (this branch) | 293/293 passed |
| Full backend suite on **unmodified main** `7e7b510`, in a temporary worktree (removed afterwards) | 838/838 passed (one run) |

**Counts:**
- existing backend tests: 838 (unchanged; none modified);
- new offline harness tests: 192;
- final combined: 1030, of which 1007 passed and 23 failed in the existing messaging tests;
- remote tests excluded by CI: 1.

**Integration-test failures: suspected pre-existing race, NOT proven.**
- **What failed:** all failures are `Sequence contains no matching element` in
  `MessagingHarness.ParentWithQueuedDeliveryAsync` and related job-runtime tests.
  - That helper claims a batch (up to 20 pointers) from the **global** dispatch queue, then selects its own
    workspace's pointer with `.Single(...)`.
  - The integration test classes run in parallel against one shared database, so a concurrent test's claim can
    take another test's pointer.
- **Why this change is unlikely to be the cause:**
  - the harness does not touch the database, the messaging code or the integration tests;
  - the failures never occur when the project runs alone;
  - they occur intermittently when five test modules load the machine concurrently.
- **What remains possible:** the one-run main baseline passed, and higher machine load from the additional
  module can make the race more likely. Increased exposure is therefore possible.
- **Next step:** a separate reliability work item, not changed here. If CI reproduces it, the CI evidence is
  attached to that item. The tests are **not** rerun until green, and the failure counts above are the actual
  results.

### 8a. Draft-tier CI for `6d847f7` (run 46872483217)
- **Attempt 1:** `.NET build, unit, architecture and integration tests` failed: 1030 total, 737 succeeded, **293
  failed**. The 293 failures are the entire `DocRelay.IntegrationTests` assembly, failing in assembly-fixture
  setup **before any test assertion**.
  - **Sanitized excerpt:** `Assembly fixture type 'DocRelay.IntegrationTests.Database.PostgresFixture' threw in
    InitializeAsync ---- Docker.DotNet.DockerApiException : ... failed to set up container networking: driver
    failed programming external connectivity on endpoint <container>: failed to listen on TCP socket: address
    already in use`.
  - The other 6 jobs succeeded.
- **Attempt 2** (one rerun of the failed job only, same commit): all 7 jobs succeeded; .NET 1030 total, 1030
  succeeded, 0 failed, 0 skipped; 79 Python tests.
- **This is a recurrence** of the Docker host-port collision first recorded for PR #20 (run 46761233122, ClamAV
  fixture), now with the PostgreSQL fixture.
  - Root cause: not established. A runner-side Docker port-publishing race is suspected.
  - The harness starts no containers.
  - **Reported for a separate reliability work item**, covering both this and the local messaging-test race in
    §8. Fixtures are not changed in this PR.
  - No further reruns were made.

### 8b. Review follow-up verification (local, 2026-12-02, before the follow-up commit)
| Check | Result |
|---|---|
| `dotnet restore DocRelay.slnx --locked-mode` | OK (no package or lockfile change) |
| `dotnet build DocRelay.slnx -c Release --no-restore --no-incremental` | 0 warnings, 0 errors |
| Harness, default invocation | 241 total: **240 passed**, 0 failed, 1 skipped (the Explicit remote test) |
| Harness, CI filter `--filter-not-trait "Category=RemoteAws"` | 240 passed, 0 skipped |
| Harness, `--filter-trait "Category=RemoteAws" --explicit only`, no opt-in | 1 skipped by the execution gate: "remote AWS execution is not authorized in this invocation (no opt-in); zero AWS requests were made" |
| `DocRelay.ArchitectureTests` | 68/68 passed |
| Full backend suite with the CI filter (one run) | 1078 total, **1055 passed, 23 failed**, 0 skipped |
| Python script tests; backlog; dependency plan; hygiene; `git diff --check` | 79 OK; OK; OK; passed; clean |

**Separate counts:**
- existing backend tests: **838**, unchanged;
- new offline harness tests: **240** (previous head 192);
- explicit remote tests: 1;
- tests excluded by the CI filter: that same 1 test (the trait appears only in this project; 838 + 240 = 1078,
  so nothing else is filtered);
- tests skipped by the execution gate: 1 (direct invocation without opt-in);
- actual failures: 23;
- known intermittent: those same 23;
- build warnings and errors: 0 and 0;
- Python tests: 79.

**The 23 failures:**
- All 23 are in `DocRelay.IntegrationTests.Messaging` (`JobRuntimeTests`, `ReviewRegressionTests`), the same
  tests and helper as in §8.
- 20 show `Sequence contains no matching element`, 19 of them in `MessagingHarness.ParentWithQueuedDeliveryAsync`.
- The other 3 are one `NullReferenceException`, one `Assert.Equal` and one `Assert.True`, at `MessagingHarness`
  claim and lookup helpers.
- **No harness test failed.** This follow-up does not touch messaging, fixtures or integration tests.
- **Not classified as proven unrelated:** see §13 and the reliability proposal.
- **Not rerun to obtain green.**

### 8c. SDK integration round verification (local, 2026-12-02, before the commit)
| Check | Result |
|---|---|
| `dotnet restore DocRelay.slnx --locked-mode` | OK; only the harness lockfile differs from `main` |
| `dotnet build DocRelay.slnx -c Release --no-restore --no-incremental` | 0 warnings, 0 errors |
| `dotnet list DocRelay.slnx package --vulnerable --include-transitive` | no vulnerable packages in any project |
| Harness, default invocation | 331 total: **330 passed**, 0 failed, 1 skipped (the Explicit remote test) |
| Harness, CI filter | 330/330 |
| New adapter tests (`AdapterTests`) | 46/46 |
| Remote entry test, direct invocation without opt-in | 1 skipped by the gate: "…no opt-in; zero AWS requests were made" |
| `DocRelay.ArchitectureTests` | 68/68 |
| Full backend suite with the CI filter (one run) | 1168 total, **1150 passed, 18 failed**, 0 skipped |
| Offline browser evaluation (`Browser/origin-evaluation.mjs`) | passed (3 earlier consecutive runs also passed) |
| Python script tests; backlog; dependency plan; hygiene; `git diff --check` | 79 OK; OK; OK; passed; clean |

**Separate counts:**
- existing backend tests: **838** (unchanged);
- harness offline tests: **330** (previous head 240; +46 adapter tests, +44 other new tests);
- explicit remote tests: 1;
- excluded by CI: that 1 test (838 + 330 = 1168);
- skipped by the execution gate: 1;
- actual failures: 18;
- known intermittent failures: those same 18;
- build warnings and errors: 0 and 0;
- Python tests: 79.

**The 18 failures:**
- All 18 are in `DocRelay.IntegrationTests.Messaging`: 16 in `JobRuntimeTests` and 2 in `ReviewRegressionTests`.
- 16 show `Sequence contains no matching element` in `MessagingHarness` (`ClaimAsync`,
  `ParentWithQueuedDeliveryAsync`); 2 are assertion failures in the same classes.
- No harness test failed.
- **Not classified as proven unrelated; not rerun** (§13, reliability proposal).
- A logged "Antiforgery validation failed" line in the output belongs to a passing test.

**No normal CI invocation can initialize AWS clients or credential providers:**
- the only remote entry test is Explicit, trait-excluded and gated;
- the production adapter environment (real profile files and the real transport) is reachable only through the
  public harness overload after an open gate;
- offline tests use synthetic transports and profile files, and assert `AwsTransport.ProductionClients == 0`.

### 8d. Final offline round verification (local, 2026-12-02, before the commit)
| Check | Result |
|---|---|
| Locked solution restore | OK; no lockfile change in this round |
| Release build | 0 warnings, 0 errors |
| Vulnerability check (all 72 projects) | no vulnerable packages |
| Harness, default invocation | 377 total: **376 passed**, 1 skipped (the Explicit remote test) |
| Harness, CI filter | 376/376 |
| Adapter and final-round tests (`AdapterTests`, `FinalOfflineTests`) | 91/91 |
| Remote entry test, direct invocation without opt-in | 1 skipped by the gate ("…zero AWS requests were made") |
| `DocRelay.ArchitectureTests` | 68/68 |
| Offline browser regression (`origin-evaluation.mjs`, including the production runner) | passed (`privateNetworkPreflightSeen` is informational) |
| Full backend suite with the CI filter (one run) | 1214 total, **1192 passed, 22 failed** |

**Counts:**
- existing backend tests: 838, unchanged;
- harness offline tests: 376 (was 330);
- explicit remote tests: 1, excluded by the CI filter and skipped by the gate;
- actual failures: 22, all known intermittent;
- build warnings and errors: 0 and 0.

**The 22 failures:** all in `DocRelay.IntegrationTests.Messaging` (18 `JobRuntimeTests`, 4
`ReviewRegressionTests`). 19 show `Sequence contains no matching element`; the others are 1 null reference and 2
assertion failures in the same helpers. No harness test failed. They are not classified as unrelated and were not
rerun.

## 9. Independent review (three read-only reviewers, before commit)
All in-scope findings were fixed before commit, and regression tests were added (offline tests went from 173 to
192).

| Perspective | Findings | Resolution |
|---|---|---|
| Security | 4 Medium, 5 Low | **Medium:**<br>- operator stop channel added: Ctrl-C, a `STOP` file, and `VERIFY-STOP` running the probe while grants are held;<br>- SDK hardening: FIPS, dualstack, ARN-region and MRAP pinned; no-proxy/no-redirect HTTP client factory; extra environment variables forbidden;<br>- bucket-owner binding (`ExpectedBucketOwner`) and grant hosts restricted to the manifest buckets;<br>- exception containment in the adapter, preflight and harness (sanitized; never rethrown).<br>**Low:**<br>- gate decisions carry an `IssuedByGate` capability, and the client counter moved into the adapter constructor;<br>- deadline bounded by the manifest window;<br>- probe storage released only on 400/403, with thread-safe flags;<br>- sanitizer gaps closed (console account ids, scheme-less hosts, run resource names, percent-encoded tokens, Bearer; one shared rule set);<br>- evidence written outside the repository with `CreateNew` |
| Architecture / QA | 3 High, 10 Medium, 3 Low | **High:**<br>- RV-13.3 redesigned: age-bound-only grant lifetimes longer than the bounds, plus the download half;<br>- every scoped case that cannot run is reported BLOCKED, and an unevaluable stop-rule case halts the run;<br>- stop channel wired (same as security).<br>**Medium:**<br>- probe: background refresher, spaced attempts, RequestExpired is INCONCLUSIVE, clock-stamped grants;<br>- X-08 requires a concrete version;<br>- RV-16 nosniff moved to an observation;<br>- characterizations no longer fail the remote test;<br>- an unavailable version count is INCONCLUSIVE;<br>- KMS denial attribution fixed;<br>- paired controls added (RV-22.2, RV-24b, RV-18), with per-signer RV-18 expectations;<br>- RV-24e claims only the role layer;<br>- 12 cases marked PARTIAL with gaps;<br>- evidence now carries status, code, detail and identity per case;<br>- any FAILED mandatory case halts the run (runbook §6.3 header rule).<br>**Low:**<br>- registry mechanism column corrected;<br>- the real/fake evidence flag is derived from the adapter type. Duplicated positive controls (extra budget) are recorded, not changed |
| Operations / FinOps | 2 High, 3 Medium, 5 Low | **High:**<br>- deadline = min(run limit, window end − 4 h);<br>- a per-run budget ledger seeds re-invocations.<br>**Medium:**<br>- exhaustion stops the run;<br>- probe holdback now covers bytes and KMS, with a 30-minute deadline grace;<br>- probe release only on 400/403.<br>**Low:**<br>- downloads settled to actual size and reads bounded;<br>- grant DELETE charged as a delete marker; unknown methods refused;<br>- dead ternary removed; anonymous PUT KMS 1;<br>- `uploaded` computed before applying;<br>- cleanup prefixes and a `RUN-SUMMARY` record;<br>- RV-13.4 swapped-key side-effect check;<br>- README residual billing uncertainty. The one-pass arithmetic (≈116 objects of 200, ≈350 MB of 5 GB charged) is recorded |

**Unresolved, recorded:**
- the duplicated positive controls in RV-04.2/04.4 and RV-05.2/05.3 (extra ~50 MB per pass, within limits);
- the partial cases above;
- the residual SocketsHttpHandler stale-connection retry.

## 10. Readiness assessment (final offline scope, §15)
| State | Status |
|---|---|
| Offline implementation | **frozen**. 66 cases have code (59 complete, 2 complete but operator-dependent, 5 partial); every preflight adapter, the browser bridge and the operator evidence handoff are implemented and offline-verified |
| Operator-dependent verification | not performed. RV-01 and RV-07.3 need operator evidence (runbook §6.1.3); RV-07.4/23a need authorized policy variants; RV-24e/25.1 need operator-provisioned roles |
| AWS provider verification | **none**. Nothing has run against AWS |
| Full Phase 1 acceptance | **not reachable yet**. Mandatory RV-12 is blocked by design, RV-07.4 is blocked, and RV-25.1 is partial |
| Narrower characterization run | refused at X-01 today: the production operator-credential path is blocked (§15.3). Once that is solved, a scope passing the gate, readiness and operator-evidence checks could run, but it is **never** full Phase 1 verification |

**Execution blockers, in order:**
1. **An operator-safe solution for SDK-internal Identity Center credential retrieval (§15.3).** Options for
   the owner, none implemented:
   - a future SDK release that accepts a client configuration;
   - an ADR approving a narrowly reviewed credential source;
   - an operator-run credential step whose output the gate can accept without static environment credentials.
2. **Operator evidence** for RV-01 and RV-07.3 (runbook §6.1.3), human-reviewed.
3. **The operator CORS rule** for the browser cases, and a remote-browser authorization.
4. **Operator policy variants and roles:** RV-07.4, RV-23a, and the roles for RV-24e and RV-25.1.
5. **The separate Phase 1 execution authorization.**

**Human gates:**
- all legal, KVKK, DPA and production gates stay open, as do R1–R22 and F1–F3;
- ADR-017 stays Proposed and D01 stays incomplete.

## 11. Focused engineering review follow-up (CR-RTH-01..05, reviewed head `15a1fc7`)
**CR-RTH-01: partial-case evidence integrity (P1). Fixed.**
- **Problem:** at `15a1fc7` the coordinator mapped any PASSED outcome to `VerifiedRemoteSynthetic`, even for a
  partially implemented row.
- **Now:** every `CaseRun` and evidence record carries three separate facts:
  - `subcheckOutcome`: what the implemented subchecks returned;
  - `completeness`: complete, partial or not-implemented;
  - the aggregate `outcome`.
- **Aggregation:** a partial row whose implemented subchecks passed becomes **INCOMPLETE**, a new aggregate-only
  status that never counts as a pass. Its `missingSubchecks` carries the registry reason. It is recorded as
  `PartialRemoteSynthetic` for a real provider and `OfflineFakeOnly` for a fake.
- **`EvidenceWriter` refuses:**
  - `VerifiedRemoteSynthetic` unless the record is complete and PASSED from a real provider;
  - any PASSED record marked partial;
  - `PartialRemoteSynthetic` from a fake or offline run.
- **Acceptance level:** every record carries `acceptanceLevel = provider-native-only`, enforced by the writer. No
  record can claim application-level acceptance.
- **Final verdict:** the remote entry test treats INCOMPLETE as not passed.
- **Tests:** aggregation theory; end-to-end partial run against the fake; writer refusals; acceptance-level
  enforcement.

**CR-RTH-02: fail-closed stop rule (P1). Fixed.**
- **Explicit per-case continuation** (`RunScope.ContinuationFor`):
  - **RequirePass** for the six decisive stop-rule cases (RV-01, 26, 04.2, 05.2, 05.3, 31.1). Anything other than
    an aggregate PASSED halts the run: INCOMPLETE, INCONCLUSIVE, BLOCKED (missing code or an unavailable role),
    NOT_TESTED, DENIED_CAUSE_UNPROVEN, CHARACTERIZED_LIMITATION or FAILED.
  - **HaltOnFailure** for other mandatory rows (runbook: "a mandatory failure stops further spending").
  - **Record** for mechanism-specific and optional rows.
- **Characterization:** a CHARACTERIZED_LIMITATION establishes only the 10 rows whose canonical expectation is a
  recording (`ContractCaseRegistry.CharacterizationCases`; none is mandatory or decisive). Elsewhere it
  aggregates to INCONCLUSIVE.
- **After a halt:** every later case is reported NOT_TESTED with the halt reason.
- **Tests:** every status × rule theory; a partial decisive case halts; an unavailable role on a decisive case
  halts; the real (partial) RV-01 halts the run.

**CR-RTH-03: persistent budget safety (P1). Fixed with the simplest safe design: an immutable attempt, no resume.**
- **Claim:** `IRunStore.TryClaim` runs before any client or credential source. It creates
  `attempt-<RUN_ID>.json` with create-new (atomic) and a create-new journal. A second claim is refused in each of
  these cases:
  - the run id was claimed before (completed, stopped or crashed);
  - an earlier attempt used the same manifest hash;
  - any attempt marker is unreadable.
- **Consequences:**
  - an interrupted or stopped run never restarts;
  - a corrupt or missing ledger cannot reset a started run;
  - two processes cannot share an identity;
  - a restart cannot extend the run duration.
- **Journal:** every reservation is written and flushed to disk (`Flush(true)`) **before** the counters change and
  before dispatch. If the write fails, the request is refused (`JournalUnavailable`) and the run stops. The
  journal also records adjustments (storage released, download settled, not dispatched), the stop (reason and
  in-flight count) and completion.
- **Reconciliation:** `JournalReader.Totals` is conservative.
  - A truncated final line counts as one more ambiguous PUT.
  - Corruption elsewhere, an unmatched adjustment or negative totals throw: manual reconciliation required.
- **Counter safety:** refunds are single-use and clamped at zero, and overflow is checked.
- **Removed:** the earlier best-effort `budget-<RUN_ID>.json` ledger and snapshot seeding.
- **Unchanged:** cleanup never depends on harness state (runbook §9, operator identity, run tags), and no
  database, Redis or paid service is involved.
- **Operator recovery** (README):
  1. Never rerun the same run id.
  2. Read `journal-<RUN_ID>.jsonl` with `FileRunStore.Reconcile`.
  3. Clean up per runbook §9.
  4. Obtain a new owner-approved run id, manifest and limits that account for what was already used.
- **Tests:** claim once; stopped run refused; same manifest refused; corrupt marker refused; 16 concurrent claims →
  exactly one; durable journal and conservative reconciliation, including a truncated tail; corrupt or
  inconsistent journals rejected; journal failure → nothing dispatched and stop; second harness invocation
  refused; non-executable scope does not consume the identity; refunds never negative.
- **Mutation check:** removing every claim guard makes the claim tests fail.

**CR-RTH-04: request-level emergency stop (P1). Fixed.**
- **Monitoring:** `StopMonitor` polls the operator signal (Ctrl-C, `STOP` file) during cases, every 1 second
  (bounded to at most 5 s). The stop cancels the stop token, and with it case waits (for example RV-13.1/13.3
  delays) and in-flight requests (`BudgetedS3Port` links the case token with the stop token).
- **Final dispatch boundary:** `StopController.TryBeginDispatch` checks the stop and registers the request as in
  flight in one locked step. A stop between reservation and dispatch refunds the reservation and sends nothing.
- **Already-transmitted requests:** a request cancelled after dispatch returns `Cancelled` (infrastructure, never
  evidence) and stays fully charged, since it may have reached AWS. `InFlightAtStop` is recorded in the journal
  and in `RUN-SUMMARY`.
- **Unchanged:**
  - no new grant after stop;
  - only the stop probe keeps its reserved budget path;
  - grant freshness and attribution rules as before;
  - IAM/SCP stop actions stay with the operator.
- **Tests:** stop between reservation and dispatch; in-flight cancellation (recorded and charged); no grant or
  dispatch after stop while the probe budget remains; the operator signal cancels a case wait; monitor interval
  bound.
- **Mutation check:** removing the final dispatch check makes its test fail.

**CR-RTH-05: completeness and readiness validation (P2). Fixed.**
- **Run configuration schema 2** adds:
  - `runKind`: `full-phase1` or `characterization`;
  - `selectedMechanismSets`: `D8`, `D2D4`, `conditional-writes`, `POST`, `optional`.
- **Gate (structure):**
  - unknown, non-Category-A or unplanned ids are refused;
  - rows of unselected mechanism or optional sets are refused;
  - unknown set names are refused;
  - a full Phase 1 run must contain groups 1–10 plus every selected set exactly;
  - every prerequisite must be in scope. Prerequisites are matrix dependencies plus every decisive case earlier
    in the plan.
- **Harness (readiness), before the attempt claim and before any client:**
  - every scoped case must have code;
  - every decisive case must be **complete**;
  - otherwise "scope is not executable" and nothing else happens.
- **Not silently discarded:** cases outside the manifest authorization were already refused by the manifest
  validator.
- **Case implementation continued** with approved dependencies only:
  - RV-04.7: `POST ?uploads` plus a multipart-upload count;
  - RV-06.1: local WHEN_SUPPORTED presign inspection, header names only;
  - RV-13.4: download-grant tampering, covering version id, removed version id, key, signature, date and method;
  - RV-24d: unrelated-bucket and other-version sources.
- **Tests:** structure, full-run coverage, mechanism selection, prerequisites, plan mapping, count
  reconciliation, dependency drift.

**Offline tests: 192 → 240.** A mutation check showed that each core guard (partial aggregation, decisive
continuation, dispatch boundary, run claim) has at least one test that fails when the guard is removed.

## 12. Browser cases and RV-12 (design only; nothing executed)
**Test-only HTTPS origin without a production domain (recommended design, needs approval before any remote
browser run):**
- **Origins:** two origins under the reserved, never-resolvable `.invalid` TLD (RFC 6761):
  `https://allowed.docrelay-test.invalid` and `https://disallowed.docrelay-test.invalid`.
- **How the pages are served:**
  - Playwright request interception serves the synthetic test page for exactly those two hosts.
  - The document origin is a genuine `https://` origin and a secure context.
  - No certificate is involved, no local TLS server exists, and **no TLS validation is disabled**: no
    `ignore-certificate-errors`, `ignoreHTTPSErrors` or `--ignore-certificate-errors-spki-list`.
  - Requests from that page to the S3 bucket host are **not** intercepted, and use normal TLS validation against
    AWS.
- **CORS configuration:** the test bucket allows only the `allowed` origin. The `disallowed` origin is the paired
  negative, which differs in one variable.
- **Side effects:**
  - Every case pairs a positive control (allowed-origin PUT succeeds; version count +1) with an observed storage
    effect.
  - For the negative, the **storage state is checked** (version count unchanged), not only the browser error. A
    "simple" CORS request can reach S3 even when the browser hides the response.
  - The grant carries signed headers, so the browser must preflight. S3 refuses the preflight for the disallowed
    origin, and the PUT is never sent.
- **No URL leakage:**
  - the grant is passed into the page as an evaluate argument;
  - tracing, HAR and video are off (runbook §6.3 group 9);
  - console and network logs are never written to evidence;
  - evidence holds only status codes, counts and booleans.
- **Alternative considered:** a local Kestrel origin with an ephemeral CA trusted only in a temporary browser
  profile. It needs NSS tooling (`certutil`) and profile manipulation: more moving parts, no stronger guarantee.
  `http://localhost` (a secure context) would also work for CORS, but it is not an HTTPS origin as the canonical
  cases require.
- **Not implemented yet:** the browser adapter would need Microsoft.Playwright for .NET (a new NuGet package) or a
  Node runner in the existing Playwright toolchain. Either is a separate approval.

**RV-12 (a grant over plaintext HTTP): stays BLOCKED.**
- **Why not send it:** a presigned grant made from role session credentials carries `X-Amz-Credential` and
  `X-Amz-Security-Token`. Sending it over `http://` exposes a live session token, and the canonical HTTPS-only rule
  forbids this. A deliberately expired or deny-all-session grant still exposes the token, which stays usable for
  other calls (for example `sts:GetCallerIdentity`).
- **Safe alternatives and what they establish:**

| Method | What it shows | Evidence class | Establishes the invariant? |
|---|---|---|---|
| Policy inspection (`GetBucketPolicy` via the observer, compared with the approved `aws:SecureTransport` deny; X-03 hash) | the deny statement exists as approved | E-cfg | no: configuration, not behaviour |
| Policy simulation (`iam:SimulatePrincipalPolicy` / custom policy with `aws:SecureTransport=false`; needs AWSSDK.IdentityManagement) | how IAM *would* evaluate | `SIMULATED_POLICY_EVALUATION` | no: simulation, not provider rejection |
| Anonymous `http://` request, no credentials | S3 refuses | at best DENIED_CAUSE_UNPROVEN | no: an anonymous request is refused anyway, and anonymous denials carry no policy attribution |
| Actual signed request over `http://` | real provider rejection | would be E-std | **not permitted**: it leaks credentials |

- **Recommendation:** keep RV-12 BLOCKED. Record policy inspection, plus simulation once approved, as separate
  E-cfg and `SIMULATED_POLICY_EVALUATION` evidence. Never label either as an actual provider rejection.
- **The HTTPS-only rule is unchanged.**

## 13. Test infrastructure reliability
> **Superseded (§16):** the reliability work item was authorized separately, implemented and merged as PR #22
> (`74d0f5e`). Its corrected root cause for the messaging failures is app/database clock skew, not cross-class
> claiming. The text below is kept as the historical record.

The two issues (Docker host-port publication failures; intermittent messaging integration-test failures) are
**not** classified as unrelated to this branch.
- A proposed, separate work item (no backlog id) is in
  `docs/development/TEST_INFRASTRUCTURE_RELIABILITY_PROPOSAL.md`.
- Fixtures, the messaging runtime and test parallelism are unchanged here. No test was disabled, serialized or
  suppressed.

## 14. SDK integration and harness completion (reviewed head `0f35854`)
**14.1 Adapters (approved packages; offline-verified only).**
- **Operator session:** `OperatorCredentialResolver`.
  - It validates the approved profile through the SDK profile model: Identity Center only, expected account,
    `DrSandboxTestRunner`, eu-central-1, no static keys, credential process, role chaining or web identity.
  - It obtains SDK `SSOAWSCredentials` with `SupportsGettingNewToken = false`, so there is never an interactive
    login.
  - Resolution happens once, through `ControlPlane`.
- **STS:**
  - `StsIdentityVerifier` (X-01).
  - `StsRoleCredentialSource`:
    - the role ARN comes only from the manifest entry, with no fallback;
    - sessions are 15–60 minutes and named `drtest-<RUN_ID>-<alias>`;
    - optional session policies must be Allow-only and at most 2,048 characters;
    - the assumed-role ARN and the expiry window are verified.
- **Inspectors:**
  - `KmsKeyInspector` (X-04);
  - `IamRoleInspector` (X-06, global endpoint);
  - `TagInventoryInspector` (X-05, RPC v2 CBOR);
  - `AccessAnalyzerInspector` (X-07);
  - `S3ControlAccountPrivacyReader` (RV-01).
  - All paginate with a bounded page limit, compare manifest-bound resources, ownership and canonical policy
    hashes, and return sanitized reasons.
- **Sessions:** `RoleSessionPool` replaces a session older than 40 minutes before each case and removes a role
  whose session cannot be renewed; there is never a substitute identity. `CachedRoleCredentials` re-assumes the
  observer when less than 20 minutes remain. No custom credential provider or signer exists.
- **Shared transport:** `AwsTransport` is the one hardened SDK configuration. Production clients are counted, and
  offline tests assert 0.
- **Control plane:** `ControlPlane` wraps every control-plane call with:
  - the stop check, deadline and budget (new class `ControlPlane`, internal cap 5,000; KMS calls also count as
    KMS);
  - the journal and the atomic dispatch check;
  - stop-linked cancellation;
  - sanitized classification. New allowlisted codes cover the control-plane errors.
- **Offline verification:** `OfflineTests/FakeAws.cs` is an in-memory transport that answers in each service's
  wire format from the synthetic manifest, with one fault switch per check.
  - 46 adapter tests check hosts, Region, signing scope, request parameters, pagination, every deviation,
    accounting, stop, deadline, cancellation and malformed responses.
  - An opted-in synthetic run executes the real X-01..X-03 path and fails closed at X-03 (S3 not modelled), with
    zero production clients.

**14.2 Dependency-cycle correction (owner-authorized).**
- **Matrix (§2 note):** RV-26 no longer lists RV-05.4. Its positive fixture is a synthetic object written by `upl`
  in the same run, with a known version, bytes and SHA-256. RV-05.4 keeps RV-26.
- **No circular assumption:** RV-05.1 and RV-02.1 use the designed role permissions, not the narrowed
  combinations.
- **Plan:** RV-04.3 now runs before RV-04.2, and RV-24a before RV-22.2. The runbook §6.3 wording is aligned.
- **Offline graph checks (`RunScope.ValidateGraph`):** cycles, unknown prerequisites, prerequisites scheduled
  after their dependents, and non-Category-A prerequisites.
- **Runtime:** a case runs only if every in-scope prerequisite was **established** in this run (aggregate PASSED,
  or a characterization of a recording row). Scope membership, INCOMPLETE, INCONCLUSIVE, BLOCKED, NOT_TESTED,
  DENIED_CAUSE_UNPROVEN and FAILED never satisfy a prerequisite. The decisive rule is unchanged.

**14.3 Case completion (priority order).**

| Case | Result | Notes |
|---|---|---|
| RV-01 | still partial | adds account-level BPA (S3 Control) and bucket-level BPA (all four flags). The setup-admin public-policy negative remains (§10) |
| RV-26 | complete | 4 KMS × 2 attribute-permission combinations via `kp` session policies, for HEAD-checksum and GetObjectAttributes by version. `kp-nodecrypt` cross-check; `api` denied. PASSED only if a combination inside the `sv` design works; never broadened |
| RV-08 | complete | `gp` narrowed to `ws/<RUN_ID>/rv-08/a/`: A read/write, B write, B version read, four traversal spellings, an altered grant. Nothing may appear under B; prefixes are not tenant authorization (R5) |
| RV-27.1 | complete | GET, HEAD-checksum and PUT. Each negative is paired with a session differing only by the KMS action; GET and PUT require KMS attribution |
| RV-29 | complete | SSE-KMS default encryption with the manifest key and Bucket Key on each bucket; key facts (enabled, rotation, account, symmetric customer key); HEAD by version shows the key and Bucket Key. ARNs are never written to evidence |
| RV-07.1 | complete | 16 operations × 6 roles from runbook §4.1, each refusal paired with an allowed role (or `gp`/`obs`), fresh keys for mutating rows, E-int of pinned objects |
| RV-07.3 | partial | no-op-equivalent write-back of the observed configuration (8 kinds × 8 runtime roles × 3 buckets) with E-cfg before/after; the H4 simulation is out of harness scope |
| RV-25.1 | partial | see §5 |
| RV-24g.1 | complete (was partial) | two concurrent `sv` sessions |
| RV-25.2 | complete (was partial) | PUT negatives for `dl`/`sv`/`upl`; K-EXP identity by HEAD and key facts |

New port operations: GetObjectAttributes, configuration snapshot read, and no-op-equivalent write. The ACL write
uses PutBucketAcl, not the deprecated PutACL.

**14.4 Safety corrections.**
- **Run identity:**
  - the run configuration names an explicit absolute `runDirectory` (schema 2), so a copied configuration still
    reaches the same claim;
  - `FileRunStore` canonicalizes it, resolving symbolic links (bounded);
  - the trust boundary is documented: one directory on one machine; no global uniqueness is claimed.
- **Journal validation:** strictly increasing sequences, no duplicates, adjustments only of earlier reservations,
  at most one refund, no release or settlement after a refund, no refund above the reservation, checked
  arithmetic, no negative amounts, and a truncated tail only. Anything else requires manual reconciliation.
- **Stop coverage:** the operator stop is monitored for the whole run. It covers credential initialization,
  identity, the read-only preflight, role sessions, cases, waits and every control-plane request (stop, deadline,
  cancellation and accounting via `ControlPlane`). Only the stop probe keeps its reserved path. A test stops a
  run while credential resolution hangs: it is cancelled and nothing is sent.
- **Defect found and fixed:** in a real run, a successful STOP-PROBE record would have been refused by the
  stricter evidence writer, because its `completeness` was not set.
- **Mutation check:** each new guard fails at least one test when removed (prerequisite enforcement, rotation,
  assumed principal, journal sequence, symlink resolution, `drtest-stop`). The `drtest-stop` test first passed
  for the wrong reason and was tightened.

**14.5 Browser evaluation** (offline, approved tooling only: `@playwright/test` 1.65.1 resolved from
`apps/portal`; no new dependency; `Browser/origin-evaluation.mjs`).
- **Result:** every required check passed on 3 consecutive local runs (Chromium 159):
  - narrow interception predicate;
  - TLS validation never disabled;
  - HAR and video off;
  - secure context;
  - a real preflight with the correct Origin;
  - the allowed upload succeeds with the File/Blob bytes and length preserved;
  - origins are distinguishable;
  - the disallowed preflight is refused and no PUT is sent.
- **Finding 1 (design amendment):** while any Playwright route is active in a context, Chromium sends **no** real
  CORS preflight; Playwright answers it (verified with and without an unrelated route).
  - The previous round's design would therefore have mocked preflight away, even for real S3 requests.
  - The amended design intercepts only the document load, then calls `unrouteAll` before any cross-origin
    request. The hazard is asserted so a behaviour change is noticed.
- **Finding 2:** Chromium blocks public→loopback requests unless `local-network-access` is granted. Only the
  offline loopback stand-in needs it; a remote adapter must not grant it.
- **Finding 3:** a typed `File` adds Content-Type to the preflight, so the test bucket's CORS `AllowedHeaders`
  must include it.
- **Not done:**
  - the .NET→Node bridge (passing grants over stdin to the approved Playwright runtime);
  - CORS setup for the `.invalid` origin;
  - remote browser authorization. RV-10.x, 11.x and 21.1 stay BLOCKED.
  - The evaluation is a local command; it is not in CI, because the .NET job has no Chromium.

**14.6 RV-12.** It stays BLOCKED and mandatory, and a full Phase 1 run cannot complete without it.
`SecureTransportPolicy` (pure, offline-tested) supports a separate E-cfg inspection of the `aws:SecureTransport`
deny. It is never live rejection evidence. Simulation would be a third, separate class.

**14.7 Reliability.**
- The proposal is refined into staged work (§2 of the proposal): existing data first, then small targeted
  reproduction, then deterministic reproduction, then a fix with sized statistics.
- The work item is not started. Fixtures and the messaging runtime are unchanged. Nothing is suppressed,
  quarantined or serialized.
- The local failures are not classified as unrelated to this branch.

## 15. Final offline completion (reviewed head `95575a1`)
**15.1 RV-01 operator evidence handoff (owner decision).**
- **Unchanged requirement:** RV-01's mandatory public-policy negative stays; it is not weakened to
  configuration-only.
- **Procedure:** the future operator step is runbook §6.1.3. It is performed by the setup admin in the authorized
  sandbox, after setup and before any object (including X-08), with account and bucket BPA on:
  1. positive control: re-apply the reviewed private policy;
  2. public-policy attempt: 403 attributed to BlockPublicPolicy;
  3. reviewed hashes unchanged.
  - Unexpected acceptance aborts setup and starts remediation.
- **Implementation** (`OperatorEvidenceDocument`, `OperatorEvidenceValidator`):
  - a strict JSON record bound to the run id, the manifest hash, the authorization reference, each logical bucket
    and its reviewed policy/BPA hashes;
  - it carries the expected control and the sanitized actual result (status, code, attribution enum), the
    positive-control result, the observation time and the setup state (object count 0);
  - a human review: reviewer role, review time, review reference, raw records reviewed.
- **Rejection rules:** the gate rejects, before any network stage:
  - missing, stale (more than 24 h, or before the last setup change), future-dated, inconsistent, incomplete or
    unreviewed evidence;
  - any attempt not attributed to BlockPublicPolicy. Generic IAM, SCP and RCP denials are rejected.
- **Trust boundary:** the JSON is operator-authored. Validation proves completeness and binding, not that an AWS
  action happened; the human review of the raw records is the proof (runbook §6.1.3).
- **Evidence separation:** the operator part is written as its own OPERATOR_OBSERVED record (never
  `fromRealProvider`). The harness-observed parts (anonymous denials, account and bucket BPA) remain separate.
- **Registry:** a new status, `ImplementedOperatorDependentRemoteNotRun`, separates an implemented
  operator-dependent workflow from a verified prerequisite. RV-01 can PASS only with validated evidence.
- **RV-07.3:** the H4 simulation uses the same handoff as SIMULATED_POLICY_EVALUATION, kept separate from the live
  denials. A simulation showing that a role policy alone allows a configuration write makes that part FAILED.
- **Tests:** 25 rejection rules, gate refusal, a separate record, summaries.

**15.2 Browser bridge** (approved tooling only; no new dependency).
- **.NET side:** `NodeBrowserBridge`.
  - The grant goes over stdin only. Arguments are fixed, and the environment is reduced to PATH, HOME, TMPDIR and
    PLAYWRIGHT_BROWSERS_PATH.
  - stdout must be one strict JSON line of known fields (header names only); stderr is discarded; a non-zero exit
    is an UNEXPECTED_RESPONSE.
  - Every request is budgeted (request plus preflight), passes the dispatch gate, and its process tree is killed
    on stop, cancellation or timeout; a killed request stays charged.
  - Remote mode refuses anything that is not an HTTPS S3 host in eu-central-1 before a process starts.
- **Node side:** `Browser/browser-runner.mjs`.
  - isolated contexts with the two `.invalid` origins;
  - only the document is intercepted, then `unrouteAll` runs, so the real preflight happens;
  - TLS is never weakened; tracing, HAR and video are off;
  - remote mode never grants local-network access.
- **Cases implemented:** RV-10.1, 10.2, 10.3, 11.1, 11.2 and 21.1, with storage side effects through the
  observer and a cookie check that counts only when header capture is proven.
- **Offline regression:** `origin-evaluation.mjs` now also drives the production runner as the bridge does:
  - an allowed upload with a real preflight;
  - a disallowed origin blocked with no PUT;
  - no app cookie to storage;
  - names-only output;
  - remote-mode refusals.
  It passes locally and is added to the existing **Portal browser E2E** CI job (bounded to 4 minutes; loopback
  only). Bridge plumbing is tested in .NET with a shell fake runner.
- **Required CORS rule:** the operator test-bucket CORS rule (README) must include the `Content-Type` allowed
  header.

**15.3 SDK-internal credential transport (section 6 safety check): BLOCKED.**
- **Mechanism:** `SSOAWSCredentials` derives from `RefreshingAWSCredentials` and creates its SSO and SSOOIDC
  clients internally (`SSOServiceClientHelpers.CreateClient`). Only a proxy is configurable (`ProxySettings`). The
  methods that accept a client (`GetSsoCredentialsAsync(ICoreAmazonSSO)`) are private, as verified by reflection
  on AWSSDK.Core 4.1.1.3.
- **Consequences:**
  - The first retrieval and every refresh bypass `AwsTransport` (no-proxy handler, no retries, timeout), the
    budget and the journal.
  - Wrapping the first `GetCredentialsAsync` in `ControlPlane` bounds only the caller's wait, not the underlying
    request.
  - A refresh can occur inside any later STS call.
- **Decision:** overriding the refresh would be a custom credential provider (not allowed). The production
  `AdapterEnvironment` therefore declares the operator credentials **uncontrolled**, and X-01 is BLOCKED before
  any profile is read, credential resolved or request sent.
- **Other paths:** role sessions use plain `SessionAWSCredentials` (no internal calls), and every other client uses
  the harness transport.
- **Test incident:** while mutation-checking this guard, the mutated build ran the production profile resolver
  once inside a test. That lets the SDK open the developer machine's default shared AWS profile files in-process.
  - Nothing was printed, logged or stored; the test only failed.
  - Whether the approved profile exists there was not checked, since checking would mean inspecting those files.
  - The test now replaces the resolver with a tripwire, so a broken guard cannot reach real profile files.

**15.4 Remaining partial cases.**

| Case | Outcome this round |
|---|---|
| RV-15.3 | **complete**: the `x-amz-delete-marker` header is asserted on the raw request path (SDK exceptions carry no headers) |
| RV-24c | adds the foreign copy-source variant (export → clean); the empty copy source stays a documented limitation |
| RV-04.6, RV-36.2a | documented limitations (not expressible without a custom signer) |
| RV-24e, RV-25.1 | operator-dependent roles; an S3-layer denial is never reported as KMS evidence |
| RV-07.4, RV-23a | the handoff is documented (runbook §6.1.3); BLOCKED until their safe setup is authorized |
| RV-23b–e | not implemented (prerequisite blocked; mechanism unselected) |
| RV-12 | mandatory and BLOCKED for live verification; never over plaintext HTTP |

**15.5 Safety confirmations (offline-tested):**
- **Fail closed and order:**
  - fail-closed readiness: gate, scope, readiness, operator evidence, run claim, then the uncontrolled-credential
    block;
  - actual prerequisite outcomes are enforced;
  - no client is initialized without a valid opt-in (`ProductionClients == 0`).
- **Run accounting:** there is no automatic resume, and every reservation is journaled durably before dispatch.
- **Evidence integrity:**
  - operator evidence is validated;
  - no secret appears in reasons, evidence or browser output;
  - no false remote evidence: the writer rules hold, and operator and simulated records are separate classes.
- **No policy mutation:** RV-07.3 writes back only observed configuration unchanged, and no other policy write
  exists.

**15.6 Reliability handoff.**
- **Results:** the latest local full suite before this round had 1168 total, 1150 passed and 18 failed (messaging);
  CI had 1168/1168. Historical records are preserved (§8–§8c).
- **No reclassification:** the failures are not classified as unrelated to this branch.
- **Untouched:** fixtures, messaging isolation and the job runtime are unchanged.
- **Next:** the staged reliability proposal awaits authorization and has not started.

## 16. Final integration and credential containment (frozen head `adc1550`)
This is the final integration and containment round. The offline scope stays frozen: no new contract case, package,
provider research or credential architecture.

**16.1 Base.**
- **Merged `main`:** `74d0f5e8152c8e38d520e040a525ee686a63c321`, the PR #22 merge commit (test infrastructure
  reliability; reviewed head `7edc4b4`).
- **Pre-merge full-tier CI:** 46907960547.
- **Post-merge `main` CI 46911479930:** 7/7 jobs green.
  - backend 857/857; Python 79;
  - Storybook 103/103;
  - visual baselines 528 present / 528 expected; visual matrix 755/755 with `FULL_MATRIX: true`.
- **Backlog on `main`:** `backlog.py validate` and `check_dependency_plan.py` are OK.
  - F01–F05 are completed; W00 and F04-T04 amendment completions and GATE-ADR015 are unchanged.
  - D01 is not completed; ADR-017 is Proposed.

**16.2 Integration with `main`.**
- **Merge:** a normal merge commit, `832aebd`. No rebase and no force push.
- **Textual conflicts:** none. No file was changed on both sides: PR #21 changed 77 files and PR #22 changed 24,
  with no overlap.
- **Semantic checks:**
  - the harness project uses none of PR #22's fixtures (`PostgresFixture`, `IsolatedDatabase`,
    `DatabaseAlignedClock`, `ProviderClock`, `TransientPortPublicationRetry`);
  - PR #22's tests carry no traits, so the CI filter `--filter-not-trait "Category=RemoteAws"` cannot exclude
    them;
  - `DocRelay.slnx` keeps all five test projects;
  - the PR #21 `ci.yml` steps (trait filter, offline browser regression) are unaffected by PR #22, which changed
    no workflow.
- **Inheritance:** PR #22's changes come from `main`. No PR #22 file differs between this branch and `main`.
- **Nothing lost:** all 857 tests of `main` run in the integrated suite.

**16.3 Credential containment.** The incident record in §15.3 is preserved unchanged. Real AWS profile files were
not read to investigate it.
- **Before:**
  - `AdapterEnvironment.Production` declared `OperatorCredentialsControlled: false`;
  - it still held a delegate that built `OperatorCredentialResolver(new DefaultProfileStoreLocation())`, which
    opens the SDK default `SharedCredentialsFile()`;
  - so one broken guard exposed the real resolver.
- **Changes** (test project only; no production code):
  - **Production delegate:** it is now `BlockedOperatorCredentials`, a static method that only returns
    `OperatorCredentialResult(null, ProductionCredentialResolutionBlocked)`. It reads no profile, builds no
    resolver and creates no SDK credentials. The `OperatorCredentialsControlled: false` guard stays, giving two
    independent controls.
  - **Default location removed:** `DefaultProfileStoreLocation` is deleted, so no code in the harness assembly can
    open the default profile files.
  - **Synthetic location:** `SyntheticProfileStoreLocation` accepts only a fully qualified path inside the system
    temporary directory. Anything else (null, empty, relative, `~/.aws/…`, the home directory) is refused when the
    location is created, before anything is opened.
  - **Explicit credentials:** `ExplicitCredentials.Require` guards all 10 SDK client constructions (S3, S3
    presigner, STS ×2, KMS ×2, IAM, tagging, Access Analyzer, S3 Control). A null credential would otherwise make
    the SDK fall back to its default chain: environment, profile files, SSO cache, instance metadata.
  - **Resolver kept but isolated:** `OperatorCredentialResolver` remains as a reviewed implementation, unreachable
    from the remote entry point and exercised only by offline tests over synthetic files.
  - **Limitation still a blocker:** the Identity Center refresh limitation (§15.3) remains an explicit blocker. No
    new authentication mechanism was introduced.

**16.4 Containment regression tests** (`OfflineTests/CredentialContainmentTests`, 10 tests).
- **Method:** containment is proven **structurally** by reading the harness assembly's compiled IL through
  reflection, with no new dependency. No test invokes a credential delegate whose containment is unproven.
- **Tests:**

| Test | Guards |
|---|---|
| `The_production_credential_delegate_is_an_unconditional_blocked_result` | the production delegate is static (no captured state) and its IL references only the `OperatorCredentialResult` constructor |
| `No_harness_code_can_open_default_or_ambient_aws_credential_sources` | no default `SharedCredentialsFile()` and no profile chain, fallback, environment, instance, ECS, process or web-identity credentials anywhere in the assembly; every IL operand resolves; the only profile location is `SyntheticProfileStoreLocation` |
| `Every_aws_service_client_is_constructed_with_explicit_required_credentials` | every SDK client constructor takes `AWSCredentials` first, and its method calls `ExplicitCredentials.Require` (at least 8 constructions found) |
| `Explicit_credentials_are_required_and_passed_through_unchanged` | null is refused; synthetic credentials pass through |
| `A_synthetic_profile_location_outside_the_temporary_directory_is_refused_before_anything_is_opened` (5 cases) | null, empty, relative, `~/.aws/credentials`, home `.aws/credentials` |
| `With_the_credential_control_flag_removed_production_still_resolves_nothing_and_X01_blocks` | **tripwire first:** it proves the delegate structurally, then runs the harness with `Production` and the flag forced to `true` over a synthetic transport: X-01 BLOCKED with the production reason, zero requests |

- **Before the fix (RED):** the first 9 tests failed for the intended reasons. The behavioral test **refused to
  invoke** the delegate (failed in 0 ms, "not contained; not invoking it").
- **Safe guard mutations,** each applied alone and then restored; none reintroduces a real resolver:

| Mutation | Result |
|---|---|
| M1: `OperatorCredentialsControlled: true` in `Production` | whole offline harness project: 385/386 passed. The only failure is the existing test asserting the flag, so the mutation is detected; the containment test passed, and no credentials were obtained |
| M2: `Require` removed at one STS client | `Every_aws_service_client…` fails |
| M3: temporary-directory check removed | the home-directory case of the synthetic-location theory fails |

**16.5 Integrated verification** (local, final tree, one run each; nothing rerun).

| Check | Result |
|---|---|
| Locked restore | OK, no lockfile change |
| Release build (`--no-incremental`) | 0 warnings, 0 errors |
| Vulnerability check (72 projects, including transitive) | no vulnerable packages |
| Architecture tests | 68/68 |
| Harness, default invocation | 387 total: 386 passed, 1 skipped (the Explicit remote test) |
| Harness, CI filter | 386/386, 0 skipped |
| Remote entry, direct and not opted in (`--filter-trait "Category=RemoteAws" --explicit only`) | 1 skipped: "remote AWS execution is not authorized in this invocation (no opt-in); zero AWS requests were made" |
| Containment tests | 10/10 |
| Offline browser regression (`origin-evaluation.mjs`) | passed (exit 0, `"passed":true`) |
| **Full backend suite, CI filter, normal parallelism** | **1243/1243 passed, 0 failed, 0 skipped**; integration 19.4 s; 0 `[fixture-retry]` records |
| Python script tests | 79 OK |
| Backlog, dependency plan, hygiene, `git diff --check` | OK |

- **Counts:**
  - existing tests: 838 from the original suite plus 19 reliability tests (PR #22, inherited);
  - harness offline tests: 376 plus 10 containment tests (new this round); 1243 in total;
  - explicit remote tests: 1, excluded by CI and skipped by the gate.
- **Messaging tests under the combined load:** the messaging tests (isolated per-test databases, aligned clock,
  ADR-016 global claim, lease and fencing tests), provider-clock expiry tests (first-request rejection), fixture
  cleanup, retry tests and harness safety tests all passed in that run. The PR #21 sessions that previously had
  15–23 messaging failures per run did not recur.
- **Every ordinary test stays offline with respect to AWS:**
  - `AwsTransport.ProductionClients` stays at 0, asserted by the existing tests;
  - no AWS credentials, profile or network were used.

**16.6 Unchanged scope.**
- **Case registry:** 59 implemented (remote not run), 2 operator-dependent, 5 partial, 3 blocked, 4 not
  implemented, 5 optional or unselected, 13 outside Phase 1, for 91 in total. This is enforced by
  `Implementation_counts_reconcile_with_the_registry`.
- **H-01..H-14:** as §3, with the H-05 and H-07 notes above.
- **X-00..X-08:** as §4. X-01 production is BLOCKED by two independent controls.
- **Unchanged features:** RV-01 operator evidence, RV-07.3 simulation-evidence separation, the browser bridge,
  budgets, durable run accounting, no automatic resume, stop controls, sanitization and prerequisite-outcome
  enforcement.
- **Dependencies:** unchanged. These are the owner-approved test-only AWS SDK pins of §6 (implementation and
  offline CI only; not remote execution, not production).

**16.7 Readiness (kept apart).**

| State | Status |
|---|---|
| 1. Offline implementation | **accepted scope, frozen; proposed for merge** |
| 2. Operator prerequisites | **not performed** (RV-01 and RV-07.3 evidence; CORS rule; RV-07.4, RV-23a, RV-24e and RV-25.1 policy variants and roles) |
| 3. AWS provider verification | **not performed**: every case is NOT_TESTED or BLOCKED; nothing has run against AWS |
| 4. Full Phase 1 acceptance | **not achieved** (RV-12 blocked, RV-07.4 blocked, RV-25.1 partial) |
| 5. D01 parent story | **incomplete**; ADR-017 Proposed |

- **Execution blockers (unchanged from §10):**
  1. an operator-safe, separately authorized credential architecture;
  2. operator evidence;
  3. the operator CORS rule and a remote-browser authorization;
  4. operator policy variants and roles;
  5. the separate Phase 1 execution authorization.
- **Remote execution:** it **remains disabled**. Real credential retrieval is blocked, RV-12 is blocked, and no
  narrower remote scope is authorized.
- **Remaining reliability risks (inherited from PR #22):**
  - the Docker port-publication root cause is unresolved;
  - historical Docker VM clock lag was not measured during the incidents;
  - production app/database clock behavior is unchanged;
  - presigned grant expiry rounding is a future D01/D02 consideration.
- **Gates:** human gates, R1–R22 and F1–F3, and the KVKK, DPA and legal gates remain open.
- **Not production readiness:** offline harness acceptance is not production readiness.
