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
| FG | ECS on Fargate: task-definition differences (no `tmpfs`, `devices`, `sharedMemorySize`, `privileged`; capabilities add only `SYS_PTRACE`); ephemeral storage (20–200 GiB, AES-256, optional customer-managed key, shared by containers); bind mounts; security considerations; task definition parameters | https://docs.aws.amazon.com/AmazonECS/latest/developerguide/fargate-tasks-services.html ; https://docs.aws.amazon.com/AmazonECS/latest/developerguide/fargate-task-storage.html ; https://docs.aws.amazon.com/AmazonECS/latest/developerguide/specify-bind-mount-config.html ; https://docs.aws.amazon.com/AmazonECS/latest/developerguide/fargate-security-considerations.html ; https://docs.aws.amazon.com/AmazonECS/latest/developerguide/task_definition_parameters.html ; https://docs.aws.amazon.com/AmazonECS/latest/developerguide/fargate-create-storage-key.html |
| ECR-EP | ECR interface endpoints + S3 gateway endpoint for image layers (`prod-<region>-starport-layer-bucket`); Logs endpoint | https://docs.aws.amazon.com/AmazonECR/latest/userguide/vpc-endpoints.html |
| S3-CW | Conditional writes (current version only; delete marker → write succeeds; 412 for the losing writer; 409 on a racing delete); enforcement by bucket policy (`s3:if-none-match`); PutObject API | https://docs.aws.amazon.com/AmazonS3/latest/userguide/conditional-writes.html ; https://docs.aws.amazon.com/AmazonS3/latest/userguide/conditional-writes-enforce.html ; https://docs.aws.amazon.com/AmazonS3/latest/API/API_PutObject.html |
| KMS | SSE-KMS permissions (PutObject `kms:GenerateDataKey`; download `kms:Decrypt`; HEAD checksum mode needs `kms:Decrypt`); Bucket Keys (cached key skips key-policy validation; per requester); KMS request quotas (Frankfurt 20,000/s shared, table) ; GetObjectAttributes permissions | https://docs.aws.amazon.com/AmazonS3/latest/userguide/UsingKMSEncryption.html ; https://docs.aws.amazon.com/AmazonS3/latest/userguide/bucket-key.html ; https://docs.aws.amazon.com/kms/latest/developerguide/requests-per-second.html ; https://docs.aws.amazon.com/AmazonS3/latest/API/API_GetObjectAttributes.html |
| AWS-PRICE-2 | AWS Price List API eu-central-1: awskms (2026-11-25), AWSQueueService (2026-11-25), AWSEvents (2026-11-25), AWSNetworkFirewall (2026-11-23), AmazonCloudWatch (2026-11-25), AWSLambda (2026-11-25), AmazonVPC (2026-11-30: endpoints, IPv4, NAT gateway $0.052/h + $0.052/GB), AmazonECS (Fargate ephemeral $0.000132/GB-h), AmazonS3 (Inventory $0.0027/M objects); EventBridge pricing page (management events ingested free) | https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/{service}/current/eu-central-1/index.json ; https://aws.amazon.com/eventbridge/pricing/ ; https://aws.amazon.com/network-firewall/pricing/ |
| CLAM | ClamAV EOL/LTS policy (1.4 LTS: EOL 2027-08-15, signatures to 2028-08-15; 1.5 regular: 1.7 + 4 months); GitHub releases (latest 1.5.5 and 1.4.7, no 1.6, checked 2026-12-01); freshclam FAQ (rate limits); private mirror (cvdupdate); clamd protocol (unauthenticated TCP); Docker; clamd.conf sample | https://docs.clamav.net/faq/faq-eol.html ; https://github.com/Cisco-Talos/clamav/releases ; https://docs.clamav.net/faq/faq-freshclam.html ; https://docs.clamav.net/appendix/CvdPrivateMirror.html ; https://docs.clamav.net/manual/Usage/ClamdProtocol.html ; https://docs.clamav.net/manual/Installing/Docker.html ; https://raw.githubusercontent.com/Cisco-Talos/clamav/main/etc/clamd.conf.sample |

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
| G-S08 Scan and release | CONDITIONAL: ClamAV on Fargate needs the Fargate-compatible design (§10a; no tmpfs/pids limit) and benchmark SB-01..06; GuardDuty alternative NOT_TESTED and needs a consumer ADR | Same; Defender tags "not tamper-resistant" | Self-hosted only | Self-hosted only | Self-hosted only | ClamAV VERIFIED_LOCAL (with the findings in §8) |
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

## 5a. Conditional writes and replay semantics (S3, DOCUMENTED; all NOT_TESTED)
- **What `If-None-Match: *` guarantees:** the write fails (412) if a **current** object version exists. In a
  versioned bucket only the current version is checked. The write **succeeds** if there is no current version
  or the current version is a **delete marker**.
- **It is not single-use.** A grant that is still valid can write again after any of these:
  - a delete (which creates a delete marker);
  - lifecycle expiry of the current version;
  - a precise `DeleteObjectVersion` of the current version.
- **Concurrent PUTs** (for example two browser tabs): the first to finish succeeds and the others get **412**.
  Every PUT that the grant can produce carries the same signed length and SHA-256, so all accepted bytes are
  identical. Version pinning and one-time finalize remain the integrity controls.
- **Racing delete:** a delete that succeeds while the write is in progress gives **409
  `ConditionalRequestConflict`**; PutObject may be retried.
- **Multipart:** in-progress multipart uploads are not considered; a losing `CompleteMultipartUpload` gets 412
  and must restart. The bound-PUT grant does not allow multipart (VERIFIED_LOCAL on SeaweedFS; RV-04 on S3).
- **Presigned URLs:** whether `If-None-Match` must be a signed header on a presigned PUT is **UNKNOWN**
  (RV-23a). A bucket policy requiring it is documented and applies to the actual request (INFERRED).
- **Cleanup must not reopen a valid grant (control, proposed for D02/P01):**
  - **Lifecycle:** staging expiry of current versions must be longer than the maximum grant TTL plus a
    finalize margin (1–2 days against ≤ 15 min).
  - **Deletion task:** it never deletes a staging object whose upload session has not expired (`expires_at` +
    clock-skew margin), or that is finalized and still needed.
  - **Abort:** an aborted session's object is deleted only after its grant has expired.
- **Client handling (proposed for D02):**

  | Outcome | Meaning | Action |
  |---|---|---|
  | 200 | Stored | Finalize with the returned version id |
  | **412** | A current object exists (an earlier attempt or tab succeeded, possibly unacknowledged) | **Do not retry the PUT.** Call finalize; the verifier pins a version **only** if its size and SHA-256 match the session (§7) |
  | **409** | A racing delete happened | Retry the PUT within the grant TTL; otherwise request a new grant |
  | Ambiguous (timeout, network error, 5xx) | Unknown | Retry the same PUT once. A 412 then means the first attempt succeeded, so finalize. Without conditional writes, a retry creates another version with identical bytes; finalize pins one verified version |
  | 403 | Signature, size or checksum rejected | No retry with the same body; report the error |

- **Retry vs new upload:**
  - A **retry** reuses the same upload session, grant and checksum.
  - A **new upload** creates a new upload session and staging key. It is never an overwrite of a finalized
    object: the finalized version is pinned, and replaced bytes would fail the checksum.
- **Status:** R2 and R7 stay **open**. Conditional writes reduce replay versions (R7) and storage abuse, but are
  an optional enhancement unless the selected design depends on them; if it does, RV-23a–f become mandatory.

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
| Cost | Reference ≈$115/month floor (1 vCPU / 4 GiB clamd task, updater, interface endpoints), then work-based; the expanded security architecture estimate adds the restricted updater egress and mirror (cost model §7) | $0.129/GB + $0.000308/object (Frankfurt) + consumer (EventBridge rule → SQS ≈$0.40/M requests). The consumer is a queue-like component that CLAUDE.md/SAD §09 allow only with an approved ADR. **Not a viable production choice** while that ADR, RV-17 and verdict handling are unresolved | $0.15/GB + ≈$9.78/account-month |
| Deployment | Fargate-compatible design in §10a (no tmpfs; bounded spool by configuration) | Managed | Managed |
| Evidence | VERIFIED_LOCAL (ClamAV 1.5.5) | DOCUMENTED, NOT_TESTED | DOCUMENTED, NOT_TESTED |

**ClamAV release line (CLAM):** 1.5 is a **regular** release, supported until 1.7 + 4 months. **1.4 is the
current LTS** (EOL 2027-08-15; database access until 2028-08-15). The test-only approval covers 1.5.5. The
production line (1.4 LTS vs the 1.5 regular line with a strict patch cadence; no 1.6 exists as of
2026-12-01) is an **owner decision**.

## 7. R3 / R20: finalize verification and worker identities (ADR-017 D4 and D8; open)
No candidate offers a HEAD-only permission:
- S3: HEAD needs `s3:GetObject` / `GetObjectVersion`, and `GetObjectAttributes` also requires them;
- Azure: `blobs/read`;
- B2: `readFiles`;
- SeaweedFS: `Read` (VERIFIED_LOCAL).

A wrapper exposing only HEAD is **not** an IAM boundary when its credential can GET content. In every option,
the ordinary API host and the upload signer hold **no** staging read credential.

| Option | Staging-read credential | Result known | Public contract and schema | Status |
|---|---|---|---|---|
| D4-a | In the API process | Synchronously | Unchanged | Rejected under SAD §08 (completeness only) |
| D4-b | Worker identity | **After** finalize returns | **Changed**: FinalizeUpload errors, API-11, `upload_status`, `file_objects` pinning "at finalize", SAD §08/§09, loss of synchronous retry | Alternative |
| **D4-c / c2** | Scan/verify task (D8) | Synchronously: the API waits (bounded, no open transaction) on a durable `VerifyUpload` job with IDs only | Unchanged | **Preferred proposed candidate (to evaluate first)** |
| D4-c / c1 | Separate verifier host from the same codebase | Synchronously, by internal RPC (security group allows the API only; mTLS or HMAC; session id + client version id only) | Unchanged; adds a deployable host and internal authentication (ADR amendment), ≈$21/month | Fallback if c2 latency is unacceptable |

**Read paths, binding and latency (CR-T03-07; details in ADR-017 D4):**
- **Version-specific verification:** HEAD `?versionId` needs `s3:GetObjectVersion` (INFERRED for HEAD,
  RV-35).
- **Current-version discovery:** HEAD without versionId needs **`s3:GetObject`** (DOCUMENTED), which also
  permits GET of current content. The recommended discovery option grants it only to the scan/verify role;
  "every read after pinning is version-specific" is a tested code rule (RV-36), not an IAM guarantee.
- **Version validity:** missing, empty, `null`, non-concrete or delete-marker versions are rejected.
- **Result binding:** results are bound to the workspace, session, declaration, candidate version and verify
  attempt.
- **Commit:** re-authorize, then a single locked transaction rechecks the session state.
- **Timeouts:** they return `SERVICE_UNAVAILABLE` without consuming the idempotent retry.
- **Latency:** SAD's p95 < 500 ms is the target, and a ≤ 10 s wait is only a timeout. RV-32 decides between
  c2, the c1 fallback, or an owner-approved exception.

**Rules common to D4-c:**
- **No arbitrary keys or URLs:** the verifier loads key, size and SHA-256 from the upload session itself.
  The caller supplies only the session id and the client-reported version id.
- **Metadata-only result:** verified / size mismatch / checksum mismatch / version missing / unavailable, plus
  the version id.
- **No transaction across the call:** no database transaction is open across the provider call or the wait.
- **Failure handling:** timeouts and unavailability return a retryable 503. `Idempotency-Key` replay joins the
  same job.
- **Version pinning (one rule, same as ADR-017 D4):** the client-reported version is pinned **only after**
  verification; no version is ever pinned unverified, and no listing is used. If
  the client lost the PUT response (§5a), then **subject to the chosen discovery option**, the verifier may
  HEAD the current version of that exact key and pin it **only if** its size and SHA-256 match.

**D8 handoff: CONDITIONAL candidate, not verified security (threat-by-threat controls in ADR-017 D8):**
1. **Scan proof:** the scan/verify task records a durable `documents.scan_attempts` proof (`scanned_version`,
   engine and signature versions, result) under the job's attempt fence.
2. **Tag gate:** it tags that exact version **after** the fenced proof commit (`docrelay-scan=clean`,
   `docrelay-scan-proof=<id>`). A database fence does not fence S3, so the promoter also requires the tag's
   proof id to equal the latest database proof. IAM gates staging version reads on the tag
   (`s3:ExistingObjectTag` is supported on `GetObjectVersion`; whether CopyObject evaluates the source tags
   is UNKNOWN). The upload signer cannot set tags.
3. **Copy of exactly the scanned bytes:** the promoter copies the **pinned version id** server-side and
   verifies the clean copy's SHA-256. A deny on non-copy `PutObject` (`s3:x-amz-copy-source`) blocks
   arbitrary uploads to clean. Bytes never pass through the promoter, and the
   source version is immutable.
4. **Verdict forgery (R4):** a shared database role cannot stop a compromised worker from forging a verdict.
   **Candidates, not selected (owner decision):** (a) a KMS-signed proof (scan role `kms:Sign`, promoter
   `kms:Verify`); (b) dedicated database permissions or a role for scan results (a role and schema change).
   R4 stays open.
5. **No secrets in jobs or logs:** job payloads and logs contain identifiers only, never bytes, URLs or grants.

**Tested assumptions needed:** RV-22, RV-24 and RV-31..RV-37, all NOT_TESTED.

## 8. Local scanner benchmark findings (D01-T03, VERIFIED_LOCAL; details in `docs/evidence/D01-T03.md`)
**Scope:** local Docker on Apple M2 with **tmpfs, a pids limit and `no-new-privileges`, none of which exist on
Fargate** (§10a). These results characterize ClamAV behaviour only. They do not prove that the production
deployment is compatible or performs the same; SB-01..SB-06 do that.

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
  - classify **`MaxScanTime` under load** (plus spool and connection errors) as a transient failure with
    bounded retry, and size, recursion, file-count and encryption limits by the permanent-violation rule
    (ADR-017 D3). No limit hit is a malware verdict, and none releases a file;
  - bound scanner concurrency to about one scan per vCPU;
  - make the timeout relationship explicit (a D03 decision):
    - **Client timeout slightly above `MaxScanTime`:** clamd bounds the work and returns a classifiable
      `MaxScanTime` result. This avoids orphaned clamd work and retry amplification, and is proposed.
    - **Client timeout below `MaxScanTime`:** the D01-T01 spike rule. The client fails closed first, but
      clamd keeps working on an abandoned scan.
    - Both fail closed. The benchmark ran with a 90 s client socket against `MaxScanTime` 60 s.
- **Memory:** about 960 MiB idle and about 1 GiB peak in this run. ClamAV guidance is 3 GiB minimum and
  4 GiB preferred, because concurrent database reloads temporarily double signature memory. The model sizes
  4 GiB.

## 9. R1–R22 cross-reference
Approval status is **Open** for every row: nothing below is closed by documentation or by this proposal.

| Risk | Finding (D01-T01/T02) | Local evidence | Provider-specific (S3 unless stated) | Proposed production mitigation | Residual risk | Owner | Required verification |
|---|---|---|---|---|---|---|---|
| R1 | Unbound PUT does not bound size | Bound PUT / POST enforce 25,000,000 (VERIFIED_LOCAL) | POST range DOCUMENTED; signed PUT length UNKNOWN | Issue only bound PUT grants (A) | Unverified on S3 | D02 | RV-04 (plan) |
| R2 | Grant replay places other bytes | Checksum binding VERIFIED_LOCAL | SHA-256 `BadDigest` DOCUMENTED; presigned NOT_TESTED; conditional writes protect only an existing current object (§5a) | Sign the declared SHA-256; verify at finalize; optional `If-None-Match` (not single-use) | Unverified on S3 | D02 | RV-05 |
| R3 | Finalize reads unscanned bytes; not one-time | Spike shortcut | No HEAD-only permission (DOCUMENTED) | Verification option D4-a/b/c (§7, owner decision); one-time finalize | Contract interpretation pending | D02 | RV-09, D02 tests |
| R4 | Forgeable clean verdict | Spike types | n/a | Verdict created only by the scanner adapter, persisted under the attempt fence; optional KMS-signed proof; tag gate for promotion (§7) | Open | D03 | D03 tests |
| R5 | No tenant authorization before signing | Prefix credentials VERIFIED_LOCAL | Prefix-scoped IAM DOCUMENTED | Authorize workspace before every grant; prefixes are defence in depth | Open | D02, D04 | API-03, RV-08 |
| R6 | Orphans after ambiguous writes | Fails closed (VERIFIED_LOCAL) | Strong consistency DOCUMENTED | Deterministic clean key per pinned version + reconciliation sweeper | Open | D03, P01 | D03 tests |
| R7 | Noncurrent staging versions accumulate | Observed | Noncurrent expiration DOCUMENTED; a delete marker reopens conditional writes (§5a) | Lifecycle: noncurrent + abort-multipart rules on staging; precise deletes; no staging deletion before grant expiry | Open | P01 / D-05 | RV-15 |
| R8 | Signature freshness | Image-baked DBs | n/a (GuardDuty: provider-managed) | Separate updater (freshclam / private mirror), max-age readiness, fail-closed release | Open | D03, G02 | D03 tests |
| R9 | Scanner egress not blocked | Ordinary bridge locally | Security groups / no NAT route (DOCUMENTED in AWS generally; not researched in detail) | Scanner subnet without internet route; only the updater reaches the mirror (§10) | Open | D03 | Deployment test |
| R10 | SeaweedFS internal ports bypass IAM | Not published locally | Not applicable to managed services | Managed service; SeaweedFS stays a test emulator | Open; becomes not applicable once a managed provider is accepted and verified | Owner (RV follow-up task to be assigned) | n/a |
| R11 | `nosniff` not settable by overrides | Recorded | Same on S3 (DOCUMENTED absence) | Mediated / proxied download for previews; attachment downloads | Open | D04 | D04 tests |
| R12 | Archive bombs, OOXML, type validation | Partial (recursion, file count) | GuardDuty limits DOCUMENTED | Size limits re-sized for F1; limit hits (F1/F3) classified as scan-limit failures, not malware; type validation; bounded OOXML parsing | Open; **F1 and F3 add false-positive and overload risks** | D03 | D03 tests (incl. per-subtype classification tests: `MaxScanTime` → transient; size, recursion and file-count limits → permanent after one confirmation retry; never malware, never released) |
| R13 | Provider, region, DPA | — | See the compliance review | ADR-017 proposal; human gate | **Open (human gate)** | Owner, counsel | Approvals |
| R14 | Grants over plain HTTP | Loopback only | `aws:SecureTransport` deny DOCUMENTED | HTTPS-only endpoint check + bucket policy | Open | D02, D04 | RV-12 |
| R15 | Non-idempotent retries | Fails closed | — | Attempt record or deterministic key; distinct cancellation outcome | Open | D03 | D03 tests |
| R16 | ACAC true; app cookies sent with `credentials:'include'` | VERIFIED_LOCAL gap | S3 returns ACAC `true` for non-`*` origins (DOCUMENTED) | Storage on a **separate registrable site** (provider host, never an app subdomain sharing cookies); host-only app cookies; client always `credentials:'omit'` | Open | D02 | RV-11 (browser) |
| R17 | No CORS rule → any origin | VERIFIED_LOCAL gap | No configuration → 403 (DOCUMENTED) | Explicit per-bucket rules (staging: PUT from the recipient origin only; clean/export: none) + drift detection | Open until RV-10 | Owner (RV follow-up) → D02/D04 | RV-10 |
| R18 | Any credential lists buckets | VERIFIED_LOCAL gap | Needs `s3:ListAllMyBuckets` (DOCUMENTED) | Do not grant it (or `ListBucket`/`ListBucketVersions` on shared prefixes) to runtime roles | Open until RV-07/RV-19 | Owner (RV follow-up) | RV-07, RV-19 |
| R19 | Write implies delete; bad principals ignored | VERIFIED_LOCAL gap | Separate delete actions; invalid principal → `MalformedPolicy` (DOCUMENTED) | Runtime roles without delete; dedicated lifecycle/deletion identity | Open until RV-07 | D03, P01 | RV-07 |
| R20 | No HEAD-only permission | VERIFIED_LOCAL | Same on S3, including `GetObjectAttributes` (DOCUMENTED) | §7 options D4-a/b/c (owner decision) | Open (design + possible contract change) | D02 | RV-09 |
| R21 | Expiry ≠ revocation | Documented | Presigned URL also expires with the role session (DOCUMENTED); with Bucket Keys, KMS key-policy changes are not re-checked for cached bucket keys (DOCUMENTED) | Short TTLs (upload ≤ 15 min, download 1–5 min); per-issuance session; mediated download where strict | Open | D02, D04 | RV-13 |
| R22 | Unconditioned POST fields (`tagging`) | VERIFIED_LOCAL gap (partially narrowed) | S3 requires every field in conditions (DOCUMENTED) | Prefer PUT; if POST, condition every field and test | **Open** | D02 | RV-14 |

## 10. Network isolation and signature updates (proposed)
- **Scanner subnet:** the clamd task runs in a private subnet with **no internet route** and no NAT. Inbound
  traffic comes only from the scan worker's security group on 3310, because the clamd TCP socket is
  unauthenticated (CLAM).
- **Interface endpoints:** Fargate tasks (platform version ≥ 1.4.0) in that subnet need both ECR interface
  endpoints (api, dkr) **and** the S3 gateway endpoint, because image layers live in S3, plus the CloudWatch
  Logs endpoint (ECR-EP). Together with the updater's IPv4 this is ≈$56/month (cost model). STS or Secrets
  Manager endpoints are needed only if the task uses them; the clamd task does not.
- **S3 gateway endpoint:** the scanner subnet gets **its own route table and gateway endpoint** (separate from
  the API/worker S3 access), with an **endpoint policy limited to the ECR layer bucket and the
  signature-mirror prefix**. An unrestricted gateway endpoint is an exfiltration path for
  a compromised scanner.
- **Updater:** a separate task, the only component with egress, running in a different subnet and holding no
  document permissions. ClamAV verifies the CVD signatures, so mirror integrity does not rely on the network
  path. Restricting egress to the ClamAV CDN cannot be done with security groups (no fixed IPs). The options
  (all priced in the cost model §7):

  | Option | Restriction | Cost (USD/month) |
  |---|---|---:|
  | Public IPv4 | Port 443 to anywhere | ≈3.65 (already in the reference) |
  | **Self-managed FQDN proxy task** (proposed baseline; the proxy image is a new dependency needing approval) | Domain allow-list | ≈10.36 extra |
  | NAT gateway | Port 443 to anywhere | ≈38 |
  | AWS Network Firewall (1 endpoint; NAT hourly charge waived when associated) | Managed domain filtering | ≈289 |
  - It publishes signed CVD files to the **dedicated signature-mirror bucket**, encrypted with the mirror KMS
    key. Its role has only `s3:PutObject` on that bucket and `kms:GenerateDataKey` on the mirror key.
- **Database handoff:** a signature-sync sidecar in the clamd task reads the mirror and reloads clamd. The
  task role, shared by clamd and the sidecar, has `s3:GetObject` on the mirror prefix and `kms:Decrypt` on the
  dedicated mirror key only. Separate Fargate tasks cannot share a
  volume without EFS, which is not proposed. The scanner never reaches the internet.
- **Freshness:** readiness parses `VERSION` (database date). Releases stop (scans fail closed) when the
  database is older than an agreed maximum age, for example 24–48 h; the value is a D03 decision.
- **Rate limits:** ClamAV rate-limits shared cloud IPs and reports 429. One mirror per environment avoids
  per-task CDN traffic.

## 10a. Fargate-compatible scanner deployment (proposed; CR-T03-01)
| Local fixture setting (Docker) | Fargate (DOCUMENTED, FG) | Proposed Fargate equivalent |
|---|---|---|
| Non-root user `1000:1000` | `user` supported | Same |
| Read-only root filesystem | `readonlyRootFilesystem` supported | Same |
| `cap-drop ALL` | `drop: ["ALL"]` supported; `add` only `SYS_PTRACE` | Drop ALL, add none |
| `no-new-privileges` | No equivalent task-definition parameter (INFERRED); privileged not allowed | Not available; rely on non-root + drop ALL; recorded gap |
| Memory 2 GiB, 1 CPU | Task-level CPU/memory (1 vCPU: 2–8 GB) | 1 vCPU / 4 GiB (ClamAV guidance); hard limit |
| `pids-limit 64` | **No pids-limit parameter**; `ulimits` supported | `nproc` ulimit (per UID, defence in depth) + clamd `MaxThreads`; recorded gap |
| (no AWS credentials locally) | Task role shared by **all containers** in the task; execution role used by the ECS agent only | Task role: mirror `s3:GetObject` + mirror-key `kms:Decrypt` only; execution role: ECR pull + Logs |
| tmpfs `/tmp`, `/run/clamav`, `/var/log/clamav`, `/var/lock` (64 MiB, `noexec`) | **`tmpfs` not supported** | Bind-mount volumes on encrypted task ephemeral storage. No size or `noexec` options, so capacity is enforced by configuration (below) |
| Loopback-published port, own Docker network | awsvpc; security groups | Inbound 3310 only from the scan/verify task's security group; no public IP |
| Egress not blocked locally | Security groups + endpoints | Egress only to the ECR/Logs interface endpoints and the S3 gateway endpoint (policy: ECR layer bucket + signature-mirror prefix) |

- **Spool enforcement (the bound is a hypothesis to be tested by SB-03/SB-05, not a filesystem quota):** `MaxThreads` equals the worker semaphore, which equals vCPU count; `StreamMaxLength`
  and the scan limits bound each stream. The planned bound is
  `(MaxThreads + MaxQueue) × StreamMaxLength + MaxThreads × MaxScanSize`, for example ≈380 MB, against 20 GiB
  of ephemeral storage. This is the same hypothesis as ADR-017 D3. A free-space health check replaces the task when
  the threshold is crossed. The entrypoint wipes the spool at start, and `LeaveTemporaryFiles` is `no`.
- **Encryption and lifetime:**
  - ephemeral storage is AES-256 with an AWS-owned key by default, or a customer-managed key set at cluster
    level;
  - storage is per task;
  - wipe at stop is UNKNOWN, so the design does not rely on it.
- **Crash recovery:**
  - a clamd crash or OOM stops the essential container, and ECS replaces the task;
  - in-flight scans become transient failures and are retried within bounds;
  - nothing is released.
- **Not proven locally:** spool usage per real file type, ARM64 vs x86 throughput, memory during a signature
  reload, cold start through endpoints. These are covered by SB-01..SB-06.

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
  (verification plan §3: tier A plus the tier-B cases of every selected mechanism) and the residency and DPA
  human gate.
- **Recommended fallback:**
  - *Mechanism fallback on S3:* a fully conditioned POST (B), or mediated upload (C), if the bound PUT fails
    remotely.
  - *Provider fallback:* Azure Blob (Germany West Central). It is conditionally viable **only with** an
    ADR-004/ADR-007 amendment (non-S3 adapter; server-side size and SHA-256 verification or mediated upload).
- **Insufficient evidence:** Backblaze B2.
- **Rejected under the current architecture:** Cloudflare R2 (no object versioning) and Wasabi (CORS model;
  plus the 90-day minimum and 1 TB minimum billing).
- **Reference only:** SeaweedFS (local emulator; self-hosting has operational burden and R10).

## 12. Diagrams (proposed architecture, not deployed; no D4 option is accepted)
### Diagram 1: document lifecycle, shown with the D4-c / c2 candidate
The finalize part shows the **preferred proposed candidate for evaluation**, not a decision. D4-b would
instead return from finalize before verification (§7).

```mermaid
sequenceDiagram
    autonumber
    participant B as Recipient browser
    participant API as DocRelay API
    participant DB as PostgreSQL
    participant S as Staging bucket
    participant V as Scan/verify task
    participant AV as clamd task
    participant P as Promote task
    participant C as Clean bucket
    B->>API: Init upload: size, SHA-256, MIME, CSRF
    API->>DB: Authorize workspace, reserve quota, create upload session
    API-->>B: Bound PUT grant: signed length and checksum, 15 min max, HTTPS
    B->>S: PUT bytes, credentials omit
    S-->>B: 200 with version id, or 412 if already stored
    B->>API: Finalize with uploadId, version id, Idempotency-Key
    API->>DB: Short tx: insert VerifyUpload job, ids only, commit
    V->>DB: Claim job with fence, read session key, size, SHA-256
    V->>S: HEAD exact version with checksum mode
    V->>DB: Metadata-only result
    API->>DB: Bounded wait with no open tx, re-authorize, then one locked tx rechecks session and result binding, pins and finalizes
    API-->>B: 202 finalized, or an existing mismatch code, or 503 retryable
    V->>DB: Claim scan job
    V->>S: GET exact pinned version
    V->>AV: INSTREAM bytes
    AV-->>V: Verdict
    V->>DB: scan_attempts proof under attempt fence
    V->>S: After the fenced proof commit, tag exact version with clean and proof id
    P->>DB: Claim promote job, require latest clean proof and matching tag proof id
    P->>C: CopyObject from pinned version id, tag-gated, copy-only destination
    P->>C: HEAD checksum mode, compare with pinned SHA-256
    P->>DB: Clean with clean version id
    B->>API: Download request, authorized and audited
    API-->>B: Signed GET of exact clean version, 1 to 5 min
```

### Diagram 2: IAM and trust boundaries (D8; KMS per SSE-KMS baseline)
```mermaid
flowchart LR
    subgraph APIH["API task role"]
      US["Upload signer<br/>PutObject staging prefix<br/>kms GenerateDataKey staging"]
      DS["Download signer<br/>GetObjectVersion clean<br/>kms Decrypt clean"]
    end
    subgraph SCAN["Scan/verify task role"]
      SR["GetObjectVersion staging<br/>GetObject staging only if discovery option i<br/>Put and DeleteObjectVersionTagging staging<br/>kms Decrypt staging<br/>no clean, no list"]
    end
    subgraph AVT["clamd task role, shared by clamd and sync sidecar"]
      AV["GetObject on signature-mirror prefix only<br/>kms Decrypt on mirror key only<br/>no document bucket, document key or database"]
    end
    subgraph PROM["Promote/export task role"]
      PR["Copy from staging only if tag scan=clean<br/>PutObject and GetObjectVersion clean, PutObject export<br/>kms Decrypt staging and clean<br/>kms GenerateDataKey clean and export"]
    end
    subgraph DELT["Lifecycle/deletion task role"]
      LD["DeleteObjectVersion only"]
    end
    subgraph UPT["Updater task role"]
      UP["PutObject signature-mirror bucket<br/>kms GenerateDataKey mirror key only"]
    end
    AD["Admin provisioning identity<br/>IaC only, MFA, not in runtime"]
    MIRB[(signature mirror)]
    STG[(staging)]
    CLN[(clean)]
    EXP[(export)]
    US -->|PUT via grant| STG
    SR -->|HEAD and GET exact version| STG
    SR -->|INSTREAM| AV
    UP --> MIRB
    AV -->|GetObject via sidecar| MIRB
    PR -->|tag-gated copy| STG
    PR --> CLN
    PR --> EXP
    DS -->|GET via grant| CLN
    LD -.->|precise deletes after grant expiry| STG
    LD -.-> CLN
    LD -.-> EXP
    AD -.->|config, policies, lifecycle, keys| STG
    US -.->|DENIED read, tag, delete, list| STG
    SR -.->|DENIED clean, delete, list| CLN
```

### Diagram 3: network and residency (Fargate, eu-central-1, proposed)
```mermaid
flowchart TB
    U["Browsers: business and recipient"] -->|HTTPS| EDGE["CDN, WAF, TLS<br/>app origins"]
    U -->|"HTTPS, separate site, no cookies"| S3[("S3 eu-central-1<br/>staging, clean, export<br/>SSE-KMS")]
    EDGE --> WEB["Next.js portal"]
    WEB --> API["API tasks"]
    subgraph VPC["VPC eu-central-1"]
      API
      WRK["Scan/verify, promote, deletion tasks"]
      DB[("PostgreSQL, private")]
      subgraph ISO["Scanner subnet, no internet route"]
        AV["clamd task<br/>read-only root, drop ALL, non-root<br/>bind-mount spool on encrypted ephemeral storage"]
      end
      subgraph PUB["Updater subnet"]
        UPD["Signature updater<br/>PutObject mirror bucket, GenerateDataKey mirror key<br/>no document permissions"]
        PX["FQDN proxy task<br/>ClamAV CDN allow-list"]
      end
      MIR[("Signature mirror bucket<br/>SSE-KMS mirror key")]
      EP["Interface endpoints: ECR api, ECR dkr, Logs"]
      GW["S3 gateway endpoint<br/>scanner policy: ECR layer bucket and mirror only"]
    end
    API --> DB
    WRK --> DB
    WRK -->|3310, security group| AV
    UPD --> PX
    UPD --> MIR
    AV --> EP
    AV --> GW
    GW --> MIR
    API --> S3
    WRK --> S3
    S3 -.->|"clean only, same Region, separate backup account"| BK[("Backup account")]
    API -.-> SEC["KMS and Secrets Manager"]
    WRK -.-> MON["CloudWatch: no PII, no file names"]
```

### Diagram 4: failure, retry and reconciliation
```mermaid
flowchart TD
    A[PUT with grant] -->|200| F[Finalize]
    A -->|"412: current object exists"| F
    A -->|"409: racing delete"| R1{Grant still valid?}
    R1 -->|yes| A
    R1 -->|no| E1[UPLOAD_EXPIRED: new grant after re-authorization]
    A -->|"403: size, checksum or signature"| E2[Rejected, nothing stored]
    A -->|"timeout or 5xx"| R2[Retry same PUT once, then finalize] --> F
    F -->|"verified size and SHA-256"| S[Scan exact pinned version]
    F -->|"mismatch or version missing"| T1[Existing FinalizeUpload code: terminal for this session]
    F -->|"verifier unavailable or timeout"| E3[503 retryable, same Idempotency-Key]
    S -->|clean| P[Tag-gated copy to clean]
    S -->|"signature detection"| Q[infected, quarantined, no manual release]
    S -->|"size, recursion, file-count or encryption limit"| C1[One confirmation retry at concurrency 1]
    C1 -->|"same result"| T2[invalid, scan_failed, new upload needed]
    C1 -->|clean| P
    S -->|"transient: MaxScanTime under load, spool, connection"| RS{Retry budget left?}
    S -->|"scanner failure: unavailable, malformed, stale signatures"| RS
    RS -->|yes| S
    RS -->|no| T3[error, scan_failed, no release, alert]
    P -->|"checksum verified"| OK[clean: downloadable after authorization]
    P -->|"mismatch or ambiguous write"| O[Orphan recorded]
    O --> SW[Daily reconciliation with S3 Inventory]
    SW --> DEL[Precise deletes: expired staging after grant expiry, exports, orphans]
```
