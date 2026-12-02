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
- **Attribution** (H-06): `CaseEvaluator` and `RemoteErrorClassifier` use per-case expectation tables. Transport,
  DNS, TLS, timeout, throttling and credential outcomes are never security evidence. Missing attribution gives
  DENIED_CAUSE_UNPROVEN.
- **Evidence** (H-09/H-10): `EvidenceWriter` holds only allowlisted typed fields and sanitizes before writing. Fake
  results are `OfflineFakeOnly` and can never be labelled `VerifiedRemoteSynthetic`.
- **Stop** (H-14): `StopController` and `StopProbe` follow the stricter runbook rule. StopEffective requires
  `AccessDenied` attributed to an identity-policy explicit deny or an SCP.
- **Ordering:** `RemoteRunCoordinator` enforces the runbook §6.3 plan and stop rule. It does not rely on xUnit
  discovery order.

## 3. H-01..H-14 traceability
| Requirement | Implementation | Offline tests | Status |
|---|---|---|---|
| H-01 explicit opt-in | `RemoteExecutionGate` | `GateTests` (single variables insufficient, partial opt-in fails closed, invocation token) | Implemented |
| H-02 zero remote requests by default | Explicit + trait + gate; `AwsRoleClientFactory.ConstructedClients` | default and CI-equivalent runs (§8); `Client_factory_refuses…`, `…constructs_no_aws_client` | Implemented |
| H-03 ordered checks | `RemoteExecutionGate` → `ExecutionPreflight` | `PreflightTests` (closed gate runs no stage; X-01 blocked or mismatch stops before S3/IAM/KMS/probe; probe write last) | Implemented; X-01 adapter BLOCKED |
| H-04 refuse non-AWS targets | `TargetValidator`, `AwsSdkS3Port.HardenedConfig`, `IsAllowedS3RequestUri` | endpoint and URL theories | Implemented |
| H-05 refuse unauthorized accounts and credential sources | `TargetValidator.CheckEnvironment`, X-01 identity match | env theories; identity-mismatch theories | Implemented (live identity check BLOCKED) |
| H-06 attributable negatives | `CaseEvaluator`, `RemoteErrorClassifier` | `BudgetAndResultTests` | Implemented |
| H-07 offline tests of gating | `OfflineTests/*` | 173 tests | Implemented |
| H-08 no remote in CI | Explicit + trait + `ci.yml` filter; no credentials or OIDC | `Ci_excludes_the_remote_trait…`, `The_remote_entry_test_is_explicit…` | Implemented |
| H-09 caches stay with the operator | the harness never reads `~/.aws` (`OperatorFileSource` refuses `.aws` paths) | — | Implemented (operator rule in README) |
| H-10 no secrets in evidence or logs | `EvidenceWriter`, `EvidenceSanitizer`, `SensitiveGrant`, `ProbeGrant` | sanitizer theories, failure-path evidence, ToString | Implemented |
| H-11 limits | `RequestBudget`, `BudgetedS3Port`, `Payloads.Synthetic` | budget tests | Implemented |
| H-12 production isolation | test-only project; no `src/` reference | isolation tests | Implemented |
| H-13 execution preflight | `ExecutionPreflight` X-00..X-08, `ManifestValidator`, `StorageInspector` | manifest theories, preflight tests | Implemented. X-01, X-04, X-05 (tagging), X-06, X-07 (live) BLOCKED; X-03 and X-05 (S3) implemented, need a role session |
| H-14 stop mode and probe | `StopController`, `StopProbe`, `BudgetedS3Port` | stop tests | Implemented |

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
`ContractCaseRegistry` holds all **91** matrix §2 rows. The offline test `Registry_matches_the_merged_matrix…`
re-parses the merged matrix and fails on any drift.

| Class | Implemented, not run | Implemented partial, not run | Blocked: dependency | Blocked: resource or policy | Not yet implemented | Optional, not implemented | Not Phase 1 (B/C/D/E) | Total |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Mandatory | 20 | 3 | 4 | 7 | 3 | 0 | 3 | 40 |
| Mechanism-specific | 20 | 9 | 0 | 1 | 0 | 1 | 10 | 41 |
| Optional | 1 | 0 | 0 | 1 | 4 | 4 | 0 | 10 |
| **Total** | **41** | **12** | **4** | **9** | **7** | **5** | **13** | **91** |

**Implemented, not run (53).** Of these, 12 are **partial** (below).
- **Storage, versioning, size and checksum:** RV-01, 02.1, 02.2, 02.3, 03.1 (native part only), 04.1–04.7,
  05.1–05.4, 06.1, 09.1, 20.1.
- **Identity, configuration and IAM:** RV-07.2, 07.5, 10.4, 15.1, 15.2, 15.3, 19, 22.1, 23f, 27.2, 27.3, 31.1,
  34.1, 35, 36.1, 36.2a.
- **Grants:** RV-13.1, 13.2, 13.3 (upload and download bounds), 13.4, 13.5, 16, 18.
- **D8 provider-native subset:** RV-22.2, 24a, 24b (characterization with a tagged-copy control), 24c, 24d, 24e,
  24f, 24g.0, 24g.1 (characterization), 24h.1, 25.2.

**Partial cases** (each gap listed in the registry):

| Case | Gap |
|---|---|
| RV-01 | account-level BPA needs S3Control |
| RV-04.6 | the missing-length variant is exercised only through the chunked request |
| RV-04.7 | no `?uploads` request and no multipart listing |
| RV-06.1 | no WHEN_SUPPORTED inspection |
| RV-13.4 | no version or download tamper |
| RV-15.3 | delete-marker header not asserted |
| RV-24c, RV-24d | copy-source variants not sent |
| RV-24e | role layer only; the bucket-policy layer is not isolated |
| RV-24g.1 | one session, not two |
| RV-25.2 | no PUT negatives; key identity not verified |
| RV-36.2a | no empty-id variant |

**Blocked or deferred (Category A), each with its reason in the registry:**

| Status | Cases | Reason |
|---|---|---|
| Blocked: dependency | RV-08, 26, 27.1 | STS session policies |
| Blocked: dependency | RV-29 | KMS client |
| Blocked: resource or policy | RV-10.1–10.3, 11.1, 11.2, 21.1 | an approved HTTPS test origin and a remote Chromium adapter |
| Blocked: resource or policy | RV-12 | sending a grant over plaintext HTTP needs an owner decision |
| Blocked: resource or policy | RV-07.4, 23a | operator policy mutation |
| Not yet implemented | RV-07.1, 07.3, 23b–e, 25.1 | — |
| Optional, not implemented | RV-13.6, 13.7, 14, 28, 30 | — |

**Notes:**
- The registry authorizes nothing. A run executes only implemented ∩ run scope ∩ manifest authorization.
- No case has run. Every expected provider code is a hypothesis.
- **Partial cases can never establish their whole row.**
- The case logic of RV-01, 02.1, 04.2, 04.3 and 05.2 was exercised against an in-memory fake (`FakeS3World`),
  which models a small subset of S3. The rest is compile-checked only.
- **Passing offline tests are not provider evidence.**

## 6. Dependency inventory and approval request (nothing added)
Approved and used:
- `AWSSDK.S3` 4.1.3.1, with `AWSSDK.Core` 4.1.1.3 transitive, test-only;
- `xunit.v3` 4.0.3.

Chromium tooling exists, but the remote browser adapter is not implemented.

**Proposed for a future approval.** All are Apache-2.0 (AWS SDK for .NET). Each's only dependency is
`AWSSDK.Core [4.1.1.3, 5.0.0)`, satisfied by the existing pin, so no new transitive packages are added. Versions
are the latest 4.x on nuget.org, read from public package metadata on 2026-12-02.

| Package | Proposed pin | Purpose | Cases / gates | Needed for |
|---|---|---|---|---|
| AWSSDK.SecurityToken | 4.1.2 | GetCallerIdentity, AssumeRole with session policies | X-01; every role session; RV-08, 26, 27.1 | future execution (essential) |
| AWSSDK.SSO | 4.1.0.4 | Identity Center role-credential resolution by the SDK | operator session | future execution (essential) |
| AWSSDK.SSOOIDC | 4.1.0.4 | Identity Center token refresh by the SDK | operator session | future execution (essential) |
| AWSSDK.KeyManagementService | 4.1.1.2 | DescribeKey, GetKeyPolicy, GetKeyRotationStatus, ListResourceTags | X-04, RV-29 | future execution |
| AWSSDK.IdentityManagement | 4.1.4 | GetRole, List/GetRolePolicy, ListAttachedRolePolicies, GetPolicyVersion | X-06 | future execution |
| AWSSDK.ResourceGroupsTaggingAPI | 4.1.0.3 | tag inventory | X-05 | future execution |
| AWSSDK.AccessAnalyzer | 4.1.0.3 | GetAnalyzer, ListFindings, GetAnalyzedResource | X-07 (live) | future execution |
| AWSSDK.S3Control (optional) | 4.1.2.1 | account-level Block Public Access read | RV-01 configuration part | optional |
| AWSSDK.CloudTrail (optional) | 4.1.0.3 | LookupEvents KMS counts | RV-30 (optional) | optional |

**Security implications:**
- These are read-only or credential-resolution clients.
- The harness would still construct them only after the gate.
- No CI job would receive credentials.
- Each is used test-only, in this project only.

**Alternatives considered:**
- the AWS CLI as a subprocess: rejected as an undocumented dependency;
- a hand-written SigV4, STS or SSO client: rejected; prohibited and unsafe;
- deferring the X-04..X-07 checks to manual operator verification: possible for some gates, but it weakens H-13.

**Not done:** no package was added; this is a request for the owner.

## 7. Request and resource limits
- **Maxima as specified:** 40,000 PUT-class (LIST counted as PUT); 100,000 GET-class; 200 objects (10 reserved
  for probes); 5,000,000,000 stored bytes; 10,000,000,000 downloaded bytes; 100,000 estimated KMS requests;
  48-hour deadline.
- **Enforcement:** before each request, atomically (a lock). Retries are separate attempts, because SDK retries
  are disabled. Overflow is checked. Unknown request classes are refused. After stop, only probe reservations are
  possible.
- **Not a billing cap.**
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
- **Partially implemented; not ready for a remote run.**
  - The safety framework (gate, preflight order, budget, attribution, evidence, stop) is implemented and
    offline-verified.
  - 53 provider-native cases are implemented: 41 complete, 12 partial.
  - Remote execution is **blocked**: no role session can exist without the STS/SSO packages, and X-04..X-07 need
    the KMS, IAM, tagging and Access Analyzer packages.
- **Next steps (each needs separate owner authorization):**
  - dependency approval (§6);
  - adapter implementation and offline tests;
  - setup tooling for manifest hashes;
  - the HTTPS browser origin decision and adapter;
  - the remaining case implementations;
  - then the Phase 1 execution authorization.
- **Human gates:** all legal and production gates stay open. The owner's AWS inquiry on KVKK, standard contracts,
  transfers and residency is pending and does not change any of them.
