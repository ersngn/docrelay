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
- **Phase 1 needs** 2 buckets and 3 keys (staging, clean, decoy). The export bucket and key are optional.
- **The signature mirror bucket and key** are deferred to Phase 2.
- **The probe bucket** is dropped: `CLN` serves as the bucket without CORS.
- **The decoy key** exists so that RV-27.3's denial is attributable to the bucket policy, not to KMS.

**Estimates** (USD; official eu-central-1 Price List, 2026-12-02; taxes, credits and free tiers excluded):

| Phase | Expected | Conservative / range | Notes |
|---|---:|---:|---|
| 1 | ≈ 0.51 | ≈ 2.61 | |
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

**Not run:**
- .NET tests and the frontend and visual suites: no code changed, so they are left to CI.
- **No remote test, cloud command or Fargate benchmark was run.**

## 11. Remaining blockers and recommendation
- **Blockers:** see work package §7.
- **Recommendation:** Phase 1 is ready for an **explicit owner authorization decision**, now that the
  independent review findings above are applied. Execution additionally requires:
  - the separately approved harness work item (work package §5, §6.7(2));
  - the account and governance setup (runbook §3).
- **Not requested:** blanket authorization for Phases 1–4.
- **Status unchanged:** ADR-017 remains Proposed; D01 remains incomplete.
