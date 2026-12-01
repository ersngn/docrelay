# AWS storage sandbox runbook (D01 remote validation, documentation only)

**Status:** proposed. **Nothing in this document is authorized or has been executed.**
- **Commands:** every command is an example with placeholders. Every command that creates, changes or deletes
  a cloud resource is marked **[FUTURE-AUTH]** and may run only inside a phase the owner has authorized in
  writing (work package §6).
- **Read-only commands:** these are marked **[FUTURE-RO]**. They are also run only in an authorized session.
- **This preparation task** created no account, inspected no credentials and called no AWS API.

**Rules that apply to every phase:**
- **Synthetic data only.** No customer documents, no production data, no production account, no production
  credentials.
- **Credentials:**
  - Role credentials are short-lived (≤ 1 hour). Identity Center sign-in with AWS CLI v2 **does write files**:
    the SSO token goes to `~/.aws/sso/cache` and can outlive one role session; role credentials go to
    `~/.aws/cli/cache`.
  - **Credentialed commands run only in a terminal and OS user account that no AI agent controls.** An AI
    coding agent with shell access on the same user account could read those caches or run `aws` as the
    operator, so the agent never receives `AWS_PROFILE`, the caches or a shell in that account.
  - At the end of every session: run `aws sso logout`, delete `~/.aws/cli/cache`, and confirm
    `~/.aws/sso/cache` is empty.
  - The Identity Center access-portal session is set short (for example 1 hour).
  - They are never written to the repository, evidence, logs, chat, issue comments or third-party tools
    (memory, graph, routing or diagnostic tools: `.claude/rules/data-boundaries.md`).
  - Never paste credentials, MFA codes, passwords, private keys, presigned URLs or signed query strings into
    a chat with an AI assistant.
- **Allowed scope:** only resources in the authorized inventory (`storage-remote-validation-resource-budget.md`
  §2), only in **eu-central-1**, only with the `drtest-<RUN_ID>` prefix and tags.
- **No silent fallback:** a remote test target is never silently replaced by SeaweedFS or another endpoint
  (§6.4).

## 1. Roles of people
| Role | Who | Responsibility |
|---|---|---|
| Owner | product/engineering owner | Creates and pays for the account, accepts AWS terms, authorizes each phase, holds root/MFA |
| Operator | a human engineer (may be the owner) | Runs setup, tests and cleanup in an authorized session; watches cost; stops the run |
| Reviewer | a second person or a reviewing agent with **no AWS access** | Reviews sanitized evidence only |
| AI assistant | — | May prepare scripts and read sanitized output in a **future authorized** session. Never creates accounts, enters payment details, accepts terms, holds root or MFA, or sees raw credentials |

## 2. Account options
| | **A. Member account in AWS Organizations (recommended)** | B. Standalone account |
|---|---|---|
| Isolation | Separate account; closed or suspended by the management account | Separate account |
| Service control policies (SCPs) | **Available**: Region and service limits, no IAM users or access keys, a stop SCP. SCPs never affect the management account, so the sandbox must be a **member** | **Not available** |
| Human access | IAM Identity Center with permission sets (short-lived role sessions, MFA) | Identity Center account instances cannot grant AWS account access, so access is an IAM user with MFA that only assumes roles (has long-lived password credentials), or the root user (not acceptable) |
| Root credentials | Centralized root access management can remove member root credentials (to be confirmed before use). The emergency path then becomes `sts:AssumeRoot` from the management account with the `S3UnlockBucketPolicy` task policy | Root password and MFA held by the owner |
| Billing | Consolidated in the management account; Budgets and Cost Explorer there | Per account |
| Cost of the structure | Free | Free |
| If the owner has no AWS account yet | Create a **new, empty management account** (no workloads), enable Organizations with all features, create the sandbox **member** account | — |

**Free plan note.** New AWS accounts may start on a credit-based free plan that is limited to select services
and closes after 6 months (aws.amazon.com/free, 2026-12-02).
- **Before the first phase,** the owner checks whether S3, KMS and IAM (Phase 1) and ECS, ECR and VPC
  endpoints (Phase 2) are available on the plan.
- **If any service is missing,** the owner chooses the paid plan. That is the owner's decision.
- **Joining an Organization:** reportedly, free-plan accounts cannot join one (medium confidence; verify on
  the setup date). A member sandbox account is therefore expected to be on the paid plan.

## 3. One-time account setup (owner, human only)
### 3.1 Account and root protection
1. Create the management account (if needed) and the member account `docrelay-storage-sandbox`. Use an email
   alias controlled by the owner. **Do not share it in the repository.**
2. Enable MFA on every root user. Create **no** root access keys. Store root recovery material offline.
3. Enable IAM Identity Center in the management account and require MFA.
4. Enable account-level S3 Block Public Access in the sandbox account. Keep the default (`BucketOwnerEnforced`,
   ACLs disabled) on every bucket.
5. Turn on billing visibility (Cost Explorer) in the management account. Create the budget in §8.1.
6. **Record:** the sandbox account id in the owner's private notes (**not** in the repository), and the
   permission-set names.

### 3.2 Permission sets (session duration 1 hour; MFA)
| Permission set | Purpose | Key limits |
|---|---|---|
| `DrSandboxBootstrap` | One-time creation of `drtest-boundary`, `drtest-boundary-p2` (Phase 2 only) and `drtest-stop` in the sandbox account. SCP and RCP attachments are made by the owner **in the management account**, not through this permission set | Used by the owner only, once per program. It is the only broad human role in the sandbox and is **never** used by tests or runtime roles. Removed or unassigned after bootstrap |
| `DrSandboxSetupAdmin` | Creates and configures `drtest-` resources | §4.1 row H1 |
| `DrSandboxTestRunner` | Assumes `/drtest/` runtime roles only | §4.1 row H2 |
| `DrSandboxCleanup` | Deletes `drtest-` resources; exempt from stop controls | §4.1 row H3 |

### 3.3 Region and service restriction (SCP on the sandbox OU)
This is based on the AWS "deny by requested Region" example. Global services must be exempted with
`NotAction`. AWS's example lists `cloudfront:*`, `iam:*`, `organizations:*`, `route53:*` and `support:*`, and
says to add other global services in use. STS is **not** in the example. This plan uses regional STS endpoints
and adds `sts:*` only if verification shows it is needed. **The SCP is not assumed effective until preflight
check G-03 passes.**

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Sid": "DenyOutsideFrankfurt",
      "Effect": "Deny",
      "NotAction": ["iam:*", "organizations:*", "support:*", "budgets:*", "ce:*", "health:*", "account:*",
                    "sso:*", "identitystore:*", "cloudfront:*", "route53:*"],
      "Resource": "*",
      "Condition": {"StringNotEquals": {"aws:RequestedRegion": "eu-central-1"}}
    },
    {
      "Sid": "DenyServicesOutsideThePhase",
      "Effect": "Deny",
      "NotAction": ["s3:*", "kms:*", "iam:*", "sts:*", "cloudtrail:LookupEvents", "budgets:*", "ce:*",
                    "sso:*", "identitystore:*", "health:*", "support:*", "tag:GetResources"],
      "Resource": "*",
      "Condition": {"ArnNotLike": {"aws:PrincipalArn": "arn:aws:iam::<ACCOUNT_ID>:role/aws-reserved/sso.amazonaws.com/*AWSReservedSSO_DrSandboxBootstrap_*"}}
    },
    {
      "Sid": "NoLongLivedCredentials",
      "Effect": "Deny",
      "Action": ["iam:CreateUser", "iam:CreateAccessKey", "iam:CreateLoginProfile"],
      "Resource": "*"
    }
  ]
}
```
- **Phase 2 additions:** add `ecs:*`, `ecr:*`, `logs:*` and the needed `ec2:` VPC actions to the
  `DenyServicesOutsideThePhase` statement **only** for Phase 2.
- **Optional items need their actions too:**
  - an authorized CloudTrail trail: `cloudtrail:CreateTrail`, `PutEventSelectors`, `StartLogging`,
    `StopLogging`, `DeleteTrail`;
  - IAM Access Analyzer: `access-analyzer:*`.
- **Order of reversion:** an SCP is narrowed back only **after** that phase's cleanup is verified. Otherwise
  the SCP itself would deny the cleanup.
- **Resource control policy (RCP), sandbox OU:** deny S3, KMS and STS access by principals outside the
  organization (`aws:PrincipalOrgID` not equal to the organization id). This backs up the trust-policy review,
  because the boundary limits what a role can do, not who can assume it.
- **Trust-policy changes:** `iam:UpdateAssumeRolePolicy` is denied to the setup admin outside the setup step
  (§4.4).
- **External-access check:** IAM Access Analyzer external-access findings are checked after setup. This is
  mandatory; there must be zero findings for `drtest-` resources.
- **Review notes:**
  - `iam:*` is excluded from the Region deny because IAM is global. IAM escalation is controlled in §4.4
    instead.
  - The service allowlist is the second line of defence against unexpected spend (for example EC2 or NAT in
    Phase 1).

## 4. IAM and KMS authorization design
### 4.1 Identity matrix
- **Paths and boundaries:** all IAM roles live on path `/drtest/` and carry the permissions boundary
  `drtest-boundary` (§4.3).
- **Trust policies:**
  - Phase 1 runtime roles trust **only** the `DrSandboxTestRunner` permission-set role (by
    `aws:PrincipalArn`).
  - Phase 2 task roles trust `ecs-tasks.amazonaws.com`, with `aws:SourceAccount` and `aws:SourceArn`
    conditions (confused-deputy protection).
- **Sessions:** maximum 1 hour. With role chaining, a session is limited to 1 hour anyway.
- **Assume and pass rights:** no runtime role may assume another role or pass a role (`sts:AssumeRole`,
  `iam:PassRole` denied by the boundary).

**Human identities and Phase 1 roles:**

| # | Identity | Trust | Allowed (summary) | Explicitly denied | Resource scope | KMS | Negative tests |
|---|---|---|---|---|---|---|---|
| H1 | Setup admin (`DrSandboxSetupAdmin`) | Identity Center, MFA | Create and configure `drtest-*` buckets; create KMS keys with the run tags; administer keys tagged `docrelay:run-id`; create, delete and attach policies for roles under `/drtest/` **only with** `iam:PermissionsBoundary` = `drtest-boundary`; `iam:PassRole` only for `/drtest/` roles to `ecs-tasks.amazonaws.com` (Phase 2); budgets read | `iam:CreateUser`, `CreateAccessKey`, `DeleteRolePermissionsBoundary`, `PutRolePermissionsBoundary` (other boundaries), `CreatePolicyVersion` / `DeletePolicy` on `drtest-boundary`; `kms:Decrypt` / `GenerateDataKey` (no data use); `s3:GetObject*` on test buckets; `organizations:*`, `account:*` | `drtest-*`, `/drtest/` | admin only | G-04: creating a role without the boundary fails; G-05: the admin cannot decrypt |
| H2 | Test runner (`DrSandboxTestRunner`) | Identity Center, MFA | `sts:AssumeRole` (no `sts:TagSession`) on `arn:aws:iam::<ACCOUNT_ID>:role/drtest/*` | everything else (no direct data access, so every data call is attributable to a role under test) | `/drtest/` roles | none | G-06: direct S3 access denied |
| H3 | Cleanup (`DrSandboxCleanup`) | Identity Center, MFA | `iam:AttachRolePolicy` on `/drtest/*` only where `iam:PolicyARN` = `drtest-stop` (emergency stop); S3: list versions and multipart uploads, `DeleteObjectVersion`, `AbortMultipartUpload`, `DeleteBucketPolicy`, `DeleteBucket` on `drtest-*`; KMS: `ScheduleKeyDeletion`, `DisableKey`, `RevokeGrant`, `ListResourceTags`, `DescribeKey` on run-tagged keys; IAM delete on `/drtest/`; Phase 2: ECS/ECR/logs/EC2 delete actions on run-tagged resources; read inventory | create or modify anything except deletion and attaching `drtest-stop` | run-tagged | no data use | exempt from `drtest-stop` and the stop SCP (§8.2) |
| R1 | `drtest-upload-signer` (`upl`) | H2 | `s3:PutObject` on `arn:aws:s3:::<STG>/ws/*` and, for RV-27.3 attribution only, on `<STG>/rv27-control/*` | `s3:GetObject*`, `s3:*Tagging`, `s3:Delete*`, `s3:List*`, all bucket configuration | staging `ws/*` | `kms:GenerateDataKey` on K-STG (ViaService S3; bucket encryption context); on K-DEC only for `rv27-control/` | RV-07, 18, 27, 31 |
| R2 | `drtest-upload-signer-alt` (`upl-alt`) | H2 | identical to R1 | as R1 | as R1 | as R1 | RV-13.5 (credential swap) |
| R3 | `drtest-scan-verify` (`sv`) | H2 | `s3:GetObjectVersion`, `s3:GetObjectVersionTagging`, `s3:PutObjectVersionTagging`, `s3:DeleteObjectVersionTagging` on staging. It writes both D8 tags: `docrelay-scan=clean` and `docrelay-scan-proof=<committed proof id>`; `s3:GetObjectVersionAttributes` only in the RV-26 variant that needs it | `s3:GetObject` (no latest reads), clean (all), `s3:List*`, `s3:Delete*` (objects) | staging | `kms:Decrypt` on K-STG | RV-22.1, 24e, 35 |
| R4 | `drtest-scan-verify-disc` (`sv-disc`) | H2 | R3 + `s3:GetObject` on staging (discovery option i) | as R3 | staging | as R3 | RV-34.1, 36.1 |
| R5 | `drtest-promote-export` (`pe`) | H2 | `s3:GetObjectVersion` on staging **with** `s3:ExistingObjectTag/docrelay-scan` = `clean`; `s3:GetObjectVersionTagging` on staging (reads the proof-id tag, which the harness compares with the latest database proof); `s3:PutObject` on clean **only with** `s3:x-amz-copy-source` like `<STG>/ws/*` (copies use `x-amz-tagging-directive: REPLACE` with **no** tags, per ADR-017 D8, so no `s3:PutObjectTagging`); `s3:GetObjectVersion` on clean (read-back); `s3:PutObject` on export (if authorized) | staging tag writes, `s3:Delete*`, `s3:List*`, `s3:GetObject` (latest) | staging (tag-gated), clean, export | Decrypt K-STG, K-CLN; GenerateDataKey K-CLN, K-EXP | RV-22.2, 24a–f |
| R6 | `drtest-download-signer` (`dl`) | H2 | `s3:GetObjectVersion` on clean | `s3:GetObject` (so a grant without `versionId` fails), staging, writes, lists | clean | Decrypt K-CLN | RV-16, 27.2 |
| R7 | `drtest-api-composite` (`api`) | H2 | R1 ∪ R6 (models one production API task role) | staging reads of any kind | as R1/R6 | as R1/R6 | RV-31.1 |
| R8 | `drtest-deletion` (`del`) | H2 | `s3:DeleteObjectVersion` on staging, clean, export | `s3:DeleteObject` (no delete markers), reads, writes, lists | buckets | none | RV-15.2 |
| R9 | `drtest-observer` (`obs`) | H2 | `s3:ListBucket`, `s3:ListBucketVersions`, `s3:ListBucketMultipartUploads`, `s3:GetBucket*`, `s3:GetAccountPublicAccessBlock`, `s3:GetEncryptionConfiguration`, `s3:GetLifecycleConfiguration`, `s3:GetObjectVersionTagging`; `iam:SimulateCustomPolicy` (attribution, RV-07.3); `kms:DescribeKey`, `GetKeyPolicy`, `GetKeyRotationStatus`; `cloudtrail:LookupEvents` | `s3:GetObject*` (no data), all writes, KMS data use | test buckets and keys | none | — |
| R10 | `drtest-grant-probe` (`gp`) | H2 | `s3:GetObject`, `s3:GetObjectVersion`, `s3:PutObject` (**no** tagging actions), `s3:DeleteObject`, `s3:DeleteObjectVersion` on test buckets (clean writes still limited by the copy-only bucket deny); used **only** to sign grants that separate signature binding from IAM (TMP-06/08 pattern) and to create delete markers | bucket configuration, lists | test buckets | Decrypt and GenerateDataKey on K-STG, K-CLN | RV-13.4, 15.3, 18 attribution |
| R11 | `drtest-kms-probe` (`kp`) | H2 (with a **session policy** per RV-26 combination) | `s3:GetObjectVersion`, `s3:GetObjectAttributes`, `s3:GetObjectVersionAttributes` on staging | — | staging | Decrypt and GenerateDataKey on K-STG (narrowed per run) | RV-26, 27.1 |
| R12 | `drtest-kms-probe-nodecrypt` | H2 | R11 without any KMS permission in the role **and** key policy | — | staging | none | RV-26 cross-check: session-policy narrowing equals a real absence |

**Phase 2 and Phase 3B identities:**

| # | Identity | Trust | Allowed | Denied | KMS | Negative tests |
|---|---|---|---|---|---|---|
| R13 | `drtest-clamd-task` (shared by clamd and the sync sidecar) | ecs-tasks, SourceArn = the cluster | `s3:GetObject` on `<MIR>/*`. Phase 2 roles carry `drtest-boundary-p2` (adds ECR pull and Logs write) instead of `drtest-boundary` | every document bucket, `s3:List*`, writes | Decrypt K-MIR only | RV-37.1–37.2 |
| R14 | `drtest-clamd-exec` (execution role) | ecs-tasks | `ecr:GetAuthorizationToken` (`*`), `ecr:BatchGetImage`, `ecr:GetDownloadUrlForLayer` on the repo; `logs:CreateLogStream`, `logs:PutLogEvents` on the log group | everything else | none | RV-37.3 (not reachable from containers) |
| R15 | `drtest-sig-updater` (`upd`) | ecs-tasks | `s3:PutObject` on `<MIR>/*` | document buckets and keys; reads | GenerateDataKey K-MIR; **Decrypt K-MIR only if multipart uploads are used and the owner approves it** (RV-37.4) | RV-37.4 |
| R16 | `drtest-driver-task` | ecs-tasks | **no AWS permissions** (payloads generated in process) | all | none | — |
| R17 | `drtest-driver-exec`, `drtest-upd-exec` | ecs-tasks | as R14 for their images | as R14 | none | — |
| R18 | `drtest-verifier-host` (only if D4-c1 is evaluated in P3B) | ecs-tasks or EC2 | as R3 (+ `s3:GetObject` under option i); network ingress only from the API security group | as R3 | Decrypt K-STG | RV-33.1 |
| R19 | Phase 3B harness roles | ecs-tasks or EC2 | as R7 (API) and R3/R5 (worker) | as those | as those | RV-32.5 |

### 4.2 KMS key policies
- **One customer managed symmetric key per bucket.** Rotation is enabled.
- **Key administration:** granted to `DrSandboxSetupAdmin` (through `aws:PrincipalArn` with the account root
  as principal). Administration covers Create, Describe, Enable, Disable, Put*, Update*, Revoke*, Tag*,
  ScheduleKeyDeletion and CancelKeyDeletion, but **no** Encrypt, Decrypt or GenerateDataKey.
- **Key use** is granted to named roles only, with:
  - `kms:ViaService` = `s3.eu-central-1.amazonaws.com`;
  - `kms:EncryptionContext:aws:s3:arn` = the **bucket** ARN. With Bucket Keys, S3 uses the bucket ARN as the
    encryption context, so object-ARN conditions would fail.
- **Cleanup and observer statements**, with the account root as principal and an `aws:PrincipalArn`
  condition, **without** `kms:ViaService`:
  - `DrSandboxCleanup`: `ScheduleKeyDeletion`, `DisableKey`, `RevokeGrant`, `ListGrants`, `DescribeKey`,
    `ListResourceTags`;
  - `drtest-observer`: `DescribeKey`, `GetKeyPolicy`, `GetKeyRotationStatus`.
  Without these, cleanup could fail while the keys keep billing, and RV-29 could not read the configuration.
- **Lockout:** do not remove the administration statement. KMS's lockout safety check is never bypassed.
- **Bucket Key caching:**
  - S3 reuses a bucket-level data key for a period. Fewer KMS calls appear in CloudTrail (RV-30).
  - A revoked key-policy grant may take effect with a delay (RV-28, R21).
- **Optional asymmetric key** (KMS-signed proof feasibility): `kms:Sign` for `sv`, `kms:Verify` for `pe`.
  Separately authorized. It does not accept the mitigation.
- **Pending deletion:** a key scheduled for deletion cannot be used and is not charged, but it is **not
  deleted** until the waiting period ends.

### 4.3 Policy templates (illustrative; reviewed before any use; placeholders only)
**Permissions boundary `drtest-boundary`** (the maximum for every `/drtest/` role):
```json
{
  "Version": "2012-10-17",
  "Statement": [
    {"Sid": "DataPlaneOnTestResources", "Effect": "Allow",
     "Action": ["s3:GetObject", "s3:GetObjectVersion", "s3:GetObjectAttributes", "s3:GetObjectVersionAttributes",
                "s3:PutObject", "s3:PutObjectTagging", "s3:GetObjectTagging", "s3:GetObjectVersionTagging", "s3:PutObjectVersionTagging",
                "s3:DeleteObjectVersionTagging", "s3:DeleteObject", "s3:DeleteObjectVersion",
                "s3:ListBucket", "s3:ListBucketVersions", "s3:ListBucketMultipartUploads", "s3:GetBucket*",
                "s3:GetEncryptionConfiguration", "s3:GetLifecycleConfiguration",
                "kms:Decrypt", "kms:GenerateDataKey", "kms:DescribeKey", "kms:GetKeyPolicy",
                "kms:GetKeyRotationStatus", "cloudtrail:LookupEvents"],
     "Resource": "*",
     "Condition": {"StringEquals": {"aws:RequestedRegion": "eu-central-1"}}},
    {"Sid": "NoControlPlane", "Effect": "Deny",
     "Action": ["iam:*", "sts:AssumeRole", "organizations:*", "s3:PutBucket*", "s3:DeleteBucket*",
                "s3:PutEncryptionConfiguration", "s3:PutLifecycleConfiguration", "s3:PutAccountPublicAccessBlock",
                "s3:PutBucketPublicAccessBlock", "s3:PutBucketOwnershipControls", "s3:PutObjectAcl",
                "kms:Create*", "kms:Put*", "kms:ScheduleKeyDeletion", "kms:CreateGrant", "kms:Disable*"],
     "Resource": "*"}
  ]
}
```
- **The boundary grants nothing by itself.** Each role's own policy grants the narrow subset in §4.1. The
  boundary's `Resource: "*"` is narrowed in the real document to the run's bucket and key ARNs.
- **Attribution (RV-07.3):** the boundary's `NoControlPlane` statement also denies configuration actions, and
  production roles will have no such boundary. A denial in RV-07.3 is therefore attributed with
  `iam:SimulateCustomPolicy`, run on the role's own policy **without** the boundary; the denying policy is
  recorded. Otherwise the result would only prove the sandbox boundary.
- **Phase 2:** `drtest-boundary-p2` additionally allows `ecr:GetAuthorizationToken`, `ecr:BatchGetImage`,
  `ecr:GetDownloadUrlForLayer`, `logs:CreateLogStream` and `logs:PutLogEvents` on the run's repository and log
  group.

**Staging bucket policy (excerpt):**
```json
{
  "Version": "2012-10-17",
  "Statement": [
    {"Sid": "TlsOnly", "Effect": "Deny", "Principal": "*", "Action": "s3:*",
     "Resource": ["arn:aws:s3:::<STG>", "arn:aws:s3:::<STG>/*"],
     "Condition": {"Bool": {"aws:SecureTransport": "false"}}},
    {"Sid": "UploadGrantAge", "Effect": "Deny", "Principal": "*", "Action": "s3:PutObject",
     "Resource": "arn:aws:s3:::<STG>/*",
     "Condition": {"NumericGreaterThan": {"s3:signatureAge": "900000"}}},
    {"Sid": "NoOtherKmsKeyWhenNamed", "Effect": "Deny", "Principal": "*", "Action": "s3:PutObject",
     "NotResource": "arn:aws:s3:::<STG>/rv27-control/*",
     "Condition": {"Null": {"s3:x-amz-server-side-encryption-aws-kms-key-id": "false"},
                   "StringNotEquals": {"s3:x-amz-server-side-encryption-aws-kms-key-id": "<K_STG_ARN>"}}},
    {"Sid": "NoOtherEncryptionWhenNamed", "Effect": "Deny", "Principal": "*", "Action": "s3:PutObject",
     "Resource": "arn:aws:s3:::<STG>/*",
     "Condition": {"Null": {"s3:x-amz-server-side-encryption": "false"},
                   "StringNotEquals": {"s3:x-amz-server-side-encryption": "aws:kms"}}},
    {"Sid": "OnlyScanVerifyWritesVersionTags", "Effect": "Deny", "Principal": "*",
     "Action": ["s3:PutObjectTagging", "s3:PutObjectVersionTagging", "s3:DeleteObjectTagging", "s3:DeleteObjectVersionTagging"],
     "Resource": "arn:aws:s3:::<STG>/*",
     "Condition": {"ArnNotLike": {"aws:PrincipalArn": [
        "arn:aws:iam::<ACCOUNT_ID>:role/drtest/drtest-scan-verify",
        "arn:aws:iam::<ACCOUNT_ID>:role/drtest/drtest-scan-verify-disc"]}}},
    {"Sid": "VersionDeleteOnlyByDeletionRole", "Effect": "Deny", "Principal": "*",
     "Action": ["s3:DeleteObjectVersion"], "Resource": "arn:aws:s3:::<STG>/*",
     "Condition": {"ArnNotLike": {"aws:PrincipalArn": [
        "arn:aws:iam::<ACCOUNT_ID>:role/drtest/drtest-deletion",
        "arn:aws:iam::<ACCOUNT_ID>:role/drtest/drtest-grant-probe",
        "arn:aws:iam::<ACCOUNT_ID>:role/aws-reserved/sso.amazonaws.com/*AWSReservedSSO_DrSandboxCleanup_*"]}}}
  ]
}
```
- **Header-less uploads are allowed.** The KMS-key and encryption denies apply only when the header is
  present (`Null` = false). An upload that relies on the bucket's default encryption, which is what the
  bound PUT does (signed headers `content-length;host;x-amz-checksum-sha256`), is not denied. RV-27.3 sends
  the header naming `K-DEC`.
- **Clean bucket policy (excerpt)**, applied to every principal including `gp`. This is ADR-017 D8's
  copy-only deny:
  ```json
  {"Sid": "CopyOnlyIntoClean", "Effect": "Deny", "Principal": "*", "Action": "s3:PutObject",
   "Resource": "arn:aws:s3:::<CLN>/*",
   "Condition": {"StringNotLike": {"s3:x-amz-copy-source": ["<STG>/ws/*", "/<STG>/ws/*"]}}}
  ```
  - A missing `x-amz-copy-source` makes `StringNotLike` true, so a plain PUT is denied (RV-24c).
  - The copy-source value may carry a leading `/`, URL encoding or `?versionId=`. The exact matching
    behaviour is recorded in RV-24c.
  - The cleanup set needs no clean `PutObject`, so it is not exempted.
- **Download grant age** on clean:
  `{"Sid": "DownloadGrantAge", "Effect": "Deny", "Principal": "*", "Action": "s3:GetObject*", "Resource": "arn:aws:s3:::<CLN>/*", "Condition": {"NumericGreaterThan": {"s3:signatureAge": "300000"}}}`.
- **Every deny statement exempts the cleanup permission set** wherever cleanup needs that action.
- **Lockout fallback:** if a bucket policy ever locks out cleanup, the owner's emergency path is:
  - with member root credentials removed (centralized root access): from the management account,
    `sts:AssumeRoot` with the `S3UnlockBucketPolicy` task policy, after detaching any stop SCP that would deny
    it;
  - otherwise: the member account's root user.

**Promote/export policy (excerpt):**
```json
{
  "Version": "2012-10-17",
  "Statement": [
    {"Sid": "ReadOnlyCleanTaggedStaging", "Effect": "Allow", "Action": "s3:GetObjectVersion",
     "Resource": "arn:aws:s3:::<STG>/ws/*",
     "Condition": {"StringEquals": {"s3:ExistingObjectTag/docrelay-scan": "clean"}}},
    {"Sid": "ReadProofIdTag", "Effect": "Allow", "Action": "s3:GetObjectVersionTagging",
     "Resource": "arn:aws:s3:::<STG>/ws/*"},
    {"Sid": "CopyIntoClean", "Effect": "Allow", "Action": "s3:PutObject",
     "Resource": "arn:aws:s3:::<CLN>/ws/*",
     "Condition": {"StringLike": {"s3:x-amz-copy-source": "<STG>/ws/*"}}},
    {"Sid": "ReadBackClean", "Effect": "Allow", "Action": "s3:GetObjectVersion",
     "Resource": "arn:aws:s3:::<CLN>/ws/*"}
  ]
}
```
- `s3:ExistingObjectTag` is supported for GetObjectVersion. Whether CopyObject evaluates it on the source is
  **UNKNOWN** (RV-24b).
- A missing `x-amz-copy-source` makes `StringLike` false, so a plain PUT is not allowed for `pe`. The clean
  bucket's deny (above) makes this hold for **every** principal (RV-24c).
- **The tag is not a verdict.** The promoter reads `docrelay-scan-proof` and promotes only if it equals the
  latest committed proof id in the database (RV-24g.0 native read; RV-24g.2 harness comparison).

**Runtime role trust policy (Phase 1):**
```json
{
  "Version": "2012-10-17",
  "Statement": [{"Effect": "Allow", "Principal": {"AWS": "arn:aws:iam::<ACCOUNT_ID>:root"},
                 "Action": "sts:AssumeRole",
                 "Condition": {"ArnLike": {"aws:PrincipalArn": "arn:aws:iam::<ACCOUNT_ID>:role/aws-reserved/sso.amazonaws.com/*AWSReservedSSO_DrSandboxTestRunner_*"}}}]
}
```

### 4.4 Escalation review notes
- **Role creation:**
  - Only `DrSandboxSetupAdmin` can create roles.
  - Creation requires the boundary (`iam:PermissionsBoundary` condition on `CreateRole`, `PutRolePolicy`,
    `AttachRolePolicy`).
  - Removing or replacing the boundary, and editing the boundary policy itself, are denied.
- **PassRole:** only `/drtest/` roles, only to `ecs-tasks.amazonaws.com` (`iam:PassedToService`), only in
  Phase 2.
- **Bucket policy, BPA, versioning suspension and ACLs:**
  - denied to all runtime roles by the boundary (RV-07.3);
  - account-level BPA stops public policies even for the admin (RV-01);
  - the SCP can additionally deny `s3:PutAccountPublicAccessBlock`.
- **Cross-account access:**
  - no policy names another account;
  - key policies and bucket policies are checked by the observer for foreign principals (E-cfg);
  - IAM Access Analyzer (free for external-access findings) is an optional check.
- **KMS:** administration and use are separated. No runtime role can `CreateGrant`, `PutKeyPolicy` or
  schedule deletion.
- **Tagging:**
  - tag writes are a security signal in D8, so only `sv` and `sv-disc` may write staging tags. This is
    enforced by the staging bucket-policy deny, not only by role policies (RV-24e);
  - `pe` copies with REPLACE and no tags.
- **Trust policies:**
  - `iam:UpdateAssumeRolePolicy` is allowed to the setup admin only during setup (a time-bounded permission
    set assignment);
  - the RCP (§3.3) denies data access by principals outside the organization;
  - Access Analyzer must report no external access.
- **Deletion:** only `del` and `gp` (for delete markers in tests) and the cleanup set can delete.
- **Session policies (RV-26):** they narrow a role. When a resource policy names the role ARN, the session
  policy still limits the session; this is **to be confirmed** by the R12 cross-check, not assumed.

## 5. Naming, tagging and run identity
- **Run id:** `RUN_ID` = `d01-<YYYYMMDD>-<4 random hex>`.
- **Names:**
  - buckets `drtest-<RUN_ID>-stg-<6 random hex>` (no account id or personal data in names);
  - keys aliased `alias/drtest-<RUN_ID>-stg`;
  - roles `/drtest/drtest-<role>`.
- **Tags on every resource:**
  - `docrelay:purpose=d01-remote-validation`
  - `docrelay:run-id=<RUN_ID>`
  - `docrelay:phase=<1|2|3B>`
  - `docrelay:expires=<ISO-8601 UTC>`
  - `docrelay:cleanup-owner=<role alias, not a personal email>`

## 6. Phase 1 runbook (S3, KMS, IAM, browser)
### 6.1 Preflight (A)
Every item is checked, and the checklist is recorded in the run evidence (Appendix B):
1. **Authorization:** a written owner authorization for **Phase 1** exists. Record its reference (PR comment,
   decision record).
2. **Account:** the operator's session is in the expected sandbox account (G-01) and Region (G-02).
3. **Credentials:**
   - the session is short-lived (Identity Center, ≤ 1 h);
   - no long-lived keys exist on the workstation for this account;
   - the shell is in an OS account no AI agent controls (rules at the top of this document).
4. **Region and service limits** are in effect: G-03 is a negative check that creating a bucket in another
   Region is denied.
5. **Budget:** the budget and its alerts exist (§8.1), and the stop procedure (§8) has been read.
6. **No production:** no production account, data or credentials are configured in the shell (`AWS_PROFILE`
   points to the sandbox profile only).
7. **Tools:** the .NET SDK from `global.json`, the Chromium build from the repository's Playwright pin, and the
   AWS CLI v2 version are recorded.
8. **Run id** is chosen. No resources with that run id exist yet (G-07).
9. **Cleanup access:** the cleanup permission set can be assumed (G-08, read-only check).

Example preflight commands **[FUTURE-RO]**. Placeholders only; outputs are checked, **not pasted** into chats
or evidence except the sanitized booleans:
```sh
export AWS_REGION=eu-central-1 AWS_DEFAULT_REGION=eu-central-1
# G-01: account check. Compare only; never print the id into shared logs.
test "$(aws sts get-caller-identity --query Account --output text)" = "$EXPECTED_SANDBOX_ACCOUNT_ID" && echo "G-01 PASS" || echo "G-01 FAIL: STOP"
# G-02: Region pinned
test "$(aws configure get region)" = "eu-central-1" && echo "G-02 PASS" || echo "G-02 FAIL: STOP"
# G-07: no leftover resources for this run id
aws resourcegroupstaggingapi get-resources --tag-filters Key=docrelay:run-id,Values="$RUN_ID" --query 'length(ResourceTagMappingList)'
aws s3api list-buckets --query "Buckets[?starts_with(Name, 'drtest-${RUN_ID}')].Name"
```
- **G-03** **[FUTURE-AUTH]**: as `DrSandboxSetupAdmin` (whose IAM policy **allows** creating `drtest-*`
  buckets), attempt to create `drtest-<RUN_ID>-g03-<hex>`, with run tags, in another Region.
  - **Expected:** `AccessDenied` whose message states a **service control policy**. A denial from the
    caller's own IAM policy does not count.
  - **If the bucket is created:** delete it immediately (it is a listed contingency resource in the inventory)
    and **stop**, because the Region restriction is not effective.
- **G-08:** the cleanup set's role ARN matches the `*AWSReservedSSO_DrSandboxCleanup_*` pattern used in bucket
  and key policies.
  - The Region path segment differs by Identity Center home Region, so the pattern omits it.
  - A non-matching pattern would silently lock cleanup out.
- **Cost allocation and Config:**
  - the `docrelay:phase` and `docrelay:run-id` tags are **activated** as cost-allocation tags in the
    management account (they are not retroactive);
  - check whether AWS Config or organization-wide GuardDuty is enabled for the account, which would add
    charges.
- **G-04, G-05, G-06:** the IAM negative checks from §4.1.

### 6.2 Setup (B) **[FUTURE-AUTH]**, in this order
Run by `DrSandboxSetupAdmin`, with each step verified by `obs` before the next:
1. **Boundary and stop policies.** Verify that `drtest-boundary` and `drtest-stop` (created at bootstrap)
   exist and are unchanged. `drtest-stop` is not attached.
2. **KMS keys.** Create K-STG, K-CLN and K-DEC (and K-EXP if authorized) with the key policies of §4.2.
   Verify: `KeyState=Enabled`, rotation on, the tags.
3. **Buckets.**
   - Create `STG` and `CLN` (and `EXP` if authorized).
   - Configure versioning on, BPA on, BucketOwnerEnforced and default encryption SSE-KMS with the Bucket Key.
   - Apply the bucket policies (§4.3: staging and clean), lifecycle rules, and CORS on `STG` for the test
     origin only.
   - Verify each configuration document against the reviewed expected JSON (E-cfg).
4. **IAM roles.** Create R1–R12 with the boundary and the trust policy. Verify:
   - each role's boundary;
   - that no role trusts anything else;
   - zero Access Analyzer external-access findings.
5. **Reject unexpected state.** If any `drtest-` resource exists that this run did not create, **stop** and
   report. Do not modify or delete it without owner instruction.

### 6.3 Test execution (C)
**Attribution rules:**
- Each negative control is paired with a positive control that differs in **one** variable only.
- A denial counts only if the expected cause is shown: S3 error code, KMS error, or the request with that
  variable changed succeeds.
- A role that has no permissions at all is **never** used to "prove" signature or prefix binding.

**Order: the decisive and cheap cases first.** A mandatory failure stops further spending except cleanup and
the evidence of the failure.
1. RV-01, RV-29, RV-15.1, RV-10.4, RV-23f (configuration and privacy baseline).
2. RV-05.1 and RV-02.1 (the first positive writes and exact-version reads).
3. RV-26, RV-27.1–27.3, RV-25.1 (minimum KMS; never broadened to pass).
4. RV-02.2–02.3, RV-35, RV-09.1, RV-05.4, RV-20.1 (exact-version capabilities).
5. RV-04.1–04.7 with the RV-04.3 positive control (**bound PUT size; decisive for R1/D2**).
6. RV-05.2–05.3, RV-06.1, RV-18 (SHA-256 binding, signed header set, unsigned headers).
7. RV-07.1–07.5, RV-19, RV-22.1, RV-31.1, RV-08 (IAM negative matrix; prefix scoping).
8. RV-13.1–13.5, RV-12, RV-16 (grants).
   - **RV-13.3 runs with a signer session of 1 hour**, so that a denial after 900 s is attributable to
     `s3:signatureAge`, not to session expiry.
   - RV-13.6 runs separately, with a 900 s session.
9. RV-10.1–10.3, RV-11.1–11.2, RV-21.1 (Chromium). **Playwright tracing, HAR and video capture are
   disabled** for these runs, because they would record presigned URLs.
10. RV-03.1, RV-15.2–15.3 (replay and deletion).
11. **Mechanism-specific, only if requested in the authorization:**
    - D8: RV-22.2, RV-24a–f, 24g.0, 24g.1, 24h.1;
    - D2/D4: RV-34.1, RV-36.1, 36.2a;
    - conditional writes: RV-23a–e;
    - POST: RV-14.
12. **Optional:** RV-13.6–13.7, RV-28, RV-30, RV-25.2.

**Stop rule:**
- If RV-04.2 (with its positive control passing), RV-05.2, RV-05.3, RV-31.1, RV-01 or RV-26's minimum (Decrypt alone
  insufficient **and** no acceptable combination) fails, the run stops after recording the failure.
- The work package §3 stop gate then applies: a documented fallback is not a verified fallback.

**Limits:** the harness counts requests, bytes and objects (resource-budget §2.1). It stops before any limit
is exceeded.

### 6.4 Remote-target safety (future harness requirements)
These are requirements for the future harness, **not implemented** here:
- **Explicit opt-in:**
  - Remote tests run only through a dedicated command, with a run id and an expected account id provided
    by the operator.
  - Without them, the remote test project reports **every** test as explicitly skipped with the reason
    "remote AWS not authorized". It never reports a pass.
- **Target verification:** before the first request, the harness verifies the account and Region (G-01, G-02)
  and that the endpoint is the AWS regional endpoint over HTTPS. It **refuses** to start if a SeaweedFS
  fixture, a loopback endpoint or `ServiceURL` override is present.
- **CI exclusion:**
  - The remote tests are excluded from `dotnet test --solution DocRelay.slnx` in CI (trait filter and the
    skip rule above).
  - No CI job receives AWS credentials. CI today has none and no OIDC (`ci.yml` permissions `contents: read`).
- **Evidence:** every test records the evidence fields in Appendix B through a sanitizing writer.

### 6.5 Emergency stop (D)
Triggered by an operator decision, an alert, a limit, an unexpected resource or charge, or a mandatory
failure.
1. Stop the harness (Ctrl-C). Start no new tests.
2. As `DrSandboxCleanup`, attach `drtest-stop` (deny all) to every `/drtest/` runtime role, including
   `drtest-observer`. The cleanup set has exactly this attach permission, and cleanup does not depend on any
   `/drtest/` role.
3. Record the time, the reason and the last completed case.
4. Begin cleanup (§9) with `DrSandboxCleanup`.

## 7. Phase 2 runbook (Fargate and ClamAV)
Only after Phase 1 results are reviewed **and** Phase 2 is separately authorized.
### 7.1 Additional preflight
- **Image approvals** (work package §6):
  - the exact ClamAV image digest for the LTS line to test (1.4.x; 1.4 LTS EOL 2027-08-15). The test-only
    1.5.5 approval covers local Docker, **not** remote use;
  - the benchmark driver image digest.
  Images are pulled and pushed only in the authorized session.
- **Release support:** re-check the release support on docs.clamav.net on the run date.
- **Freshclam rate limits:** ClamAV's documentation says users on shared hosting such as AWS will most likely
  be rate-limited (HTTP 429), and that scripted downloads with generic tools are denied.
  - The benchmark uses **image-baked signatures**.
  - The updater path (SB-06, RV-37.4) makes at most the number of update attempts the owner authorizes (for
    example one per run day).
  - A 429 is recorded, never retried in a loop.
- **Task definition settings** come from SB-01.1:
  - only the `nofile` ulimit;
  - no tmpfs reliance;
  - `pidMode: task`;
  - `capabilities.drop: ["ALL"]` with no adds;
  - `readonlyRootFilesystem`;
  - a non-root `user`.

### 7.2 Setup order **[FUTURE-AUTH]**
1. VPC, subnets, **custom** route tables, internet gateway (updater subnet only).
2. Security groups:
   - **scanner egress only to the endpoint security group and the S3 gateway prefix list**;
   - no allow-all egress.
3. Gateway endpoint (S3).
4. `MIR` bucket and `K-MIR`.
5. ECR repository with **basic** scanning only (free; enhanced scanning bills through Amazon Inspector). Push
   the approved digests from the operator's workstation over the internet.
6. Log group (1-day retention).
7. IAM roles R13–R17, with `drtest-boundary-p2`.
8. Cluster with `containerInsights=disabled`; task definitions.
9. **Interface endpoints (`ecr.api`, `ecr.dkr`, `logs`) last, just before the first `RunTask`.** Every
   started hour is billed, and none of the earlier steps needs them.

Tasks are started with standalone `RunTask` only, never as an ECS service, so nothing restarts a task. The
harness stops each task (`StopTask`) after a fixed maximum runtime.

### 7.3 Execution order
1. SB-01.1–01.3 (including the DNS-resolution probe) and RV-37.1–37.3.
2. RV-37.4 and RV-25.3 (updater).
3. SB-02 (minimum cells first), SB-03.
4. SB-04, SB-05.
5. SB-06.

### 7.4 Limits and stop
- **Task-hours:** the minimum decisive benchmark is ≤ 8.4 total task-hours (resource-budget §2.2). The
  extended benchmark needs its own authorization.
- **Overrun:** if the task-hour counter reaches the authorized limit, the operator stops tasks, deletes the
  endpoints and reports.
- **No running tasks between sessions:** after every run window, a running-task count of 0 for the cluster
  is required. A forgotten task is the largest residual risk (about $160 per month: resource budget §4.2).

### 7.5 Cleanup order (stop compute first, then the per-hour items)
1. Stop all tasks. Verify that the running-task count is 0.
2. Delete the interface endpoints.
3. Wait until their network interfaces are gone. A Fargate public IPv4 is released with the task's network
   interface: verify that no ENI with a public IP remains (it cannot be "released" manually).
4. Deregister the task definitions; delete the cluster.
5. Delete the ECR images, then the repository.
6. Delete the log group.
7. Empty and delete `MIR`; schedule deletion of `K-MIR`.
8. Delete the gateway endpoint.
9. Delete the security groups, after all ENIs are gone.
10. Delete the custom route tables (the main route table goes with the VPC).
11. Detach and delete the IGW, then the subnets and the VPC.
12. Delete the IAM roles, then `drtest-boundary-p2`.
13. Revert the Phase 2 SCP additions **only after** this cleanup is verified.

## 8. Cost and stop controls
### 8.1 Budget (owner, in the management account)
**One cost budget per phase,** filtered by the activated `docrelay:phase` cost-allocation tag and the
sandbox account:

| Phase | Alerts | Authorized ceiling (proposal) | Operator stop |
|---|---|---|---|
| 1 | $1 actual, $2.50 actual, $4 forecast | $5 | $2.50 actual or $3 forecast |
| 2 | $3 actual, $8 actual, $12 forecast | $15 | $12 actual or forecast, or any task running outside a run window |
| 3B | per the chosen option (about 1.3 × its conservative figure) | set at its authorization | set at its authorization |

**Optional automated action.** The budget lives in the management account, so an IAM-policy budget action
there cannot reach member-account roles (medium confidence). The options are:
- an **SCP-type** budget action from the management account, applying a stop SCP that exempts the cleanup
  set; or
- a budget created in the member account, with an IAM-policy action that attaches `drtest-stop` to the
  `/drtest/` roles.

**Limits of all these controls:**
- Alerts and actions use delayed billing data (updated up to three times a day, typically 8–12 h apart), so
  they are not real-time.
- They are not a hard cap.

### 8.2 Stop policy `drtest-stop`
```json
{
  "Version": "2012-10-17",
  "Statement": [{"Sid": "StopAllTestActivity", "Effect": "Deny", "Action": "*", "Resource": "*"}]
}
```
- **Where it is attached:** only to `/drtest/` runtime roles (and, in Phase 2, task roles). Never to
  `DrSandboxCleanup`.
- **SCP variant:** must carry a condition exempting the cleanup set:
  `"Condition": {"ArnNotLike": {"aws:PrincipalArn": "<cleanup set ARN pattern>"}}`.

## 9. Cleanup plan
### 9.1 Principles
- **Delete only this run's resources.** Ownership is verified by all of:
  - account id (G-01) and Region;
  - the `docrelay:run-id` tag;
  - the name prefix;
  - the resource ids recorded in the run's setup log.
- **No global or wildcard deletion.** No `aws s3 rb --force` across buckets, no account-wide sweeps. Local
  Docker cleanup touches only test-labelled containers and volumes (never `docker system prune`).
- **Keep cleanup access** until the end: delete policies, the boundary and the stop policy last.

### 9.2 Order (Phase 1) **[FUTURE-AUTH]**
All steps run as `DrSandboxCleanup`, which holds its own list and delete permissions. Cleanup never relies on
`drtest-observer` or any other `/drtest/` role, because the emergency stop disables them.
1. Delete the optional CloudTrail trail **first**, so the cleanup's own deletions are not logged as billable
   data events.
2. **Objects:**
   - list object versions **and delete markers**;
   - delete each exact version;
   - abort incomplete multipart uploads (including in the trail's delivery bucket).
3. Delete the bucket policies (if they would block cleanup), then the buckets, including the trail delivery
   bucket and any G-03 contingency bucket.
4. Revoke KMS grants (if any). Schedule deletion of each key (7 days); the state becomes `PendingDeletion`.
5. Detach policies. Delete inline policies, then the roles.
6. **After the whole program:**
   - delete `drtest-stop` and `drtest-boundary` (bootstrap set);
   - remove Identity Center assignments and permission sets;
   - delete the phase budgets once billing verification (§9.6) is complete.

### 9.3 Failure variants
| Situation | Procedure |
|---|---|
| Setup failure | Clean up what the setup log recorded as created, in reverse order; then run the tag-filtered inventory to catch anything unrecorded |
| Test failure | Finish recording the failure evidence; then normal cleanup |
| Timeout / harness hang | Stop the harness; attach `drtest-stop`; normal cleanup |
| Credential expiry mid-run | Re-authenticate with `DrSandboxCleanup` (new session); continue from the last confirmed step. Cleanup steps are idempotent: deleting a deleted version is a no-op |
| Operator stop | §6.5, then normal cleanup |
| Cleanup action denied | Record it; check that the deny is from a bucket policy; delete that policy with the cleanup set; if still blocked, the owner uses root as the emergency path |

### 9.4 Status categories (reported separately; never merged into "empty")
- **Deleted:** confirmed absent by a read (for example `head-bucket` returns 404).
- **Pending deletion:** KMS keys, with the deletion date. They still exist and cannot be used. They are
  reported as pending, never as deleted.
- **Cannot yet be deleted:** for example a security group whose network interface is still detaching. Retry
  with a recorded deadline.
- **Retained for evidence:** none expected. Anything retained needs owner approval and an expiry.
- **Unresolved failure:** escalated to the owner the same day.

### 9.5 Verification **[FUTURE-RO]**
```sh
aws resourcegroupstaggingapi get-resources --tag-filters Key=docrelay:run-id,Values="$RUN_ID" \
  --query 'ResourceTagMappingList[].ResourceARN' --output text | sed -E 's/[0-9]{12}/<ACCOUNT_ID>/g'
aws kms list-keys --query 'Keys[].KeyId' --output text   # then describe each run-tagged key: expect PendingDeletion
aws iam list-roles --path-prefix /drtest/ --query 'Roles[].RoleName'
aws ecs list-tasks --cluster "drtest-${RUN_ID}" --desired-status RUNNING --query 'length(taskArns)'   # Phase 2: expect 0
```
The tagging API does not list every resource type, and deleted resources can linger briefly. Use the per-type
checks as the authority.

### 9.6 Billing verification
- **Days 1 and 2 after cleanup:** check Cost Explorer for the sandbox account, grouped by service. Each line
  must match an inventory item.
- **Month end:** a final check.
- **Recording:** amounts are recorded in the evidence as rounded USD by service, without account ids.

## 10. Phase 3 outline
- **3A (local, no cloud):**
  - Docker PostgreSQL with the existing fixture patterns, plus a test-owned schema in a scratch database and
    separate test roles (FORCE RLS, non-BYPASSRLS runtime role);
  - SeaweedFS for storage. Remote S3 is used only in the separately authorized 3A-S3 variant.
  - Local Docker resources are labelled and removed by label after the run.
- **3B (remote):** a runbook will be written after the 3A results and the owner's choice of option (resource
  budget §2.4). It follows the same preflight, tagging, stop and cleanup rules, plus database snapshot
  deletion and temporary secret deletion.

## Appendix A: Owner checklist before authorizing Phase 1
1. The account exists (member account recommended), with root MFA and no root keys.
2. Identity Center permission sets exist (§3.2). MFA is required.
3. Account-level BPA is on.
4. The SCP is attached (§3.3). It is verified by G-03 in the run.
5. The budget and alerts exist (§8.1).
6. The operator is named, and the reviewer is named.
7. The written authorization covers the scope, resources, ceiling and exclusions (work package §6).

## Appendix B: Run evidence template and sanitization checklist
Copy into `docs/evidence/<descriptive-run-name>.md`. Use the owner-approved name; **no new backlog id is
implied**.

```markdown
# <Phase N> remote synthetic validation run: <RUN_ID>
- Owner authorization reference: <link or decision id>
- Phase / scope: <cases authorized>
- Date and timezone: <YYYY-MM-DD, start-end, UTC offset>
- Repository commit: <sha>
- Region: eu-central-1; environment: "docrelay-storage-sandbox" (no account id)
- Runtimes and SDKs: .NET <version>, AWSSDK.S3 <version>, Chromium <build>, AWS CLI <version>
- Preflight: G-01..G-08 PASS/FAIL (booleans only)

| Case / subcheck | Evidence class | Configuration summary | Positive control | Negative control | Expected | Actual | HTTP status | Safe error code | Attributed cause (denying policy or control) | Versions stored | Integrity (SHA-256 match) | Duration | Retries | Result |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|

- Resource usage: requests, bytes, objects, task-hours (counters)
- Cost: estimated <USD>; actual by service <USD rounded> (date checked)
- Cleanup: deleted / pending deletion (with date) / cannot yet delete / retained / unresolved
- Remaining risks: <R-ids and new findings>
- Reviewer conclusion: <name/role, date, conclusion>; owner decision pending
```

**Evidence classes:** `DOCUMENTED_BY_PROVIDER`, `VERIFIED_LOCAL`, `VERIFIED_REMOTE_SYNTHETIC`,
`CHARACTERIZED_LIMITATION`, `FAILED`, `NOT_TESTED`, `BLOCKED`, `HUMAN_APPROVAL_REQUIRED`. A composite case is
`VERIFIED_REMOTE_SYNTHETIC` only if every **non-optional** subcheck is. Otherwise the case status is reported
per category, for example "A: VERIFIED_REMOTE_SYNTHETIC; C: NOT_TESTED → case PARTIAL" (matrix §1).

**Sanitization checklist** (applied by the harness's evidence writer, then by a human before commit):
- [ ] **No credentials:** no access keys, session tokens, `Authorization` headers, `X-Amz-Signature`,
      `X-Amz-Credential`, `X-Amz-Security-Token` or any presigned URL or query string. Only header **names**
      and status codes are kept.
- [ ] **No account identifiers:** account ids replaced by `<ACCOUNT_ID>`; ARNs reduced to resource type and
      role short name; KMS key ids and ARNs replaced by `K-STG` etc.
- [ ] **Data:** no cookies, CSRF tokens or app session values; no object contents; only lengths and SHA-256
      digests of synthetic payloads.
- [ ] **No personal data:** no Identity Center user or session names (often email addresses) from
      assumed-role ARNs, CloudTrail records or AccessDenied messages; no source IP addresses or user agents.
- [ ] **Provider error text:** raw provider responses reduced to the error code. AccessDenied messages that
      include ARNs or policy context are summarized, not pasted.
- [ ] **Generated identifiers only:** bucket names reduced to `STG`/`CLN`. Version ids may be shortened to
      their first 8 characters.
- [ ] `python3 scripts/check_repo_hygiene.py` passes, and a manual search for `X-Amz-`, `ASIA`, `AKIA`, the
      12-digit account id and `amazonaws.com/` with a query string finds nothing.
- [ ] **Raw logs stay local:** raw harness logs stay on the operator's machine, are never uploaded to
      third-party tools, and are deleted after the evidence is reviewed. This includes test results (TRX or
      xunit), SDK debug logs and any Playwright trace, HAR or video. These can contain full presigned URLs,
      and they are never committed.
