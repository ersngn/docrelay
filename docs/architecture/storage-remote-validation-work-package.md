# Proposed work package: remote synthetic validation of the storage and scanner design

**Status:** **Proposed / Not authorized.** Revision 2, 2026-12-02, from the owner-authorized D01 remote
validation **preparation** task (branch `task/D01-remote-validation-preparation`, base `fa997d4`). Revision 1
was the D01-T03 closeout proposal.
- **No backlog task id is assigned.** The owner decides whether and where the execution work enters the
  backlog.
- **Nothing here is authorized or started.** No AWS account, credential, resource, dependency extension or
  spending is approved.
- **ADR-017 stays Proposed.** D01 stays incomplete.

**Companion documents:**
- `storage-remote-validation-matrix.md`: every case, subcheck, risk and finding mapped to a category, phase,
  harness and owner.
- `storage-remote-validation-resource-budget.md`: resource inventories, official prices, formulas and estimates.
- `docs/development/AWS_STORAGE_SANDBOX_RUNBOOK.md`: account setup, IAM/KMS design, operator runbooks, stop
  controls, cleanup and the evidence template.
- `docs/evidence/D01-REMOTE-VALIDATION-PREPARATION.md`: how this plan was prepared, with findings and checks.

## 1. Purpose
Execute the verification plan (`storage-provider-verification-plan.md`) against the candidate provider with
synthetic data only. The aim is that ADR-017's conditional directions can be accepted, revised or rejected on
remote evidence (`VERIFIED_REMOTE_SYNTHETIC`) rather than on documentation.
- The program is split into **separately authorized phases**. No phase authorizes or triggers another.
- Phase 0 (this preparation) produced the plans.

## 2. Five validation categories (mandatory separation)
The D01-T03 research acceptance record requires these categories to be kept apart. A result in one category
never stands in for another.

| Category | Proves | Environment | Never proves |
|---|---|---|---|
| **A. Provider-native AWS contract** | S3/KMS/IAM behaviour: privacy, versions, bound PUT, SHA-256, IAM/KMS, CORS, TTL, tampering, conditional writes, copy and tag permissions, exact-version deletion | Local .NET and Chromium against sandbox S3/KMS (Phase 1) | Application finalize, pinning, proof or promotion correctness |
| **B. Fargate scanner** | Supported task settings, image pull, startup, signatures, isolation, limits, spool, throughput, F1–F3 classes | Disposable ECS/Fargate (Phase 2) | Production capacity or SLA |
| **C. Application-level feasibility** | Finalize binding, one-time finalize, exact-version promotion, proof validation, stale and late results, races, orphan reconciliation | Disposable harness (Phase 3A; S3 variant optional) | The product implementation |
| **D. Database-backed** | RLS, workspace isolation, durable VerifyUpload jobs, fencing, idempotency, concurrent finalize, expiry, transaction boundaries, claim latency, polling load, API p95 | Real PostgreSQL: local (3A), representative remote (3B) | The product implementation |
| **E. Downstream acceptance** | API-10, API-11, API-12, API-25 and the document lifecycle acceptance scenarios | D02, D03, D04, P01, G02 stories | Nothing in this program |

**Composite cases** are split into subchecks (matrix §1). A case passes only when all its subchecks pass.

## 3. Phases and decision gates

| | **Phase 0: Preparation** | **Phase 1: S3/KMS contract** | **Phase 2: Fargate/ClamAV** | **Phase 3A: local app + PostgreSQL** | **Phase 3B: representative latency** | **Phase 4: decision and closeout** |
|---|---|---|---|---|---|---|
| Status | Done in this PR (documents only) | Proposed; packet in §6 | Proposed | Proposed | Proposed, conditional | Proposed |
| Entry criteria | Owner authorized preparation | Written Phase 1 authorization (§6); harness built and reviewed (§5); setup preflight and setup gates G-00..G-09 pass, and the execution preflight X-00..X-08 passes before tests (runbook §6.1–§6.2), including the mandatory Access Analyzer gate G-09; an owner or named deputy with management-account stop rights is reachable during run windows | Phase 1 evidence reviewed; owner judges continuation justified; written Phase 2 authorization; image digests approved | Written authorization; harness design reviewed; no cloud needed (3A-S3 variant: separate resource authorization) | 3A shows c2 (or c1) can plausibly meet 500 ms; owner chooses option 1, 2 or 3 and authorizes it | Evidence from the phases the owner chose to run |
| Approvals | — | Account, resources, ceiling, test-dependency extension, harness work item, operator | Image digests (ClamAV LTS line, driver), resources, ceiling, updater attempts | Test-only schema and roles in a scratch DB; harness work item | Resources (EC2 or RDS + Fargate), ceiling, any new image | ADR-017 revision; security review; legal gates stay separate |
| Dependencies | — | §5 harness | Phase 1 (identity model, mirror bucket pattern) | Existing PostgreSQL fixture; S3Interceptor | Phase 3A; Phase 1 resources pattern | — |
| Resource inventory | none | resource-budget §2.1 | §2.2 | §2.3 (local only) | §2.4 | none |
| Expected cost (conservative); residual if left running | $0 | ≈ $0.58 (≈ $2.61); ≈ $4/month | ≈ $2.12 minimum / $4.22 full (≈ $11.16); up to ≈ $160/month with a task left running | $0 (3A-S3 ≈ $0.5) | ≈ $1.95 option 2 / $4.02 option 3 (≈ ×3); ≈ $53 / $180 per month if left running | $0 |
| Time and usage limits | — | ≤ 48 h lifetime; request, byte and object limits (§2.1) | ≤ 2 run days; ≤ 8.4 task-hours (minimum) | local | ≤ 8 h run window | — |
| Required tests | — | Matrix §2, A rows: tier A plus the authorized tier-B mechanisms | Matrix §3 | Matrix §4 P3A rows and §2 C/D rows | RV-32.5, RV-33.1/33.3 (c1 only) | — |
| Failure stop | — | §3.1 | SB-01.1 rejects the hardening; scanner reaches the internet; any clean verdict on error; task-hour limit | Correctness failure in result binding or fencing | p95 measured | — |
| Cleanup | — | runbook §9 | runbook §7.5, §9 | local, by label | runbook §10 | — |
| Evidence | this PR | run evidence (runbook App. B) | same | same (VERIFIED_LOCAL) | same | ADR-017 update proposal |
| Exit criteria | Owner can authorize a bounded Phase 1 | Every authorized case recorded; cleanup verified; billing checked | same | same | p95/p99 recorded against 500 ms | Owner decisions |
| Owner decision before the next phase | Authorize Phase 1 (or not) | Continue to Phase 2 and/or 3A? Revise D2/D4/D8? | Accept the scanner sizing proposal or revise D3 | Run 3B? Choose c2 or c1 or an exception | Accept, revise or reject D4 direction | Accept, revise or reject ADR-017 parts; D01 closeout |

### 3.1 Phase 1 stop gate
If an essential storage invariant cannot be satisfied, the operator stops further spending (cleanup
excepted) and reports. Essential invariants:
- the bound-PUT size (RV-04.2 with its positive control);
- SHA-256 binding (RV-05.2/05.3);
- privacy (RV-01);
- the API identity boundary (RV-31.1);
- a workable minimum KMS combination (RV-26).

**A documented fallback (for example the POST policy, or a mediated upload) is not a verified fallback.** It
needs its own tier-B cases in a new authorization before it can satisfy the failed requirement.

### 3.2 D4-c2 latency: a structural risk found during preparation
The current job runtime makes c2 latency structurally problematic. INFERRED from the code and its
defaults; to be measured in RV-32.4:
- **Polling only:** the Worker polls with `PollInterval` = 1 s (`JobOrchestratorService`, F04). There is no
  LISTEN/NOTIFY. The claim wait alone is therefore roughly uniform between 0 and 1 s, putting p95 near 0.95 s.
- **Head-of-line blocking:** `DispatchQueue` claims strictly FIFO (`ORDER BY available_at, id`), with no
  job-type filter or priority. `JobOrchestrator.RunOnceAsync` then runs up to `MaxJobsPerCycle` = 20 claimed
  jobs one after another, and the service drains the queue before sleeping.
  - Under ADR-017 D8, scan and verify run in the same scan/verify task, so a verify job waits behind every
    earlier scan job, each taking seconds.
  - With a scan backlog (an RV-32 condition), finalize latency is **unbounded** by the poll interval. ADR-017
    D4 already notes that verify jobs need their own queue or priority.
- **Code-derived, not measured.** These are expectations from reading the code and its defaults. No latency
  has been measured. RV-32.4 (local) and RV-32.5 (representative) produce the measurements.
- **Possible future feasibility options** (none selected, none implemented; any change needs a separately
  reviewed architecture decision, an ADR-016 amendment, and test evidence):
  - job-type partitioning of the claim query, so verify jobs are not queued behind scans;
  - dedicated verification execution (a separate worker pool or service for verify jobs);
  - PostgreSQL `LISTEN/NOTIFY` as a **wake-up optimization only**. The existing durable PostgreSQL jobs stay
    the source of truth, and periodic polling remains the recovery path for missed notifications;
  - D4-c1 (a verifier host) as the fallback;
  - an explicit owner-approved latency exception.
- **Target:** the canonical **API p95 < 500 ms** (SAD §15, NFR-02) is preserved. The ≤ 10 s wait is a
  timeout, not a target.
- **ADR-016 and the job infrastructure are not modified** by this work.
- **Gate:**
  - Phase 3A measures the current design with a scan backlog, and a prototype with a test-only claim client
    (RV-32.4).
  - Phase 3B is proposed for c2 only if a prototype shows a local p95 with clear margin under 500 ms.
  - Otherwise the owner decides between evaluating c1 and an explicit latency exception.

## 4. Case ownership summary
Full detail is in the matrix.
- **Phase 1:** 78 Category A rows.
  - **Tier A:** RV-01, 02, 03.1, 07, 08, 09.1, 10, 11.1–11.2, 12, 13.1–13.5, 15.1–15.3, 16, 19, 22.1, 25.1,
    26, 27, 29, 31.1.
  - **Tier B by mechanism:**
    - D2 (bound PUT): RV-04.1–04.7, 05.1–05.4, 06.1, 18, 20.1, 21.1, 34.1, and RV-23a–f where D2 depends on
      conditional writes;
    - D4: RV-35, 36.1, 36.2a;
    - D8: RV-22.2, 24a–f, 24g.0, 24g.1, 24h.1, 25.2 (export path of the promote/export role);
    - POST: RV-14.
  - **Optional:** RV-13.6–13.7 (additional characterization), RV-28, RV-30.
  - **Optional-resource effects** are listed in matrix §1a. D8 results from Phase 1 are reported only as the
    "D8 provider-native subset".
  - **Status rule:** tier-A cases with C subchecks (RV-03, RV-09, RV-31) stay **PARTIAL** until Phase 3A.
    Provider acceptance for D1 is judged on their A subchecks (matrix §1).
- **Phase 2:** SB-01.1–SB-06, RV-37.1–37.4 and RV-25.3.
- **Phase 3A:**
  - RV-03.2, 09.2, 20.2, 24g.2, 24h.2, 24i, 31.2, 32.1–32.4, 32.7 (RLS), 34.2, 36.2b, 36.3;
  - c1 only: RV-33.2;
  - optional: the R4 mitigation feasibility.
- **Phase 3A/3B:** RV-33.3 (c1 only).
- **Phase 3B:** RV-32.5; c1 only: RV-33.1.
- **Already verified locally in the spike (application validation, not provider evidence):** RV-04.8,
  RV-05.5.
- **Downstream (E):** RV-32.6, plus API-10/11/12/25 and AT-03/04/12/14 (`Not run`, unchanged). Related design
  items: storage hostname, mobile browsers, deletion ledger (matrix §7).
- **Excluded:** RV-17 (GuardDuty).

## 5. Test harness: required future work (not implemented here)
The existing spike **cannot be retargeted to AWS by configuration alone** (preparation evidence §4):
- its fixture provisions SeaweedFS identities, buckets and policies;
- it uses static keys, HTTP, path-style URLs and `AuthenticationRegion` `us-east-1`, with POST signing
  hardcoded to `us-east-1`;
- it asserts SeaweedFS-specific error codes and gaps;
- it has no opt-in gate;
- the architecture test requires every test project to be in the solution, so a new project would run in CI
  automatically.

**Proposed test-only architecture** (to be built in a separately authorized work item, then reviewed before
any cloud run):

| Component | Classification | Change needed | Owner |
|---|---|---|---|
| Remote test project (for example `tests/DocRelay.Spikes.StorageRemote`) | NEW_DISPOSABLE_HARNESS_REQUIRED | Its own fixture, which **does not provision anything**: resources come from the operator's setup and are passed by run id. Role clients via STS AssumeRole from the operator's session. HTTPS, virtual-hosted style, Region eu-central-1. Per-provider expectation tables (S3 codes). An evidence writer with sanitization | future harness work item |
| Opt-in gate and credential separation | NEW | The harness runs in the operator's OS account, which no AI agent controls (runbook rules). Dedicated command, run id and expected account id required. Without them every test is reported **skipped** with a reason, never passed. G-01/G-02 checked before the first request. Refuse SeaweedFS or loopback endpoints. CI trait filter excludes it; no CI credentials or OIDC | same |
| Shared spike helpers (`Storage.cs` grants and pinning, `S3Interceptor`, `S3Error`, `Payloads`, `SpikeLimits`) | RWC / RAI | presigner checksum calculation `WHEN_REQUIRED` made explicit (today it is set only in `SeaweedFsFixture.cs:199-200`); Region parameter for POST signing; error classification that does not turn transport errors into expected denials (the existing `Classify` can let "fails closed" assertions pass on a broken endpoint); assertions on exact codes, not just `NotEqual(OK)` | same |
| IAM matrix, prefix scoping | NEW | Real roles and session policies; Object Ownership semantics (ACL rows may return 400) | same |
| Chromium probe | REUSE_WITH_ADAPTER | Per-bucket virtual-hosted origins; an HTTPS test origin; cookie test redesigned (cookies cannot be set on `amazonaws.com`); Playwright trace, HAR and video capture disabled | same |
| Grant tests | REUSE_WITH_ADAPTER | Two real signer roles (`upl`, `upl-alt`); STS-session-expiry characterization | same |
| Phase 3A application harness | NEW | Test-owned schema and roles in a scratch database (the existing `PostgresFixture.ForDatabase` and bootstrap patterns); a minimal VerifyUpload job type and result-binding table **in the test project only**; reuse of the dispatch queue, fencing and idempotency store as they are for the baseline, plus a **test-only claim client** for the priority or wake-up prototype (RV-32.4). Respect the architecture rules (no `HttpClient` or EF retry in `src/`; no production module changes) | separate work item |
| Fargate benchmark driver | NEW | A small image generating deflated PDF/DOCX/XLSX payloads in process and streaming them to clamd. **Its base image needs approval** | Phase 2 work item |

### 5.1 Harness readiness requirements (for the separate work item; not implemented here)
The harness may be built only under a separately authorized work item. The owner assigns its backlog
placement; no official id is created here. Before any cloud run, its review must confirm each requirement:

| # | Requirement |
|---|---|
| H-01 | **Explicit remote opt-in:** a dedicated command plus the operator-supplied run id, expected account id and profile name. Nothing else enables remote mode |
| H-02 | **Default invocation makes zero remote requests.** `dotnet test --solution DocRelay.slnx` (local or CI) never constructs an AWS client for the remote project. Non-opted-in remote tests report **skipped, with the reason**, never passed |
| H-03 | **Ordered target checks** (runbook §6.1.2): (a) offline argument, environment and manifest checks, with no network call; (b) identity verification via `sts:GetCallerIdentity`, normally the first AWS API call (credential resolution may contact sign-in endpoints first); (c) read-only resource checks; only then tests. The effective Region is pinned to eu-central-1 in code, not read from the environment. Any mismatch aborts the whole run |
| H-04 | **Refuse non-AWS targets:** any `ServiceURL` or custom endpoint, loopback or private address, HTTP, SeaweedFS fixture or `AWS_ENDPOINT_URL*` setting aborts. There is **no** fallback to SeaweedFS |
| H-05 | **Refuse unauthorized accounts**, static or environment credentials, and anything other than Identity Center role sessions for the expected account |
| H-06 | **Negative security tests count only on an attributable denial:** an expected HTTP status **and** an expected provider error code (for example `AccessDenied`, `SignatureDoesNotMatch`, `BadDigest`), plus the paired positive control in the same run. Transport failures, DNS failures, timeouts, TLS errors, throttling and credential or expiry errors are reported as **INCONCLUSIVE**, never as a passed negative test |
| H-07 | **Offline unit tests** cover the gating and target-validation logic (H-01..H-06): opt-in absent, wrong account, wrong Region, endpoint override, static credentials, transport-error classification. They run in normal CI with no AWS access |
| H-08 | **No remote execution in ordinary CI:** no AWS credentials, secrets or OIDC (`id-token: write`, AWS actions) are added to CI. The remote project is excluded by trait and by H-02 |
| H-09 | **Credential caches stay in the isolated operator environment:** the harness never reads or copies `~/.aws` caches, never logs credential-bearing objects, and runs in an OS account that no AI agent controls |
| H-10 | **No secrets in evidence or logs:** presigned URLs, signatures, tokens, `Authorization` headers and raw provider responses never reach evidence, test output, TRX files or logs. The sanitizing evidence writer is unit-tested with these patterns |
| H-11 | **Limits** (requests, bytes, objects, runtime) are enforced in code and stop the run before they are exceeded |
| H-12 | **Production isolation:** the remote project lives in `tests/` only. It changes no production code. It respects the architecture tests (solution membership, no `HttpClient` in `src/`) |
| H-13 | **Execution preflight X-00..X-08** (runbook §6.1.2). It is separate from the setup preflight, which requires that nothing exists. It checks the approved resource manifest through the observer role and H2's read-only IAM inspection: every bucket, key and role exists, is owned by the run and matches the reviewed configuration hashes, and there are no missing or unexpected run resources. Governance record G-09 must be current. The test runner never gets object-data permissions for this |
| H-14 | **Stop mode and stop probe** (runbook §6.5): on a stop request the harness stops sending test requests, keeps its in-memory probe grants, and probes only on operator command. The probe is a fresh bound PUT under `stop-probe/<RUN_ID>/`, with a positive control (X-08) recorded before the stop, a held set of 3 fresh grants (re-minted every 5 minutes, used within 10 minutes) and at most 3 attempts. **Stop-effective only on 403 `AccessDenied` attributed to an identity-policy explicit deny (`drtest-stop`) or the stop SCP**; `AccessDenied` without that attribution is DENIED_CAUSE_UNPROVEN; signature, digest, expiry, credential and transport outcomes and stale grants are INCONCLUSIVE; a probe that still succeeds means the stop is not yet effective. Probe objects count against limits and are cleaned up. Grants are never logged or persisted (revised 2026-12-02 to match the runbook; implementation: `tests/DocRelay.Spikes.StorageRemote`, evidence `docs/evidence/D01-REMOTE-TEST-HARNESS.md`) |

## 6. Phase 1 owner authorization packet (for review; nothing is approved by this document)
### 6.1 Proposed scope
- **Cases:**
  - every tier-A row of matrix §2;
  - the tier-B rows for **bound PUT (D2)**, **D4 discovery (option i: RV-34.1, 35, 36.1, 36.2a)** and the
    **D8 native rows (RV-22.2, 24a–f, 24g.0, 24g.1, 24h.1)**;
  - **RV-23a–f** (cheap, and they decide whether D2 depends on conditional writes).
- **Included after review:** RV-25.2. The export bucket and key are in the recommended scope (matrix §1a).
- **Optional, owner's choice:** RV-14 (POST), RV-13.6–13.7, RV-28,
  RV-30.
- **Capabilities exercised:** S3 versioning, presigned SigV4 PUT/GET, checksums, conditional writes, object
  tags and copy conditions, bucket policies, Block Public Access, CORS, SSE-KMS with Bucket Keys, KMS key
  policies, IAM roles, session policies and permissions boundaries.
- **Excluded:** all Category B, C, D and E rows; RV-17; anything needing compute, networking or a database.
- **Expected evidence:** one run evidence file (runbook Appendix B), sanitized, plus an ADR-017 evidence-column
  update proposal.

### 6.2 Account and Region
- **Account:** a dedicated sandbox account that **is a member of an AWS Organization**, which is **required**
  by this packet (runbook §2). It is created and paid for by the owner, who accepts AWS's terms.
  - SCPs and RCPs do not restrict the management account, so the sandbox is never the management account.
  - A standalone account is **not** covered by this packet. It would need a separate authorization that
    accepts its missing controls (runbook §2).
- **Region:** eu-central-1 only.
- **Access:** human-controlled, short-lived (IAM Identity Center, 1-hour sessions, MFA).

### 6.3 Resources (maximum)
- **Buckets:** 3 (staging, clean, export).
- **KMS keys:** 4 customer managed (staging, clean, export, decoy).
- **IAM:**
  - 12 IAM roles on `/drtest/`, plus 2 managed policies (boundary, stop);
  - 5 Identity Center permission sets (bootstrap, setup admin, test runner, cleanup, diagnostics).
- **Access Analyzer:** 1 external-access analyzer (account zone of trust, eu-central-1). It is **mandatory**
  (gate G-09) and free. Unused-access and internal-access analyzers are billable and **not** used.
- **Organization policies:** 1 SCP and 1 RCP on the sandbox OU, attached by the owner in the management
  account.
- **Contingency:** 1 bucket outside eu-central-1, only if the Region-restriction check G-03 wrongly succeeds
  (deleted immediately).
- **Budget:** 1 AWS Budget.
- **Logging:** CloudTrail event history only; an optional data-event trail adds 1 bucket.
- **Lifetime:** at most 48 hours from creation to cleanup completion. KMS keys are then pending deletion for 7
  days, at no charge.
- **Usage limits:** ≤ 40,000 PUT-class and ≤ 100,000 GET-class requests; ≤ 200 objects of 25 MB; ≤ 5 GB
  stored; ≤ 10 GB downloaded; ≤ 100,000 KMS requests.

### 6.4 Cost
- **Expected:** about **$0.58**, including the export bucket and key.
- **Conservative maximum modelled:** about **$2.61** (limits reached, 7-day cleanup delay).
- **Residual if cleanup failed entirely:** about $4.12 per month until fixed.
- **Requested spending authorization (ceiling):** **$5**.
- **Budget alerts:** $1 actual, $2.50 actual, $4 forecast.
- **Operator stop:** $2.50 actual or $3 forecast, or any unexpected service line.
- **A budget is not a hard cap.** Alerts arrive hours late. The operator watches the run and stops it
  manually (runbook §6.5, §8).

### 6.5 Dependencies and tools
- **Existing test-only approvals** (AWSSDK.S3 4.1.3.1, Playwright Chromium, from D01-T01/T02) are currently
  limited to local test infrastructure and CI. **Decision requested:** extend them to remote synthetic tests
  against the sandbox. No new package is needed for Phase 1.
- **AWS CLI v2 on the operator's workstation** (an operator tool, not a repository dependency). Decision
  requested.
- **No image, container or new package is needed for Phase 1.**

### 6.6 Explicit exclusions
Fargate, ECS, ECR, VPC endpoints, RDS, EC2, GuardDuty, production deployment, real customer data, legal or DPA
approval, production dependency approval, changes to accepted ADRs, ADR-017 acceptance and D01 completion.

### 6.7 Decisions the owner must make before execution (none are taken here)
1. **Account:** create an Organizations **member** sandbox account (required) on a plan that allows S3, KMS,
   IAM and Organizations membership.
2. **Harness:** approve a **separate work item** (owner assigns backlog placement) to build the remote test
   project and opt-in gate of §5. The cloud run starts only after that code is reviewed and merged, with no
   AWS access during its development.
3. **Scope:** confirm the case scope in §6.1, including which optional rows run.
4. **Resources:** approve the resource list and limits (§6.3), including the decoy key and, optionally, the
   export bucket and key and the data-event trail.
5. **Money:** approve the $5 ceiling, the alert thresholds and the operator stop threshold.
6. **Tools:** extend the test-dependency approvals (§6.5) to the remote sandbox.
7. **People:** name the operator, the reviewer and a **deputy with management-account rights** to attach the
   stop SCP if the owner is unreachable. Confirm credentials stay in the operator's session only
   and are never shared with AI tools or chats.
8. **Evidence:** approve the evidence file name and the sanitization rules (runbook Appendix B).
9. **Governance controls:**
   - approve the SCP, the RCP and the stop SCP (runbook §3.3, §6.5, §8.2);
   - approve the Access Analyzer analyzer (§3.4);
   - activate the `docrelay:phase` and `docrelay:run-id` cost-allocation tags before the run.
10. **Workstation:** credentialed commands run only in an OS account that no AI agent controls. The CLI and SSO
    caches are cleared at the end of each session (runbook rules).

### 6.8 What Phase 1 does not decide
It does not select S3, Frankfurt, SSE-KMS, the bound PUT or D4/D8 options. It does not approve GuardDuty,
DPAs, transfers or production use. It does not change the API contract or database schema. Acceptance remains
an owner decision in Phase 4. Legal gates (DPA, transfers, region) are separate and are not closed by this
work.

## 7. Remaining blockers
| Blocker | Blocks | Resolution |
|---|---|---|
| No sandbox account | Phases 1, 2, 3B | Owner (runbook §3) |
| No remote harness or opt-in gate | Phase 1 execution | Separate harness work item (§5) |
| No owner authorization for any phase | All phases | §6 packet |
| Test-dependency approvals are local/CI only | Phase 1 | Decision §6.7(6) |
| ClamAV LTS image and driver image not approved for remote use | Phase 2 | Separate approval with exact digests |
| Scanner DNS egress (VPC resolver) not covered by the no-route design | R9, SB-01.3 | Record in SB-01.3; DNS Firewall evaluation (not priced) |
| Freshclam rate limiting from AWS addresses | SB-06, RV-37.4 | Image-baked signatures for the benchmark; bounded update attempts; private mirror design (D03) |
| `nproc` ulimit not available on Fargate (only `nofile`) | ADR-017 D3 hardening text | SB-01.1; ADR-017 revision proposal in Phase 4 |
| c2 claim latency: 1 s polling plus FIFO head-of-line blocking behind scan jobs | D4-c2 | §3.2; an ADR-016 amendment would be needed for a verify claim path or wake-up |
| `ExistingObjectTag` on the CopyObject source is UNKNOWN | D8 | RV-24b |
| Phase 3A harness design and scratch-schema approval | Phase 3A | Separate work item |
| Representative-environment option choice | Phase 3B | Owner, after 3A |
| Legal (region, DPA, transfers) | Production | Counsel; not affected by this work |

## 8. Deliverables and exit criteria (per executed phase)
- One evidence file per run, recording every case per runbook Appendix B. No URLs, signatures, keys,
  credentials or account ids.
- **Exit:**
  - every authorized case has passed, **or** its failure is recorded with an alternative and that
    alternative's own tier-B cases (a failed test plus an alternative is not a verified alternative);
  - cleanup verification is recorded, with pending-deletion keys listed separately;
  - billing is checked;
  - ADR-017 evidence columns are updated through a reviewed PR.
- **Not decided by any phase:** acceptance remains an owner decision. Legal gates are separate.
