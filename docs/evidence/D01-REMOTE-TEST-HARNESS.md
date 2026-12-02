# D01 remote test harness: offline implementation evidence

**Descriptive file name, not a backlog id.** This is evidence for the owner-authorized subtask "D01 — Remote Test
Harness Implementation".
- **Not a completion record.** `progress.json` and `amendment_progress.json` are unchanged.
- **No AWS access of any kind:** no account, credential, login, AWS API call, AWS CLI, resource, remote test,
  presigned URL issued against AWS, or spending.
- **Status:** ADR-017 stays Proposed and D01 stays incomplete.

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

## 3. H-01..H-14 traceability
| Requirement | Implementation | Offline tests | Status |
|---|---|---|---|
| H-01 explicit opt-in | `RemoteExecutionGate` | `GateTests` (single variables insufficient, partial opt-in fails closed, invocation token) | Implemented |
| H-02 zero remote requests by default | Explicit + trait + gate; `AwsRoleClientFactory.ConstructedClients` | default and CI-equivalent runs (§8); `Client_factory_refuses…`, `…constructs_no_aws_client` | Implemented |
| H-03 ordered checks | `RemoteExecutionGate` → `ExecutionPreflight` | `PreflightTests` (closed gate runs no stage; X-01 blocked or mismatch stops before S3/IAM/KMS/probe; probe write last) | Implemented; X-01 adapter BLOCKED |
| H-04 refuse non-AWS targets | `TargetValidator`, `AwsSdkS3Port.HardenedConfig`, `IsAllowedS3RequestUri` | endpoint and URL theories | Implemented |
| H-05 refuse unauthorized accounts and credential sources | `TargetValidator.CheckEnvironment`, X-01 identity match | env theories; identity-mismatch theories | Implemented (live identity check BLOCKED) |
| H-06 attributable negatives | `CaseEvaluator`, `RemoteErrorClassifier` | `BudgetAndResultTests` | Implemented |
| H-07 offline tests of gating | `OfflineTests/*` | 240 tests | Implemented |
| H-08 no remote in CI | Explicit + trait + `ci.yml` filter; no credentials or OIDC | `Ci_excludes_the_remote_trait…`, `The_remote_entry_test_is_explicit…` | Implemented |
| H-09 caches stay with the operator | the harness never reads `~/.aws` (`OperatorFileSource` refuses `.aws` paths) | — | Implemented (operator rule in README) |
| H-10 no secrets in evidence or logs | `EvidenceWriter`, `EvidenceSanitizer`, `SensitiveGrant`, `ProbeGrant` | sanitizer theories, failure-path evidence, ToString | Implemented |
| H-11 limits | `RequestBudget`, `BudgetedS3Port`, `Payloads.Synthetic`, `FileRunStore` journal | budget and run-store tests | Implemented (local accounting, not a billing cap) |
| H-12 production isolation | test-only project; no `src/` reference | isolation tests | Implemented |
| H-13 execution preflight | `ExecutionPreflight` X-00..X-08, `ManifestValidator`, `StorageInspector` | manifest theories, preflight tests | Implemented. X-01, X-04, X-05 (tagging), X-06, X-07 (live) BLOCKED; X-03 and X-05 (S3) implemented, need a role session |
| H-14 stop mode and probe | `StopController` (atomic dispatch gate, in-flight record), `StopMonitor`, `StopProbe`, `BudgetedS3Port` | stop tests | Implemented |

## 4. X-00..X-08
| Gate | Implementation | Adapter status |
|---|---|---|
| X-00 offline | gate, configuration, manifest | Implemented, offline |
| X-01 identity | `IIdentityVerifier`, test-runner role ARN match | **BLOCKED** (AWSSDK.SecurityToken, AWSSDK.SSO, AWSSDK.SSOOIDC) |
| X-02 Region | by construction (`RegionEndpoint.EUCentral1`) | Implemented |
| X-03 buckets | `StorageInspector` through the observer: versioning, tags, policy, CORS, lifecycle, encryption, BPA, ownership hashes | Implemented; needs an observer session (BLOCKED via STS) |
| X-04 keys | `IKeyInspector` | **BLOCKED** (AWSSDK.KeyManagementService) |
| X-05 inventory | tag inventory, plus the S3 bucket listing compared with the manifest | tag inventory **BLOCKED** (AWSSDK.ResourceGroupsTaggingAPI); listing implemented |
| X-06 roles | `IRoleInspector` | **BLOCKED** (AWSSDK.IdentityManagement) |
| X-07 governance | manifest G-09 record checked offline; live analyzer `IGovernanceInspector` | offline part implemented; live **BLOCKED** (AWSSDK.AccessAnalyzer) |
| X-08 probe positive control | `StopProbe.RunPositiveControlAsync` (first write) | Implemented; needs an upload-signer session (BLOCKED) |

A blocked mandatory check is never skipped: the run aborts with BLOCKED.

**Not implemented:**
- setup tooling that computes manifest hashes;
- the account-level BPA read (needs AWSSDK.S3Control).

## 5. Case registry and implementation status
`ContractCaseRegistry` holds all **91** matrix §2 rows: 78 Category A (Phase 1) and 13 in Categories B–E. It is
checked offline against the merged matrix:
- **Row drift:** `Registry_matches_the_merged_matrix…` re-parses the matrix and fails on any drift.
- **Dependency drift:** `Case_dependencies_match_the_merged_matrix` checks the "Deps" column and the case-only
  "Positive control" column.
- **Plan coverage:** `Every_category_A_row_is_planned_exactly_once…` checks that all 78 Category A rows are in the
  runbook plan exactly once, and each is in the core groups 1–10 or in one mechanism set.
- **Counts:** `Implementation_counts_reconcile_with_the_registry` fixes the counts below.

**Implementation coverage (registry rows, independently recounted from the generated registry):**

| Class | Complete | Partial | Blocked: dependency | Blocked: resource or policy | Not yet implemented | Optional or unselected | Not Phase 1 (B–E) | Total |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Mandatory | 21 | 2 | 4 | 7 | 3 | 0 | 3 | 40 |
| Mechanism-specific | 23 | 6 | 0 | 1 | 0 | 1 | 10 | 41 |
| Optional | 1 | 0 | 0 | 1 | 4 | 4 | 0 | 10 |
| **Total** | **45** | **8** | **4** | **9** | **7** | **5** | **13** | **91** |

**Change from the previous head (`15a1fc7`):** complete 41 → 45 and partial 12 → 8. RV-04.7, RV-06.1, RV-13.4 and
RV-24d are now complete (§11, CR-RTH-05). No placeholder reports success: a row without code is reported BLOCKED
with its registry reason.

**Registry coverage is not executable coverage.**
- With today's registry, **no scope is executable**. RV-01 (decisive) is partial: its account-level Block Public
  Access check needs AWSSDK.S3Control.
- Every case after RV-01 has RV-01 as a prerequisite, and every case after RV-26 also needs RV-26, which is
  blocked on dependencies.
- The harness therefore refuses every run before claiming the run attempt or creating any client. This is offline
  tested by `With_the_real_registry_no_scope_is_executable…`.

**Remaining partial cases** (the gap is in the registry and in every evidence record's `missingSubchecks`):

| Case | Class | Missing |
|---|---|---|
| RV-01 | M, decisive | account-level BPA (E-cfg) needs AWSSDK.S3Control |
| RV-15.3 | M | the latest-GET delete-marker response header is not asserted |
| RV-04.6 | MS (D2) | a missing-length body cannot be expressed with HttpClient except through the chunked variant (sent) |
| RV-24c | MS (D8) | empty and foreign copy-source variants of a plain PUT are not sent |
| RV-24e | MS (D8) | role layer only; the staging bucket-policy layer is not isolated (runbook §4.5) |
| RV-24g.1 | MS (D8) | one `sv` session, not two concurrent sessions |
| RV-25.2 | MS (D8) | no PUT negatives for `dl`/`sv`/`upl`; K-EXP key identity needs a KMS client |
| RV-36.2a | MS (D4) | the empty version-id variant is not sent (the SDK may omit an empty value and fall back to latest) |

**Missing (no code):**

| Status | Cases | Reason |
|---|---|---|
| Blocked: dependency | RV-08, 26, 27.1 | STS session policies |
| Blocked: dependency | RV-29 | KMS client |
| Blocked: resource or policy | RV-10.1–10.3, 11.1, 11.2, 21.1 | an approved HTTPS test origin and a browser adapter (§12) |
| Blocked: resource or policy | RV-12 | no safe way to send a grant over plaintext HTTP (§12); stays BLOCKED |
| Blocked: resource or policy | RV-07.4, 23a | operator policy mutation |
| Not yet implemented | RV-07.1 (120-row role matrix), 07.3 (no-op-equivalent configuration writes), 23b–e (depend on RV-23a), 25.1 (needs KMS evidence) | — |
| Optional or unselected | RV-13.6, 13.7, 14, 28, 30 | — |

**Matrix observations** (reported, not changed: the matrix is a merged source of truth):
- **Dependency cycle:** RV-05.4 lists RV-26 under "Deps", and RV-26 lists RV-05.4. Membership validation accepts
  this, because both must be in scope.
- **Order mismatch:** the runbook orders RV-26 (group 3) before RV-05.4 (group 4). The owner should decide which
  dependency direction is intended.
- **References outside §2:** RV-25.3 → RV-37 is omitted from the generated dependencies.

**Notes:**
- The registry authorizes nothing.
- No case has run. Every expected provider code is a hypothesis.
- **Partial cases can never establish their whole row** (§11, CR-RTH-01).
- The case logic of RV-01, 02.1, 04.2, 04.3, 05.2 and 13.1 was exercised against an in-memory fake
  (`FakeS3World`), which models a small subset of S3. The rest is compile-checked only.
- **Passing offline tests are not provider evidence.**

## 6. Dependency inventory and approval packet (nothing added)
**Approved and used:**
- `AWSSDK.S3` 4.1.3.1, with `AWSSDK.Core` 4.1.1.3 transitive, test-only;
- `xunit.v3` 4.0.3.

**Verification method** (2026-12-02). Public metadata only: no account, no credential and no AWS request.
- **nuget.org:** registration and catalog entries (version, listing, licence, dependency groups, deprecation,
  vulnerabilities) and owners from the search API.
- **Package contents:** each `.nupkg` was downloaded to a scratch directory outside the repository, and its
  `lib/` folders were listed.
- **Signatures:** `dotnet nuget verify --all` on each download.
- **Advisories:** the GitHub Advisory Database (`gh api /advisories?ecosystem=nuget&affects=…`).
- **Nothing was restored into the repository.**

**Correction to the previous head's §6.** The packages do not all depend only on `AWSSDK.Core`.
- AWSSDK.ResourceGroupsTaggingAPI 4.1.0.3 also requires AWSSDK.Extensions.CborProtocol `[4.1.0.3, 5.0.0)`.
- That package requires System.Formats.Cbor `[11.0.0, )`.
- So two more packages are part of the request.

| Package | Pin | Latest stable? | Licence | lib TFMs | Dependencies | Owner / signature | Advisories |
|---|---|---|---|---|---|---|---|
| AWSSDK.SecurityToken | 4.1.2 | yes | Apache-2.0 | net8.0, net10.0, net11.0, netstandard2.0, net472 | AWSSDK.Core [4.1.1.3, 5.0.0) | awsdotnet (verified); nuget.org repository signature, valid | none |
| AWSSDK.SSO | 4.1.0.4 | yes | Apache-2.0 | same | AWSSDK.Core | same | none |
| AWSSDK.SSOOIDC | 4.1.0.4 | yes | Apache-2.0 | same | AWSSDK.Core | same | none |
| AWSSDK.KeyManagementService | 4.1.1.2 | yes | Apache-2.0 | same | AWSSDK.Core | same | none |
| AWSSDK.IdentityManagement | 4.1.4 | yes | Apache-2.0 | same | AWSSDK.Core | same | none |
| AWSSDK.ResourceGroupsTaggingAPI | 4.1.0.3 | yes | Apache-2.0 | same | AWSSDK.Core; **AWSSDK.Extensions.CborProtocol [4.1.0.3, 5.0.0)** | same | none |
| AWSSDK.AccessAnalyzer | 4.1.0.3 | yes | Apache-2.0 | same | AWSSDK.Core | same | none |
| AWSSDK.S3Control | 4.1.2.1 | yes | Apache-2.0 | same | AWSSDK.Core | same | none |
| AWSSDK.CloudTrail | 4.1.0.3 | yes | Apache-2.0 | same | AWSSDK.Core | same | none |
| *transitive* AWSSDK.Extensions.CborProtocol | 4.1.0.3 | yes | Apache-2.0 | same | AWSSDK.Core [4.1.1.3, ); System.Formats.Cbor [11.0.0, ) | same | none |
| *transitive* System.Formats.Cbor | 11.0.0 | yes | MIT | net10.0 (no dependencies), net11.0, netstandard2.0, net462 | none on net10.0 | Microsoft (verified); **author** (Microsoft Corporation) and repository signatures, valid | GHSA-vmv3-wvjp-wqpj (CVE-2026-118747, DoS) affects < 11.0.0; **11.0.0 is the fixed version** |
| *existing* AWSSDK.Core | 4.1.1.3 | — | Apache-2.0 | — | — | — | GHSA-9cvc-h2w8-phrp (low) affects 4.0.0 – < 4.0.3.3 only; the pin is not affected |

**Classification:**

| Need | Packages | Why |
|---|---|---|
| **Essential (identity)** | SecurityToken, SSO, SSOOIDC | X-01 and every role session; without them no remote request is possible |
| **Required (inspection)** | KeyManagementService, IdentityManagement, ResourceGroupsTaggingAPI (+ CborProtocol, System.Formats.Cbor), AccessAnalyzer | X-04, X-06, X-05 tag inventory, X-07 live; a blocked mandatory preflight aborts the run |
| **Required (privacy)** | **S3Control** | RV-01 is mandatory and decisive. Its account-level BPA check needs S3Control, and without it **no scope is executable** (§5). The review's re-classification from optional to required is confirmed |
| **Optional** | CloudTrail | RV-30 only (optional row); required only if an approved scope selects the `optional` set |

**Integrity and supply-chain notes:**
- The AWS packages carry only the nuget.org repository signature (owner `awsdotnet`), with no author signature.
  The approved AWSSDK.S3 4.1.3.1 is the same.
- Each AWS service package ships Roslyn analyzers (`analyzers/dotnet/cs/*.CodeAnalysis.dll`), which run at build
  time, as AWSSDK.S3's do.
- They also ship `tools/install.ps1` and `uninstall.ps1`. These run only for legacy `packages.config` projects in
  Visual Studio, never with PackageReference, which this repository uses.
- System.Formats.Cbor adds `buildTransitive` content.
- The catalogue's "published" timestamps (2026-12-01) are nuget.org catalogue timestamps, not necessarily release
  dates. Pins were taken as the latest stable versions on 2026-12-02.

**Restore impact (assessed, not performed):**
- **Shared file:** `Directory.Packages.props` gains `PackageVersion` entries (9 direct packages, plus central pins
  for CborProtocol and System.Formats.Cbor if wanted).
- **Lockfiles:** central transitive pinning is enabled. Only `tests/DocRelay.Spikes.StorageRemote/packages.lock.json`
  would change.
  - The only other project using AWSSDK is `DocRelay.Spikes.StorageScanner` (AWSSDK.S3 only), and none of the new
    packages is in its graph.
  - No `src/` lockfile contains any AWSSDK or Cbor package.
- **Isolation:** references only from the harness project, which the architecture tests already keep out of
  `src/`.

**Request:**
- **Owner approval of the exact pins above**, for test-only use in `tests/DocRelay.Spikes.StorageRemote`,
  including the two transitive packages. CloudTrail can be deferred.
- **Approval covers adding the packages and offline adapter tests only.** It does not authorize remote
  execution, credentials, AWS access or spending.

**Alternatives (rejected):**
- the AWS CLI as a subprocess: an undocumented dependency;
- a hand-written SigV4, STS, SSO or token parser: prohibited;
- manual operator verification instead of X-04..X-07: weakens H-13.

**Nothing was installed or added.**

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

## 10. Readiness assessment
- **Partially implemented; not ready for a remote run; not ready for final merge.**
  - The safety framework is implemented and offline-verified: gate, scope validation, preflight order, immutable
    run attempt with a write-ahead journal, budget, attribution, partial-case aggregation, evidence and the
    request-level stop.
  - 53 provider-native cases are implemented: 45 complete, 8 partial.
  - **No scope is executable today** (§5). RV-01 (decisive) needs AWSSDK.S3Control. RV-26 (decisive) and every
    role session need AWSSDK.SecurityToken, SSO and SSOOIDC. X-04..X-07 need the KMS, IAM, tagging and Access
    Analyzer packages.
- **Next steps (each needs separate owner authorization):**
  - dependency approval (§6);
  - adapter implementation and offline tests;
  - RV-26/27.1/08 with session policies;
  - setup tooling for manifest hashes;
  - the browser origin decision (§12);
  - the remaining cases (§5);
  - the reliability work item (`docs/development/TEST_INFRASTRUCTURE_RELIABILITY_PROPOSAL.md`);
  - then the Phase 1 execution authorization.
- **Human gates:**
  - All legal and production gates stay open, as do R1–R22 and F1–F3.
  - ADR-017 stays Proposed and D01 stays incomplete.
  - The owner's AWS inquiry on KVKK, standard contracts, transfers and residency is pending and does not change
    any of them.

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
The two issues (Docker host-port publication failures; intermittent messaging integration-test failures) are
**not** classified as unrelated to this branch.
- A proposed, separate work item (no backlog id) is in
  `docs/development/TEST_INFRASTRUCTURE_RELIABILITY_PROPOSAL.md`.
- Fixtures, the messaging runtime and test parallelism are unchanged here. No test was disabled, serialized or
  suppressed.
