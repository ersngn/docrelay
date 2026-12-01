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
- **D01-T03 benchmark:** ClamAV throughput on one vCPU, plus two findings:
  - **F1:** legitimate 25 MB PDF and OOXML files are flagged with the spike's `MaxScanSize 30M`;
  - **F2:** the tmpfs spool caps concurrency;
  - **F3:** overload is reported as a `MaxScanTime` *detection*.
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
  - **Encryption:** SSE-S3 by default. This **departs from SAD §12**, which names KMS. SSE-KMS with Bucket
    Keys vs SSE-S3 is an owner decision (residency checklist item 11).
  - **Requests:** HTTPS-only bucket policy (`aws:SecureTransport`).
  - **Lifecycle:** noncurrent-version and abort-multipart rules.
  - **No Object Lock**, and no WORM without a deletion-impact analysis (D-05).
  - **Conditional on:** the blocking verification set passing (verification plan §3: RV-01..RV-16 and
    RV-18..RV-23; RV-17 optional), and the G-S10 human gate.
- **D2. Upload mechanism: Option A, a checksum-bound presigned PUT.**
  - **Signed values:** exact `Content-Length` (generated by the browser from a `Blob` or `File`) plus
    `x-amz-checksum-sha256`, over the exact staging key.
  - **Grant:** short TTL, HTTPS only, STS-session signer (minimum STS session 900 s; AssumeRole rate quotas
    apply, so "one session per issuance" needs measurement).
  - **Grant headers:** the grant's `headers` map must **not** contain `Content-Length`, which browsers forbid
    setting. The browser derives it from the body; the grant carries `x-amz-checksum-sha256` (and any other
    signed header).
  - **Single-use candidate:** S3 documents conditional writes (`If-None-Match: *` on PutObject), and a bucket
    policy can require them (`s3:if-none-match`). A signed `If-None-Match: *` would make a grant usable once
    and remove replayed staging versions. It is DOCUMENTED and NOT_TESTED (RV-23); also verify the browser
    sends it and CORS allows it.
  - **Fallback B:** a POST policy with **every** field conditioned, run through RV-14.
  - **Fallback C:** mediated upload. This needs an ADR-004 amendment and a contract review.
  - **No contract change for the grant itself:** `UploadGrant` already supports PUT with headers.
- **D3. Scanner: an isolated self-managed ClamAV worker.**
  - **Isolation:** separate task, non-root, read-only root, capabilities dropped, bounded CPU, memory, pids
    and tmpfs; private subnet with no internet route; inbound only from the scan worker.
  - **Signatures:** a separate signature updater or private mirror; max-age readiness; fail closed.
  - **Release line:** 1.4 LTS vs the regular line is an **owner decision**.
  - **Limits:** production limits must be re-sized for findings F1, F2 and F3 (D03).
  - **Network cost:** the isolated design needs interface endpoints for ECR and Logs (≈$56/month, cost model).
    Updater egress restricted to the ClamAV CDN needs an FQDN-filtering proxy or a network firewall (not
    costed), because the CDN has no fixed IPs. Otherwise the updater has general egress but holds no document
    access.
  - **Owner option:** GuardDuty Malware Protection for S3, as a replacement or defence in depth.
    - It is cheaper below about 4,100 base workspaces, including the avoided scanner networking.
    - It carries `versionId` in an at-least-once EventBridge result.
    - It is NOT_TESTED and AWS-only. Tags must never be used as the verdict.
    - **Consuming EventBridge results needs an EventBridge → SQS/Lambda/HTTP target, a queue-like component.
      CLAUDE.md and SAD §09 forbid a broker without an approved ADR**, so choosing GuardDuty needs its own ADR
      for that path.
- **D4. Finalize verification without content read in the API (R3/R20): an OPEN QUESTION, not a plan.**
  - **Constraint:** no candidate has a metadata-only permission. On S3, HEAD needs `s3:GetObject` or
    `GetObjectVersion`, and `GetObjectAttributes` also requires `s3:GetObject` / `s3:GetObjectVersion` plus its
    own attribute permission (DOCUMENTED). A HEAD-only wrapper is not a credential boundary.
  - **Option D4-a (current contract):** the API itself verifies at finalize. It **holds a staging read
    credential**, which breaks SAD §08 ("application signer cannot read unscanned objects") unless that
    credential sits in a separate, narrowly scoped verifier task called synchronously.
  - **Option D4-b (worker-side verification):** finalize records the request; the worker's verifier identity
    resolves the candidate version, checks size and SHA-256, and pins it. **Impacted specs** (all would need
    owner-approved changes):
    - API §5/§7 and FinalizeUpload: `FILE_CHECKSUM_MISMATCH` and API-11's 422/413/409 could no longer be
      returned at finalize;
    - `UploadState` / `@upload_status` (`reserved, finalized, expired, aborted`) has no verifying or
      verification-failed state;
    - `documents.file_objects` (verified `staging_version`, `size_bytes`, `sha256` pinned "at finalize");
    - SAD §08 (API performs the HEAD) and §09 (`UploadFinalized` starts the scan);
    - the client's single finalize would be consumed before verification, removing today's synchronous retry
      within the grant TTL.
  - **Option D4-c:** a separate verifier task (its own role: `GetObjectVersion` on staging only), called
    synchronously by the API through an internal endpoint. It keeps the contract and adds a service-to-service
    call.
  - **Version selection after a replay:** the verifier must pin the version the client reports
    (`storageVersion`) **only after** verifying its size and SHA-256, never the "latest" version. Listing
    versions would need `ListBucketVersions`, which no runtime role should hold (RV-20).
  - **Decision:** the owner chooses D4-a/b/c. D02 must not assume D4-b.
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
- **D8. Worker identity separation.** API and Worker run as separate tasks with separate task roles (a
  requirement, not an option). Inside the worker, the **scan/verify task** (staging read only, no clean read,
  which SAD §08 requires) runs separately from the **promote/export** task and the **lifecycle/deletion**
  task. On ECS one task has one role, so co-locating them would merge the permissions. Untrusted-content
  parsing (type validation, OOXML) runs only in the scan task. If the owner co-locates them, the merged
  permissions are an accepted residual risk.

## Impacted specs and tests (if accepted; no change is made by this ADR)
| Spec / test | Impact |
|---|---|
| SAD §02, §08, §14 | Concrete provider, region and scanner (replacing "candidate" wording); KMS vs SSE-S3 (D1) |
| SAD §08, §09; API spec §5, §7, FinalizeUpload; API-11; `UploadState`/`@upload_status`; `documents.file_objects` | Only if D4-b is chosen (list in D4) |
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
  - **F3:** overload returns `Heuristics.Limits.Exceeded.MaxScanTime FOUND`. Limit hits must be treated as
    retryable scan failures, never as malware verdicts, and must never release a file.

## Compliance implications
Human gates, unchanged:
- cloud DPA acceptance;
- sub-processor review;
- the KVKK transfer mechanism and notification;
- GDPR onward-transfer analysis (DPF appeal C-703/25 P pending);
- customer DPA and terms;
- retention (D-05);
- special categories in identity documents.

Provider certifications are not DocRelay compliance. See the residency review §6 checklist. **No real customer
data before approval.**

## Cost summary (steady state, USD per month, list prices 2026-12-01, taxes excluded; planning hypotheses)
| Profile | 100 workspaces | 1,000 | 10,000 |
|---|---:|---:|---:|
| Low | $116 | $117 | $135 |
| Base | $120 | $156 | $519 |
| High | $278 | $1,301 | $10,915 |

These are S3 Frankfurt figures with self-managed ClamAV, including the isolated scanner networking.
- **At launch:** the self-managed scanner floor (≈$115/month: task, updater and interface endpoints)
  dominates.
- **At scale:** internet egress from downloads and exports dominates.
- **With GuardDuty instead:** the S3 total would be ≈$7 at 100 and ≈$69 at 1,000 base workspaces. This
  excludes the EventBridge consumer, which needs its own ADR.

Full model and sensitivity: `docs/architecture/storage-cost-model.md`.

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
| Lock-in (GuardDuty, S3 features) | Provider port (D7); ClamAV portable; version ids opaque |
| Cost growth from egress | Quotas, export limits, budget alerts; revisit B2 or another provider when evidence exists |

## Required validation
- The blocking set RV-01..RV-16 and RV-18..RV-23 (RV-17 optional) in an approved sandbox.
- Scanner benchmark on the production instance type with limits re-sized for F1, F2 and F3.
- Browser File/Blob bound PUT in Chromium, plus mobile Safari and Chrome (NOT_TESTED).
- Latency from Turkey to Frankfurt (NOT_TESTED).
- Remaining D02/D03/D04 story tests.

## Required human approvals
1. The owner accepts or rejects D1–D7. It is decided **per decision**, and none is accepted by default.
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
- If accepted, D02/D03/D04 build against the S3 adapter behind the provider port, with the bound-PUT grant and
  worker-mediated finalize.
- If RV fails, this ADR is revised before implementation.
- D01 is **not complete** because of this proposal. See `docs/evidence/D01-T03.md` (completion readiness).

## References
See the source table in `docs/architecture/storage-provider-evaluation.md` §2. All sources are official and were
accessed on 2026-12-01.
