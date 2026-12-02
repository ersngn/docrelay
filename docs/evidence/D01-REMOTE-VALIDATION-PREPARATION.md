# D01 remote validation preparation: evidence

**Descriptive file name; not a backlog id.** This is evidence for the owner-authorized preparation subtask of
D01. It is **not** a D01 completion record, and `progress.json` and `amendment_progress.json` are unchanged.

## 1. Base and scope
- **Branch:** `task/D01-remote-validation-preparation`, created from `main` `fa997d4e07a2c150e1e66a1fbdfb32dda76b286c`
  (merge of PR #19, D01-T03).
- **Post-merge CI:** the push CI run on `main` `fa997d4` is 46750242627: **success**. The pre-merge
  full-tier run 46744006169 was green on head `2575e5c`.
- **Preflight (2026-12-02):**
  - working tree clean;
  - `backlog.py validate` OK (71 stories, 168 tasks, 5 completion records);
  - `check_dependency_plan.py` OK;
  - completed stories F01–F05; W00 and F04-T04 amendment records unchanged;
  - PRs #17, #18 and #19 merged; D01 not in `progress.json`;
  - ADR-017 `Proposed`;
  - no competing remote-validation branch or PR (the only other open PR is Dependabot #4).
- **Scope:** preparation only, in documents:
  - five-category case separation;
  - phases and gates;
  - harness gap analysis;
  - IAM/KMS design;
  - resource inventories;
  - phase budgets;
  - runbooks, cleanup and the evidence template;
  - the Phase 1 authorization packet.
- **Not done:** no account, credential inspection, AWS API call, resource, spending, harness, production code,
  contract, schema, dependency or ADR acceptance.

## 2. Deliverables
| Id | Deliverable | Path |
|---|---|---|
| A | Updated work package (revision 2) | `docs/architecture/storage-remote-validation-work-package.md` |
| B | Traceability matrix | `docs/architecture/storage-remote-validation-matrix.md` |
| C | AWS sandbox runbook (incl. IAM/KMS design, cleanup plan) | `docs/development/AWS_STORAGE_SANDBOX_RUNBOOK.md` |
| D | Resource inventory and budget plan | `docs/architecture/storage-remote-validation-resource-budget.md` |
| E | Run evidence template and sanitization checklist | runbook Appendix B |
| F | This evidence | `docs/evidence/D01-REMOTE-VALIDATION-PREPARATION.md` |
| G | Phase 1 owner authorization packet | work package §6 |
| — | Pointer notes (no case changes) | `docs/architecture/storage-provider-verification-plan.md` §1, §4 |

## 3. Source documents read
- **Product and architecture:** PRD (NFR-02); SAD §15 (API p95 < 500 ms; 20 RPS sustained, 50 burst,
  100-tenant dataset); ADR-016 (dispatch queue); ADR-017 (D3, D4, D8).
- **Backlog:** stories, technical tasks and the acceptance-test matrix (API-10/11/12/25, AT-03/04/12/14
  `Not run`).
- **Earlier evidence:** D01-T01, D01-T02, D01-T03.
- **Storage documents:** the evaluation, the verification plan and the cost model.
- **Code (read-only):**
  - the storage/scanner spike (all files);
  - the integration-test PostgreSQL fixture, RLS, role, job and idempotency tests;
  - `src/BuildingBlocks/Infrastructure/Jobs`, `Worker/JobOrchestratorService.cs`, the Documents module
    scaffold;
  - `.github/workflows/ci.yml`.
- **External official sources:** listed in resource-budget §1 and §7 (accessed 2026-12-02; no account used).

## 4. Test-harness gap analysis (summary)
**Fixtures and execution:**
- **Fixtures:**
  - SeaweedFS and ClamAV are xunit assembly fixtures (one container per run).
  - Identities come from a SeaweedFS `s3.json` (12 identities, SeaweedFS action syntax). Policies use
    `arn:aws:iam::000000000000:user/...` principals.
  - Bucket names are fixed (`docrelay-staging`, `docrelay-clean`, `docrelay-iam-probe`, `docrelay-iam-own`)
    and there is no per-run cleanup.
- **Client:**
  - static keys, no STS;
  - `ServiceURL` on HTTP, `ForcePathStyle=true`, `AuthenticationRegion=us-east-1`;
  - checksum calculation and validation `WHEN_REQUIRED`; `MaxErrorRetry=0`.
  - POST signing hardcodes `us-east-1` (`Spike/Storage.cs:201`, `UploadBoundsTests.cs:358,493`).
  - Several tests hardcode `Protocol.HTTP` and path-style URL shapes.
- **Assertions:**
  - Exact codes asserted: `SignatureDoesNotMatch`, `NoSuchVersion`, `BadDigest`, `AccessDenied`.
  - Several tests assert **SeaweedFS gaps** (ListBuckets allowed, unconditioned POST fields, principal form,
    no-CORS bucket readable). These would fail, not silently pass, on S3.
  - Some negatives are weak (`NotEqual(OK)`), and `Classify` maps transport errors to failure codes. Against a
    wrong endpoint these could pass for the wrong reason, so the remote harness needs exact-code assertions and
    target verification.
- **Opt-in and CI:**
  - No opt-in exists. The spike runs in CI on every PR (`dotnet test --solution DocRelay.slnx`).
  - The architecture test `Solution_includes_every_source_and_test_project` forces every test project into the
    solution, so a remote project would run in CI unless gated.
  - CI has no secrets, no OIDC and `contents: read` only.

**Component classification:**

| Component | Classification |
|---|---|
| SeaweedFS fixture; IAM matrix; workspace-prefix tests | NEW_DISPOSABLE_HARNESS_REQUIRED |
| `S3Interceptor`, `S3Error`, payloads, limits, scanner client types | REUSE_AS_IS |
| `Spike/Storage.cs`, `StorageProviderTests` (except the docker-inspect test), `ProviderBehaviourTests` | REUSE_WITH_CONFIGURATION, plus per-provider expectations |
| `VersionPinningTests`, `GrantSecurityTests`, `UploadBoundsTests`, Chromium probe | REUSE_WITH_ADAPTER |
| ClamAV fixture, `ScannerTests`, `PromotionTests` (as written), docker-inspect test | LOCAL_ONLY |
| Documents finalize, VerifyUpload job, scan-proof table | DOWNSTREAM_IMPLEMENTATION_REQUIRED (the product). Phase 3A uses a NEW test-only model |
| PostgreSQL fixture (`postgres:17.8-alpine`, migrator/app/scheduler roles, FORCE RLS), dispatch queue (`FOR UPDATE SKIP LOCKED`, lease token, `attempt_fence`), `PostgresIdempotencyStore`, scratch databases (`PostgresFixture.ForDatabase`) | REUSE_AS_IS / REUSE_WITH_CONFIGURATION for Phase 3A |
| Latency measurement | NEW (none exists) |

## 5. Findings
1. **Composite cases.** These cases combined provider-native behaviour with application, database or product
   behaviour, and are now split into subchecks:
   - RV-03 (native replay vs finalize, scan and download);
   - RV-04 (provider enforcement vs declaration validation);
   - RV-05 (checksum binding vs malformed-digest validation);
   - RV-09 (R20 vs the end-to-end design);
   - RV-11 (browser vs production hostname);
   - RV-15 (deletion vs ledger);
   - RV-20 and RV-34 (metadata capability vs session-bound pinning);
   - RV-21 (Chromium vs mobile);
   - RV-24 g, h, i (tag permissions vs durable proof, fencing and reconciliation);
   - RV-31 (IAM denial vs key-from-database);
   - RV-32 and RV-33 (application/database correctness and latency);
   - RV-36 (discovery permission vs the no-latest-after-pin rule);
   - RV-37 (IAM policy vs container credential isolation);
   - SB-01 (task-definition acceptance vs runtime isolation).
2. **D4-c2 latency risk.**
   - **Polling:** the Worker polls with `PollInterval` = 1 s and has no wake-up.
   - **Head-of-line blocking:** the dispatch queue claims strictly FIFO (`ORDER BY available_at, id`, with no
     job-type filter or priority), and the orchestrator drains up to 20 claimed jobs one after another before
     sleeping.
   - **Consequence:** under c2, a verify job would wait both for the poll and behind every earlier scan job.
     With a scan backlog the claim latency is unbounded, against the 500 ms target (INFERRED from the code;
     measured in RV-32.4).
   - **Remedy:** a verify claim path or wake-up changes the claim query and runtime, and needs an ADR-016
     amendment. Phase 3B for c2 is gated on 3A results (work package §3.2).
3. **Fargate ulimits.** Only `nofile` is tunable on Fargate (official task definition docs, 2026-12-02).
   - ADR-017 D3's "`nproc` and `nofile` ulimits" cannot be implemented as written.
   - This is recorded for an ADR-017 revision proposal (Phase 4). ADR-017 is not edited in this PR.
   - The docs are ambiguous on tmpfs; the plan does not rely on it.
4. **Benchmark size.** The full SB-01..SB-06 matrix needs about 18.6 task-hours including the driver task,
   exceeding the earlier 10 task-hour assumption. A minimum decisive benchmark (≈ 8.4 task-hours) and an
   optional extension are proposed.
5. **Benchmark driver.** SB-02..SB-05 need a driver inside the VPC. The scanner has no inbound path from the
   operator, and ECS Exec would add endpoints and break isolation. The driver image is a new approval item.
6. **Freshclam rate limiting.** ClamAV's FAQ says AWS-hosted clients will most likely be rate-limited (429),
   and scripted downloads are denied. The benchmark uses image-baked signatures, and update attempts are
   bounded and authorized.
7. **KMS pending deletion is not charged** (KMS pricing page). The earlier "one key-month each" assumption is
   replaced by hourly proration. A pending key is still reported as pending, not deleted.
8. **Updater multipart uploads.** Multipart uploads under SSE-KMS require `kms:Decrypt` as well as
   `GenerateDataKey` (S3 documentation; to be confirmed in RV-37.4). The updater design must either upload in
   one part or have the owner approve Decrypt on the mirror key. This is not silently broadened.
9. **Exact-version downloads enforced by IAM.** A download signer without `s3:GetObject` cannot serve a
   grant without `versionId`. This turns "exact version only" into an IAM property (tested in RV-16's
   negative control).
10. **Upload grant age enforceable by policy.** `s3:signatureAge` lets a bucket policy cap how long a grant
    is usable, regardless of `X-Amz-Expires` (RV-13.3).
11. **Cookie test redesign.** Cookies cannot be set for `amazonaws.com`, so CORS-07's same-host leak cannot
    recur on S3 hostnames. The production risk moves to choosing a storage hostname that is same-site with the
    app (RV-11.3, D02/D04).
12. **Credential caching (security review).** AWS CLI v2 with Identity Center writes SSO-token and
    role-credential caches to disk. Credentials are therefore not "memory only".
    - Credentialed commands must run in an OS account that no AI agent controls.
    - The caches are cleared at the end of each session (runbook rules).
13. **D8 controls belong in bucket policies (security review).**
    - The copy-only deny and the tag-writer restriction are enforced by the clean and staging bucket
      policies, as ADR-017 D8 specifies, not only by role policies.
    - The promoter reads the proof-id tag (`GetObjectVersionTagging`) so the harness can compare it with the
      latest database proof (RV-24g.0, 24g.2).
    - Copies use REPLACE with no tags.
14. **Composite status rule (architecture review).**
    - Case status is reported per category. Tier-A provider acceptance is judged on Category A subchecks;
      cases with C subchecks stay PARTIAL until Phase 3A.
    - Additional characterization and related items are excluded from the composite rule (matrix §1, §7).
15. **Unverified documentation points:**
    - S3 GetObjectAttributes and tagging request classes (modelled at the higher price);
    - `ExistingObjectTag` on the CopyObject source (RV-24b);
    - `If-None-Match` in presigned URLs (RV-23a);
    - session-policy narrowing against key policies that name the role (RV-26 cross-check);
    - multi-architecture ClamAV images (checked before Phase 2).

## 6. Traceability coverage (from the matrix)
- **Represented:**
  - RV-01..RV-37, with RV-23a–f and RV-24a–i;
  - SB-01..SB-06;
  - R1–R22 and F1–F3.
  - RV-17 is excluded (GuardDuty, deferred).
- **Row counts:**
  - §2: 91 rows (78 A in P1);
  - §3: 12 B rows;
  - §4: 11 C/D/E rows;
  - §5: 1 excluded.
- **Coverage check:** an inline Python check (recorded in §10) confirmed every RV id from 01 to 37, every
  RV-23 and RV-24 subcase, and SB-01..SB-06 appear in the matrix.
- **Risk closure:** no risk is closed. R10 has no S3 case and stays tracked for any self-hosted provider; R13
  is a legal gate.

## 7. Resource reconciliation and cost review
- **Phase 1 needs** 3 buckets and 4 keys (staging, clean, export, decoy). The export bucket and key were
  optional in the first revision and are now included (CR-RVP-05).
- **The signature mirror bucket and key** are deferred to Phase 2.
- **The probe bucket** is dropped: `CLN` serves as the bucket without CORS.
- **The decoy key** exists so that RV-27.3's denial is attributable to the bucket policy, not to KMS.

**Estimates** (USD; official eu-central-1 Price List, 2026-12-02; taxes, credits and free tiers excluded):

| Phase | Expected | Conservative / range | Notes |
|---|---:|---:|---|
| 1 | ≈ 0.58 (was 0.51) | ≈ 2.61 | |
| 2 | ≈ 2.12 (minimum) / 4.22 (full) | ≈ 11.16 | |
| 3A | 0 | 0 | local |
| 3B | 1.95–4.02 | about × 3 | per option |

- **Residual cost if cleanup fails:** Phase 1 ≈ $4.12 per month; Phase 2 ≈ $31 per month, dominated by
  interface endpoints.
- **Arithmetic:** recomputed with a scratch script (outside the repository) from the formulas in
  resource-budget §3. The FinOps reviewer reran it independently and reproduced every total. Residual
  figures were added after review: a Phase 2 task left running ≈ $160 per month; 3B ≈ $53 or $180 per month.

## 8. Security review (preparation scope)
The security perspective is part of the independent review in §9. The preparation itself:
- used no AWS account, credential or API;
- read no `~/.aws` or credential store;
- added no executable cloud workflow, script, IaC or CI change.

All cloud commands in the documents are placeholders marked `[FUTURE-AUTH]` or `[FUTURE-RO]`.

## 9. Independent review (three read-only reviewers, before commit)
Three reviewers were run as separate agents: security, architecture/QA, and FinOps/operations. Each read the
documents and the relevant code or official pricing, changed nothing, and had no cloud access. **All findings
below were applied before commit**, except where "recorded" is stated.

| Perspective | Findings | Main items and resolution |
|---|---|---|
| Security | 2 High, 10 Medium, 4 Low | **H:** the staging KMS-key deny would have denied every header-less (default-encryption) upload. Fixed with `Null`-guarded denies, and `rv27-control/` granted to `upl`. **H:** "credentials in memory only" was false for CLI v2 with Identity Center. Fixed: separation from AI agents and cache clearing. **M:** sanitization extended to personal data and test artifacts; cleanup no longer depends on a role the emergency stop disables; key policies now include cleanup and observer statements; D8 copy-only and tag-writer denies moved into bucket policies (`gp` tagging and `pe` PutObjectTagging removed); RCP and Access Analyzer added against trust-policy abuse; root emergency path via `sts:AssumeRoot`; G-03 must be attributed to the SCP; scanner DNS egress added to SB-01.3; Phase 2 boundary. **L:** IdC ARN pattern; budget action placement; document inconsistencies; `sts:TagSession` removed |
| Architecture / QA | 3 High, 8 Medium, 4 Low | **H:** FIFO head-of-line blocking added to the c2 analysis; proof-id tag binding added (RV-24g.0, `pe` tag read); per-category status rule so tier A is decidable. **M:** boundary attribution via `iam:SimulateCustomPolicy`; RV-06.1 reference corrected (`SeaweedFsFixture.cs:199-200`); test ids corrected (TTL-04, TTL-05); runbook test order fixed to respect dependencies; RV-13.3 attribution (1-hour sessions, clean 300,000 ms statement); RLS row RV-32.7 added; RV-33.1 recategorized; RV-36.2 split into A and C. **L:** tier and class consistency (RV-34 under D2, RV-25.2 optional, RV-32.6 MS); counts and lists; SB-01.1 expectation relabelled; attribution column in the evidence template |
| FinOps / operations | 1 High, 5 Medium, 5 Low | **H:** Phase 2 residual with a running task (≈ $160 per month) and controls (RunTask only, StopTask timeout, running-task check). **M:** Phase 1 conservative case relabelled as a 7-day total lifetime, with the stop at $2.50 actual or $3 forecast; superseded "< $10" items in the verification plan marked; Phase 2 ceiling, alerts and stop added; per-phase budgets via activated cost-allocation tags; 3B residuals, Secrets Manager, final snapshot, T4g credits and IPv4 priced or noted; endpoints created last. **L:** basic ECR scanning, Container Insights off, Config check; cleanup order (trail first, Identity Center and budgets at the end, ENI wait); inventory reconciliation; arithmetic assumptions; fixed versus variable costs |

**Recorded, not changed:**
- The Fargate `nproc` finding is routed to an ADR-017 revision proposal. ADR-017 is not edited.
- Two prices supplied by a reviewer (Secrets Manager, T4g surplus credits) are marked "re-verify at
  authorization".
- Several AWS behaviours stay UNKNOWN until tested: `ExistingObjectTag` on the copy source, `If-None-Match`
  in presigned URLs, request classes, member-account budget-action reach, and free-plan Organization
  membership.

## 10. Executed local verification (2026-12-02, after all edits)
| Command | Result |
|---|---|
| `python3 scripts/backlog.py validate` | `OK: 71 stories; 168 technical tasks; 5 completion records` |
| `python3 scripts/check_dependency_plan.py` | `OK: amended plan is acyclic; approvals and completions verified` |
| `python3 -m unittest discover -s scripts/tests -p 'test_*.py'` | `Ran 79 tests … OK` |
| `git diff --check` (with new files staged as intent-to-add) | clean |
| `python3 scripts/check_repo_hygiene.py` | `Repository hygiene check passed` |
| Changed-path check (`git diff --name-only origin/main`) | only `docs/` files; no `progress.json`, `amendment_progress.json`, backlog CSV, accepted ADR, SAD, OpenAPI or database file |
| Pattern scan of the new documents for access keys, signatures and 12-digit account ids | none, except SeaweedFS's synthetic `000000000000` principal quoted in §4 |
| Matrix coverage (inline Python: every `RV-01..RV-37`, RV-23a–f, RV-24a–i, SB-01..SB-06 present; rows per section) | no RV id missing; counts as in §6 |
| Budget arithmetic (scratch `budget.py`, `python3 -I`) | totals as in resource-budget §4 |

**Re-run after the CR-RVP follow-up (2026-12-02, before the second commit):**
- backlog validation OK;
- dependency plan OK;
- 79 Python tests OK;
- `git diff --check` clean;
- hygiene passed;
- the example `preflight.sh` passes `bash -n` (**syntax only; not executed**);
- matrix coverage: no RV id missing, SB-01..SB-06 present, §2 rows = 91 (40 M, 41 MS, 10 O);
- stale-text scan (recommended member account, optional export, $0.51, observer wildcard deny, observer IAM
  simulation): none found.

**Not run:**
- .NET tests and the frontend and visual suites: no code changed, so they are left to CI.
- **No remote test, cloud command or Fargate benchmark was run.**

## 11. CI record for the first commit (`d644376`)
- **Run:** 46761233122 (draft tier, `pull_request`).
- **Attempt 1:**
  - **Result:** `.NET build, unit, architecture and integration tests` failed. The other 6 jobs succeeded.
  - **Tests:** 838 total, 468 succeeded, **370 failed**, 0 skipped.
  - **Scope:** all 370 failures are the whole `DocRelay.Spikes.StorageScanner` assembly. Each failed at 0 ms
    in assembly-fixture setup, **before any test assertion**.
  - **Sanitized excerpt:** `Assembly fixture type 'DocRelay.Spikes.StorageScanner.Fixtures.ClamAvFixture'
    threw in InitializeAsync ---- Docker.DotNet.DockerApiException : Docker API responded with status
    code='InternalServerError', response='{"message":"failed to set up container networking: driver failed
    programming external connectivity on endpoint <container>: failed to listen on TCP socket: address already
    in use"}'` (the endpoint id is omitted).
- **Attempt 2** (one rerun of the failed job only, same commit `d644376`): all 7 jobs succeeded; .NET 838
  total, 838 succeeded, 0 failed, 0 skipped; 79 Python script tests.
- **Interpretation:**
  - **Suspected**, not proven: a transient host-port collision on the GitHub runner while Docker published
    the ClamAV container's port. The fixture requests a random host port (`ClamAvFixture.cs:69`,
    `assignRandomHostPort: true`).
  - The commit changed only `docs/`, so the failure cannot come from the change. The root cause is
    **not established**.
  - The fixture is not modified in this documentation PR.
- **Follow-up rule:** if the same failure recurs, it is reported for a separate reliability work item. It is
  not rerun repeatedly to obtain a green result.

## 12. Focused review follow-up (PR #20, head `d644376`): CR-RVP-01..05
Owner review on 2026-12-02 authorized documentation corrections only. AWS authorization facts were rechecked
against official sources (Service Authorization Reference for S3, KMS, IAM and CloudTrail; KMS, IAM, Access
Analyzer, Organizations and AWS CLI documentation), accessed 2026-12-02. **No policy has been validated
against live AWS.** The templates stay illustrative.

| Finding | Resolution |
|---|---|
| **CR-RVP-01** Provisioning order (P1) | **Runbook §6.2 rewritten as dependency-ordered stages** 0–7: bootstrap → preflight → **observer role first** → keys with complete policies → buckets (policy applied before any object) → runtime roles (created without policies, then attached) → governance gate G-09 → tests. **Cycles are broken by principal form:** key and bucket policies refer to roles only through `aws:PrincipalArn` conditions with the account principal. KMS requires that principals **named** in a key policy exist, and a directly named role turns into a unique id that a recreated role does not match. Role policies are written after the resource ARNs exist. Each stage has a safe intermediate state (unusable keys, private empty buckets, policy-less roles) and a setup-log entry. Cleanup is possible from every stage. Cleanup is the reverse order (§9.2) |
| **CR-RVP-02** Effective IAM permissions (P1) | **The convention is now "identity policies contain only Allow"**, and explicit denies live only in the boundary, bucket policies, SCP, RCP and stop policy. The observer's `s3:GetObject*` deny (which matched `GetObjectVersionTagging`) is removed, and so is its `iam:SimulateCustomPolicy`, which the boundary's `iam:*` deny made impossible. **Simulation moved to a new human permission set H4 `DrSandboxDiagnostics`**, outside the boundary; its output is a separate evidence class, `SIMULATED_POLICY_EVALUATION` (the simulator supports SCPs, not RCPs). **The boundary** gets separate statements: run buckets and objects; run-tagged keys; account-level `*` actions (`GetAccountPublicAccessBlock`, `LookupEvents`, analyzer reads). **Observer actions** are checked against the S3 reference (HeadBucket → `ListBucket`, GetBucketCors → `GetBucketCORS`, GetBucketEncryption → `GetEncryptionConfiguration`). `sv-disc`'s `s3:GetObject` is no longer blocked by an inherited deny. **Decoy key:** K-DEC is usable by `upl` through S3, and only the bucket policy distinguishes the prefixes, so RV-27.3's denial is attributable. Encryption context with Bucket Keys is the bucket ARN, so KMS cannot enforce prefixes. KMS actions per S3 operation are listed. **New runbook §4.5:** a per-identity reconciliation of identity policy, boundary, session, bucket and key policies, SCP and RCP, plus the attribution of each negative control. RV-24e's bucket-layer isolation is recorded as a limitation, to avoid granting tagging rights to a probe role |
| **CR-RVP-03** Organizations, RCP and Access Analyzer (P2) | **An Organizations member account is required** by the Phase 1 packet. The standalone alternative is outside it, with its missing controls listed (runbook §2). The SCP service allowlist is reconciled with bootstrap, analyzer, diagnostics and cleanup operations (§3.3). **The RCP is illustrative**, with service-principal handling (`aws:PrincipalIsAWSService`, `aws:SourceOrgID`, `aws:SourceAccount`). Its limits are stated: no effect on the management account, service-linked roles or AWS managed keys. It must be reconciled with AWS's official examples before use. **Access Analyzer is mandatory** (§3.4): one external-access analyzer, account zone, eu-central-1, with its service-linked role and key-policy read statements; free; unused and internal analyzers are billable and not used. Pending, missing or error results are **not** proof of zero external access (gate G-09). Direct role, key and bucket policies remain the primary controls |
| **CR-RVP-04** Fail-closed preflight and stop (P1) | **Example `preflight.sh` with `set -euo pipefail`** and a `fail()` that exits non-zero. It: refuses environment credentials and `AWS_ENDPOINT_URL*`; checks the profile is Identity Center for the expected account with no static key; compares the account and Identity Center role ARN without printing them; pins `--region eu-central-1` on every call; and checks run-id uniqueness. Gates and informational checks are separated, and setup runs only after exit 0. The future harness repeats the checks in code (work package §5.1). **The emergency stop (§6.5)** now: kills setup and tests, stops compute, attaches `drtest-stop` to runtime roles (a `Deny *` also covers their existing sessions), and has the owner **or a named deputy** attach a **stop SCP** that covers human sets and later-created roles while exempting cleanup. H3 attaches `drtest-stop` to any new role until the SCP lands. It also removes H1/H2 assignments, verifies propagation without assuming a role (an H4 policy listing and simulation, plus a pre-minted probe grant), records the residual risk of live human sessions (≤ 1 h), and handles credential expiry. Nothing is described as instantaneous or as a cap |
| **CR-RVP-05** Optional resources (P2) | **New matrix §1a** maps each optional resource to its subchecks. **The export bucket and key are now in the recommended Phase 1 packet**: about $0.07, and needed for negative controls on the combined promote/export role (RV-25.2 and the export rows of RV-07.1, RV-15.2, RV-19). Unauthorized optional items leave rows BLOCKED. **D8 reporting** is limited to a "provider-native subset", and D8 stays CONDITIONAL. Phase 1 expected cost is now ≈ $0.58 (was $0.51); the conservative ≈ $2.61 is unchanged (it already assumed 4 keys). Class counts are now 40 M, 41 MS, 10 O |
| Harness readiness (§7 of the review) | Work package §5.1, H-01..H-12: opt-in, zero remote requests by default, target and ownership checks, refusal of non-AWS targets, negative tests requiring an attributable denial (transport, DNS, timeout and credential errors are INCONCLUSIVE), offline unit tests of the gating, no CI credentials or OIDC, cache isolation, sanitized evidence |
| D4-c2 findings (§8 of the review) | Work package §3.2. Code-derived expectations are separated from measurements, and the future options are listed without selection: partitioning, dedicated execution, `LISTEN/NOTIFY` as a wake-up with durable jobs as the source of truth and polling as recovery, c1 fallback, exception. ADR-016 and the job code are unchanged; the 500 ms p95 target is preserved |
| CI incident (§9 of the review) | §11 above |

**Independent review of this follow-up** (one read-only reviewer, before commit): **1 High, 7 Medium, 6
Low**, all applied.
- **High:** the program-wide boundary contained per-run scoping that nobody could edit. It is now scoped to
  `drtest-*` and the `docrelay:purpose` tag, with per-run scoping in role policies.
- **Medium:**
  - `pe` gained export read-back and K-EXP Decrypt;
  - RV-25.2's KMS-layer isolation uses `gp`, while `dl`'s denial is recorded as S3;
  - H1 gained the preflight's read actions, and the inventory calls fail through `fail()`;
  - KMS alias actions were added to the administration and cleanup statements;
  - the stop verification no longer depends on assuming a role;
  - a named deputy and an H3 fallback loop now back up the owner-only stop SCP;
  - trail deletion rights were added for H3 and the SCP, conditional on a trail.
- **Low:**
  - "recommended" changed to "required" for the member account;
  - one cleanup order;
  - G-02 is by construction, with the profile Region as I-02;
  - the identity check is per permission set;
  - G-00 and G-09 were added to the entry criteria and the evidence template;
  - G-05 and G-06 were placed in stage 5;
  - leftover `/drtest/` roles are detected;
  - optional-row wording, explicit IAM delete actions, the AssumeRoot path and a section reference were
    corrected.

**The reviewer confirmed:**
- the matrix counts (91 rows; 40 M, 41 MS, 10 O) and cost totals;
- the bucket-policy `Null` logic;
- the RCP structure;
- the preflight's fail-closed behaviour.

## 14. Final consistency follow-up (PR #20, head `76b4372`): CR-RVP-06..08
Documentation corrections only. All examples remain **unexecuted**: no signed URL was issued and no AWS call
was made.

| Finding | Resolution |
|---|---|
| **CR-RVP-06** Stop SCP vs verification identity | **The stop SCP exempts only the cleanup set H3.** H4 Diagnostics is **not** exempted; a narrowly constrained H4 exception was evaluated and rejected, because it would widen the identities that survive the stop. **Stop verification after the SCP uses H3's read-only actions:** `iam:ListRoles`, `GetRole`, `ListAttachedRolePolicies`, `ListRolePolicies` and `ecs:ListTasks`/`DescribeTasks`. H3 has **no** data access, no provisioning, no policy-content change and no Organizations, SCP or Identity Center action. H3 may detach `drtest-stop` only as the final step of deleting an otherwise policy-less role (an `iam:PolicyARN` condition plus the §9.2 order), so it cannot re-enable access. **The evidence keeps three kinds separate:** policy inspection (H3, E-cfg), policy simulation (H4, not performed during a stop) and real authorization (the stop probe). The identity matrix, stop SCP (§8.2), §4.5, the stop sequence (§6.5) and Appendix B are reconciled |
| **CR-RVP-07** Separate setup and execution preflights | **§6.1.1 setup preflight** (identity hard-coded to `DrSandboxSetupAdmin`): an unused run id, no leftovers and no `/drtest/` roles, plus gates G-00..G-09. **§6.1.2 execution preflight**, gates X-00..X-08: the test-runner identity; the approved resource manifest (kept local; only its SHA-256 goes in the evidence); positive identification of every bucket, key and role; configuration hashes; no missing or unexpected run resources; current governance (G-09); the stop-probe positive control as the **first write**. **Ordering:** offline → `GetCallerIdentity` (normally the first AWS API call; credential resolution may contact sign-in endpoints) → read-only checks → tests. **Permissions:** H2 gains only IAM metadata reads for X-06, with no object data. Resource checks go through the observer role, which gains `tag:GetResources` and `s3:ListAllMyBuckets` (account-level reads); RV-07.2 excludes the observer as a test instrument. **Harness requirements:** H-03 is revised and H-13 (execution preflight) and H-14 (stop mode and probe) are added in work package §5.1 |
| **CR-RVP-08** Stop-probe attribution | **Prefix:** an isolated `stop-probe/<RUN_ID>/`, explicitly allowed to `upl`. **Request:** a bound 16-byte PUT with no encryption header and no `If-None-Match`, so no KMS-key, conditional-write or checksum confound. **Positive control:** X-08, before the stop. **Grants:** a set of 3 fresh grants with distinct keys, re-minted every 5 minutes, used within 10 minutes (inside the 900 s grant-age bound); never logged or persisted. **Timing:** the probe runs right after `drtest-stop` is confirmed attached, and is attributed to it. **Results:** pass only on `AccessDenied` with identity-policy or SCP deny context; `AccessDenied` without that context is "denied, cause unproven" (it could be a KMS denial); signature, digest, expiry, transport and timeout errors and stale grants are INCONCLUSIVE. **Accounting:** at most 1 + 3 per stop and 10 per run, counted against the limits and removed by cleanup |

**Focused independent review of these corrections** (one read-only reviewer, before commit): **1 High, 6
Medium, 7 Low**, all applied.
- **High:** H3's unconditioned `DetachRolePolicy` could remove `drtest-stop` from a live role. It is now
  conditioned, with an ordered final detach.
- **Medium:**
  - setup bullets moved back under §6.1.1;
  - the setup script's identity is hard-coded;
  - X-08 is ordered as the first write;
  - the probe retry rules use 3 pre-held grants;
  - `AccessDenied` without deny context is no longer counted as a pass;
  - H3 gained `kms:ListKeys` and `ListAliases` for cleanup discovery.
- **Low:**
  - the probe runs after `drtest-stop`, not after the SCP;
  - "same grant pattern" wording;
  - the §4.5 and §3.3 rows were updated;
  - stage references;
  - the §6.4 ordering;
  - RV-07.2 scope;
  - the H2 policy-ARN scope.

**The reviewer confirmed:**
- G-06 and "no direct data access" are intact;
- the observer's reads cover X-03..X-07;
- no staging deny hits the probe;
- no H4 use remains after the stop;
- the Phase 2 runbook and §8.1 are intact;
- nothing implies live verification.

**Local checks after these corrections (2026-12-02):**
- backlog validation OK (71 stories, 168 tasks, 5 completion records);
- dependency plan OK;
- 79 Python tests OK;
- `git diff --check` clean;
- hygiene passed;
- the setup preflight example passes `bash -n` (syntax only, **not executed**);
- matrix: no RV id missing, SB-01..SB-06 present, §2 = 91 rows (40 M, 41 MS, 10 O);
- runbook sections §6.1.1, §6.1.2, §6.5, §7, §8.1, §8.2 and §9.2 present;
- no leftover H4-after-stop or setup/test identity mixing;
- only `docs/` changed.

**Incident note:** an intermediate editing script briefly removed runbook §6.5–§8.1 in the working tree. It
was detected immediately, restored from the committed file, and the edit was re-applied. No commit contained
the defect.

## 15. Preparation review acceptance (owner, 2026-12-02)
This is a **preparation-review acceptance only**. It is **not** an AWS execution authorization, not a
production owner approval, and it closes no human gate.

| Item | Value |
|---|---|
| Reviewed head | `76b4372016ce5c4e99619e08bbd0d886a4222f2d`, with the final corrections of §14 in the following commit |
| Reviewed base (merged `main`) | `fa997d4e07a2c150e1e66a1fbdfb32dda76b286c` |
| Verified draft-tier CI | run 46835034893 (all 7 jobs passed) |
| CR-RVP-01..05 | Accepted as addressed (owner review of `76b4372`) |
| CR-RVP-06..08 | Resolved in documentation (§14), subject to this PR's local checks and full-tier CI |
| Scope | Preparation only: five-category validation model, traceability matrix, phased plan with gates, harness gap analysis and requirements (work package §5.1, H-01..H-14), IAM/KMS design, governance, preflights, stop and cleanup procedures, resource inventories, phase budgets, the evidence template and the Phase 1 authorization packet |

**Every policy, script and command in these documents is an unexecuted example.**
- The SCP, RCP, IAM, key and bucket policies need final validation at execution time.
- No AWS account, credential, resource, cloud request or spending was used.

**Remaining execution blockers (all unresolved):**
- no sandbox account;
- no remote test harness;
- no Phase 1 execution authorization;
- no remote extension of the existing test-dependency approvals;
- the illustrative SCP, RCP and IAM policies still require final execution-time validation;
- no remote approval for the ClamAV or load-driver images;
- D4-c2 latency is unmeasured;
- the D8 scan-to-promotion handoff remains CONDITIONAL;
- R1–R22 and F1–F3 remain open;
- legal and production human gates remain open.

**Unresolved human gates:**
- ADR-017 D1–D8 owner decisions (ADR-017 stays **Proposed**);
- the sandbox account and each phase authorization;
- spending ceilings;
- test-dependency and image approvals;
- region, transfers, DPAs and the KVKK standard contract (counsel);
- the ClamAV production line;
- security review before production;
- D01 closeout. D01, API-10, API-11 and API-12 stay incomplete, and `progress.json` and
  `amendment_progress.json` are unchanged.

**Proposed next work item (not started; no backlog id assigned):** *D01 — Remote Test Harness
Implementation*.
- Scope: build the gated remote test project to requirements H-01..H-14, with offline unit tests and no AWS
  access during development.
- It requires separate owner authorization and backlog placement by the owner.

## 13. Remaining blockers and recommendation
- **Blockers:** see work package §7.
- **Recommendation:**
  - The preparation is ready for a **preparation-only owner merge** once full-tier CI passes (§15).
  - Phase 1 remains subject to an explicit owner authorization decision **and** the harness work item. Execution additionally requires:
  - the separately approved harness work item (work package §5, §6.7(2));
  - the account and governance setup (runbook §3).
- **Not requested:** blanket authorization for Phases 1–4.
- **Status unchanged:** ADR-017 remains Proposed; D01 remains incomplete.
