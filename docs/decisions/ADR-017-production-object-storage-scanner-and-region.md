# ADR-017: Production object storage, malware scanner and data region (D01-T03)

- **Status:** **Proposed** (2026-12-01). Not accepted. It approves no provider, scanner, region, DPA, transfer,
  dependency, account or spend.
- **Date:** 2026-12-01
- **Owner:** product/engineering owner. Security review and counsel review are required (human gates).
- **Story:** D01 (Private storage ve dosya taraması spike), task **D01-T03** (Provider/region ADR ve maliyet notu)
- **Relates to SAD register entries (no standalone files exist for these):**
  - ADR-004 (private storage + version-pinned scan; mediated-upload fallback);
  - ADR-007 (provider abstraction + adapter contract tests);
  - ADR-010 (single approved data region candidate).
- **Open decisions informed, not closed:**
  - D-01: cloud, region, transfers, launch countries;
  - D-02: storage version pinning, content-length enforcement, AV benchmark;
  - D-05: retention, lifecycle, backups;
  - D-07: quotas and abuse limits;
  - D-09: load profile and HA budget.
- **Inputs:**
  - `docs/architecture/storage-provider-evaluation.md` (matrices, gates, scoring, R1–R22, diagrams);
  - `docs/architecture/storage-cost-model.md` and `scripts/storage_cost_model.py`;
  - `docs/architecture/storage-provider-verification-plan.md`;
  - `docs/architecture/storage-remote-validation-work-package.md` (proposal, not started);
  - `docs/compliance/STORAGE_RESIDENCY_AND_TRANSFER_REVIEW.md`;
  - `docs/evidence/D01-T01.md`, `D01-T02.md`, `D01-T03.md`.

## Context
- **Product:** DocRelay is a sector-agnostic, multi-tenant B2B document collection SaaS for Turkey and global
  markets, with one codebase. Recipients upload without an account, through scoped grants.
- **Architecture requirements:**
  - private object storage (SAD §08);
  - exact-version pinning before scan and download;
  - an application signer that cannot read unscanned objects;
  - provider-enforced or mediated upload bounds (25,000,000 bytes);
  - SHA-256 integrity;
  - an isolated scanner that fails closed;
  - one approved data region before real customer data (ADR-010, D-01).
- **D01-T01 and D01-T02** proved the pipeline locally against SeaweedFS 4.56, ClamAV 1.5.5 and real Chromium
  (838 backend tests at `3c8f657`, 370 of them in the spike). They also recorded provider limitations
  R1–R22.
- **SeaweedFS is a test emulator only.** Its results are not evidence for a production provider.

## Problem
Which production storage provider, upload and download mechanism, scanner architecture and data region should
DocRelay adopt? The choice must keep every non-negotiable security property, keep launch cost low, and stay
portable. What must still be verified, and who must approve, before real customer data?

## Non-negotiable requirements
Gates G-S01..G-S10, as defined in the evaluation §4:
- **G-S01** private storage;
- **G-S02** immutable object identity;
- **G-S03** replay and overwrite safety;
- **G-S04** upload size enforcement;
- **G-S05** SHA-256 integrity;
- **G-S06** least privilege;
- **G-S07** browser and grant security;
- **G-S08** scan and release safety;
- **G-S09** retention and deletion;
- **G-S10** residency and compliance.

Canonical values are unchanged:
- 25,000,000-byte file limit;
- upload grant ≤ 15 minutes;
- download grant 1–5 minutes;
- RPO ≤ 24 h / RTO ≤ 8 h;
- scan p95 < 120 s (targets, not measurements).

## Existing local evidence (summary)
- **VERIFIED_LOCAL (SeaweedFS):**
  - version pinning, replay and overwrite safety;
  - bound PUT exact length (25,000,001 rejected with the checksum isolated) and SHA-256 binding;
  - POST range;
  - IAM, prefixes and CORS gaps (R16–R20);
  - expiry and tampering;
  - real-ClamAV fail-closed behaviour.
- **D01-T03 benchmark:** local Docker on Apple M2, using **tmpfs and a pids limit, which Fargate does not
  offer**. It measured ClamAV throughput on one vCPU and found three issues:
  - **F1:** legitimate 25 MB PDF and OOXML files are flagged with the spike's `MaxScanSize 30M`;
  - **F2:** the tmpfs spool caps concurrency;
  - **F3:** overload is reported as a `MaxScanTime` *detection*.

  These are local characterizations, not proof of production compatibility (D3).
- **Remote provider tests:** none (**BLOCKED**, no approved sandbox).

## Options considered
| Provider | Gate outcome | Score | Classification |
|---|---|---:|---|
| Amazon S3 (eu-central-1) | 0 FAIL; G-S04/05/06/07/08 CONDITIONAL; G-S10 human | 73 | **Proposed primary (conditional)** |
| Azure Blob (Germany West Central) | G-S04 FAIL for direct upload (no size binding; block staging); G-S05 CONDITIONAL (server-side SHA-256 only) | 68 | Fallback **only** with an ADR-004/ADR-007 amendment |
| Backblaze B2 | Many UNKNOWN (no POST; SHA-256 and HEAD by version undocumented; coarse keys) | 52 | Insufficient evidence |
| Wasabi | G-S07 FAIL as documented: CORS not manageable or drift-checkable through the S3 API (console only), default `ACAO: *` | — | Rejected under the current architecture (also 90-day and 1 TB minimum billing) |
| Cloudflare R2 | G-S02/G-S03 FAIL for version pinning. A write-once key (`If-None-Match: *` → 412) is allowed by SAD §08 in principle, but R2 also lacks version recovery and noncurrent lifecycle, has no `versionId` in events, and size/SHA-256 binding is UNKNOWN | — | Rejected under the current architecture. Revisit only with an immutable-key design ADR and remote tests |
| SeaweedFS self-hosted | Operational burden; R10 internal ports; R18–R20 | — | Reference only |

Upload mechanisms: (A) checksum-bound presigned PUT; (B) fully conditioned POST policy; (C) mediated upload.
Scanner options:
- isolated self-managed ClamAV;
- GuardDuty Malware Protection for S3;
- Defender for Storage (Azure only).

## Proposed decisions (each requires owner approval)
- **D1. Primary storage candidate: Amazon S3, eu-central-1 (Frankfurt), S3 Standard.**
  - **Buckets:** separate staging (quarantine prefix or bucket), clean and export buckets.
  - **Bucket settings:** versioning on, Block Public Access on (account and bucket), ACLs disabled.
  - **Encryption (proposed baseline, consistent with SAD §12): SSE-KMS with S3 Bucket Keys.**
    - **Keys:** one customer-managed key per trust boundary (staging, clean, export, backup account). The key
      policy and IAM split is in the verification plan (RV-25..RV-30).
    - **Bucket Key behaviour (DOCUMENTED):** subsequent requests using a cached bucket-level key "do not
      result in AWS KMS API requests or validate access against the AWS KMS key policy". **Revoking KMS
      key-policy access is therefore not immediate**; S3/IAM denies still apply immediately. This goes with
      R21 and is measured by RV-28.
    - **Bucket Key encryption context:** it becomes the bucket ARN, so key policies must not rely on the
      object ARN.
    - **KMS quota:** the shared Frankfurt symmetric quota is listed at 20,000 requests/s or higher (the AWS page
      has an inconsistent table and prose; to be verified in Service Quotas).
    - **SSE-S3** would be a deviation from SAD §12 and is only an owner option. It costs about $5/month less
      at 1,000 base workspaces (cost model §7).
  - **Requests:** HTTPS-only bucket policy (`aws:SecureTransport`).
  - **Lifecycle:** noncurrent-version and abort-multipart rules.
  - **No Object Lock**, and no WORM without a deletion-impact analysis (D-05).
  - **Conditional on:** the tier-A baseline cases and the tier-B cases of every selected mechanism passing
    (verification plan §3), and the G-S10 human gate.
- **D2. Upload mechanism: Option A, a checksum-bound presigned PUT.**
  - **Signed values:** exact `Content-Length` (generated by the browser from a `Blob` or `File`) plus
    `x-amz-checksum-sha256`, over the exact staging key.
  - **Grant:** short TTL, HTTPS only, STS-session signer (minimum STS session 900 s; AssumeRole rate quotas
    apply, so "one session per issuance" needs measurement).
  - **Grant headers:** the grant's `headers` map must **not** contain `Content-Length`, which browsers forbid
    setting. The browser derives it from the body; the grant carries `x-amz-checksum-sha256` (and any other
    signed header).
  - **Conditional writes (optional enhancement, NOT single-use):** S3 documents `If-None-Match: *` on
    PutObject, enforceable by bucket policy (`s3:if-none-match`).
    - **What it does:** it prevents overwriting an **existing current object**. In a versioned bucket it
      checks the current version only, and a write still **succeeds** when there is no current version or the
      current version is a delete marker. Concurrent writers: the first to finish wins and the others get
      412. A delete racing the write gives 409 `ConditionalRequestConflict` (retryable).
    - **What it does not do:** it is **not** a single-use guarantee. Deletion or lifecycle expiry during the
      grant's validity reopens the key.
    - **Content integrity** is still carried by the checksum binding, exact-version pinning and one-time
      finalize, which do not depend on this header.
    - **Status:** DOCUMENTED, NOT_TESTED (RV-23a–f; presigned-header behaviour UNKNOWN). The handling rules
      are in the evaluation §5a.
  - **Fallback B:** a POST policy with **every** field conditioned, run through RV-14.
  - **Fallback C:** mediated upload. This needs an ADR-004 amendment and a contract review.
  - **No contract change for the grant itself:** `UploadGrant` already supports PUT with headers.
- **D3. Scanner: an isolated self-managed ClamAV worker, on ECS Fargate (proposed deployment target).**
  - **Fargate compatibility (DOCUMENTED, CR-T03-01):**
    - Fargate does **not** support `tmpfs`, `devices`, `sharedMemorySize`, `privileged`, `ipcMode`,
      `maxSwap` or `swappiness`.
    - Capabilities: `drop` accepts `ALL`; `add` accepts only `SYS_PTRACE`.
    - There is **no pids-limit parameter**; `ulimits` are supported (e.g. `nofile`, `nproc`).
    - `readonlyRootFilesystem` and a non-root `user` are supported.
    - Writable paths come from **bind-mount volumes on the task's ephemeral storage**: AES-256 encrypted with
      an AWS-owned key, or a customer-managed key configured at cluster level; 20–200 GiB; shared by all
      containers in the task. **No per-volume size limit exists.**
    - The local benchmark's Docker tmpfs, pids limit and `no-new-privileges` therefore **do not carry over**;
      the local results do not prove production compatibility.
  - **Proposed Fargate task: clamd plus a signature-sync sidecar (CR-T03-09).**
    - **The credential boundary is the task, not the container.** The ECS **task role** is granted to
      **all containers in the task** (DOCUMENTED, `RegisterTaskDefinition.taskRoleArn`), so clamd and the
      sidecar share it; there is no per-container role.
    - **Task role:** `s3:GetObject` on the **dedicated signature-mirror bucket** (no document data; encrypted
      with the mirror key) only, and
      `kms:Decrypt` on the dedicated **mirror KMS key** only. The sidecar fetches known file names (`main`,
      `daily`, `bytecode`), so `s3:ListBucket` is not granted.
    - **The task has no access to** any document bucket, any document KMS key (staging, clean, export,
      backup) or the database.
    - **Task execution role** (used by the ECS agent, not available to containers, DOCUMENTED): ECR image pull
      and CloudWatch Logs only.
    - **Mirror encryption:** SSE-KMS with a dedicated mirror key (+$1/month), consistent with the SSE-KMS
      baseline and with no exposure of document keys. The updater role holds `kms:GenerateDataKey` on that key
      and `s3:PutObject` on the mirror prefix. SSE-S3 for the mirror would be an owner option, since the
      content is public signatures.
    - **Signature sync:** a sidecar container in the **same task** copies signed CVD files from the mirror
      (through the S3 gateway endpoint) into the shared bind mount and triggers `RELOAD`. clamd verifies the
      CVD signatures.
    - **Not possible:** sharing a volume between separate Fargate tasks would need EFS, a new service, so it
      is not proposed.
    - Resources: 1 vCPU / 4 GiB (2 vCPU / 8 GiB if measured); x86 or ARM64 decided by benchmark SB-02.
    - Hardening: `user` non-root, `readonlyRootFilesystem: true`, `capabilities.drop: ["ALL"]`, no adds,
      `initProcessEnabled: true`, `ulimits` `nproc` and `nofile` set (`nproc` is per UID, so it is defence in
      depth only), `pidMode` task.
    - Writable bind mounts (no image content is writable): `/var/lib/clamav-spool` (clamd
      `TemporaryDirectory`), `/run/clamav`, `/var/log/clamav` and a signature directory.
    - Logs go to stdout; no customer data appears in them.
  - **Spool capacity is enforced, not assumed from the volume size:**
    1. **Concurrency:** clamd `MaxThreads` equals the worker-side per-task semaphore, which equals vCPU
       count; `MaxQueue` is small.
    2. **Per-stream bounds:** `StreamMaxLength` (30M) per stream, plus `MaxScanSize` / `MaxFileSize` /
       `MaxRecursion` / `MaxFiles` per scan.
    3. **Planned spool bound (a hypothesis to test in SB-03/SB-05, not a proven filesystem quota; Fargate
       cannot quota a bind mount):**
       `(MaxThreads + MaxQueue) × StreamMaxLength + MaxThreads × MaxScanSize`.
       - Queued connections may already be spooling, and extraction is bounded by `MaxScanSize`, not by a
         multiple of the stream.
       - Example: (2 + 4) × 30 MB + 2 × 100 MB ≈ 380 MB, far below the 20 GiB default.
       - The synthetic observation (≈2× per stream) is a sanity check only; SB-03 and SB-05 measure the
         real values.
       - **Aggregate limit:** clamd's `MaxThreads`/`MaxQueue` enforce the per-task limit whatever the number
         of scan/verify tasks. Workers reach clamd tasks through service discovery (ECS Service Connect or
         Cloud Map), to be chosen in D03.
    4. **Free-space health check:** a container health check fails when spool free space drops below a
       threshold, so ECS replaces the task.
    5. **Clean start:** the entrypoint empties the spool directory at start, and `LeaveTemporaryFiles` is
       `no`.
  - **Failure handling:**
    - **Crash or OOM:** the task is replaced on fresh ephemeral storage. Whether storage is wiped at task stop
      is UNKNOWN, so the design does not rely on it: it is encrypted and per task. In-flight scans surface as
      connection errors, which count as transient failures.
    - **Resource exhaustion:** fails closed. Fargate memory is a hard task limit.
  - **Network:**
    - awsvpc security group: inbound 3310 only from the scan/verify task's security group; no public IP.
    - Egress only to the ECR (`api`, `dkr`) and Logs interface endpoints and the S3 gateway endpoint. That
      endpoint's policy is limited to the ECR layer bucket (`prod-eu-central-1-starport-layer-bucket`) and the
      signature-mirror prefix. **No general egress.**
  - **Scan outcome classes (proposal for D03; every class except `clean` blocks release; the existing enums
    are reused, no schema change):**

    | Class | Examples | `scan_attempts.result` / `file_objects.status` | Handling |
    |---|---|---|---|
    | Confirmed malware | Signature detection (not `Heuristics.Limits.*`) | `infected` / `quarantined` | Terminal; no manual release |
    | Permanent scan-limit violation | `Heuristics.Limits.Exceeded.MaxScanSize` / `MaxFileSize` / `MaxRecursion` / `MaxFiles`, or encrypted content. **Operational definition:** the same result again on **one confirmation retry at concurrency 1** with the approved limits | `invalid` / `scan_failed` (internal `scan_attempts.error_code` only, e.g. `SCAN_LIMIT_EXCEEDED`; not a new public error code) | Terminal after the confirmation retry; recipient asked for a new upload |
    | Transient overload | `MaxScanTime` under load (F3), spool write errors (F2), connection reset, queue full | `error` | Bounded retry (for example 3 attempts with backoff and jitter, at lower concurrency), then `scan_failed` |
    | Scanner failure | Unavailable, malformed reply, signatures older than the maximum age, engine version mismatch | `error` | Bounded retry; release stays blocked; alert |
  - **Production-instance benchmark plan:** SB-01..SB-06 in the verification plan. It runs on the proposed
    Fargate task and storage configuration, only with separate authorization.
  - **Signatures:** a separate signature updater or private mirror; max-age readiness; fail closed.
  - **Release line:** the **currently supported LTS line** is the proposed direction: 1.4 LTS (latest 1.4.7;
    EOL 2027-08-15; signature access until 2028-08-15), verified on docs.clamav.net and GitHub releases on
    2026-12-01. 1.5 is a regular release (EOL is 1.7 + 4 months). This selects no dependency: production use,
    the image digest and any upgrade need owner approval. The test-only 1.5.5 approval is unchanged.
  - **Limits:** production limits must be re-sized for findings F1, F2 and F3 (D03).
  - **Network cost:**
    - The isolated design needs interface endpoints for ECR and Logs: ≈$56/month including the updater's
      public IPv4.
    - **Updater egress options** (cost model §7). The ClamAV CDN has no fixed IPs, so security groups alone
      cannot restrict it.

      | Option | What it gives | Cost |
      |---|---|---|
      | Public IPv4 | Port 443 to anywhere | Included |
      | Self-managed FQDN proxy task | Domain allow-list. **Proposed baseline**; its image is a new dependency | +≈$10/month |
      | NAT gateway | Port 443 to anywhere | ≈$38/month |
      | AWS Network Firewall | Managed domain filtering | ≈$289/month per endpoint |
    - **Common to every option:** the updater holds no document permissions, and ClamAV verifies the CVD
      signatures.
  - **Owner option:** GuardDuty Malware Protection for S3, as a replacement or defence in depth.
    - Expanded-estimate break-even (both sides with their required infrastructure, cost model §7):
      - base profile: about **1,650–11,800 workspaces**, depending on the updater egress option (≈2,000 with
        the FQDN proxy baseline);
      - low profile: about 13,500–97,900;
      - high profile: about 300–1,150.

      Networking is charged on both sides: the D8 tasks' ECR/Logs endpoints and the consumer's SQS endpoint
      on the GuardDuty side.
    - **It is not a viable production choice** while its own conditions are unresolved: the EventBridge
      consumer ADR, RV-17, and verdict handling.
    - It carries `versionId` in an at-least-once EventBridge result.
    - It is NOT_TESTED and AWS-only. Tags must never be used as the verdict.
    - **Consuming EventBridge results needs an EventBridge → SQS/Lambda/HTTP target, a queue-like component.
      CLAUDE.md and SAD §09 forbid a broker without an approved ADR**, so choosing GuardDuty needs its own ADR
      for that path.
- **D4. Finalize verification without content read in the API (R3/R20). Open; no option is accepted.**
  - **Constraint:** no candidate has a metadata-only permission. On S3, HEAD needs `s3:GetObject` or
    `GetObjectVersion`, and `GetObjectAttributes` also requires `s3:GetObject` / `s3:GetObjectVersion`
    (DOCUMENTED). A wrapper exposing only HEAD is **not** an IAM boundary when its credential can GET content.
  - **Invariant for every option:** the ordinary API host and the upload signer never hold a staging read
    credential.
  - The three options differ by **where** the staging-read credential lives and **when** the client learns the
    result:

    | | D4-a | D4-b | D4-c |
    |---|---|---|---|
    | Who reads staging metadata | The API process itself | A worker identity | A worker identity, separately credentialed |
    | When the result is known | Synchronously, inside FinalizeUpload | **After** FinalizeUpload returns | Synchronously, **before** FinalizeUpload returns |
    | Credential in the API host | **Yes, so it breaks the invariant** | No | No |
    | Public contract and schema | Unchanged | **Changed** (see below) | Public contract unchanged. **c2 needs a small Documents-owned schema addition** to hold the verification result (for example `verified_version` and `verification_status` on `documents.upload_sessions`; a proposal, not made here). c1 returns the result over RPC and needs none |
    | Status | Rejected under SAD §08; listed only for completeness | Alternative with contract changes | **Preferred proposed candidate** (to be evaluated) |

  - **D4-a:** the API calls HEAD (checksum mode) with its own staging-read credential. It is simple, but the
    API could read unscanned bytes, which contradicts SAD §08.
  - **D4-b (asynchronous):** finalize records the request and returns; a worker verifies, pins and scans
    later. **Impacted specs:**
    - FinalizeUpload errors: `FILE_CHECKSUM_MISMATCH` and API-11's 422/413/409 can no longer be returned at
      finalize;
    - `UploadState` / `@upload_status` (`reserved, finalized, expired, aborted`) gains no verifying or
      verification-failed state;
    - `documents.file_objects` requires a verified `staging_version`, `size_bytes` and `sha256` "at
      finalize";
    - SAD §08 (the API does the HEAD) and §09 (`UploadFinalized` starts the scan);
    - retry: the client's single finalize is consumed before verification, so today's synchronous retry
      within the grant TTL is lost.
  - **D4-c (synchronous, separately credentialed). Two variants, neither accepted:**
    - **c2, job-mediated synchronous wait (no new host, preferred to evaluate first):**
      1. FinalizeUpload authorizes the workspace and the upload session.
      2. In a short transaction it inserts a durable `VerifyUpload` job carrying **identifiers only**:
         upload session id and client-reported version id. It commits; no transaction stays open.
      3. The scan/verify task (D8 identity) claims the job through the existing PostgreSQL job runtime
         (ADR-016 fencing). It reads the upload session itself in a scoped worker transaction, so the staging
         key, expected size and SHA-256 come from the database, never from the caller. It then performs one
         HEAD with checksum mode on **that exact key and version**.
      4. It writes a metadata-only result: verified / size mismatch / checksum mismatch / version missing /
         unavailable, plus the version id. The result is stored in a **Documents-owned** location (schema
         addition above). The API's FinalizeUpload handler (also Documents) reads it there, never from
         `messaging.jobs` internals (module boundary).
      5. The API waits on the job result for a bounded time (for example ≤ 10 s, using short polls with no
         open transaction).
         - On success it pins the version and finalizes in one transaction.
         - On a mismatch it returns **existing** FinalizeUpload codes only: `FILE_CHECKSUM_MISMATCH` (checksum),
           `DOMAIN_VALIDATION_FAILED` (size), `STATE_CONFLICT` (version missing or session not finalizable).
           No new status or code is introduced. Concurrent finalizes with different `Idempotency-Key`s are
           guarded by the session's one-finalize state and `version` (D02 test).
         - On timeout or unavailability it returns a retryable 503. The request carries an `Idempotency-Key`,
           so a replay continues the same job and never starts a second finalize.
       Costs and risks:
       - Finalize latency depends on job-claim latency, so verify jobs need their own queue or priority,
         separate from scans.
       - Long waits hold an HTTP request but no database transaction.
       - No new internal network surface or service authentication is needed.
    - **c1, internal verifier endpoint (separate deployable host from the same codebase):** the API calls an
      internal-only endpoint in a verifier host with its own task role (`GetObjectVersion` on staging only).
      - **Network:** private network; security group allows only the API.
      - **Authentication:** mTLS, or HMAC-signed requests carrying the session id, client version id, nonce and
        expiry. HMAC replay protection needs a nonce store (or a strict expiry plus idempotent verification).
      - **Lookup:** the verifier still loads the key, size and SHA-256 from the database, so it cannot verify
        arbitrary keys or URLs, and returns metadata only.
      - **Failure handling:** timeout of a few seconds, at most one internal retry, then a retryable 503 with
        the same idempotency semantics.
      - **Cost and ADR impact:** a third runtime host. It is not a business microservice (no domain
        ownership), but it is a new deployable unit, with about $21/month for 2 tasks (cost model) and a new
        internal authentication mechanism that needs an ADR amendment (ADR-001/ADR-012 host layout).
    - **Common rules for both variants:**
      - no database transaction is held across the provider call or the internal wait;
      - no bearer grant, URL, credential or document byte is written to job payloads or logs;
      - **one pinning rule:** if the client supplies `storageVersion` (optional in `UploadFinalize`), the
        verifier pins that exact version only after its size and SHA-256 match. If it is absent, for example
        after a 412 or a lost PUT response, then **subject to the chosen discovery option** (the table
        below), the verifier HEADs the **current version of the session's exact key** and pins it only if its
        size and SHA-256 match. Under option (iii) finalize without `storageVersion` is rejected instead. No version is ever pinned unverified, and no
        listing is used (RV-20, RV-34);
      - no runtime role holds `ListBucketVersions`.
  - **Two read paths with different permissions (CR-T03-07; S3, DOCUMENTED unless marked):**

    | Path | When | Request | IAM action | KMS (SSE-KMS, general-purpose bucket) |
    |---|---|---|---|---|
    | Version-specific verification | The client supplied `storageVersion` | `HEAD ?versionId=<v>` with `x-amz-checksum-mode: ENABLED` | `s3:GetObjectVersion` (DOCUMENTED for GET; INFERRED for HEAD, RV-35) | `kms:Decrypt` on the staging key (DOCUMENTED for checksum mode) |
    | Current-version discovery | `storageVersion` absent (optional in `UploadFinalize`), e.g. after a 412 or a lost PUT response | `HEAD` without versionId | **`s3:GetObject`** (DOCUMENTED). It also allows GET of the current content | `kms:Decrypt` on the staging key |

    - **Discovery options (owner decision; none selected):**
      - **(i) Recommended:** grant the scan/verify role `s3:GetObject` on the staging prefix in addition to
        `s3:GetObjectVersion`. This creates no new capability class, because that role already reads unscanned
        staging bytes by version. IAM cannot restrict it to HEAD, so "discovery only; every later read is
        version-specific" is a code rule with a test (RV-36), not an IAM guarantee.
      - **(ii)** A separate discovery role assumed by the same task. It adds no real boundary, because the same
        process holds both.
      - **(iii)** No discovery: the client must always send `storageVersion`, and after a lost response it
        re-PUTs without the conditional header to obtain a version. Making an optional field effectively
        required is a **contract change** and needs an owner decision.
      - **(iv)** Record the version from S3 event notifications. That needs an event consumer, which is
        broker-like and needs an ADR.
    - **Version validity:**
      - reject missing, empty, `null` (pre-versioning) and non-concrete version identifiers;
      - reject a current version that is a delete marker (HEAD 404 with `x-amz-delete-marker`) or a specified
        version that is a delete marker (405);
      - after a version is pinned, **every** read (scan, copy, download) is version-specific, and no
        latest-version read is allowed.
    - **Neither path is ever available** to the ordinary API host or the upload signer.
  - **Result binding and finalize commit (applies to both D4-c variants; in c1 the result arrives over RPC
    instead of from the job record, and the c1 verifier role gets `s3:GetObject` only if discovery option (i)
    is chosen):**
    - **Each verification result is bound to:**
      - `workspace_id` and `upload_session_id`;
      - the expected declaration (size, SHA-256) as read from the session;
      - the concrete candidate version id;
      - the observed size and SHA-256;
      - the verify job id and its attempt fence (ADR-016);
      - an expiry, no later than the session's `expires_at`.
    - **Commit steps:** the API first re-authorizes the recipient grant and workspace. Then, in **one short
      transaction** (RLS scope, row lock on the session):
      1. check that the session is still `reserved`, not expired, and at the same `version`;
      2. check that the result belongs to the **latest** verify attempt and matches the current declaration
         and candidate version;
      3. pin the version, set `finalized`, insert `file_objects` and enqueue the scan job atomically.
    - **Rejections:**
      - a stale attempt's result, a session changed since verification, or an expired session (`UPLOAD_EXPIRED`)
        is rejected;
      - concurrent finalizes: one wins on the row lock and `version`; the others replay its idempotent outcome
        or get `OPERATION_IN_PROGRESS` / `STATE_CONFLICT`.
    - **Timeout and late results:**
      - the wait bound (for example ≤ 10 s) is a **timeout**, not a latency target;
      - on timeout the API returns `SERVICE_UNAVAILABLE` (retryable). That transient response is **not**
        stored as the final idempotent outcome, so a retry is not consumed;
      - the job continues, and a late verified result stays usable only while it is bound to the current
        session state and is unexpired;
      - an `unavailable` result is terminal for that attempt only, and the next finalize starts a new attempt;
      - no transient failure is cached beyond its attempt.
    - **Schema:** the public contract is unchanged. The binding needs the Documents-owned verification-result
      addition already noted (a proposal, not made here).
  - **Latency (SAD §15: API p95 < 500 ms, file transfer excluded):**
    - c2's finalize latency = job-claim latency + HEAD + polling. With polling-based claims it is likely to
      **exceed 500 ms**, unless verify jobs get a dedicated queue and a low-latency wake-up (for example
      PostgreSQL `LISTEN/NOTIFY`, which adds no new infrastructure but is unmeasured).
    - **RV-32** measures it under realistic load.
    - **If the target cannot be met:** the owner decides between D4-c/c1 (synchronous RPC, conditional
      fallback) and an explicitly approved finalize-latency exception. A timeout bound does not replace the
      latency target.
  - **Decision:** the owner chooses. D02 must not assume any option. D4-c (c2 first) is the proposed direction
    for evaluation, subject to the trust-boundary review and the latency check in the verification plan.
- **D5. Download: an exact-version signed GET.**
  - **Grant:** 1–5 minutes, `attachment` and `no-store` overrides.
  - **Where mediated or proxied:** strict revocation (R21), `nosniff` (R11) and previews (D04).
- **D6. Region strategy A: a single EU region (Frankfurt) for the database, documents, scanner, backups and
  logs.**
  - **Backup copy:** in the same Region, in a separate account.
  - **Not proposed:** a separate Turkey deployment (strategy B), because no AWS or Azure region exists in
    Türkiye and a Turkish provider was not evaluated; and multi-region replication.
  - **Legal gate:** the TR→EU transfer mechanism (KVKK Art. 9 standard contracts with 5-business-day
    notification) is a counsel decision.
- **D7. Portability (ADR-007).** A provider-neutral port inside the Documents module.
  - **Port operations:** `CreateUploadGrant`, `VerifyCandidateVersion`, `ReadPinnedVersion`,
    `PromoteVerifiedClean`, `CreateDownloadGrant`, `DeleteExactVersion`, `GetCapabilities`.
  - **Error classes:** safe, not provider codes.
  - **Kept inside Infrastructure:** provider SDK types and version-id formats. Version ids are stored as opaque
    text (`staging_version` / `clean_version`) and are **not portable between providers**.
  - **Migration:** copy, re-hash, record new (key, version) pairs, keep the old store until verification, then
    delete precisely. If a migration needs provider references in the schema, that is a separate data-model
    proposal.
- **D8. Separate least-privilege runtime identities (proposed, subject to the handoff design below).**
  - **Deployment units:** the scan/verify, promote/export and lifecycle tasks are the **existing Worker host
    artifact** (same codebase and image), deployed as separate ECS services partitioned by job type, each with
    its own task role. They are **not** new hosts, so no ADR-012 host-layout amendment is needed. D4-c/c1 would
    add a new HTTP-serving entrypoint and does need one.
  - **Identities:**
    - API and Worker run as separate tasks with separate task roles; this is required.
    - The worker side is split into a **scan/verify task**, a **promote/export task** (one role; export
      writes go only to the export bucket) and a **lifecycle/deletion task**.
      - **Scan/verify task:** staging `GetObjectVersion`, plus `s3:GetObject` only if discovery option (i)
        is chosen; `Put`/`DeleteObjectVersionTagging` on staging; no clean access.
    - The **clamd task** (D3) has no document-bucket, document-key or database permissions. Its task role,
      shared by clamd and the sync sidecar, can only read the signature mirror.
    - On ECS each task has exactly one role, so co-locating these identities would merge their permissions.
  - **Scan-to-promotion handoff: CONDITIONAL candidate design, not verified security (CR-T03-08).**
    - **Authority:** the **authoritative verdict is the database scan proof**. An S3 tag is only an
      access-control signal. Promotion must be bound to an authenticated, current, exact-version scan proof
      and the verified SHA-256.
    - **Proposed controls:**

      | Threat | Proposed control | Evidence status |
      |---|---|---|
      | Promoting bytes other than those scanned | Server-side `CopyObject` from the **pinned `staging_version`** read from the database, with `x-amz-tagging-directive: REPLACE` and no tags on clean copies, so no source-tag read is needed; afterwards the clean copy's SHA-256 (copy result `ChecksumSHA256` or HEAD checksum mode on the clean version) must equal the pinned `sha256` | Copy permissions DOCUMENTED (source `s3:GetObjectVersion` with versionId; destination `s3:PutObject`); returning SHA-256 when requested is INFERRED (RV-24) |
      | Copying an unscanned or unrelated version | Promoter IAM: `s3:GetObjectVersion` on staging only with `s3:ExistingObjectTag/docrelay-scan = clean` (the key is supported on `GetObjectVersion`, DOCUMENTED). Plus a database check that the pinned version is the one with the current clean proof | **Whether CopyObject evaluates the source version's tags is UNKNOWN** (RV-24) |
      | Using ordinary `PutObject` instead of approved promotion | Deny `s3:PutObject` on clean unless `s3:x-amz-copy-source` matches the staging bucket's workspace prefixes, following AWS's documented copy-only example. The deny applies to the clean bucket. Export ZIPs are written to the separate export bucket by the same promote/export role, under its export-bucket permissions only | Example DOCUMENTED; the deny when the header is absent is INFERRED (RV-24) |
      | Tag writes after a worker lost its database lease (a database fence does **not** fence S3) | Tag only **after** the fenced proof commit succeeds, carrying the committed proof id (`docrelay-scan-proof=<id>`). The promoter requires the tag's proof id to equal the **latest** proof id in the database. A stale worker cannot commit, so it has no proof id to tag with | Design only; the race test is in RV-24 |
      | Stale or replayed scan attempts | The promote job accepts only the latest attempt (`attempt_no` and fence) for that `file_object`, result `clean`, while the file is still `pending_scan`. Older proofs are ignored | Design only (D03 tests) |
      | Database proof and tags diverge | The database wins. A newer non-clean proof removes the tag (`DeleteObjectVersionTagging`) **before** committing; a reconciliation sweep compares tags with proofs; release depends only on database state | Design only |
      | Failed tag update | The scan job's tag step is retried idempotently; the promote job waits; nothing is released | Design only |
      | Ambiguous copy outcome or retries | Deterministic clean key per `file_object`; the version id returned by the copy is recorded only after the digest check; extra versions are orphans for reconciliation (R6, R15) | Design only |
      | Forged database scan result (shared database role) | **Candidates, not selected:** (a) KMS-signed proof (scan role `kms:Sign`, promoter `kms:Verify` on an asymmetric key); (b) dedicated database permissions or a role for scan results (a role and schema change). Owner decision | R4 stays **open** |
      | Tag mutation by other identities | Only the scan role may put or delete tags on staging versions (`PutObjectVersionTagging`/`DeleteObjectVersionTagging`); the upload signer and promoter are denied; grants never sign `x-amz-tagging` (RV-18). `s3:ExistingObjectTag` is not supported for PUT/DELETE object authorization (DOCUMENTED), so it gates reads only | Partly DOCUMENTED |

    - **Status:** until RV-24's cases pass, and an R4 mitigation is chosen or its absence accepted, the
      handoff is **CONDITIONAL**. R4, R6 and R15 stay open.
  - **Tested assumptions needed:** RV-22, RV-24 (incl. the negative and race cases) and RV-35..RV-37, all
    NOT_TESTED. D03 owns the database-side tests (latest-attempt, stale proof, divergence, retry).
  - **Residual risk if the owner co-locates the identities:** untrusted-content handling would run with
    clean read and delete rights, which contradicts SAD §08 ("no broad clean read" for the scanner).

## Impacted specs and tests (if accepted; no change is made by this ADR)
| Spec / test | Impact |
|---|---|
| SAD §02, §08, §14 | Concrete provider, region and scanner (replacing "candidate" wording); KMS vs SSE-S3 (D1) |
| SAD §08, §09; API spec §5, §7, FinalizeUpload; API-11; `UploadState`/`@upload_status`; `documents.file_objects` | Only if D4-b is chosen (list in D4) |
| SAD §08 text "API → staging: verify HEAD" | **D4-c as well:** the HEAD moves to a worker identity (c2) or a verifier host (c1); the SAD wording would need an owner-approved update |
| `documents.upload_sessions` | D4-c/c2 only: a Documents-owned verification-result addition (proposal) |
| API spec §5 `UploadGrant` | None for the grant shape; the documentation should state that `headers` never includes `Content-Length` |
| `acceptance_test_matrix.csv` API-10, API-11 | Unchanged; run later in D02/D03/D04 against the chosen provider |
| SAD §09 / CLAUDE.md "no broker" | Affected only if GuardDuty with an EventBridge consumer is chosen (separate ADR) |
| D02, D03, D04, P01 story tests | Use this ADR's verification results; acceptance criteria unchanged |
| `tests/DocRelay.Spikes.StorageScanner` | Unchanged (test-only, SeaweedFS) |

## Security implications
- Every risk from R1 to R22 stays **open** until its verification (cross-reference in the evaluation §9).
- **R16:** the storage host must be a separate site from the application, and clients always use
  `credentials: 'omit'`. S3 returns `Access-Control-Allow-Credentials: true` for non-wildcard origins.
- **R17/R18/R19** become controllable on S3 (documented): no CORS means 403, `ListAllMyBuckets` can be denied,
  and malformed principals are rejected. They are still not remote-verified.
- **R22 may not reproduce on S3**, because AWS requires every POST field to be conditioned. This is
  NOT_TESTED, so R22 stays open.
- **New:** D03 must resolve three findings before release:
  - **F1:** scanner false positives at the allowed size with `MaxScanSize 30M`. 100M was tested on synthetic
    PDF-like and stored-OOXML shapes only (20 samples, ARM). Real deflated PDF and OOXML can expand further,
    and higher limits increase exposure to decompression bombs (R12). Limits must be re-validated with
    realistic compressed files;
  - **F2:** the spool capacity caps concurrency. The observed need is about 2× per stream (spooled stream plus
    extracted members), more than `StreamMaxLength` alone;
  - **F3:** overload returns `Heuristics.Limits.Exceeded.MaxScanTime FOUND`. `MaxScanTime` under load, spool
    errors and connection errors are **transient** (bounded retry). Size, recursion, file-count and encryption
    limits follow the permanent-violation rule in D3. No limit hit is a malware verdict, and none ever releases
    a file.

## Compliance implications
Human gates, unchanged:
- cloud DPA acceptance;
- sub-processor review;
- the KVKK transfer mechanism and notification;
- GDPR onward-transfer analysis (DPF appeal C-703/25 P pending);
- customer DPA and terms;
- retention (D-05);
- special categories in identity documents.

**Two different transfer questions** (residency review §3a):
- **Turkey → EU** under KVKK Art. 9: Turkish controllers' data stored in Frankfurt.
- **EU → Turkey or other third countries** under GDPR Chapter V: EU customers' data accessed or processed
  from Turkey, for example by DocRelay staff or support, or by US sub-processors.

Frankfurt residency does **not** by itself make either transfer lawful.

Provider certifications are not DocRelay compliance. See the residency review §6 checklist. **No real customer
data before approval.**

## Cost summary (steady state, USD per month, Frankfurt list prices 2026-12-01, taxes excluded; planning hypotheses)
| Profile | Workspaces | Reference estimate (S3 + ClamAV) | **Expanded security estimate (S3 + ClamAV)** | Expanded security estimate (S3 + GuardDuty) |
|---|---:|---:|---:|---:|
| Low | 100 / 1,000 / 10,000 | $116 / $118 / $142 | **$166 / $168 / $192** | $109 / $115 / $170 |
| Base | 100 / 1,000 / 10,000 | $120 / $156 / $519 | **$169 / $206 / $570** | $116 / $178 / $798 |
| High | 100 / 1,000 / 10,000 | $278 / $1,301 / $10,915 | **$328 / $1,352 / $10,979** | $257 / $1,588 / $14,127 |

- **Reference estimate:** storage and requests, egress, the ClamAV task, the updater and the isolated
  scanner networking.
- **Expanded security architecture estimate:** the reference estimate plus SSE-KMS with Bucket Keys (4 document keys + 1 signature-mirror key), the D8 task
  identities, D4-c variant c2, a restricted updater egress (FQDN proxy), the signature mirror, monitoring,
  inventory-based reconciliation and restore-drill requests.
- **Unpriced** items are listed in the cost model and are never set to zero.
- **GuardDuty** figures include the consumer (SQS, endpoint, alarms) and the D8 tasks' endpoints, with
  object tagging disabled. They are **not** a viable production choice while the consumer ADR, RV-17 and
  verdict handling are unresolved.
- **Variant costs:**
  - D4-c variant c1 (verifier host) adds ≈$21;
  - Network Firewall instead of the proxy adds ≈$278;
  - SSE-S3 would save ≈$5 at 1,000 base workspaces.

Full model: `docs/architecture/storage-cost-model.md`.

## Operational implications
- **Scanner capacity:** autoscaled tasks with a floor of 1 (2 in the high profile); peak sizing in the cost
  model.
- **Alerts:**
  - scan queue lag and oldest pending scan (target < 5 min, SAD §15);
  - signature age;
  - scanner timeout and error rates;
  - S3 503 SlowDown;
  - orphan count;
  - monthly cost.
- **Process:**
  - quarterly restore rehearsal (database plus object versions, deletion ledger);
  - IaC with OIDC deploy roles;
  - bucket configuration drift checks (CORS, policy, versioning, BPA).

## Risks and mitigations
| Risk | Mitigation |
|---|---|
| Bound PUT length not enforced by S3 | RV-04 decides; fallback B, then C |
| US provider and transfer law change (DPF) | SCCs + TIA prepared; region in the EU; counsel review |
| ClamAV false positives, limits or overload (F1/F2/F3) | Re-size limits; benchmark on production instance types (D03) |
| Scanner freshness or CDN rate limits | Private mirror; max-age readiness; fail closed |
| Fargate cannot reproduce the local tmpfs/pids/no-new-privileges hardening | Bounded spool by concurrency × stream limits + free-space health check; non-root, read-only root, `drop ALL`, `nproc` ulimit; production benchmark SB-01..06 |
| Bucket Keys skip key-policy checks for cached keys (revocation delay) | Short grant TTLs; documented with R21; revocation drill in RV-28 |
| Conditional writes misread as single-use | Not relied on; checksum binding + pinning + one-time finalize; no staging deletion before grant expiry (evaluation §5a) |
| Lock-in (GuardDuty, S3 features) | Provider port (D7); ClamAV portable; version ids opaque |
| Cost growth from egress | Quotas, export limits, budget alerts; revisit B2 or another provider when evidence exists |

## Required validation
- Verification plan §3: tier A (baseline) plus the tier-B cases of every selected mechanism:
  - KMS: RV-25, RV-26, RV-27 and RV-29 in tier A; RV-28 and RV-30 are tier C measurements;
  - the finalize boundary: RV-31, plus RV-32 or RV-33;
  - the scanner production benchmark: SB-01..SB-06.
  Every case needs an approved sandbox.
- Scanner benchmark on the production instance type with limits re-sized for F1, F2 and F3.
- Browser File/Blob bound PUT in Chromium, plus mobile Safari and Chrome (NOT_TESTED).
- Latency from Turkey to Frankfurt (NOT_TESTED).
- Remaining D02/D03/D04 story tests.

## Required human approvals
1. The owner accepts, amends or rejects **each of D1–D8 separately**. None is accepted by default or by this
   ADR. Directions proposed for evaluation (recommendations only, not decisions):

   | Decision | Proposed direction (conditional) | Condition before it could be accepted |
   |---|---|---|
   | D1 | Amazon S3 Standard, Frankfurt | Baseline remote verification (plan §3) passes |
   | D2 | Checksum-bound presigned PUT | Provider enforcement (RV-04/05/06), extra-header rejection (RV-18), version selection (RV-20, RV-34) and browser File/Blob verification (RV-21) pass |
   | D3 | Isolated ClamAV on a **supported LTS line** (1.4 as of 2026-12-01), subject to dependency and benchmark approval | Fargate-compatible design (D3 deployment) and production-instance benchmark |
   | D4 | Evaluate D4-c/c2 first; D4-c/c1 stays a conditional fallback | Discovery option chosen (D4 table); result binding verified; **RV-32 shows API p95 < 500 ms**, or the owner chooses c1 or an explicit latency exception; incremental cost accepted |
   | D5 | Exact-version signed GET; mediated download where strict revocation or safe preview requires it | D04 design |
   | D6 | Single EU region (candidate only) | Counsel and owner approval of transfers and DPAs |
   | D7 | Provider-neutral Documents adapter within the existing module boundaries | Owner review |
   | D8 | Separate least-privilege identities and a verified promotion handoff | Handoff (CONDITIONAL) verified by RV-22/RV-24; R4 mitigation chosen or its absence accepted |
2. Authorization of the remote sandbox (verification plan §5).
3. Counsel and owner on region, transfers and DPAs (residency review §6).
4. The ClamAV production release line and any new production dependency (for example AWSSDK.S3 in
   Infrastructure); dependency approval stays separate from this ADR.
5. A security review before the first production environment.

## Conditions for reconsideration
- RV-04, RV-05 or RV-07 fail on S3.
- A Türkiye region becomes available from an eligible provider, or counsel requires in-country storage.
- R2 adds object versioning with version-specific reads.
- B2 or Wasabi document SHA-256 validation, POST conditions and least-privilege policies.
- Measured usage diverges from the model by more than 2×.
- The DPF is invalidated.

## Consequences
- Nothing is decided by this ADR. If the owner later accepts some or all of D1–D8, D02/D03/D04 build against
  those accepted decisions only.
  - The finalize mechanism (D4-a/b/c) stays **open** until the owner chooses. D4-b would require approved
    contract and schema changes first.
- If RV fails, this ADR is revised before implementation.
- D01 is **not complete** because of this proposal. See `docs/evidence/D01-T03.md` (completion readiness).

## References
See the source table in `docs/architecture/storage-provider-evaluation.md` §2. All sources are official and were
accessed on 2026-12-01.
