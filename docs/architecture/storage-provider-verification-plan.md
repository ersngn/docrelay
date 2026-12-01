# Production storage provider remote verification plan (D01-T03)

**Status:** plan only. **BLOCKED:** no approved disposable, non-production cloud sandbox exists. On 2026-12-01 no
cloud credentials were present in the environment, there was no `~/.aws` or `~/.azure`, and no documented storage
sandbox. Nothing in this plan was executed. Running it requires the owner authorization in §5.

Target: the ADR-017 primary candidate, **Amazon S3 in eu-central-1**. The same cases apply to any fallback
provider; non-S3 providers need adapter equivalents. SeaweedFS results (D01-T01/T02) are **not** evidence for S3.

## 1. Environment requirements
- **Account:** a new, empty AWS account (or one dedicated to DocRelay test work) under the owner's
  organization, with **no production data or credentials**. An AWS Budget of **$10** with alerts at $2 and $5
  (alerts only, unless Budget Actions or an SCP enforce a stop).
- **Resources (created by IaC or a reviewed script, deleted afterwards):**
  - three buckets: `drtest-staging-*`, `drtest-clean-*`, `drtest-probe-*`;
  - versioning, Block Public Access (account and bucket), Object Ownership "bucket owner enforced";
  - CORS on staging only;
  - lifecycle rules on staging.
- **Identities:** IAM roles with policies mirroring Diagram 2 of the evaluation (upload signer, scan reader,
  promoter, download signer, lifecycle/deletion, and an admin for setup only). Short-lived STS sessions only,
  assumed by a human-run test harness. No long-lived access keys.
- **Data:** synthetic payloads only (random bytes, the generated PDF/OOXML shapes, the EICAR test string
  assembled at runtime for GuardDuty). Maximum object 25,000,001 bytes; total transfer < 2 GB.
- **Client:** the existing spike project, retargeted by configuration (endpoint, Region, HTTPS), plus the
  Chromium probe for CORS. This needs no new dependency: AWSSDK.S3 4.1.3.1 is already approved for test use.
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
| RV-20 | Version selection after a replay: the verifier pins the client-reported version only after size + SHA-256 verification; never "latest"; works without list permissions | As described | G-S03, R2, R3 |
| RV-21 | CORS preflight with `x-amz-checksum-sha256` (and `If-None-Match` if used) from a real `File` body in Chromium; only `x-amz-version-id` exposed | Allowed for the recipient origin only | G-S07, R16, R17 |
| RV-22 | Scan/verify role cannot read, list or delete in clean; promoter cannot read staging | 403 | G-S06, D8 |
| RV-23 | Conditional write: a bucket policy requiring `If-None-Match: *` on staging PUT; a second PUT with the same grant → 412; a PUT without the header → 403 | Single-use grant | G-S03, R2, R7 |
| RV-17 (optional) | GuardDuty Malware Protection for S3 on the staging bucket: the EICAR object returns `THREATS_FOUND` in EventBridge with `versionId`; latency recorded | Recorded | G-S08 (option) |

## 3. Acceptance criteria
- **Blocking set:** RV-01..RV-16 and RV-18..RV-23 (RV-17 is optional; RV-23 decides only the single-use
  enhancement). Each either passes or has its failure recorded with an alternative (for example, RV-04
  fails → switch to Option B and run RV-14; RV-14 also fails → mediated upload).
- Every case records the request, the response status, the S3 error code and the stored version count, with
  **no URLs, signatures or credentials in the evidence**.
- Results are added to `docs/evidence/` as **VERIFIED_REMOTE_SYNTHETIC** with the date, Region and SDK version.

## 4. Cost and cleanup
- **Estimated maximum cost: < $5.**
  - storage: a few GB for under a day;
  - requests: under 10,000;
  - egress: under 2 GB, ≈ $0.18;
  - GuardDuty (optional): under 1 GB, ≈ $0.13 plus per-object fees;
  - an AWS Budget of $10 with alerts. **A budget only alerts**; a hard stop needs Budget Actions or an SCP, and the
    operator must watch spend during the run.
- **Cleanup:**
  - delete every object version and delete marker in each bucket (ListObjectVersions → DeleteObjects);
  - abort open multipart uploads;
  - delete the buckets, roles and policies, and disable any GuardDuty malware protection plan;
  - verify an empty resource inventory (and Cost Explorer the next day);
  - record the cleanup in the evidence file.

## 5. Required owner authorization (none given yet)
1. Approval to create or use a disposable AWS test account (who owns it and how it is billed). Claude must not
   create accounts, enter payment details or accept terms.
2. Approval of the IAM roles and resources above and the $10 budget cap.
3. Approval to use the D01 test dependencies against a remote provider (they are currently approved for local
   test infrastructure and CI).
4. Agreement that only synthetic data is used and that credentials are short-lived, held only by the human
   operator's session, and never committed or sent to any third-party tool.

**Blocking production conditions:** without the blocking set (RV-01..RV-16, RV-18..RV-23), the production
provider is not verified, ADR-017
cannot move beyond Proposed for the storage-mechanism parts, and D01's production-provider verification is not
complete.
