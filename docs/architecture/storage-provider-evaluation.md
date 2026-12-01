# Production object storage and malware scanning: provider evaluation (D01-T03)

**Status:** research input to **ADR-017 (Proposed)**. Nothing here is an accepted decision, a provisioned
resource or a legal approval. **Research date:** 2026-12-01. **Base:** `main` at `3c8f657`.

Related documents:
- `docs/decisions/ADR-017-production-object-storage-scanner-and-region.md`: the proposal.
- `docs/architecture/storage-cost-model.md` and `scripts/storage_cost_model.py`: cost.
- `docs/architecture/storage-provider-verification-plan.md`: remote contract tests (not run).
- `docs/compliance/STORAGE_RESIDENCY_AND_TRANSFER_REVIEW.md`: residency and legal questions.
- `docs/evidence/D01-T01.md`, `docs/evidence/D01-T02.md`, `docs/evidence/D01-T03.md`: evidence.

## 1. Evidence classes
| Class | Meaning |
|---|---|
| VERIFIED_LOCAL | Executed in this repository (SeaweedFS 4.56 / ClamAV 1.5.5 / Chromium), D01-T01..T03 |
| VERIFIED_REMOTE_SYNTHETIC | Executed against the real provider with synthetic data. **No such test was run** (no approved sandbox) |
| DOCUMENTED_BY_PROVIDER | Stated in the provider's official documentation or price list; **not executed** |
| INFERRED | Derived from documented facts; not stated directly |
| ASSUMPTION | A planning input chosen by us |
| UNKNOWN | No reliable source found |
| NOT_TESTED / BLOCKED | Not executed / cannot be executed without an approval |
| HUMAN_APPROVAL_REQUIRED | Owner, security, counsel or finance must decide |

SeaweedFS results are **not** transferred to any other provider. A documented PASS is not a remote PASS.

## 2. Sources (accessed 2026-12-01; all official)
Collected by five research passes (AWS; Cloudflare; Backblaze and Wasabi; Microsoft; KVKK/EU/ClamAV) restricted to official domains, plus direct Price List API reads. Short ids
are used in the tables below.

| Id | Source | URL |
|---|---|---|
| AWS-VER | S3 User Guide: Versioning; How S3 Versioning works | https://docs.aws.amazon.com/AmazonS3/latest/userguide/Versioning.html ; https://docs.aws.amazon.com/AmazonS3/latest/userguide/versioning-workflows.html |
| AWS-PRE | Download and upload objects with presigned URLs (expiry, temporary credentials, `s3:signatureAge`, auditing) | https://docs.aws.amazon.com/AmazonS3/latest/userguide/using-presigned-url.html |
| AWS-SIG | SigV4 query-parameter authentication (sign `host` and all `x-amz-*` headers) | https://docs.aws.amazon.com/AmazonS3/latest/API/sigv4-query-string-auth.html |
| AWS-CHK | Checking object integrity for uploads (SHA-256, `BadDigest`, multipart composite only) | https://docs.aws.amazon.com/AmazonS3/latest/userguide/checking-object-integrity-upload.html |
| AWS-POST | POST policy (every form field must appear in the conditions); POST Object | https://docs.aws.amazon.com/AmazonS3/latest/API/sigv4-HTTPPOSTConstructPolicy.html ; https://docs.aws.amazon.com/AmazonS3/latest/API/RESTObjectPOST.html |
| AWS-HEAD | HeadObject permissions (`s3:GetObject`; no HEAD-only action); GetObject (`s3:GetObjectVersion`) | https://docs.aws.amazon.com/AmazonS3/latest/API/API_HeadObject.html ; https://docs.aws.amazon.com/AmazonS3/latest/API/API_GetObject.html |
| AWS-DEL | DeleteObject (`s3:DeleteObject`, `s3:DeleteObjectVersion`); ListBuckets (`s3:ListAllMyBuckets`) | https://docs.aws.amazon.com/AmazonS3/latest/API/API_DeleteObject.html ; https://docs.aws.amazon.com/AmazonS3/latest/API/API_ListBuckets.html |
| AWS-BPA | Block Public Access; Object Ownership (bucket owner enforced default) | https://docs.aws.amazon.com/AmazonS3/latest/userguide/access-control-block-public-access.html ; https://docs.aws.amazon.com/AmazonS3/latest/userguide/about-object-ownership.html |
| AWS-CORS | CORS troubleshooting (no configuration → 403 preflight); common response headers (ACAC) | https://docs.aws.amazon.com/AmazonS3/latest/userguide/cors-troubleshooting.html ; https://docs.aws.amazon.com/AmazonS3/latest/API/RESTCommonResponseHeaders.html |
| AWS-ENC | Default encryption FAQ; S3 Bucket Keys; KMS pricing | https://docs.aws.amazon.com/AmazonS3/latest/userguide/default-encryption-faq.html ; https://docs.aws.amazon.com/AmazonS3/latest/userguide/bucket-key.html ; https://aws.amazon.com/kms/pricing/ |
| AWS-LC | Lifecycle rules (noncurrent expiration, abort multipart); Object Lock | https://docs.aws.amazon.com/AmazonS3/latest/userguide/intro-lifecycle-rules.html ; https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-lock-managing.html |
| AWS-REG | AWS Regions; Istanbul Local Zone (2026-05-20); European Sovereign Cloud | https://docs.aws.amazon.com/global-infrastructure/latest/regions/aws-regions.html ; https://aws.amazon.com/about-aws/whats-new/2026/05/aws-local-zones-istanbul-turkiye/ ; https://aws.amazon.com/blogs/aws/opening-the-aws-european-sovereign-cloud/ |
| AWS-PRICE | AWS Price List API, eu-central-1: AmazonS3 (published 2026-11-29), AWSDataTransfer (2026-11-19), AmazonGuardDuty (2026-10-30), AmazonECS/Fargate (2026-11-25); S3 pricing page (binary GB) | https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/{service}/current/eu-central-1/index.json ; https://aws.amazon.com/s3/pricing/ |
| AWS-GD | GuardDuty Malware Protection for S3: how it works, EventBridge result (with `versionId`, at-least-once), quotas | https://docs.aws.amazon.com/guardduty/latest/ug/how-malware-protection-for-s3-gdu-works.html ; https://docs.aws.amazon.com/guardduty/latest/ug/monitor-with-eventbridge-s3-malware-protection.html ; https://docs.aws.amazon.com/guardduty/latest/ug/malware-protection-s3-quotas-guardduty.html |
| AWS-DPA | AWS DPA; sub-processors; Data Privacy FAQ (content not moved outside chosen Region); ISO / SOC FAQs | https://d1.awsstatic.com/legal/aws-dpa/aws-dpa.pdf ; https://aws.amazon.com/compliance/sub-processors/ ; https://aws.amazon.com/compliance/data-privacy-faq/ ; https://aws.amazon.com/compliance/iso-27001-faqs/ ; https://aws.amazon.com/compliance/soc-faqs/ |
| AWS-SDK | SDK data-integrity defaults (`WHEN_SUPPORTED`) | https://docs.aws.amazon.com/sdkref/latest/guide/feature-dataintegrity.html |
| R2-API | R2 S3 API compatibility (page modified 2026-11-10); release notes; changelog | https://developers.cloudflare.com/r2/api/s3/api/ ; https://developers.cloudflare.com/r2/platform/release-notes/ |
| R2-DOC | R2 presigned URLs; API tokens; temporary credentials; CORS; data location; bucket locks; lifecycle; pricing; DPA v6.3; subprocessors | https://developers.cloudflare.com/r2/api/s3/presigned-urls/ ; https://developers.cloudflare.com/r2/api/tokens/ ; https://developers.cloudflare.com/r2/api/s3/temporary-credentials/ ; https://developers.cloudflare.com/r2/buckets/cors/ ; https://developers.cloudflare.com/r2/reference/data-location/ ; https://developers.cloudflare.com/r2/buckets/bucket-locks/ ; https://developers.cloudflare.com/r2/pricing/ ; https://www.cloudflare.com/gdpr/subprocessors/ |
| B2-DOC | B2 S3-compatible API (unsupported features incl. POST); bucket versions; GetObject/DeleteObject; application keys; data regions; lifecycle; pricing; DPA; subprocessors | https://www.backblaze.com/docs/cloud-storage-s3-compatible-api ; https://www.backblaze.com/docs/cloud-storage-s3-compatible-api-bucket-versions ; https://www.backblaze.com/apidocs/s3-get-object ; https://www.backblaze.com/docs/cloud-storage-application-keys ; https://www.backblaze.com/docs/cloud-storage-data-regions ; https://www.backblaze.com/cloud-storage/pricing ; https://www.backblaze.com/company/dpa.html ; https://www.backblaze.com/company/policy/subprocessors |
| WAS-DOC | Wasabi pricing FAQ (90-day minimum, 1 TB minimum, egress policy); additional checksums; IAM/STS; CORS support; regions; DPA processing statement; event notifications | https://wasabi.com/pricing/faq ; https://docs.wasabi.com/docs/additional-checksums ; https://docs.wasabi.com/apidocs/iam-and-sts-support ; https://docs.wasabi.com/apidocs/bucket-cors-support-with-the-wasabi-s3-api ; https://wasabi.com/company/storage-regions ; https://docs.wasabi.com/docs/why-does-the-data-processing-contract-state-that-data-will-be-processed-in-the-united-states-of-america-when-we-store-the-data-in-an-eu-data-center ; https://docs.wasabi.com/docs/event-notifications-bucket |
| AZ-DOC | Blob versioning; service and user-delegation SAS (incl. `srh`, sv 2026-04-06); Put Blob / Put Block / Put Block List; conditional headers; built-in roles; ABAC; shared key prevention; CORS; immutable storage; lifecycle; regions list; Retail Prices API | https://learn.microsoft.com/en-us/azure/storage/blobs/versioning-overview ; https://learn.microsoft.com/en-us/rest/api/storageservices/create-user-delegation-sas ; https://learn.microsoft.com/en-us/rest/api/storageservices/put-block-list ; https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/storage ; https://learn.microsoft.com/en-us/azure/storage/common/shared-key-authorization-prevent ; https://learn.microsoft.com/en-us/rest/api/storageservices/cross-origin-resource-sharing--cors--support-for-the-azure-storage-services ; https://learn.microsoft.com/en-us/azure/reliability/regions-list ; https://prices.azure.com/api/retail/prices |
| AZ-DEF | Defender for Storage malware scanning (index tags "aren't tamper-resistant"; same-region scanning; pricing) | https://learn.microsoft.com/en-us/azure/defender-for-cloud/introduction-malware-scanning ; https://learn.microsoft.com/en-us/azure/defender-for-cloud/on-upload-malware-scanning ; https://azure.microsoft.com/pricing/details/defender-for-cloud/ |
| AZ-DPA | Microsoft DPA; EU Data Boundary; breach notice | https://www.microsoft.com/licensing/docs/view/Microsoft-Products-and-Services-Data-Protection-Addendum-DPA ; https://learn.microsoft.com/en-us/privacy/eudb/eu-data-boundary-learn |
| CLAM | ClamAV EOL/LTS policy; freshclam FAQ (rate limits); private mirror (cvdupdate); clamd protocol (unauthenticated TCP); Docker; clamd.conf sample | https://docs.clamav.net/faq/faq-eol.html ; https://docs.clamav.net/faq/faq-freshclam.html ; https://docs.clamav.net/appendix/CvdPrivateMirror.html ; https://docs.clamav.net/manual/Usage/ClamdProtocol.html ; https://docs.clamav.net/manual/Installing/Docker.html ; https://raw.githubusercontent.com/Cisco-Talos/clamav/main/etc/clamd.conf.sample |

Every provider price used in the cost model is listed with its source in `docs/architecture/storage-cost-model.md`. All AWS figures (S3, egress, GuardDuty and Fargate) were reproduced independently from the Price List API.

## 3. Capability matrix (production candidates)
| Capability | Amazon S3 (eu-central-1) | Azure Blob (Germany West Central) | Cloudflare R2 (EU jurisdiction) | Backblaze B2 (EU Central) | Wasabi (EU) |
|---|---|---|---|---|---|
| Concrete object version ids | **Yes**: opaque, S3-generated; versioning can only be suspended once enabled (DOCUMENTED, AWS-VER) | **Yes**: timestamp-form id in `x-ms-version-id`; previous versions immutable (DOCUMENTED, AZ-DOC) | **No**: `PutBucketVersioning` unimplemented; no `versionId` on GET/HEAD/DELETE (DOCUMENTED, R2-API) | **Yes**: always versioned; GET/DELETE `versionId` (DOCUMENTED); HEAD `versionId` UNKNOWN | **Yes**: GET/DELETE by version (DOCUMENTED); HEAD by version UNKNOWN |
| Exact-version read and delete | GET/HEAD/DELETE with `versionId` (DOCUMENTED) | `?versionid=`; deleting a version needs `deleteBlobVersion/action` (DOCUMENTED) | Only `If-Match: <ETag>` (fails if changed; cannot read an older version) | Documented for GET/DELETE | Documented for GET/DELETE |
| No overwrite of a finalized key | Every PUT creates a new version; pinned version unchanged (DOCUMENTED). Conditional writes `If-None-Match: *` / `If-Match` on PutObject, enforceable by bucket policy (`s3:if-none-match`) (DOCUMENTED, https://docs.aws.amazon.com/AmazonS3/latest/userguide/conditional-writes.html); NOT_TESTED | SAS `c` + `If-None-Match: *` on Put Blob / Put Block List; Put Block unconditional (DOCUMENTED) | `If-None-Match: *` → 412 (DOCUMENTED); bucket locks | Versions retained (DOCUMENTED); conditional writes UNKNOWN | Versions retained; conditional writes UNKNOWN |
| Presigned upload size binding | **POST** `content-length-range` (DOCUMENTED, AWS-POST). **PUT** signed `Content-Length` enforcement **UNKNOWN** (not stated) | **None** in SAS; block staging bypasses single-request limits (INFERRED, AZ-DOC); `srh` header pinning UNKNOWN | Not documented (UNKNOWN); no POST | No POST (DOCUMENTED); PUT binding UNKNOWN | POST support contradictory (DOCUMENTED, conflicting); PUT UNKNOWN |
| SHA-256 checksum validated by provider | **Yes**: `x-amz-checksum-sha256`, mismatch → `BadDigest`; HEAD returns with `x-amz-checksum-mode`; multipart SHA-256 composite only (DOCUMENTED, AWS-CHK); presigned binding **NOT_TESTED** | **No SHA-256**: MD5 / CRC64 only; Put Block List MD5 not validated (DOCUMENTED / INFERRED) | Accepts SHA-256 on PutObject (DOCUMENTED); validation and HEAD return UNKNOWN | UNKNOWN for `x-amz-checksum-sha256` (native SHA-1) | Additional SHA-256 for single objects < 96 MB (DOCUMENTED); header name UNKNOWN |
| Action-level least privilege | IAM actions incl. separate `DeleteObjectVersion`, `ListAllMyBuckets`, `PutBucketVersioning`, `PutLifecycleConfiguration`; invalid principal → `MalformedPolicy` (DOCUMENTED) | RBAC data actions + ABAC (`blobs:path`, `versionId`); Contributor lacks version delete; shared key can be disabled (DOCUMENTED) | Tokens: Admin/Object R&W/RO, bucket-scoped; temp credentials with actions/prefixes (docs conflict) | Capabilities with bucket + `namePrefix`; `writeFiles` can add delete markers (DOCUMENTED) | AWS-style IAM subset ("actions not listed are not supported") |
| HEAD without GET | **No**: HEAD needs `s3:GetObject` / `GetObjectVersion`; `GetObjectAttributes` also requires them (DOCUMENTED, https://docs.aws.amazon.com/AmazonS3/latest/API/API_GetObjectAttributes.html) | **No**: `blobs/read` (DOCUMENTED) | Object read tokens read and list | **No**: both need `readFiles` | UNKNOWN (AWS-style → likely no) |
| Public access prevention | Block Public Access at org/account/bucket; ACLs disabled by default (DOCUMENTED) | Anonymous access prohibited by default; `$web` always public (DOCUMENTED) | Private by default; r2.dev must be disabled (DOCUMENTED) | Private buckets (DOCUMENTED) | Private by default (DOCUMENTED) |
| CORS without configuration | Preflight 403 (DOCUMENTED) | Disabled by default; no CORS headers (DOCUMENTED) | Browser uploads fail without policy (DOCUMENTED) | S3 CORS API (DOCUMENTED) | **Returns `Access-Control-Allow-Origin: *`**; S3 CORS API unsupported, console only (DOCUMENTED) |
| `Access-Control-Allow-Credentials` | `true` when the allowed origin is not `*` (DOCUMENTED) → R16 applies | `true` when rule is not `*` (DOCUMENTED) → R16 applies | UNKNOWN | UNKNOWN | UNKNOWN |
| Lifecycle (noncurrent cleanup) | Noncurrent expiration, abort multipart (DOCUMENTED) | Previous-version delete by age (DOCUMENTED) | No noncurrent rules (DOCUMENTED) | `daysFromHidingToDeleting` ≥ 1 day (DOCUMENTED) | UNKNOWN for noncurrent rules |
| Encryption at rest | SSE-S3 default; SSE-KMS + Bucket Keys (DOCUMENTED) | Microsoft-managed default; CMK in Key Vault (DOCUMENTED) | Provider-managed (not researched in detail) | SSE-B2 / SSE-C; no KMS (DOCUMENTED) | AES-256 always; no KMS (DOCUMENTED) |
| Upload event with version id | EventBridge / S3 events; GuardDuty result carries `versionId` (DOCUMENTED) | Event Grid; Defender result version linkage UNKNOWN | Queues, **no versionId** (DOCUMENTED) | Webhooks (DOCUMENTED) | **AWS SNS only** (DOCUMENTED) |
| Managed malware scanning | GuardDuty Malware Protection for S3 (DOCUMENTED) | Defender for Storage (DOCUMENTED) | None for stored objects (UNKNOWN / none found) | None | None |
| EU regions; Turkey | Frankfurt, Milan (opt-in) and others; **no Türkiye Region**; Istanbul Local Zone (S3 One Zone-IA only) | Germany West Central and others; **no Türkiye region listed** | EU jurisdiction guarantees storage location (DOCUMENTED); processing scope UNKNOWN | EU Central (Amsterdam), one region per account | Amsterdam, Frankfurt, Paris, Milan, London; no Türkiye |
| .NET | First-party AWSSDK.S3 (already in the spike) | First-party Azure.Storage.Blobs (different adapter) | AWSSDK.S3 with payload signing disabled | AWSSDK.S3 compatible | AWSSDK.S3 compatible |

## 4. Mandatory security gates (before any score)
PASS here means **documented by the provider**; no gate is VERIFIED_REMOTE_SYNTHETIC. A documented PASS keeps
the requirement **NOT_TESTED** until the verification plan runs.

| Gate | Amazon S3 | Azure Blob | Cloudflare R2 | Backblaze B2 | Wasabi | SeaweedFS (self-hosted reference) |
|---|---|---|---|---|---|---|
| G-S01 Private storage | PASS (doc) / NOT_TESTED | PASS (doc) / NOT_TESTED | PASS (doc) | PASS (doc) | PASS (doc) | CONDITIONAL (R10 internal ports must be network-isolated) |
| G-S02 Immutable identity | PASS (doc) / NOT_TESTED | PASS (doc) / NOT_TESTED | **FAIL** under ADR-004 version pinning | CONDITIONAL (HEAD by version UNKNOWN) | CONDITIONAL (HEAD by version UNKNOWN) | PASS (VERIFIED_LOCAL) |
| G-S03 Replay / overwrite | PASS (doc) / NOT_TESTED | PASS (doc) / NOT_TESTED | FAIL for version pinning (alternative design needed) | CONDITIONAL | CONDITIONAL | PASS (VERIFIED_LOCAL) |
| G-S04 Size enforcement | **CONDITIONAL**: POST range documented; signed PUT length UNKNOWN; must be remote-tested | **FAIL** for direct upload (no size binding; block bypass) → mediated or post-upload rejection (ADR change) | UNKNOWN | UNKNOWN (no POST) | UNKNOWN | PASS (VERIFIED_LOCAL, bound PUT and POST) |
| G-S05 SHA-256 integrity | CONDITIONAL: documented `BadDigest`; presigned binding NOT_TESTED | CONDITIONAL: no SHA-256 at the provider; server-side SHA-256 of the pinned version (as in ADR-017 D4); bytes are stored before rejection | UNKNOWN | UNKNOWN | CONDITIONAL (< 96 MB single object) | PASS (VERIFIED_LOCAL) |
| G-S06 Least privilege | CONDITIONAL: action-level IAM documented; **R20** (HEAD = GET) needs the finalize design in §7 | CONDITIONAL: same R20; version delete only via Owner/custom role | CONDITIONAL (coarse long-lived tokens) | CONDITIONAL (coarse; delete markers by `writeFiles`) | UNKNOWN | CONDITIONAL (R18, R19, R20 VERIFIED_LOCAL gaps) |
| G-S07 Browser and grant security | CONDITIONAL: ACAC `true` for non-`*` origins → R16 mitigation (separate site, `credentials: 'omit'`); no CORS → 403 (documented; R17 stays open until RV-10) | CONDITIONAL (same R16) | UNKNOWN | UNKNOWN | **FAIL** as documented: CORS configuration not manageable or drift-checkable through the S3 API (console only; to be re-checked against Wasabi's CORS page), default `ACAO: *` | CONDITIONAL (R16, R17 VERIFIED_LOCAL) |
| G-S08 Scan and release | Architecture (ClamAV worker) CONDITIONAL; GuardDuty alternative NOT_TESTED | Same; Defender tags "not tamper-resistant" | Self-hosted only | Self-hosted only | Self-hosted only | ClamAV VERIFIED_LOCAL (with the findings in §8) |
| G-S09 Retention and deletion | PASS (doc) / NOT_TESTED | PASS (doc) / NOT_TESTED | CONDITIONAL (no version rules) | PASS (doc) | CONDITIONAL (90-day billing minimum on deletes) | Operator-built |
| G-S10 Residency and compliance | **HUMAN_GATE** | **HUMAN_GATE** | HUMAN_GATE | HUMAN_GATE (DPA states transfers outside the EEA) | HUMAN_GATE (DPA: may process from the US) | HUMAN_GATE (operator-run) |
| **Eligible under the current architecture?** | **Conditionally**: 0 FAIL, 5 CONDITIONAL (G-S04..G-S08), 1 HUMAN_GATE | **Only with an ADR change** (G-S04 FAIL under direct upload) | **No** (version pinning; see the R2 note below) | Insufficient evidence | **No** as documented (CORS), plus insufficient evidence | Reference only (not a managed production option) |

**R2 note:** SAD §08 accepts "version pinning/conditional writes". R2's `If-None-Match: *` (412) would allow a write-once-key design. R2 is still rejected **under the current architecture**: no object versioning or version recovery, no noncurrent lifecycle, no `versionId` in events, size/SHA-256 binding UNKNOWN, and a design change would be needed (immutable keys, ADR).

## 5. Upload and download mechanisms
| Option | Exact declared size | Mandatory SHA-256 | Field/header surface | Browser | Evidence | Status |
|---|---|---|---|---|---|---|
| **A. Checksum-bound presigned PUT** | Signed `Content-Length` (browser generates it from a `Blob`/typed-array body; the client never sets it) | Signed `x-amz-checksum-sha256`, sent by the client exactly as granted | Unsigned `x-amz-*` rejected | Real Chromium bound PUT accepted with a typed-array body; File/Blob **NOT_TESTED** | VERIFIED_LOCAL (SeaweedFS, incl. exact 25,000,001 rejection); S3 **NOT_TESTED** (length enforcement UNKNOWN) | **Preferred proposed candidate**, conditional on S3 remote verification |
| B. Conditioned POST policy | Range only (`content-length-range`), not the declared size | Possible as a pinned condition (`x-amz-checksum-sha256`) on S3 (DOCUMENTED) | On S3 every field must appear in the conditions (DOCUMENTED): **R22 may not reproduce on S3**; NOT_TESTED | Multipart form | VERIFIED_LOCAL on SeaweedFS with the R22 gap (`tagging` not constrainable) | **Experimental fallback** only if A fails remotely |
| C. Mediated upload (SAD §08 fallback) | Enforced by the gateway while streaming | Computed incrementally while streaming | API surface only | Normal API request | Not built | Fallback if neither A nor B holds; needs API/worker capacity (streaming, request limits, rate limits, temp quarantine) and an **ADR-004 amendment plus a contract review** (`UploadGrant.url` would point to the API) |

Download: an **exact-version signed GET** (1–5 minute lifetime, `attachment`, `no-store` overrides) is the
proposed default, as today. **R11:** `nosniff` cannot be set by S3 response overrides. **R21:** an issued URL
stays usable until it expires. A **mediated download** (or an isolated download origin behind a proxy) is
required wherever strict revocation or `nosniff` is mandatory (D04). Previews stay on an isolated origin; no
active content runs on the application origin.

## 6. Scanner options
| | Self-managed ClamAV worker (proposed) | GuardDuty Malware Protection for S3 | Defender for Storage |
|---|---|---|---|
| Licence | GPLv2, used over a socket (no linking) | Commercial service | Commercial service |
| Exact bytes | Worker streams the **pinned version** (INSTREAM), VERIFIED_LOCAL | Scans each new object version; EventBridge result includes `versionId` and `eTag`, **at-least-once** (DOCUMENTED) | Triggered by BlobCreated; version linkage UNKNOWN |
| Verdict authenticity | Created by our adapter, persisted (D03, R4) | Consume EventBridge, **not object tags** (tags writable by anyone with `PutObjectTagging`) | Index tags "aren't tamper-resistant" (DOCUMENTED) |
| Limits | Configurable; see §8 findings | 100 GB object; 100,000 extracted files; depth 100 (DOCUMENTED) | 50 GB |
| Freshness | Our responsibility (updater + max-age readiness) | Provider | Provider |
| Data location | Our region | Same Region (INFERRED from the regional service) | Same region (DOCUMENTED) |
| Lock-in | None (portable) | AWS only | Azure only |
| Cost | ≈$115/month floor (one always-on 1 vCPU / 4 GiB task, updater, interface endpoints for the isolated subnet), then work-based | $0.129/GB + $0.000308/object (Frankfurt); consuming results needs EventBridge → SQS/Lambda, a queue-like component that CLAUDE.md/SAD §09 allow only with an approved ADR | $0.15/GB + ≈$9.78/account-month |
| Evidence | VERIFIED_LOCAL (ClamAV 1.5.5) | DOCUMENTED, NOT_TESTED | DOCUMENTED, NOT_TESTED |

**ClamAV release line (CLAM):** 1.5 is a **regular** release, supported until 1.7 + 4 months. **1.4 is the
current LTS** (EOL 2027-08-15; database access until 2028-08-15). The test-only approval covers 1.5.5. The
production line (1.4 LTS vs the 1.5/1.6 regular line with a strict patch cadence) is an **owner decision**.

## 7. R3 / R20: finalize without granting content read
No candidate offers a HEAD-only permission:
- S3: `s3:GetObject`; `GetObjectAttributes` also requires `s3:GetObject` / `GetObjectVersion`;
- Azure: `blobs/read`;
- B2: `readFiles`;
- SeaweedFS: `Read` (VERIFIED_LOCAL).

A wrapper exposing only `HeadObject` is **not** a credential boundary. The options are ADR-017 D4, and the owner
decides:

| Option | Credential-level result | Contract and schema impact |
|---|---|---|
| D4-a. API verifies at finalize with its own staging read credential | API can read unscanned bytes: **breaks SAD §08** | None |
| D4-b. Worker verifies after finalize (async) | API has no staging read | **Large:** FinalizeUpload errors (`FILE_CHECKSUM_MISMATCH`), API-11 statuses, `upload_status` enum (no verifying/failed state), `file_objects` pinning "at finalize", SAD §08/§09, one-shot finalize consumed before verification |
| **D4-c. Separate verifier task, called synchronously by the API** | Verifier role holds `GetObjectVersion` on staging only; API and scanner unchanged | None for the public contract; adds an internal call and a task |
| Provider-native metadata-only permission | Not available (S3 `GetObjectAttributes` needs `GetObject`/`GetObjectVersion`, DOCUMENTED) | — |
| Mediated upload | Gateway sees bytes while streaming | ADR-004 amendment |
| S3 event notification (size, `versionId`, `eTag` without a read permission) | No SHA-256; delivery is asynchronous | Could complement but not replace the checksum check (INFERRED) |

**Version selection after a replay:** pin only the version the client reports, after verifying its size and
SHA-256. Never use "latest". No runtime role holds `ListBucketVersions` (RV-20). A single-use grant using a
required `If-None-Match: *` (RV-23) would remove replayed versions entirely.

## 8. Local scanner benchmark findings (D01-T03, VERIFIED_LOCAL; details in `docs/evidence/D01-T03.md`)
- **Configuration recorded:** clamd `MaxScanTime 60000` ms, client socket timeout 90 s, `StreamMaxLength 30M`,
  `MaxFileSize 26M`, `MaxRecursion 8`, `MaxFiles 50`, `AlertExceedsMax yes`.
- **Throughput on 1 vCPU (Apple M2 container, 2 GiB):**
  - random bytes about 20–34 MB/s;
  - PDF-like about 13–14 MB/s;
  - synthetic OOXML/ZIP about **1.9 MB/s** (25 MB ≈ 13 s).

  Throughput is CPU-bound: extra concurrency on one vCPU does not add throughput, and at 4 concurrent scans it
  **fell** from about 0.20 to 0.09 scans/s while median latency rose to about 43 s. A 25 MB OOXML scan at
  ≈13 s fits the scan p95 < 120 s target (SAD §15) only while the queue is short.
- **Finding F1 (false positive at the allowed size):** with the spike's limits (`MaxScanSize 30M`,
  `AlertExceedsMax yes`), **legitimate 25 MB PDF and OOXML files are flagged
  `Heuristics.Limits.Exceeded.MaxScanSize`**, because decoded and extracted content counts toward the scan
  budget. This fails closed, but it would quarantine valid uploads. With `MaxScanSize 100M` the **synthetic**
  shapes return `OK` (25 MB PDF-like ≈1.3 s, stored OOXML ≈13.6 s), and oversize streams are still refused.
  This is **not** proof for real files: deflated PDF/OOXML can expand beyond 100 MB, and higher limits raise
  decompression-bomb exposure (R12). Limits must be re-validated with realistic compressed files (D03).
- **Finding F2 (concurrency cap):** clamd spools INSTREAM data to its temporary directory. With the fixture's
  64 MiB tmpfs, **4 or more concurrent 10 MB streams fail** ("Can't write to file" / broken pipe), although
  4 × 10 MB is below 64 MiB. The observed need is about **2× per stream** (spooled stream plus extracted
  members). This fails closed. Scanner temporary storage must be sized from measured per-type spool usage
  (D03), and clamd's `MaxThreads` / connection queue must match the worker's concurrency.
  **Confirmed:** with a 512 MiB spool, 4 concurrent scans all succeed.
- **Finding F3 (overload produces a detection, not an error):** with 8 concurrent 10 MB OOXML scans on one
  vCPU, **all 32 returned `Heuristics.Limits.Exceeded.MaxScanTime FOUND`**. With `AlertExceedsMax yes`, limit
  hits are reported as detections. D03 must:
  - classify `Heuristics.Limits.Exceeded.*` as a retryable scan-limit failure (still fail closed: no release),
    distinct from a malware verdict;
  - bound scanner concurrency to about one scan per vCPU;
  - keep the client timeout below `MaxScanTime`.
- **Memory:** about 960 MiB idle and about 1 GiB peak in this run. ClamAV guidance is 3 GiB minimum and
  4 GiB preferred, because concurrent database reloads temporarily double signature memory. The model sizes
  4 GiB.

## 9. R1–R22 cross-reference
Approval status is **Open** for every row: nothing below is closed by documentation or by this proposal.

| Risk | Finding (D01-T01/T02) | Local evidence | Provider-specific (S3 unless stated) | Proposed production mitigation | Residual risk | Owner | Required verification |
|---|---|---|---|---|---|---|---|
| R1 | Unbound PUT does not bound size | Bound PUT / POST enforce 25,000,000 (VERIFIED_LOCAL) | POST range DOCUMENTED; signed PUT length UNKNOWN | Issue only bound PUT grants (A) | Unverified on S3 | D02 | RV-04 (plan) |
| R2 | Grant replay places other bytes | Checksum binding VERIFIED_LOCAL | SHA-256 `BadDigest` DOCUMENTED; presigned NOT_TESTED | Sign the declared SHA-256; verify at finalize | Unverified on S3 | D02 | RV-05 |
| R3 | Finalize reads unscanned bytes; not one-time | Spike shortcut | No HEAD-only permission (DOCUMENTED) | Verification option D4-a/b/c (§7, owner decision); one-time finalize | Contract interpretation pending | D02 | RV-09, D02 tests |
| R4 | Forgeable clean verdict | Spike types | n/a | Verdict created only by the scanner adapter, persisted | Open | D03 | D03 tests |
| R5 | No tenant authorization before signing | Prefix credentials VERIFIED_LOCAL | Prefix-scoped IAM DOCUMENTED | Authorize workspace before every grant; prefixes are defence in depth | Open | D02, D04 | API-03, RV-08 |
| R6 | Orphans after ambiguous writes | Fails closed (VERIFIED_LOCAL) | Strong consistency DOCUMENTED | Deterministic clean key per pinned version + reconciliation sweeper | Open | D03, P01 | D03 tests |
| R7 | Noncurrent staging versions accumulate | Observed | Noncurrent expiration DOCUMENTED | Lifecycle: noncurrent + abort-multipart rules on staging; precise deletes | Open | P01 / D-05 | RV-15 |
| R8 | Signature freshness | Image-baked DBs | n/a (GuardDuty: provider-managed) | Separate updater (freshclam / private mirror), max-age readiness, fail-closed release | Open | D03, G02 | D03 tests |
| R9 | Scanner egress not blocked | Ordinary bridge locally | Security groups / no NAT route (DOCUMENTED in AWS generally; not researched in detail) | Scanner subnet without internet route; only the updater reaches the mirror (§10) | Open | D03 | Deployment test |
| R10 | SeaweedFS internal ports bypass IAM | Not published locally | Not applicable to managed services | Managed service; SeaweedFS stays a test emulator | Open; becomes not applicable once a managed provider is accepted and verified | Owner (RV follow-up task to be assigned) | n/a |
| R11 | `nosniff` not settable by overrides | Recorded | Same on S3 (DOCUMENTED absence) | Mediated / proxied download for previews; attachment downloads | Open | D04 | D04 tests |
| R12 | Archive bombs, OOXML, type validation | Partial (recursion, file count) | GuardDuty limits DOCUMENTED | Size limits re-sized for F1; limit hits (F1/F3) classified as scan-limit failures, not malware; type validation; bounded OOXML parsing | Open; **F1 and F3 add false-positive and overload risks** | D03 | D03 tests (incl. a unit test: `Heuristics.Limits.Exceeded.*` → retryable non-malware failure, never released) |
| R13 | Provider, region, DPA | — | See the compliance review | ADR-017 proposal; human gate | **Open (human gate)** | Owner, counsel | Approvals |
| R14 | Grants over plain HTTP | Loopback only | `aws:SecureTransport` deny DOCUMENTED | HTTPS-only endpoint check + bucket policy | Open | D02, D04 | RV-12 |
| R15 | Non-idempotent retries | Fails closed | — | Attempt record or deterministic key; distinct cancellation outcome | Open | D03 | D03 tests |
| R16 | ACAC true; app cookies sent with `credentials:'include'` | VERIFIED_LOCAL gap | S3 returns ACAC `true` for non-`*` origins (DOCUMENTED) | Storage on a **separate registrable site** (provider host, never an app subdomain sharing cookies); host-only app cookies; client always `credentials:'omit'` | Open | D02 | RV-11 (browser) |
| R17 | No CORS rule → any origin | VERIFIED_LOCAL gap | No configuration → 403 (DOCUMENTED) | Explicit per-bucket rules (staging: PUT from the recipient origin only; clean/export: none) + drift detection | Open until RV-10 | Owner (RV follow-up) → D02/D04 | RV-10 |
| R18 | Any credential lists buckets | VERIFIED_LOCAL gap | Needs `s3:ListAllMyBuckets` (DOCUMENTED) | Do not grant it (or `ListBucket`/`ListBucketVersions` on shared prefixes) to runtime roles | Open until RV-07/RV-19 | Owner (RV follow-up) | RV-07, RV-19 |
| R19 | Write implies delete; bad principals ignored | VERIFIED_LOCAL gap | Separate delete actions; invalid principal → `MalformedPolicy` (DOCUMENTED) | Runtime roles without delete; dedicated lifecycle/deletion identity | Open until RV-07 | D03, P01 | RV-07 |
| R20 | No HEAD-only permission | VERIFIED_LOCAL | Same on S3, including `GetObjectAttributes` (DOCUMENTED) | §7 options D4-a/b/c (owner decision) | Open (design + possible contract change) | D02 | RV-09 |
| R21 | Expiry ≠ revocation | Documented | Presigned URL also expires with the role session (DOCUMENTED) | Short TTLs (upload ≤ 15 min, download 1–5 min); per-issuance session; mediated download where strict | Open | D02, D04 | RV-13 |
| R22 | Unconditioned POST fields (`tagging`) | VERIFIED_LOCAL gap (partially narrowed) | S3 requires every field in conditions (DOCUMENTED) | Prefer PUT; if POST, condition every field and test | **Open** | D02 | RV-14 |

## 10. Network isolation and signature updates (proposed)
- **Scanner subnet:** the clamd task runs in a private subnet with **no internet route** and no NAT. Inbound
  traffic comes only from the scan worker's security group on 3310, because the clamd TCP socket is
  unauthenticated (CLAM).
- **Interface endpoints:** Fargate tasks in that subnet need endpoints for ECR (api, dkr) and CloudWatch Logs
  (≈$56/month incl. the updater's IPv4; cost model), plus STS or Secrets Manager endpoints if used.
- **S3 gateway endpoint:** any gateway endpoint reachable from the scanner subnet must have an **endpoint
  policy limited to the signature-mirror prefix**. An unrestricted gateway endpoint is an exfiltration path for
  a compromised scanner.
- **Updater:** a separate task, the only component with egress, running in a different subnet with a public
  IPv4 or NAT and holding no document permissions.
  - **Restricting egress to the ClamAV CDN** cannot be done with security groups (no fixed IPs). It needs an
    FQDN-filtering proxy or AWS Network Firewall, which is **not costed**. Without it, the updater has general
    egress but no access to documents.
  - It publishes signed CVD files to a private mirror: an S3 prefix, or an internal HTTP mirror.
- **Database handoff:** the scanner pulls databases from that mirror (`PrivateMirror`), or the updater hands
  them over atomically on a shared read-only volume. The scanner process itself never reaches the internet.
- **Freshness:** readiness parses `VERSION` (database date). Releases stop (scans fail closed) when the
  database is older than an agreed maximum age, for example 24–48 h; the value is a D03 decision.
- **Rate limits:** ClamAV rate-limits shared cloud IPs and reports 429. One mirror per environment avoids
  per-task CDN traffic.

## 11. Weighted scoring (eligible or conditionally eligible candidates only)
Weights are from the task brief. **UNKNOWN and NOT_TESTED never receive a full score.** No score substitutes for
a security or legal approval.

| Category (weight) | Amazon S3 | Azure Blob (needs ADR change) | Backblaze B2 (insufficient evidence) |
|---|---|---|---|
| Security and IAM (25) | 4: action-level IAM, BPA, `MalformedPolicy` on bad principals, `ListAllMyBuckets` deniable; R20 and remote verification open | 4: RBAC/ABAC, user-delegation SAS, shared key can be disabled; R20 open | 2: coarse capabilities, no policies, `writeFiles` adds delete markers |
| Version pinning and integrity (20) | 4: versionId semantics documented; not remote-tested | 4: documented; adapter differs | 3: GET/DELETE documented; HEAD UNKNOWN |
| Upload size and checksum (15) | 3: POST range + SHA-256 `BadDigest` documented; PUT length UNKNOWN | 1: no SAS size binding; no SHA-256 | 1: no POST; PUT and SHA-256 UNKNOWN |
| Residency and DPA (15) | 3: EU regions, region statement, DPA; US provider; human gate | 4: EU Data Boundary documented; human gate | 2: DPA says transfers outside the EEA |
| Total operational cost (15) | 3: highest at scale (egress) | 3: similar to S3 | 5: lowest modelled |
| .NET integration (10) | 5: first-party SDK already used by the spike | 4: first-party SDK, new adapter | 3: S3-compatible with unknowns |
| **Weighted (0–100)** | **73** | **68** | **52** |
| Evidence confidence | Medium (documented; 0 remote) | Medium | Low |
| Unresolved mandatory requirements | 6 (G-S04..G-S08 conditional; G-S10 human) | 1 FAIL + 4 conditional + human | 5+ unknown or conditional + human |
| Remote-verified requirements | 0 | 0 | 0 |
| Architecture exceptions | None if bound PUT verifies; otherwise POST (B) or mediated (C); D4 finalize option pending | Non-S3 adapter (ADR-007), post-upload size/hash or mediated upload (ADR-004) | Probably mediated upload |
| Operational complexity | Low–medium (managed) | Medium (second SDK and adapter) | Medium (event and webhook gaps) |

`Weighted = Σ(score / 5 × weight)`. S3: 0.8×25 + 0.8×20 + 0.6×15 + 0.6×15 + 0.6×15 + 1.0×10 = 73.
Azure: 20 + 16 + 3 + 12 + 9 + 8 = 68. B2: 10 + 12 + 3 + 6 + 15 + 6 = 52.

**Classification:**
- **Recommended primary candidate:** Amazon S3, eu-central-1 (Frankfurt). Conditional on remote verification
  (RV-01..RV-16) and the residency and DPA human gate.
- **Recommended fallback:**
  - *Mechanism fallback on S3:* a fully conditioned POST (B), or mediated upload (C), if the bound PUT fails
    remotely.
  - *Provider fallback:* Azure Blob (Germany West Central). It is conditionally viable **only with** an
    ADR-004/ADR-007 amendment (non-S3 adapter; server-side size and SHA-256 verification or mediated upload).
- **Insufficient evidence:** Backblaze B2.
- **Rejected under the current architecture:** Cloudflare R2 (no object versioning) and Wasabi (CORS model;
  plus the 90-day minimum and 1 TB minimum billing).
- **Reference only:** SeaweedFS (local emulator; self-hosting has operational burden and R10).

## 12. Diagrams (proposed architecture, not deployed)
### Diagram 1: document lifecycle
Shown with verification in a verifier/scan identity separate from the API. Whether verification runs
synchronously at finalize (D4-c) or asynchronously after it (D4-b) is an open owner decision (§7). The
diagram does not decide it.
```mermaid
sequenceDiagram
    autonumber
    participant B as Recipient browser
    participant API as DocRelay API
    participant DB as PostgreSQL
    participant S as Private staging bucket
    participant W as Scan worker
    participant AV as Isolated ClamAV
    participant C as Private clean bucket
    B->>API: Init upload (size, SHA-256, MIME) + CSRF
    API->>DB: Authorize workspace, reserve quota, upload session
    API-->>B: Bound PUT grant (exact Content-Length + checksum, ≤15 min, HTTPS)
    B->>S: PUT bytes (credentials: omit; no app cookies)
    S-->>B: 200 + x-amz-version-id
    B->>API: Finalize(uploadId) → 202
    API->>DB: Durable finalize/scan job (one-time, idempotent)
    W->>DB: Claim job (lease, fence)
    W->>S: HEAD + GET exact client-reported version (verifier/scan identity)
    W->>W: Verify size + SHA-256, pin version
    W->>AV: INSTREAM exact pinned bytes
    AV-->>W: Verdict (fail closed on error/timeout/stale DB)
    W->>C: PUT clean object (promoter identity), read back, verify digest
    W->>DB: Clean / Quarantined / Failed (+ event)
    B->>API: Download request (authorized, audited)
    API-->>B: Signed GET of exact clean version (1–5 min, attachment, no-store)
```

### Diagram 2: IAM and trust boundaries
```mermaid
flowchart LR
    subgraph API["API host"]
      US[Upload signer<br/>PutObject staging/ws-prefix only]
      DS[Download signer<br/>GetObjectVersion clean only]
    end
    subgraph SCAN["Scan/verify task (own role)"]
      SR[Scan reader / verifier<br/>GetObjectVersion staging only<br/>no clean read, no list]
    end
    subgraph PROM["Promote/export task (own role)"]
      PR[Promoter<br/>PutObject + GetObjectVersion clean]
      EX[Export worker<br/>GetObjectVersion clean, PutObject export]
    end
    subgraph DELT["Lifecycle/deletion task (own role)"]
      LD[DeleteObjectVersion only]
    end
    AD[Admin provisioning identity<br/>IaC only, MFA, not in runtime]
    STG[(staging)]
    CLN[(clean)]
    EXP[(export)]
    US -- "PUT via grant" --> STG
    SR -- read exact version --> STG
    PR -- write + read back --> CLN
    DS -- "GET via grant" --> CLN
    EX --> CLN
    EX --> EXP
    LD -. precise deletes .-> STG
    LD -. precise deletes .-> CLN
    LD -. precise deletes .-> EXP
    AD -. bucket config, policies, lifecycle .-> STG
    US -. "DENIED: read staging, delete, list, config" .-> STG
    SR -. "DENIED: clean read, delete, list" .-> CLN
    DS -. "DENIED: staging, delete" .-> STG
```

### Diagram 3: network and residency
```mermaid
flowchart TB
    U[Browsers: business, recipient] -->|HTTPS| EDGE[CDN / WAF / TLS<br/>app origins]
    U -->|HTTPS, separate site, no cookies| S3[(S3 eu-central-1<br/>staging · clean · export)]
    EDGE --> WEB[Next.js portal]
    WEB --> API[API tasks]
    subgraph VPC["VPC eu-central-1 (proposed)"]
      API
      WRK[Worker tasks]
      DB[(PostgreSQL private)]
      subgraph ISO["Scanner subnet: no internet route"]
        AV[clamd]
      end
      UPD["Signature updater, separate subnet<br/>egress via FQDN filter, not costed"]
      MIR[(Private signature mirror)]
    end
    API --> DB
    WRK --> DB
    WRK --> AV
    UPD --> MIR
    MIR --> AV
    API -->|gateway endpoint| S3
    WRK -->|gateway endpoint| S3
    S3 -. "clean only: replication, same Region, separate account" .-> BK[(Backup account)]
    AV -. "gateway endpoint policy: mirror prefix only" .-> MIR
    API -.-> SEC[Secrets manager / KMS]
    WRK -.-> MON[Monitoring: no PII, no file names]
```

### Diagram 4: failure and reconciliation
```mermaid
flowchart TD
    A[Upload attempt] -->|network error| R1[Client retry within grant TTL] --> A
    A -->|grant expired| E1[UPLOAD_EXPIRED → new grant re-authorized]
    A -->|size or checksum mismatch| E2[Provider rejects 403/400 → nothing stored]
    A -->|stored| F[Finalize job]
    F -->|version missing / digest mismatch| T1[Upload failed: terminal, quota released after cleanup]
    F -->|verified| S[Scan]
    S -->|scanner error / timeout / stale DB| RS{Retry budget left?}
    RS -->|yes| S
    RS -->|no| T2[ScanFailed: terminal, no release]
    S -->|signature detection| Q[Quarantine: no access, retention 7 days, no manual release]
    S -->|"limit hit: Heuristics.Limits.Exceeded.*"| RS
    S -->|clean| P[Promote to clean]
    P -->|read-back digest mismatch / ambiguous write| O[Orphan recorded → reconciliation sweeper]
    O --> P
    P -->|verified| OK[Clean: downloadable after authorization]
    SW[Daily reconciliation] --> O
    SW --> DEL[Precise version deletes of expired staging, exports and orphans]
```
