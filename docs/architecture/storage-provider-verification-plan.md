# Production storage provider remote verification plan (D01-T03)

**Status:** plan only. **BLOCKED:** no approved disposable, non-production cloud sandbox exists. On 2026-12-01 no
cloud credentials were present in the environment, there was no `~/.aws` or `~/.azure`, and no documented storage
sandbox. Nothing in this plan was executed. Running it requires the owner authorization in §5.

Target: the ADR-017 primary candidate, **Amazon S3 in eu-central-1**. The same cases apply to any fallback
provider; non-S3 providers need adapter equivalents. SeaweedFS results (D01-T01/T02) are **not** evidence for S3.

## 1. Environment requirements
- **Account:** a new, empty AWS account (or one dedicated to DocRelay test work) under the owner's
  organization, with **no production data or credentials**. An AWS Budget with alerts (thresholds superseded: work package §6.4, runbook §8.1).
  It alerts only and is not a hard cap (§4).
- **Resources (created by IaC or a reviewed script, deleted afterwards):**
  - five buckets: `drtest-staging-*`, `drtest-clean-*`, `drtest-export-*`, `drtest-probe-*` and a signature-mirror bucket;
  - versioning, Block Public Access (account and bucket), Object Ownership "bucket owner enforced";
  - CORS on staging only;
  - lifecycle rules on staging;
  - default encryption SSE-KMS with Bucket Keys, using 5 customer-managed keys (staging, clean, export, probe, signature mirror);
  - for SB-01..SB-06 and RV-37: an updater task in a public subnet with an internet gateway and one public IPv4 (no NAT, no Network Firewall; a proxy task only if its image is approved); one ECS cluster, Fargate task definitions as in ADR-017 D3, a private subnet with ECR,
    Logs and S3 gateway endpoints, an ECR repository with the pinned ClamAV image, and a log group.
- **Identities:** IAM roles and key policies mirroring Diagram 2 of the evaluation: upload signer,
  scan/verify, promoter/export, download signer, lifecycle/deletion, and an admin for setup only. Short-lived STS sessions only,
  assumed by a human-run test harness. No long-lived access keys.
- **Data:** synthetic payloads only (random bytes, the generated PDF/OOXML shapes, the EICAR test string
  assembled at runtime for GuardDuty). Maximum object 25,000,001 bytes; total transfer < 2 GB.
- **Client:** the existing spike project, retargeted by configuration (endpoint, Region, HTTPS), plus the
  Chromium probe for CORS.
  **Correction (D01 remote validation preparation, 2026-12-02):** configuration alone is not enough. The
  fixture provisions SeaweedFS identities and uses HTTP, path-style URLs and `us-east-1`. A gated remote test
  project is required (`storage-remote-validation-work-package.md` §5). This needs no new dependency: AWSSDK.S3 4.1.3.1 is already approved for test use.
  **Open point:** this approval covers test infrastructure only; running it against AWS needs explicit owner
  approval.

## 2. Contract test cases
| Id | Case (maps to D01-T01/T02 tests) | Expected outcome on S3 | Gate / risk |
|---|---|---|---|
| RV-01 | Private buckets; anonymous GET/PUT/LIST denied; BPA on | 403 everywhere | G-S01 |
| RV-02 | Versioning: PUT returns a version id; GET/HEAD by version; nonexistent / malformed / deleted version ids rejected; no fallback to latest | Exact error codes recorded (UNKNOWN today) | G-S02 |
| RV-03 | Overwrite and replay: re-PUT the same key with the grant before and after finalize; the pinned version is unchanged and is the one scanned and served | Pinned bytes unchanged | G-S03, API-10 (storage part) |
| RV-04 | **Bound PUT size:** a grant declaring exactly 25,000,000; send 25,000,001 with the checksum of the actual body (length isolated); positive control with a matching signed length; empty body; missing length; `Transfer-Encoding: chunked`; multipart initiation with the PUT grant | 403 `SignatureDoesNotMatch` / rejection with **0 versions**; control 200 | **G-S04, R1 (decisive for Option A)** |
| RV-05 | **SHA-256:** signed `x-amz-checksum-sha256`; different bytes (400 `BadDigest`?); replaced or missing header; HEAD with `x-amz-checksum-mode: ENABLED` returns the value; ETag not used | As described; result recorded | G-S05, R2 |
| RV-06 | AWS SDK for .NET presigning with the default `WHEN_SUPPORTED` checksum calculation (does it add an unwanted CRC?); configure `WHEN_REQUIRED` for the presigner if needed | A deterministic signed header set | G-S05 |
| RV-07 | IAM negative matrix (IamMatrixTests port): each runtime role × operations incl. ListAllMyBuckets, DeleteObject(Version), PutBucketVersioning/Policy/Lifecycle/CORS/ACL, tagging, copy; bucket-policy deny with a malformed principal (expect `MalformedPolicy`) | Only the intended actions allowed | G-S06, R18, R19 |
| RV-08 | Prefix scoping (WorkspacePrefixTests port) | Cross-prefix denied | G-S06, R5 |
| RV-09 | HEAD vs GET: a role with `GetObjectVersion` can GET (confirms R20 on S3); the scan-reader-only design works end to end | R20 confirmed; design OK | R3, R20 |
| RV-10 | CORS: no configuration → preflight 403; staging rule: allowed origin PUT, disallowed origin, unlisted header, DELETE; clean and export without CORS; exposed headers minimal | As configured; drift check script | G-S07, R17 |
| RV-11 | Real Chromium: `credentials: 'omit'`, and `include` with application cookies on an app site, against the S3 host (separate site) | No app cookies sent to S3 (different site) | G-S07, R16 |
| RV-12 | HTTPS only: `aws:SecureTransport` deny; an HTTP request is rejected | 403 | R14 |
| RV-13 | TTL: expiry boundaries for upload (≤ 15 min) and download (1–5 min); signature-age policy; tampering (method, bucket, key, version, signature, credential swap with a second authorized role, date, signed headers) | 403 `SignatureDoesNotMatch` / `AccessDenied` as appropriate | G-S07, R21 |
| RV-14 | POST policy: content-length-range; every field must be conditioned (`tagging`, `success_action_redirect`, `Content-Type`, checksum fields); unconditioned field rejected? | Record observed behaviour | R22 |
| RV-15 | Lifecycle and deletion: noncurrent expiration and abort-multipart rules exist; precise `DeleteObjectVersion` by the deletion identity only; delete markers do not remove the pinned version | As configured (lifecycle timing not awaited) | G-S09, R7 |
| RV-16 | Download grant: exact version, `response-content-disposition=attachment`, `cache-control=no-store` honoured; `nosniff` not settable (R11) | Recorded | G-S07, R11 |
| RV-18 | Unsigned extra headers on a bound PUT: `x-amz-tagging`, SSE-C headers, `x-amz-storage-class`, `x-amz-website-redirect-location`, object-lock headers (the PUT counterpart of R22) | 403, nothing stored | R22, G-S07 |
| RV-19 | Runtime roles cannot `ListBucket` / `ListBucketVersions` (no key or version enumeration across workspaces) | 403 | G-S06, R5, R18 |
| RV-20 | Version selection after a replay (one rule, ADR-017 D4): with `storageVersion`, pin exactly that version after size + SHA-256 verification; nothing is pinned unverified; no list permissions | As described | G-S03, R2, R3 |
| RV-34 | Finalize **without** `storageVersion` (optional in `UploadFinalize`), e.g. after a 412 or a lost PUT response: with the chosen discovery option, the verifier HEADs the current version of the session's exact key and pins it only if size + SHA-256 match; a mismatching current version is rejected (`FILE_CHECKSUM_MISMATCH` / `DOMAIN_VALIDATION_FAILED`) | As described | G-S03, R2 |
| RV-35 | **Version-specific HEAD permission:** HEAD `?versionId` with only `s3:GetObjectVersion` (no `s3:GetObject`) succeeds; plain HEAD with only `s3:GetObjectVersion` fails | Confirms the INFERRED rule | D4 |
| RV-36 | **Discovery path:** with the chosen option (D4 table), HEAD without versionId works only for the scan/verify role. `null` version ids, delete markers (404/405) and empty or missing ids are rejected. After pinning, code makes only version-specific reads: an integration test fails if any latest-version GET or HEAD occurs after pinning | As described | D4, G-S02 |
| RV-37 | **Scanner task role (shared by clamd + sidecar) and updater role:** the task role can GET the mirror objects and decrypt with the mirror key, and is denied on every document bucket, every document KMS key and `ListBucket`. The updater role can only PutObject to the mirror bucket (`kms:GenerateDataKey` on the mirror key) and is denied on document buckets and keys. The task execution role pulls the image and writes logs but is not usable from the containers | As described | D3, G-S06 |
| RV-21 | CORS preflight with `x-amz-checksum-sha256` (and `If-None-Match` if used) from a real `File` body in Chromium; only `x-amz-version-id` exposed | Allowed for the recipient origin only | G-S07, R16, R17 |
| RV-22 | Scan/verify role cannot read, list or delete in clean; promoter cannot read **untagged** staging versions | 403 | G-S06, D8 |
| RV-23a | Conditional write with a presigned PUT: is `If-None-Match: *` accepted signed and/or unsigned; a bucket policy (`s3:if-none-match` Null=false) rejects a PUT without it (403) | Recorded (UNKNOWN today) | G-S03, R2 |
| RV-23b | Existing current object: a second PUT with the same grant → 412, nothing new stored | 412, version count unchanged | R2, R7 |
| RV-23c | Concurrent PUTs with the same grant (parallel requests) → one 200, the others 412 | As documented | G-S03 |
| RV-23d | **Delete marker / deletion during grant validity:** delete the current version (creating a delete marker), then PUT with the still-valid grant → **succeeds** (documented). This demonstrates the method is **not single-use**, and the cleanup control (no staging deletion before grant expiry) is required | 200 recorded; control verified separately (D02/P01) | R2, R7 |
| RV-23e | Racing delete during a conditional PUT → 409 `ConditionalRequestConflict`; a retry within the TTL succeeds | 409 then 200 | R7 |
| RV-23f | Lifecycle current-version expiry is configured longer than grant TTL + finalize margin (configuration check, no waiting) | Configuration matches | R7 |
| RV-24 | **D8 handoff (CONDITIONAL design):** (a) the promoter can `GetObjectVersion` a staging version only when its tag is `docrelay-scan=clean`; (b) **whether CopyObject evaluates the source version's tags** (UNKNOWN), and whether the COPY tagging directive needs `s3:GetObjectTagging`; (c) a non-copy `PutObject` to clean is denied (`s3:x-amz-copy-source`, incl. a missing header); (d) a copy from an untagged, unrelated or other version is denied; (e) the upload signer and promoter cannot put or delete version tags; (f) the copy returns `ChecksumSHA256` when SHA-256 is requested, and HEAD checksum on the clean version matches; (g) **race:** a worker whose database lease expired attempts to tag after a newer attempt committed. The promoter must refuse because the tag proof id ≠ latest proof; (h) a newer non-clean proof removes the tag before commit, and promotion is refused; (i) ambiguous copy and retry leave a verified single recorded version plus reconcilable orphans | Each denial and refusal recorded; database-side checks are D03 tests | G-S06, G-S08, R4, R6, R15 |
| RV-25 | **KMS responsibilities:** key policies + IAM per identity. Upload signer: `kms:GenerateDataKey` on the staging key only. Scan/verify: `kms:Decrypt` on the staging key. Promote/export (one role): `kms:Decrypt` on staging and clean keys, `kms:GenerateDataKey` on clean and export keys. Download signer: `kms:Decrypt` on the clean key only. Deletion: no KMS. Updater: `kms:GenerateDataKey` on the mirror key only. Scanner task: `kms:Decrypt` on the mirror key only. Admin: key administration only, no data use | Each role works for its own path only | G-S06 |
| RV-26 | **Minimum KMS for checksum retrieval** (general-purpose bucket, SSE-KMS staging key): HEAD `?versionId` with `x-amz-checksum-mode: ENABLED` and GetObjectAttributes (`Checksum`) tried with (1) no KMS permission, (2) `kms:Decrypt` only, (3) `kms:GenerateDataKey` only, (4) both. Expected per the docs: Decrypt alone suffices (GenerateDataKey is a directory-bucket requirement). Also test GetObjectAttributes with versionId with and without `s3:GetObjectVersionAttributes` (the docs disagree). Grant only the minimum that works. The API role is always denied | Minimum combination recorded; keys stay separated (staging, clean, export, backup, mirror) | G-S05, G-S06, R3 |
| RV-27 | Unauthorized key use: a role without the key permission fails PUT/GET/HEAD-checksum; the download signer cannot decrypt staging; a PUT naming another KMS key is denied (`s3:x-amz-server-side-encryption-aws-kms-key-id` condition) | 403 / KMS access denied | G-S06 |
| RV-28 | Bucket Key behaviour: requests reuse the bucket-level key; record the observed delay before a revoked key-policy grant takes effect (documented: cached bucket keys are not re-validated) | Delay recorded; R21 note updated | R21 |
| RV-29 | Encryption and ownership: default bucket encryption = SSE-KMS with the expected key ARN and Bucket Key enabled; HEAD shows it; key owned by the DocRelay account; key rotation enabled | As configured | G-S10 (technical part) |
| RV-30 | KMS request count and cost for a fixed synthetic workload (CloudTrail / billing next day) against the model's 10 % Bucket Key assumption | Recorded; model updated | Cost |
| RV-31 | **Finalize identity boundary:** the API task role and the upload signer cannot GET/HEAD/HEAD-checksum any staging object; the verifier (scan/verify role) can, but only for the session's exact key and version (key and size come from the database, never the caller) | API denied; verifier works | R3, R20, D4 |
| RV-32 | **D4-c/c2 latency and correctness under realistic load:** N concurrent finalizes (incl. the same session with different `Idempotency-Key`s); a scan backlog with verify jobs prioritized; measured job-claim latency (polling vs `LISTEN/NOTIFY`); polling load on PostgreSQL; timeout → `SERVICE_UNAVAILABLE` without consuming the idempotent retry; late results after timeout; stale results from an older attempt rejected; an expired session rejected; **recipient grant or workspace revoked between verification and commit** rejected; **session changed after verification** (e.g. aborted) rejected; idempotent replay returns the stored outcome. **Pass criterion:** API p95 < 500 ms (SAD §15), not only the ≤ 10 s timeout | p95 and p99 recorded; otherwise c1 or an owner-approved exception | D4, NFR-02 |
| RV-33 | D4-c/c1 (only if chosen): verifier endpoint reachable only from the API security group; unauthenticated, replayed (nonce) or expired requests rejected; arbitrary key requests impossible; **plus RV-32's correctness cases** (result binding, stale and expired results, revoked grant or workspace between verification and commit, changed session, concurrent finalizes, idempotent replay) and **the same pass criterion: API p95 < 500 ms** | Rejected / recorded | D4, NFR-02 |
| RV-17 (optional) | GuardDuty Malware Protection for S3 on the staging bucket: the EICAR object returns `THREATS_FOUND` in EventBridge with `versionId`; latency recorded | Recorded | G-S08 (option) |

## 2a. Production scanner benchmark (proposed Fargate configuration; separate authorization)
| Id | Case | Records |
|---|---|---|
| SB-01 | The clamd task as proposed (ADR-017 D3): read-only root, non-root, drop ALL, `nproc`/`nofile` ulimits, bind-mount spool on 20 GiB ephemeral storage, ECR via endpoints | Start-up and cold start (image pull through endpoints), readiness |
| SB-02 | Throughput and latency, x86 vs ARM64, 1 vCPU / 4 GiB and 2 vCPU / 8 GiB, concurrency 1 and 2 | Per-type latency (median/p95 with ≥ 20 samples), CPU, memory |
| SB-03 | Spool usage per type, with realistic **deflated** PDF, DOCX and XLSX at 1/10/25 MB plus synthetic shapes, sampled during scans | The expansion factor k per type; confirms the spool bound |
| SB-04 | Limits: `MaxScanSize` candidates (100M, 150M) against realistic compressed files; confirm no false `Heuristics.Limits.Exceeded` at the allowed size and that oversize streams are still refused (F1) | Verdicts |
| SB-05 | Overload: concurrency above `MaxThreads`; spool near the health-check threshold (F2, F3) | Classification (transient vs permanent), health-check replacement |
| SB-06 | Signature reload under load (`ConcurrentDatabaseReload`) and the stale-signature max-age readiness path | Memory peak, scan errors, release blocked |

## 3. Tiers and acceptance criteria
- **Tier A: baseline provider acceptance.** Mandatory for D1 whatever the upload mechanism:
  RV-01, RV-02, RV-03, RV-07, RV-08, RV-09, RV-10, RV-11, RV-12, RV-13, RV-15, RV-16, RV-19, RV-22, RV-25,
  RV-26, RV-27, RV-29, RV-31.
  (RV-22's promoter/tag part is D8-specific and is evaluated with RV-24 in tier B.)
- **Tier B: mechanism-specific.** Mandatory when that mechanism is selected, or when it is the fallback that
  would actually be used:
  - **Bound PUT (D2):** RV-04, RV-05, RV-06, RV-18, RV-20, RV-21, RV-34.
  - **POST policy (only if selected or needed as the fallback):** RV-14.
  - **Conditional writes (only if the selected design depends on them):** RV-23a–f. Otherwise they are
    tier C.
  - **D4-c:** RV-32 (c2) or RV-33 (c1), plus RV-35 and RV-36.
  - **D8 handoff:** RV-22 (tag-gate part) and RV-24.
  - **D3 ClamAV:** SB-01..SB-06 and RV-37.
  - **GuardDuty (only if selected):** RV-17, plus its consumer design.
- **Tier C: optional enhancements and measurements:** RV-23a–f when not required, RV-28, RV-30, RV-17 when not
  selected.

**Rules:**
- Every non-negotiable security invariant (gates G-S01..G-S09) must **pass** for the architecture actually
  recommended. A failure with a documented alternative is **not** a verified alternative: the alternative must
  run and pass its own tier-B cases.
- Every case records the request kind, the response status, the S3 or KMS error code and the stored version
  count. **No URLs, signatures, credentials or keys appear in the evidence.**
- Evidence classes stay separate:
  - provider documentation;
  - local emulator evidence (SeaweedFS, local Docker ClamAV);
  - remote synthetic evidence (this plan, VERIFIED_REMOTE_SYNTHETIC);
  - production validation (later stories and the security review).
- **Current status:** all original cases (RV-01..RV-23) and all new cases (RV-23a–f, RV-24..RV-37,
  SB-01..SB-06) are **NOT_TESTED / BLOCKED**. Nothing runs without separate owner authorization.

## 4. Cost, stop procedure and cleanup
> **Superseded for planning (2026-12-02):**
> - phase-specific resources and budgets: `storage-remote-validation-resource-budget.md`;
> - case ownership: `storage-remote-validation-matrix.md`;
> - operator procedures: `docs/development/AWS_STORAGE_SANDBOX_RUNBOOK.md`.
>
> The combined "< $10" figure below did not cover a benchmark driver or the application/database harness. It is kept for history. Case ids and definitions in §2–§3 are unchanged and remain authoritative.

- ~~**Estimated maximum cost: < $10.**~~ *(superseded; see the note above. Phase estimates and ceilings are in
  the resource and budget plan.)*
  - **S3:** a few GB for under a day; requests under 20,000; egress under 2 GB (≈ $0.18).
  - **KMS:** 5 keys, prorated hourly for about one day plus the pending-deletion period. Whether keys pending
    deletion are charged is UNKNOWN, so the plan budgets one key-month each, ≤ $5. Requests are cents.
  - **Fargate for SB-01..SB-06** (superseded: about 18.6 task-hours for the full matrix, resource budget §2.2):
    under 10 task-hours at ≤ 2 vCPU / 8 GiB (≈ $1.30), plus three interface
    endpoints for a day (≈ $1).
  - **Not used:** no NAT gateway and no Network Firewall in the sandbox.
  - **GuardDuty (optional):** under 1 GB (≈ $0.13) plus per-object fees.
- **Allowed resources only:**
  - the five buckets (staging, clean, export, probe, mirror), 5 KMS keys, IAM roles and policies for the listed identities;
  - one ECS cluster, task definitions and a CloudWatch log group;
  - one ECR repository holding the pinned ClamAV image;
  - the VPC endpoints for the run.
  - Nothing else.
- **Stop procedure:**
  - An AWS Budget **alerts only** and is **not a hard spending cap**.
  - The operator must watch spend during the run. Optionally, a Budget Action can apply a deny policy at a
    threshold, or an SCP can limit services and Regions to eu-central-1.
  - The run is stopped manually as soon as the cases are complete or any unexpected charge appears.
- **Cleanup:**
  - S3: delete every object version and delete marker in each bucket, abort open multipart uploads, delete
    the buckets.
  - Compute and network: stop tasks, deregister task definitions, delete the cluster, the ECR repository and
    images, the log groups, the VPC endpoints and the IAM roles and policies.
  - KMS: schedule key deletion (7-day minimum waiting period).
  - Disable any GuardDuty malware-protection plan.
  - Verify an empty resource inventory and Cost Explorer the next day. Record the cleanup in the evidence
    file.

## 5. Required owner authorization (none given yet)
1. Approval to create or use a disposable AWS test account (who owns it and how it is billed). Claude must not
   create accounts, enter payment details or accept terms.
2. Approval of the IAM roles and resources, and of the budget alerts. **Superseded (2026-12-02):** the
   per-phase resource lists, alert thresholds and ceilings are in `storage-remote-validation-work-package.md`
   §6.3–§6.4 and runbook §8.1. A budget alerts only and is not a hard cap.
3. Approval to use the D01 test dependencies against a remote provider (they are currently approved for local
   test infrastructure and CI), and to push a pinned ClamAV image to a sandbox ECR repository. **SB-01..SB-06
   only cover the line actually tested.** The approved test image is 1.5.5. Benchmarking the proposed 1.4 LTS
   line needs approval to use a pinned 1.4.x image in the sandbox.
4. Approval of the KMS keys and key policies and the Fargate benchmark resources, per phase. **Superseded
   (2026-12-02):** the earlier < $10 bound is replaced by per-phase ceilings (work package §3, §6.4).
5. Agreement that only synthetic data is used and that credentials are short-lived, held only by the human
   operator's session, and never committed or sent to any third-party tool.

**Blocking production conditions:** without tier A and the tier-B cases of every selected mechanism, the
production provider is not verified, ADR-017
cannot move beyond Proposed for the storage-mechanism parts, and D01's production-provider verification is not
complete.
