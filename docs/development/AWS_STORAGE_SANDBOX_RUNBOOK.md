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
| | **A. Member account in AWS Organizations (required by the Phase 1 packet)** | B. Standalone account (outside the packet) |
|---|---|---|
| Isolation | Separate account; closed or suspended by the management account | Separate account |
| Service control policies (SCPs) | **Available**: Region and service limits, no IAM users or access keys, a stop SCP. SCPs never affect the management account, so the sandbox must be a **member** | **Not available** |
| Human access | IAM Identity Center with permission sets (short-lived role sessions, MFA) | Identity Center account instances cannot grant AWS account access, so access is an IAM user with MFA that only assumes roles (has long-lived password credentials), or the root user (not acceptable) |
| Root credentials | Centralized root access management can remove member root credentials (to be confirmed before use). The emergency path then becomes `sts:AssumeRoot` from the management account with the `S3UnlockBucketPolicy` task policy | Root password and MFA held by the owner |
| Billing | Consolidated in the management account; Budgets and Cost Explorer there | Per account |
| Cost of the structure | Free | Free |
| If the owner has no AWS account yet | Create a **new, empty management account** (no workloads), enable Organizations with all features, create the sandbox **member** account | — |

**Requirement for the Phase 1 authorization packet:** option **A** is **required**. The governance design in
this runbook depends on controls that exist only for Organizations **member** accounts:
- SCPs (Region and service limits, the stop SCP);
- the RCP (an organization identity perimeter on S3, KMS and STS);
- centralized root access.

SCPs and RCPs never restrict the management account, so the sandbox is never the management account.

**Standalone alternative (not covered by the Phase 1 packet).** It would need its own written authorization,
accepting these missing controls:
- no Region or service restriction beyond the permissions boundary and role policies;
- no organization perimeter (RCP);
- no account-level stop other than detaching role policies one by one;
- human access through an IAM user with a long-lived password;
- root credentials held by the owner.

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
| `DrSandboxDiagnostics` | Read-only IAM policy simulation and policy reads for attribution (RV-07.3, §4.5) | §4.1 row H4. No data access, no writes |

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
      "NotAction": ["s3:*", "kms:*", "iam:*", "sts:*", "access-analyzer:*", "cloudtrail:LookupEvents",
                    "budgets:*", "ce:*", "sso:*", "identitystore:*", "health:*", "support:*",
                    "tag:GetResources"],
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
- **Service allowlist reconciliation.** Every mandatory Phase 1 operation is in the `NotAction` list:

  | Operation group | Actions |
  |---|---|
  | Bootstrap | `iam:*`, `kms:*`, `s3:*`, `access-analyzer:*` (the bootstrap set is also exempt from this statement) |
  | Setup | `s3:*`, `kms:*`, `iam:*` |
  | Tests | `s3:*`, `kms:*`, `sts:*` |
  | Observer | `s3:Get*`/`List*` (incl. `ListAllMyBuckets`), `kms:Describe*`/`Get*`, `cloudtrail:LookupEvents`, `tag:GetResources` |
  | Analyzer | `access-analyzer:*`, plus `iam:CreateServiceLinkedRole` (within `iam:*`) |
  | Diagnostics | `iam:Simulate*`, `iam:Get*` |
  | Cleanup | `s3:*`, `kms:*`, `iam:*`, `access-analyzer:DeleteAnalyzer`, `tag:GetResources` |
  | Budgets | `budgets:*`, `ce:*` |

  `sts:GetCallerIdentity` works even under an explicit deny (STS API reference).
- **Optional items need their actions too:**
  - an authorized CloudTrail trail: `cloudtrail:CreateTrail`, `PutEventSelectors`, `StartLogging`,
    `StopLogging`, `DeleteTrail`.
- **Order of reversion:** an SCP is narrowed back only **after** that phase's cleanup is verified. Otherwise
  the SCP itself would deny the cleanup.
- **Resource control policy (RCP) on the sandbox OU** (illustrative). The official RCP examples are published
  in AWS's examples repository; this text is **to be reconciled with them before use**:
  ```json
  {
    "Version": "2012-10-17",
    "Statement": [
      {"Sid": "EnforceOrgIdentities", "Effect": "Deny", "Principal": "*",
       "Action": ["s3:*", "kms:*", "sts:AssumeRole"], "Resource": "*",
       "Condition": {"StringNotEqualsIfExists": {"aws:PrincipalOrgID": "<ORG_ID>"},
                     "BoolIfExists": {"aws:PrincipalIsAWSService": "false"}}},
      {"Sid": "EnforceConfusedDeputyProtection", "Effect": "Deny", "Principal": "*",
       "Action": ["s3:*", "kms:*", "sts:AssumeRole"], "Resource": "*",
       "Condition": {"StringNotEqualsIfExists": {"aws:SourceOrgID": "<ORG_ID>"},
                     "Null": {"aws:SourceAccount": "false"},
                     "Bool": {"aws:PrincipalIsAWSService": "true"}}}
    ]
  }
  ```
  - **Org identities and service principals:**
    - The first statement denies callers outside the organization.
    - AWS service principals are excluded from it (`aws:PrincipalIsAWSService`), so ECS, S3 and KMS calls on
      a role's behalf are not denied. Forward access sessions carry the calling role's organization.
    - The second statement still binds service principals to resources of this organization (confused-deputy
      protection, per the data-perimeter guidance: `aws:PrincipalIsAWSService` with `aws:SourceOrgID` and
      `aws:SourceAccount`).
  - **Anonymous requests** match the first statement (no `aws:PrincipalOrgID`), so RV-01's anonymous denial
    has more than one cause. RV-01 attributes privacy to the bucket configuration (E-cfg: BPA, no public
    policy) and records the RCP as an additional layer.
  - **What RCPs do not cover:** resources in the management account, calls by service-linked roles (for
    example Access Analyzer's), and AWS managed KMS keys. RCPs require all features; `RCPFullAWSAccess` is
    attached by default.
  - **Primary controls:** RCPs and SCPs only restrict. The **primary** least-privilege controls stay the role
    policies, key policies and bucket policies (§4).
- **Trust-policy changes:** `iam:UpdateAssumeRolePolicy` is denied to the setup admin outside the setup step
  (§4.4).
- **External-access check:** IAM Access Analyzer (§3.4) is **mandatory** for Phase 1.
- **Review notes:**
  - `iam:*` is excluded from the Region deny because IAM is global. IAM escalation is controlled in §4.4
    instead.
  - The service allowlist is the second line of defence against unexpected spend (for example EC2 or NAT in
    Phase 1).

### 3.4 IAM Access Analyzer (mandatory, Phase 1)
- **Resource:** one **external access** analyzer, `drtest-external-access`.
  - Zone of trust: **current account** (the sandbox member account).
  - Region: **eu-central-1**. Analyzers are Regional.
  - An organization-wide analyzer would need the management or delegated-administrator account and is not
    proposed.
- **Created by:** `DrSandboxBootstrap`, during bootstrap. AWS creates the service-linked role
  `AWSServiceRoleForAccessAnalyzer` automatically (`iam:CreateServiceLinkedRole`).
- **Cost:** external access analysis is provided at no additional charge. **Unused-access** ($0.20 per role or
  user per month) and **internal-access** ($9.00 per resource per Region per month) analyzers are billable and
  **not used**.
- **KMS prerequisite:** each key policy allows the analyzer's service-linked role `kms:DescribeKey`,
  `kms:GetKeyPolicy` and `kms:List*` (§4.2). Otherwise the key shows an ACCESS_DENIED error finding instead of
  an analysis.
- **Verification (gate G-09), after setup and after any policy change:**
  - the analyzer status is `ACTIVE`;
  - every run resource (buckets, keys, roles) has an analyzed result, not "not yet analyzed";
  - there are **zero active external-access findings** for run resources.
  - **Timing:** results can lag policy changes by up to 30 minutes, and account-level Block Public Access is
    re-evaluated only every 6 hours.
  - **Pending results are not proof.** A `CREATING` analyzer, missing results or error findings mean
    G-09 is **not passed**, and tests do not start.
- **Permissions:** `access-analyzer:GetAnalyzer`, `ListFindings` and `GetAnalyzedResource` for the setup
  admin and observer; `access-analyzer:DeleteAnalyzer` for the cleanup set.
- **Cleanup:** delete the analyzer after the whole program, then optionally delete its service-linked role.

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

**Policy-writing convention (effective-permission consistency):**
- **Role and permission-set identity policies contain only `Allow` statements.** Anything not allowed is
  implicitly denied. The "Not granted" column below is therefore **not** an explicit deny.
- This avoids two traps:
  - a wildcard deny such as `s3:GetObject*`, which also matches `s3:GetObjectVersionTagging`,
    `s3:GetObjectAttributes` and other metadata reads;
  - a role "inheriting" a deny that blocks a permission it needs.
- **Explicit denies exist only in:** the permissions boundary (`NoControlPlane`), bucket policies, the SCP, the
  RCP and the stop policy. They are reconciled per identity in §4.5.
- **Resource policies name principals without requiring them to exist.** Key policies and bucket policies use
  the account principal `arn:aws:iam::<ACCOUNT_ID>:root` together with an `aws:PrincipalArn` condition. They
  **never** name a role ARN directly.
  - KMS requires principals named in a key policy to exist and be visible.
  - A directly named role is converted to a unique id and stops matching if the role is recreated.
  - Condition ARNs are not converted. AWS recommends this pattern for Identity Center permission-set roles.

**Human identities and Phase 1 roles:**

| # | Identity | Trust | Allowed (identity policy, summary) | Not granted (implicit) | Resource scope | KMS (role policy **and** key policy must both allow) | Negative tests |
|---|---|---|---|---|---|---|---|
| H1 | Setup admin (`DrSandboxSetupAdmin`) | Identity Center, MFA | Create and configure `drtest-<RUN_ID>-*` buckets and their policies; `kms:CreateKey` with run tags, then key administration on run-tagged keys; create roles under `/drtest/` **only with** `iam:PermissionsBoundary` = `drtest-boundary`, and put or attach their policies; `iam:PassRole` only for `/drtest/` roles to `ecs-tasks.amazonaws.com` (Phase 2); `access-analyzer:GetAnalyzer`, `ListFindings`, `GetAnalyzedResource`; preflight reads `tag:GetResources`, `s3:ListAllMyBuckets`, `iam:ListRoles` (G-07) | object data (`s3:GetObject`, `s3:GetObjectVersion`, `s3:PutObject`), KMS data use, `iam:CreateUser`, `CreateAccessKey`, boundary removal or replacement, boundary or stop-policy edits, `organizations:*` | `drtest-*`, `/drtest/` | administration only (no Encrypt, Decrypt or GenerateDataKey) | G-04: a role created without the boundary fails; G-05: the admin cannot decrypt or read objects |
| H2 | Test runner (`DrSandboxTestRunner`) | Identity Center, MFA | `sts:AssumeRole` on `arn:aws:iam::<ACCOUNT_ID>:role/drtest/*`; read-only IAM inspection for the execution preflight X-06: `GetRole`, `ListRoles`, `ListAttachedRolePolicies`, `ListRolePolicies` and `GetRolePolicy` on `arn:aws:iam::<ACCOUNT_ID>:role/drtest/*`; `GetPolicy` and `GetPolicyVersion` on `arn:aws:iam::<ACCOUNT_ID>:policy/drtest-*` (the boundary, stop and run policies) | everything else, including `sts:TagSession` and direct S3 or KMS access, so every data call is attributable to a role under test | `/drtest/` roles | none | G-06: direct S3 access denied |
| H3 | Cleanup (`DrSandboxCleanup`) | Identity Center, MFA | `iam:AttachRolePolicy` on `/drtest/*` only with `iam:PolicyARN` = `drtest-stop`; **stop verification (read-only):** `iam:ListRoles`, `iam:GetRole`, `iam:ListAttachedRolePolicies`, `iam:ListRolePolicies` on `/drtest/*`, `ecs:ListTasks`/`DescribeTasks` (Phase 2); `ecs:StopTask` (Phase 2); S3 `ListBucket`, `ListBucketVersions`, `ListBucketMultipartUploads`, `GetBucket*`, `DeleteObjectVersion`, `AbortMultipartUpload`, `DeleteBucketPolicy`, `DeleteBucket` on `drtest-*`; KMS `ScheduleKeyDeletion`, `DisableKey`, `RevokeGrant`, `ListGrants`, `DescribeKey`, `ListResourceTags`, `DeleteAlias`; IAM `DeleteRolePolicy` and `DeleteRole` on `/drtest/*`; `DetachRolePolicy` on `/drtest/*` **only** where `iam:PolicyARN` is not `drtest-stop` (`ArnNotEquals`); `drtest-stop` itself may be detached only as the **last** step before `DeleteRole`, when every other attached and inline policy is already gone, so the role holds no permission at that moment (§9.2); `kms:ListKeys` and `kms:ListAliases` (resource `*`, read-only, for cleanup discovery); `access-analyzer:DeleteAnalyzer`; `tag:GetResources`; `cloudtrail:StopLogging` and `cloudtrail:DeleteTrail` on the run trail **only if a trail is authorized** (the SCP allowlist is extended likewise); Phase 2: ECS/ECR/logs/EC2 delete actions on run-tagged resources | object reads and writes, KMS data use, any create; any policy content change (no `PutRolePolicy`, `CreatePolicyVersion`, `UpdateAssumeRolePolicy`); no Organizations, SCP or Identity Center action. It **cannot** modify or remove the stop SCP (management account only). Detaching `drtest-stop` is possible only as the final step of deleting an otherwise policy-less role, so it never re-enables access, whether or not the stop SCP is attached | run-tagged | key-policy statement without `kms:ViaService` | exempt from `drtest-stop`, the stop SCP and bucket-policy denies it needs (§8.2); the **only** identity usable after the stop SCP |
| H4 | Diagnostics (`DrSandboxDiagnostics`), **not available after the stop SCP** (it is not exempted; see §6.5) | Identity Center, MFA | `iam:SimulateCustomPolicy` (resource `*`), `iam:SimulatePrincipalPolicy` on `/drtest/*`, `iam:GetRole`, `GetRolePolicy`, `ListRolePolicies`, `ListAttachedRolePolicies`, `GetPolicy`, `GetPolicyVersion` on `/drtest/` and `drtest-*` | every write, every data action | IAM read only | none | — |
| R1 | `drtest-upload-signer` (`upl`) | H2 | `s3:PutObject` on `<STG>/ws/*`, `<STG>/rv27-control/*` (RV-27.3 control only) and `<STG>/stop-probe/<RUN_ID>/*` (emergency-stop probe only, §6.5) | object reads, tagging, deletes, lists, bucket configuration | staging | `kms:GenerateDataKey` on K-STG and K-DEC | RV-07, 18, 27, 31 |
| R2 | `drtest-upload-signer-alt` (`upl-alt`) | H2 | identical to R1 (on `ws/*` only) | as R1 | as R1 | `kms:GenerateDataKey` on K-STG | RV-13.5 (credential swap) |
| R3 | `drtest-scan-verify` (`sv`) | H2 | `s3:GetObjectVersion`, `s3:GetObjectVersionTagging`, `s3:PutObjectVersionTagging`, `s3:DeleteObjectVersionTagging` on `<STG>/ws/*`. It writes both D8 tags: `docrelay-scan=clean` and `docrelay-scan-proof=<proof id>`. `s3:GetObjectVersionAttributes` only in the RV-26 variant that needs it | `s3:GetObject` (no latest reads), clean, lists, deletes | staging | `kms:Decrypt` on K-STG | RV-22.1, 24e, 35 |
| R4 | `drtest-scan-verify-disc` (`sv-disc`) | H2 | R3's allows plus `s3:GetObject` on `<STG>/ws/*` (discovery option i). No inherited deny can block it: §4.5 | as R3 except `s3:GetObject` | staging | as R3 | RV-34.1, 36.1, 36.2a |
| R5 | `drtest-promote-export` (`pe`) | H2 | `s3:GetObjectVersion` on `<STG>/ws/*` **with** `s3:ExistingObjectTag/docrelay-scan` = `clean`; `s3:GetObjectVersionTagging` on `<STG>/ws/*` (reads the proof id); `s3:PutObject` on `<CLN>/ws/*` **with** `s3:x-amz-copy-source` like `<STG>/ws/*` (REPLACE with no tags, so no tagging action); `s3:GetObjectVersion` on `<CLN>/ws/*`; `s3:PutObject` and `s3:GetObjectVersion` (read-back) on `<EXP>/*` | staging tag writes, deletes, lists, `s3:GetObject` | staging (tag-gated), clean, export | `kms:Decrypt` K-STG, K-CLN and K-EXP; `kms:GenerateDataKey` K-CLN and K-EXP | RV-22.2, 24a–f, 25.2 |
| R6 | `drtest-download-signer` (`dl`) | H2 | `s3:GetObjectVersion` on `<CLN>/ws/*` | `s3:GetObject` (a grant without `versionId` fails), staging, export, writes, lists | clean | `kms:Decrypt` K-CLN | RV-16, 25.2, 27.2 |
| R7 | `drtest-api-composite` (`api`) | H2 | union of R1 (on `ws/*` only) and R6, modelling one production API task role | staging reads of any kind | as R1/R6 | as R1/R6 | RV-31.1 |
| R8 | `drtest-deletion` (`del`) | H2 | `s3:DeleteObjectVersion` on `<STG>/*`, `<CLN>/*`, `<EXP>/*` | `s3:DeleteObject` (no delete markers), reads, writes, lists | buckets | none | RV-15.2 |
| R9 | `drtest-observer` (`obs`) | H2 | S3: `ListBucket` (also authorizes HeadBucket), `ListBucketVersions`, `ListBucketMultipartUploads`, `GetBucketVersioning`, `GetBucketPolicy`, `GetBucketCORS`, `GetEncryptionConfiguration`, `GetLifecycleConfiguration`, `GetBucketPublicAccessBlock`, `GetBucketOwnershipControls`, `GetBucketTagging` on the run buckets; `GetObjectVersionTagging` on their objects; `GetAccountPublicAccessBlock`, `s3:ListAllMyBuckets` and `tag:GetResources` (resource `*`; execution preflight X-05). KMS: `DescribeKey`, `GetKeyPolicy`, `GetKeyRotationStatus`, `ListResourceTags`. `cloudtrail:LookupEvents` (resource `*`). `access-analyzer:GetAnalyzer`, `ListFindings`, `GetAnalyzedResource` | `s3:GetObject`, `s3:GetObjectVersion` (no object data), every write, KMS data use, any IAM action (simulation moved to H4) | run buckets and keys | key-policy read statement without `kms:ViaService` | — |
| R10 | `drtest-grant-probe` (`gp`) | H2 | `s3:GetObject`, `s3:GetObjectVersion`, `s3:PutObject`, `s3:DeleteObject`, `s3:DeleteObjectVersion` on the run buckets' objects. Signs grants that separate signature binding from IAM (TMP-06/08 pattern) and creates delete markers. No tagging actions; clean writes are still limited by the copy-only bucket deny | bucket configuration, lists, tagging | test buckets | `kms:Decrypt` and `GenerateDataKey` on K-STG, K-CLN | RV-13.4, 15.3, 18 attribution |
| R11 | `drtest-kms-probe` (`kp`) | H2, with a **session policy** per RV-26 combination | `s3:GetObject`, `s3:GetObjectVersion`, `s3:GetObjectAttributes`, `s3:GetObjectVersionAttributes` on `<STG>/ws/*`. The GetObjectAttributes API is listed against both the attribute and the object actions in the S3 authorization reference, so RV-26 records which one is evaluated | — | staging | `kms:Decrypt` and `GenerateDataKey` on K-STG, narrowed per run | RV-26, 27.1 |
| R12 | `drtest-kms-probe-nodecrypt` | H2 | R11's S3 actions, with **no** KMS action in the role and **no** key-policy statement for it | KMS | staging | none | RV-26 cross-check: session-policy narrowing equals a real absence |

**Phase 2 and Phase 3B identities:**

| # | Identity | Trust | Allowed | Denied | KMS | Negative tests |
|---|---|---|---|---|---|---|
| R13 | `drtest-clamd-task` (shared by clamd and the sync sidecar) | ecs-tasks, SourceArn = the cluster | `s3:GetObject` on `<MIR>/*`. Phase 2 roles carry `drtest-boundary-p2` (adds ECR pull and Logs write) instead of `drtest-boundary` | (not granted) every document bucket, lists, writes | Decrypt K-MIR only | RV-37.1–37.2 |
| R14 | `drtest-clamd-exec` (execution role) | ecs-tasks | `ecr:GetAuthorizationToken` (`*`), `ecr:BatchGetImage`, `ecr:GetDownloadUrlForLayer` on the repo; `logs:CreateLogStream`, `logs:PutLogEvents` on the log group | everything else | none | RV-37.3 (not reachable from containers) |
| R15 | `drtest-sig-updater` (`upd`) | ecs-tasks | `s3:PutObject` on `<MIR>/*` | document buckets and keys; reads | GenerateDataKey K-MIR; **Decrypt K-MIR only if multipart uploads are used and the owner approves it** (RV-37.4) | RV-37.4 |
| R16 | `drtest-driver-task` | ecs-tasks | **no AWS permissions** (payloads generated in process) | all | none | — |
| R17 | `drtest-driver-exec`, `drtest-upd-exec` | ecs-tasks | as R14 for their images | as R14 | none | — |
| R18 | `drtest-verifier-host` (only if D4-c1 is evaluated in P3B) | ecs-tasks or EC2 | as R3 (+ `s3:GetObject` under option i); network ingress only from the API security group | as R3 | Decrypt K-STG | RV-33.1 |
| R19 | Phase 3B harness roles | ecs-tasks or EC2 | as R7 (API) and R3/R5 (worker) | as those | as those | RV-32.5 |

### 4.2 KMS key policies
- **One customer managed symmetric key per bucket,** plus the decoy key K-DEC. Rotation is enabled.
- **No default "Enable IAM User Permissions" statement.** That statement (`kms:*` for the account principal)
  would let any identity whose IAM policy allows KMS, for example the bootstrap set, use the key. Every
  statement below is narrowed by `aws:PrincipalArn`.
- **Principal form:** every statement uses `"Principal": {"AWS": "arn:aws:iam::<ACCOUNT_ID>:root"}` with an
  `aws:PrincipalArn` condition. The key can therefore be created **before** the roles it names exist (§6.2),
  and recreated roles keep matching.
  - With the account principal, **both** the key policy and the caller's IAM policy must allow an action
    (KMS delegates to IAM).
  - Example: `upl` uses K-STG only if its role policy allows `kms:GenerateDataKey` on K-STG **and** the K-STG
    statement matches its ARN.

| Statement | Principal ARN condition | Actions | Further conditions |
|---|---|---|---|
| Administration | `*AWSReservedSSO_DrSandboxSetupAdmin_*`, `*AWSReservedSSO_DrSandboxBootstrap_*` | `kms:Describe*`, `Get*`, `List*`, `Enable*`, `Disable*`, `Put*`, `Update*`, `Revoke*`, `Tag*`, `Untag*`, `CreateAlias`, `DeleteAlias`, `ScheduleKeyDeletion`, `CancelKeyDeletion` (no Encrypt, Decrypt or GenerateDataKey). Alias actions also need the caller's IAM permission on the alias resource | satisfies the lockout safety check (the creator keeps `PutKeyPolicy`) |
| Cleanup | `*AWSReservedSSO_DrSandboxCleanup_*` | `ScheduleKeyDeletion`, `DisableKey`, `RevokeGrant`, `ListGrants`, `DescribeKey`, `ListResourceTags`, `DeleteAlias` | none (direct API calls) |
| Observer | `.../role/drtest/drtest-observer` | `DescribeKey`, `GetKeyPolicy`, `GetKeyRotationStatus`, `ListResourceTags` | none |
| Access Analyzer | `.../role/aws-service-role/access-analyzer.amazonaws.com/AWSServiceRoleForAccessAnalyzer` | `DescribeKey`, `GetKeyPolicy`, `List*` | none (otherwise an ACCESS_DENIED error finding) |
| Data use (per key) | the roles in the KMS column of §4.1, for example K-STG: `upl`, `upl-alt`, `sv`, `sv-disc`, `pe`, `gp`, `kp` | K-STG: `GenerateDataKey` for writers, `Decrypt` for readers | `kms:ViaService` = `s3.eu-central-1.amazonaws.com`; `kms:EncryptionContext:aws:s3:arn` = the **bucket** ARN |

- **Encryption context:** with Bucket Keys, S3 uses the bucket ARN as the encryption context (without
  Bucket Keys it would be the object ARN). Object-prefix restrictions therefore **cannot** be expressed in
  KMS.
- **The decoy key K-DEC** allows `upl` `GenerateDataKey` through S3 for the staging bucket's ARN. The
  restriction to `rv27-control/` is enforced only by S3:
  - `upl`'s PutObject resource scope;
  - the staging bucket policy's `NotResource` exception.
  - **Positive control:** `upl` PUT to `rv27-control/x` naming K-DEC (full key ARN) → stored.
  - **Negative control:** the same request to `ws/x` → denied by `NoOtherKmsKeyWhenNamed`. The only
    difference is the key prefix, and only the bucket policy distinguishes the two prefixes for K-DEC, so the
    denial is attributable to it.
  - The harness always names keys by **full ARN**, because the condition compares the ARN string.
- **KMS actions per S3 operation:**

  | S3 operation | KMS actions |
  |---|---|
  | PUT | `GenerateDataKey` |
  | GET, and HEAD with checksum mode | `Decrypt` (RV-26 measures HEAD) |
  | Multipart upload | `GenerateDataKey` **and** `Decrypt` |
  | Copy | `Decrypt` on the source key, `GenerateDataKey` on the destination key |
- **Lockout:** the administration statement is never removed. KMS's lockout safety check is never bypassed.
- **Bucket Key caching:**
  - S3 reuses a bucket-level data key for a period, so fewer KMS calls appear in CloudTrail (RV-30). KMS
    `Decrypt` and `GenerateDataKey` are management events, visible in the free 90-day event history.
  - A revoked key-policy grant may take effect with a delay (RV-28, R21).
- **Optional asymmetric key** (KMS-signed proof feasibility): `kms:Sign` for `sv`, `kms:Verify` for `pe`.
  Separately authorized. It does not accept the mitigation.
- **Pending deletion:** a key scheduled for deletion cannot be used and is not charged, but it is **not
  deleted** until the waiting period ends.

### 4.3 Policy templates (illustrative; reviewed before any use; placeholders only)
**Permissions boundary `drtest-boundary`** (the maximum for every Phase 1 `/drtest/` role):
```json
{
  "Version": "2012-10-17",
  "Statement": [
    {"Sid": "ObjectAndBucketActionsOnRunResources", "Effect": "Allow",
     "Action": ["s3:GetObject", "s3:GetObjectVersion", "s3:GetObjectAttributes", "s3:GetObjectVersionAttributes",
                "s3:PutObject", "s3:GetObjectTagging", "s3:GetObjectVersionTagging", "s3:PutObjectVersionTagging",
                "s3:DeleteObjectVersionTagging", "s3:DeleteObject", "s3:DeleteObjectVersion",
                "s3:ListBucket", "s3:ListBucketVersions", "s3:ListBucketMultipartUploads",
                "s3:GetBucketVersioning", "s3:GetBucketPolicy", "s3:GetBucketCORS", "s3:GetEncryptionConfiguration",
                "s3:GetLifecycleConfiguration", "s3:GetBucketPublicAccessBlock", "s3:GetBucketOwnershipControls",
                "s3:GetBucketTagging"],
     "Resource": ["arn:aws:s3:::drtest-*", "arn:aws:s3:::drtest-*/*"]},
    {"Sid": "KeyActionsOnRunKeys", "Effect": "Allow",
     "Action": ["kms:Decrypt", "kms:GenerateDataKey", "kms:DescribeKey", "kms:GetKeyPolicy",
                "kms:GetKeyRotationStatus", "kms:ListResourceTags"],
     "Resource": "arn:aws:kms:eu-central-1:<ACCOUNT_ID>:key/*",
     "Condition": {"StringEquals": {"aws:ResourceTag/docrelay:purpose": "d01-remote-validation"}}},
    {"Sid": "AccountLevelReads", "Effect": "Allow",
     "Action": ["s3:GetAccountPublicAccessBlock", "s3:ListAllMyBuckets", "tag:GetResources",
                "cloudtrail:LookupEvents", "access-analyzer:GetAnalyzer",
                "access-analyzer:ListFindings", "access-analyzer:GetAnalyzedResource"],
     "Resource": "*",
     "Condition": {"StringEquals": {"aws:RequestedRegion": "eu-central-1"}}},
    {"Sid": "NoControlPlane", "Effect": "Deny",
     "Action": ["iam:*", "sts:AssumeRole", "organizations:*", "s3:PutBucket*", "s3:DeleteBucket*",
                "s3:PutEncryptionConfiguration", "s3:PutLifecycleConfiguration", "s3:PutAccountPublicAccessBlock",
                "s3:PutBucketPublicAccessBlock", "s3:PutBucketOwnershipControls", "s3:PutObjectAcl",
                "s3:PutObjectTagging", "kms:Create*", "kms:Put*", "kms:ScheduleKeyDeletion", "kms:CreateGrant",
                "kms:Disable*"],
     "Resource": "*"}
  ]
}
```
- **Explicit deny `iam:*`:** no `/drtest/` role can make any IAM call, including the policy simulator. Policy
  simulation therefore belongs to the **human diagnostics permission set H4**, which is outside the boundary.
- **Account-level actions:** `s3:GetAccountPublicAccessBlock`, `cloudtrail:LookupEvents` and the Access
  Analyzer reads have no resource type. They are listed in the separate `AccountLevelReads` statement with
  `Resource: "*"`; a bucket-scoped statement would silently block them.
- **Tagging:** `s3:PutObjectTagging` (non-version) is denied for every role. Staging tag writes use the
  version-specific actions, which are allowed for `sv` and `sv-disc` only by their role policies and by the
  staging bucket policy.
- **The boundary grants nothing by itself.** Each role's own policy grants the narrow subset in §4.1.
- **Program-wide boundary, run-scoped roles.** The boundary is created once per program at bootstrap, and
  nobody edits it afterwards. It is therefore scoped to the program: `drtest-*` buckets and keys tagged
  `docrelay:purpose=d01-remote-validation`. **Per-run scoping** (`drtest-<RUN_ID>-*` and the run's recorded
  key ARNs) is done in each role policy.
- **Attribution (RV-07.3):** the boundary's `NoControlPlane` statement also denies configuration actions, and
  production roles will have no such boundary. The live denial is recorded as the real AWS result.
  - Separately, **H4** runs `iam:SimulateCustomPolicy` on the role's own policy **without** the boundary, to
    show the role policy alone would also deny.
  - Simulation is recorded as evidence class **SIMULATED_POLICY_EVALUATION**, never as
    VERIFIED_REMOTE_SYNTHETIC.
  - The simulator makes no real request. It supports SCPs but **not RCPs**, uses only the resource policies
    supplied to it, and its results can differ from live AWS.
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
  - IAM Access Analyzer external-access analysis is **mandatory** (§3.4, gate G-09).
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

### 4.5 Effective-permission reconciliation (illustrative; not live-verified)
An action succeeds only if **no layer explicitly denies it** and the required layers allow it:
- the identity policy (∩ the permissions boundary ∩ any session policy);
- the resource policy where the resource requires one: KMS key policies always; bucket policies here only
  deny;
- the SCP and RCP.

The table checks every identity's needed actions against each explicit deny. Nothing here has been verified
against live AWS. Phase 1 records the real outcome of every positive control (§6.3).

| Identity | Needed action (positive control) | Boundary | Bucket-policy denies | SCP / RCP | Key policy | Result |
|---|---|---|---|---|---|---|
| H1 setup admin | create and configure buckets, keys, roles, policies | not bounded | `TlsOnly` only | allowed services; RCP: organization principal | administration statement | allowed |
| H2 test runner | `sts:AssumeRole` into `/drtest/*`; read-only IAM inspection of `/drtest/*` roles and the run policies (X-06) | not bounded | — | `sts:*` allowed; RCP allows org principals | — | allowed (trust policy matches the test-runner ARN pattern) |
| H3 cleanup | read-only stop verification (`iam:ListRoles`, `GetRole`, `ListAttachedRolePolicies`, `ListRolePolicies`, `ecs:ListTasks`); list and delete versions; delete bucket policy and bucket; schedule key deletion; attach `drtest-stop` | not bounded | exempt from `VersionDeleteOnlyByDeletionRole`; `TlsOnly` satisfied | exempt from the stop SCP | cleanup statement | allowed |
| H4 diagnostics | `iam:Simulate*`, IAM reads | not bounded (a permission set, not a `/drtest/` role) | — | `iam:*` allowed; **denied by the stop SCP** (no exemption) | — | allowed before a stop; **no** data access |
| R1 `upl` | PUT `ws/*` (no encryption header; or K-STG ARN) | allowed | `UploadGrantAge` (age ≤ 900 s), `NoOtherKmsKeyWhenNamed` (absent or K-STG ARN) | allowed | K-STG data statement | allowed |
| R1 `upl` | PUT `stop-probe/<RUN_ID>/*` (bound PUT, no encryption header, no `If-None-Match`) | allowed | `UploadGrantAge` (fresh grant), no key header | allowed | K-STG data statement | allowed before the stop (positive control); denied by `drtest-stop` or the stop SCP after it |
| R1 `upl` | PUT `rv27-control/*` naming K-DEC | allowed | `NoOtherKmsKeyWhenNamed` excepts `rv27-control/` | allowed | K-DEC data statement | allowed (RV-27.3 positive) |
| R3 `sv` | GET/HEAD by version; put or delete version tags | allowed | `OnlyScanVerifyWritesVersionTags` excepts `sv` | allowed | K-STG Decrypt | allowed |
| R4 `sv-disc` | `s3:GetObject` (HEAD/GET without versionId) | allowed (`s3:GetObject` in the boundary allow) | no GetObject deny on staging | allowed | K-STG Decrypt | allowed. No deny anywhere names `s3:GetObject` for staging, so nothing inherited blocks it |
| R5 `pe` | tag-gated GetObjectVersion; GetObjectVersionTagging; copy-PUT to clean; PUT and read-back on export | allowed | `CopyOnlyIntoClean` satisfied by the copy source; export has no copy-only deny | allowed | K-STG/K-CLN/K-EXP Decrypt; K-CLN/K-EXP GenerateDataKey | allowed (copy source tag evaluation UNKNOWN: RV-24b) |
| R6 `dl` | GetObjectVersion on clean by presigned GET | allowed | `DownloadGrantAge` (≤ 300 s) | allowed | K-CLN Decrypt | allowed |
| R8 `del` | DeleteObjectVersion | allowed | exempt from `VersionDeleteOnlyByDeletionRole` | allowed | — | allowed |
| R9 `obs` | bucket configuration reads, `GetObjectVersionTagging`, `GetAccountPublicAccessBlock`, `ListAllMyBuckets`, `tag:GetResources`, KMS reads, `LookupEvents`, analyzer reads | allowed (`AccountLevelReads` for the `*` actions) | no read denies | allowed (`s3:*`, `kms:*`, `cloudtrail:LookupEvents`, `access-analyzer:*`) | observer statement | allowed. Its earlier `s3:GetObject*` deny and `iam:SimulateCustomPolicy` are removed |
| R10 `gp` | GET/PUT/DELETE objects; delete markers | allowed | clean `CopyOnlyIntoClean` **denies** a plain PUT to clean (intended); staging version delete exempt | allowed | K-STG/K-CLN | allowed except plain PUT to clean (RV-24c negative) |
| R11/R12 `kp` | RV-26 combinations | allowed | — | allowed | K-STG statement for `kp` only; none for R12 | as narrowed per run |
| Analyzer SLR | read bucket, key and role policies | not bounded | `TlsOnly` satisfied | SCPs and RCPs do not apply to service-linked roles | Access Analyzer statement | allowed |
| Anonymous | anything | — | — | RCP denies (no organization) | — | denied by several layers; RV-01 attributes via E-cfg |

**Negative controls whose intended layer must be shown:**

| Case | Intended denying layer | How attribution is shown |
|---|---|---|
| RV-27.3 | the bucket policy | the same request succeeds under `rv27-control/` |
| RV-24c | the clean bucket policy | `gp` holds `s3:PutObject` on clean, so only the bucket deny can refuse the plain PUT |
| RV-24e | the staging bucket policy and implicit role denial | `upl` and `pe` lack tagging actions anyway; `gp` likewise. The bucket-policy layer is shown by E-cfg plus the `sv` positive control. A role that *has* tagging rights but is not `sv` would isolate the bucket layer: it is not created, to avoid granting tagging; recorded as a limitation |
| RV-07.3 | the role policy | live denial (boundary, recorded as such) plus simulation without the boundary (H4) |
| RV-12 | `TlsOnly` | the HTTPS twin succeeds |
| RV-13.3 | `UploadGrantAge` / `DownloadGrantAge` | 1-hour signer sessions; the request inside the bound succeeds |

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
### 6.1 Preflights (A): setup preflight and execution preflight
There are **two separate fail-closed gates**:
- the **setup preflight** runs before provisioning;
- the **execution preflight** runs before any test, against already provisioned resources.

They are not interchangeable. The setup preflight requires that **nothing** of the run exists. The execution
preflight requires that **exactly** the approved resources exist.

Both follow the same ordering:
1. **Offline checks.** Arguments, environment, profile configuration and the approved resource manifest. No
   network call.
2. **Identity verification.** `sts:GetCallerIdentity`, normally the **first AWS API call**. Resolving
   Identity Center credentials may itself contact AWS sign-in endpoints before it. No S3, KMS or IAM request
   is made before this check passes.
3. **Read-only resource checks.**
4. **Only then** provisioning (setup) or tests (execution).

#### 6.1.1 Setup preflight (identity: `DrSandboxSetupAdmin`)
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

**Gates and informational checks:**
- **Gates (G-xx)** stop the run on failure.
- **Informational checks (I-xx)** are recorded only:
  - I-01: tool versions;
  - I-02: the AWS CLI's configured profile Region, which is **not** trusted as the effective Region.

**Example preflight script [FUTURE-RO].** Documentation only; nothing here has been run.
- Every AWS call pins `--region eu-central-1` explicitly. `--region` overrides `AWS_REGION`,
  `AWS_DEFAULT_REGION` and the profile's `region`.
- Endpoint overrides are ignored or refused.
- Static and environment credentials are refused.
- Any failure exits non-zero, and the setup wrapper runs **only** if this script exits 0. Account ids are
  compared, never printed.

```sh
#!/usr/bin/env bash
# preflight-setup.sh (setup preflight, §6.1.1): fail closed. Run as: ./preflight-setup.sh && ./setup.sh
set -euo pipefail
fail() { echo "PREFLIGHT FAIL: $1" >&2; exit 1; }
: "${EXPECTED_SANDBOX_ACCOUNT_ID:?set by the operator}" "${RUN_ID:?set by the operator}" "${EXPECTED_PROFILE:?set by the operator}"
EXPECTED_PERMISSION_SET=DrSandboxSetupAdmin   # setup preflight only; the execution preflight is §6.1.2
REGION=eu-central-1
export AWS_PROFILE="$EXPECTED_PROFILE" AWS_REGION="$REGION" AWS_DEFAULT_REGION="$REGION"
export AWS_IGNORE_CONFIGURED_ENDPOINT_URLS=true AWS_STS_REGIONAL_ENDPOINTS=regional
# G-00: no static or overriding credentials or endpoints in the environment
for v in AWS_ACCESS_KEY_ID AWS_SECRET_ACCESS_KEY AWS_SESSION_TOKEN AWS_ENDPOINT_URL AWS_ENDPOINT_URL_S3 \
         AWS_ENDPOINT_URL_STS AWS_ENDPOINT_URL_KMS AWS_ENDPOINT_URL_IAM AWS_CA_BUNDLE; do
  [ -z "${!v:-}" ] || fail "G-00 $v is set"
done
# G-00b: the profile is an Identity Center profile for the expected account, with no static key
[ "$(aws configure get sso_account_id --profile "$EXPECTED_PROFILE")" = "$EXPECTED_SANDBOX_ACCOUNT_ID" ] || fail "G-00b profile account"
[ -z "$(aws configure get aws_access_key_id --profile "$EXPECTED_PROFILE" 2>/dev/null)" ] || fail "G-00b static key in profile"
# G-01: caller account and permission-set role (compared, not printed)
ident="$(aws sts get-caller-identity --region "$REGION" --query '[Account,Arn]' --output text)" || fail "G-01 identity call"
acct="${ident%%[[:space:]]*}"; arn="${ident##*[[:space:]]}"
[ "$acct" = "$EXPECTED_SANDBOX_ACCOUNT_ID" ] || fail "G-01 account"
case "$arn" in arn:aws:sts::"$EXPECTED_SANDBOX_ACCOUNT_ID":assumed-role/AWSReservedSSO_"$EXPECTED_PERMISSION_SET"_*/*) ;; *) fail "G-01 not the expected permission set";; esac
# G-02 is enforced by construction: every call passes --region "$REGION" (highest precedence).
# I-02 (informational): a different profile Region is recorded, never used.
[ "$(aws configure get region --profile "$EXPECTED_PROFILE" || true)" = "$REGION" ] || echo "I-02 note: profile region differs; ignored"
# G-07: positive identification. Nothing tagged with this run id exists yet, and no untagged drtest-<RUN_ID> bucket.
n="$(aws resourcegroupstaggingapi get-resources --region "$REGION" --tag-filters Key=docrelay:run-id,Values="$RUN_ID" --query 'length(ResourceTagMappingList)' --output text)" || fail "G-07 tag inventory call"
[ "$n" = "0" ] || fail "G-07 run id already in use"
b="$(aws s3api list-buckets --region "$REGION" --query "length(Buckets[?starts_with(Name, 'drtest-${RUN_ID}')])" --output text)" || fail "G-07 bucket list call"
[ "$b" = "0" ] || fail "G-07 bucket name collision"
r="$(aws iam list-roles --region "$REGION" --path-prefix /drtest/ --query 'length(Roles)' --output text)" || fail "G-07 role list call"
[ "$r" = "0" ] || fail "G-07 leftover /drtest/ roles from an earlier run"
echo "PREFLIGHT PASS (gates G-00, G-00b, G-01, G-02, G-07). Gates G-03..G-09 follow in §6.2."
```
- **Gates G-03..G-09** run after this script, in the order of §6.2. Each one also exits non-zero on failure.
- **Profile check limits:** `aws configure get` reads only the named profile's non-secret settings. The
  preflight never prints or copies credential files.
- **Run-resource identification:** every later command addresses run resources by their recorded ARNs, or by
  the `docrelay:run-id` tag **and** the `drtest-<RUN_ID>` prefix. A resource matching only one of the two is
  treated as unexpected (stop and report).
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
- **The future harness performs the execution preflight in code** (§6.1.2, work package §5.1). It does not
  trust the shell's checks.

#### 6.1.2 Execution preflight (identity: `DrSandboxTestRunner`, then the observer role)
Run immediately before tests. The test runner H2 has **no** object-data permissions, and none are added for
the preflight.

**Inputs:** the **approved resource manifest** for the run:
- the bucket names, key ARNs and role ARNs recorded by setup;
- SHA-256 hashes of each reviewed bucket policy, key policy, CORS, lifecycle and role policy document;
- the expected tags;
- the G-09 completion record.

The manifest stays on the operator's machine, because it contains the account id. Only its SHA-256 is
recorded in the evidence.

**Gates:**

| Gate | Order | Check | Identity |
|---|---|---|---|
| X-00 | 1 (offline) | the run id and manifest are present and parse; the manifest's run id equals `RUN_ID`; same environment, credential and endpoint refusals as G-00/G-00b | none |
| X-01 | 2 (first API call) | `GetCallerIdentity`: the expected account and the `DrSandboxTestRunner` permission set | H2 |
| X-02 | 2 | the effective Region is pinned by construction (`--region eu-central-1` in every call) | — |
| X-03 | 3 (read-only) | assume `drtest-observer` (H2's only action is `sts:AssumeRole` on `/drtest/*`), then check every manifest bucket: exists, `docrelay:run-id` tag, versioning on, BPA on, SSE-KMS with the manifest key ARN and Bucket Key, and policy, CORS and lifecycle hashes equal to the manifest | `obs` |
| X-04 | 3 | every manifest key: `Enabled`, rotation on, run tags, key-policy hash equals the manifest | `obs` |
| X-05 | 3 | **no missing or unexpected run resources:** the tag inventory (`tag:GetResources`) and bucket listing (`s3:ListAllMyBuckets`) for `drtest-<RUN_ID>` equal the manifest set exactly | `obs` |
| X-06 | 3 | every manifest role exists on `/drtest/`, carries `drtest-boundary`, has the manifest policy hashes and does **not** carry `drtest-stop` | H2 (read-only IAM inspection on `/drtest/*`, §4.1) |
| X-07 | 3 | governance: the G-09 record is present and newer than the last setup change; `obs` re-reads the analyzer status (`ACTIVE`) and finds zero active findings for run resources | `obs` |
| — | — | read-only gates X-00..X-07 must all pass; any failure exits non-zero and nothing further runs | — |
| X-08 | 4 (first write; first test step) | the stop-probe positive control (§6.5): one bound PUT under `stop-probe/<RUN_ID>/` succeeds | `upl` |
| — | 4 | the remaining tests (§6.3) start only after X-08 passes | — |

- **Observer additions:** the observer needs `tag:GetResources` and `s3:ListAllMyBuckets` for X-05. These are
  added to its policy and to the boundary's `AccountLevelReads`.
  - The observer is a test instrument, not a model of a production role. RV-07.2 (no runtime role lists
    buckets) is evaluated on the runtime roles R1–R8 only.
- **H2 inspection rights:** the IAM read-only inspection (`iam:GetRole`, `ListRoles`,
  `ListAttachedRolePolicies`, `ListRolePolicies`, `GetRolePolicy`, `GetPolicy`, `GetPolicyVersion` on
  `/drtest/*`) is metadata, not object data. It does not affect the attribution of data-plane requests, which
  always go through a role under test.


#### 6.1.3 Operator evidence handoff **[FUTURE-AUTH]** (RV-01 public-policy negative; RV-07.3 simulation)
The harness never mutates a policy. Two required subchecks are therefore operator steps. The operator records
them in a sanitized **operator evidence** file named by the run configuration (`operatorEvidencePath`; schema in
the harness README). The gate validates the file before any network stage.

**RV-01: public-policy attempt.**
- **When:** in the separately authorized sandbox, by the setup admin (H1), after setup and its manifest are final
  and **before any object exists**, including X-08 probe objects.
- **Preconditions:**
  - account- and bucket-level Block Public Access are fully on;
  - no customer data exists anywhere.
- **For each run bucket (STG, CLN, EXP):**
  1. **Positive control:** re-apply the reviewed private bucket policy unchanged (`put-reviewed-private-policy`);
     it must succeed, which proves the setup admin holds `s3:PutBucketPolicy`.
  2. **Attempt:** put a public policy (`put-public-policy`). Expected: 403 AccessDenied whose message attributes
     the refusal to **BlockPublicPolicy**. A denial attributed to an identity policy, SCP or RCP does **not**
     establish the BPA invariant and is recorded as such.
  3. **Verify unchanged:** the policy and BPA configuration hashes equal the manifest before and after.
- **Unexpected acceptance:** abort setup at once. Restore the reviewed policy, record the incident, run the
  §9 cleanup review, and do not start the run.
- **Record per bucket** (sanitized: logical names, hashes, status, code, attribution enum; no ARNs, account ids
  or raw messages):
  - setup state `after-setup-before-any-object-upload`;
  - the object version count (0);
  - the BPA flags;
  - before/after hashes;
  - both outcomes;
  - the observation time.

**RV-07.3: H4 simulation.**
- **Who:** the diagnostics set (H4).
- **What:** it simulates each runtime role's policy **without** the boundary for the 8 bucket-configuration
  writes.
- **Record per role:** the count evaluated and the count allowed (SIMULATED_POLICY_EVALUATION; never a provider
  denial).

**Human review (trust boundary).**
- The file is operator-authored. Its validation proves completeness and binding to the run id, the manifest hash,
  the authorization reference and the reviewed hashes, but **not** that an AWS action happened.
- The owner (or the security reviewer) reviews the operator's raw records against the file before the run and
  sets `review.rawRecordsReviewed`, `reviewedAt` and `reviewReference`.
- Raw records stay with the operator, outside the repository and any agent context.
- The gate rejects missing, stale (older than 24 h or older than the last setup change), inconsistent or
  unreviewed evidence.

**RV-07.4 and RV-23a (policy variants).** They need operator-prepared policy variants (a malformed principal; a
policy requiring `s3:if-none-match`). They stay BLOCKED until their safe setup is authorized. When authorized,
they follow the same handoff pattern (positive control, attributed refusal, unchanged reviewed configuration,
review).

### 6.2 Setup (B) **[FUTURE-AUTH]**: dependency order
**How circular dependencies are broken:**
- **Resource policies** (key and bucket policies) refer to roles **only through `aws:PrincipalArn`
  conditions** with the account principal (§4.2). They can be written before the roles exist.
- **Role policies** refer to bucket and key ARNs. They are written **after** the buckets and keys exist. The
  bucket ARNs are known in advance from the chosen names. Key ARNs are known only after creation, so they are
  recorded in the setup log.
- **The encryption-context condition** uses the bucket ARN, which is known before the bucket is created.

**Stages.** Every created resource is written to the run's setup log **before** the next step, so a partial
setup can be cleaned up.

| Stage | Who | Step | Verified by | Safe intermediate state |
|---|---|---|---|---|
| 0. Bootstrap (once per program; owner) | owner in the management account; `DrSandboxBootstrap` in the sandbox | Organization, OU, SCP, RCP; permission sets H1–H4 and their assignments; `drtest-boundary`, `drtest-stop`; the Access Analyzer analyzer (§3.4); budgets; cost-allocation tag activation | owner (G-03, G-08, G-09 baseline) | no data resources exist |
| 1. Setup preflight | operator | §6.1.1 script, then G-03, G-08 | the script exits 0 | nothing created |
| 2. Observer role | H1 | create `drtest-observer` with boundary and trust. Its policy names the run's bucket ARNs (known names) and keys by the `docrelay:run-id` tag | H4 reads the role and policies; G-04 | the observer has read-only access to resources that do not exist yet |
| 3. KMS keys | H1 | create K-STG, K-CLN, K-EXP and K-DEC with the **complete** key policies of §4.2 (account principal + `aws:PrincipalArn`), run tags and rotation | `obs` DescribeKey, GetKeyPolicy, rotation status | data-use statements name roles that do not exist yet, so **no one can use the keys**; cleanup can schedule deletion from creation |
| 4. Buckets | H1 | per bucket, in this order: create (BPA and BucketOwnerEnforced are defaults; confirm them) → default SSE-KMS with the Bucket Key (key ARN from stage 3) → versioning → **bucket policy** → lifecycle → CORS (STG only) → tags | `obs` E-cfg per bucket | no object exists. Until the policy is applied the bucket is private (BPA), and no runtime role exists yet. **No object is written before the policy is in place** |
| 5. Runtime roles | H1 | create R1–R8, R10–R12 with boundary and trust policy **and no permissions policy**; then attach each role policy referencing the recorded bucket and key ARNs | H4 reads roles and policies; `obs` re-reads key policies; G-05 (H1 cannot decrypt or read objects) and G-06 (H2 has no direct S3 access) | a role without a policy can do nothing; the boundary caps every role |
| 6. Governance verification | operator | G-09 (Access Analyzer `ACTIVE`, every run resource analyzed, zero external-access findings); H4 policy reads compared with the reviewed templates | G-09 passes | tests have not started |
| 7. Tests | H2 | execution preflight X-00..X-08 (§6.1.2), then §6.3 | evidence | — |

**Further rules:**
- **Setup admin separation:** H1 never receives object-data or KMS-data permissions in any stage. It cannot
  read what tests write.
- **Cleanup access throughout:**
  - H3 exists from stage 0;
  - key policies include the cleanup statement from creation;
  - bucket policies exempt cleanup from the denies it needs;
  - after a failure at any stage, cleanup follows the setup log in reverse (§9.3).
- **Unexpected state:** if any `drtest-` resource exists that this run did not create, **stop** and report.
  Do not modify or delete it without owner instruction.
- **Reconciliation:**
  - the inventory (resource budget §2.1) lists the same resources;
  - cleanup (§9.2) is this order in reverse: stop tests → runtime roles → objects and buckets → keys →
    observer role → (program end) analyzer, bootstrap policies, permission sets, budgets.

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
3. RV-26, RV-27.1–27.3, RV-25.1 (minimum KMS; never broadened to pass). RV-26 uses its own synthetic positive
   fixture (known version, bytes and SHA-256) and does not depend on RV-05.4 (matrix §2 dependency correction).
4. RV-02.2–02.3, RV-35, RV-09.1, RV-05.4, RV-20.1 (exact-version capabilities).
5. RV-04.1–04.7 with the RV-04.3 positive control, which runs before RV-04.2 (**bound PUT size; decisive for R1/D2**).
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
    - D8: RV-24a, then RV-22.2 (it depends on RV-24a), RV-24b–f, 24g.0, 24g.1, 24h.1, RV-25.2;
    - D2/D4: RV-34.1, RV-36.1, 36.2a;
    - conditional writes: RV-23a–e;
    - POST: RV-14.
12. **Optional:** RV-13.6–13.7, RV-28, RV-30.

**Stop rule:**
- If RV-04.2 (with its positive control passing), RV-05.2, RV-05.3, RV-31.1, RV-01 or RV-26's minimum (Decrypt alone
  insufficient **and** no acceptable combination) fails, the run stops after recording the failure.
- The work package §3 stop gate then applies: a documented fallback is not a verified fallback.

**Limits:** the harness counts requests, bytes and objects (resource-budget §2.1). It stops before any limit
is exceeded.

### 6.4 Remote-target safety (future harness requirements)
The full list is in work package §5.1. In summary, these are requirements for the future harness, **not
implemented** here:
- **Explicit opt-in:**
  - Remote tests run only through a dedicated command, with a run id and an expected account id provided
    by the operator.
  - Without them, the remote test project reports **every** test as explicitly skipped with the reason
    "remote AWS not authorized". It never reports a pass.
- **Target verification** (H-03 ordering):
  - offline checks first;
  - then `GetCallerIdentity` as the first AWS API call (account and test-runner permission set);
  - then the read-only resource checks of the execution preflight (§6.1.2).
  - No S3 or KMS request is made before these pass.
  - The endpoint must be the AWS regional endpoint over HTTPS. It **refuses** to start if a SeaweedFS
  fixture, a loopback endpoint or `ServiceURL` override is present.
- **CI exclusion:**
  - The remote tests are excluded from `dotnet test --solution DocRelay.slnx` in CI (trait filter and the
    skip rule above).
  - No CI job receives AWS credentials. CI today has none and no OIDC (`ci.yml` permissions `contents: read`).
- **Evidence:** every test records the evidence fields in Appendix B through a sanitizing writer.

### 6.5 Emergency stop (D)
Triggered by an operator decision, an alert, a limit, an unexpected resource or charge, or a mandatory
failure. The steps take effect over minutes, not instantly:
- IAM and Organizations changes are eventually consistent;
- issued presigned grants and role sessions stay valid until they are denied or expire (grants ≤ 15 min,
  sessions ≤ 1 h).

No step is a spending cap.
1. **Stop new work:**
   - The harness enters **stop mode**: it sends no further test requests, but keeps its in-memory probe grant
     (step 5).
   - Setup scripts are killed. No new tests, provisioning or tasks start.
   - If the harness must be killed outright, the probe is lost. Real-authorization verification is then
     recorded as **INCONCLUSIVE**, and verification rests on policy inspection.
2. **Stop compute (Phase 2 and 3B):** as H3, `StopTask` every running task in the run's cluster, and stop any
   3B instance or database.
3. **Deny the runtime roles:** as H3, attach `drtest-stop` (deny all) to every `/drtest/` role, including
   `drtest-observer`. A `Deny *` applies to existing sessions of those roles too, so no separate
   revoke-sessions policy is needed.
4. **Cover the human identities and roles created later.**
   - The owner, **or a named deputy with management-account rights** (named in the authorization; reachable
     during every run window), attaches the **stop SCP** to the sandbox account. It denies everything except
     the cleanup set (`aws:PrincipalArn` exemption), so it also covers H1, H2, H4 and any role created after
     step 3.
   - The same person removes the account assignments of H1 and H2, so no new sessions start. Identity Center
     sessions are revoked in Identity Center; IAM revoke-sessions does not apply to them.
   - **Until the stop SCP lands,** H3 re-lists `/drtest/` roles every minute and attaches `drtest-stop` to any
     new role.
   - **Residual risk:** an existing H1 or H4 session can act for up to its remaining session time (≤ 1 h) if
     neither the owner nor the deputy can be reached. This is recorded in the run evidence.
5. **Verify,** using only identities that survive the stop. Three kinds of evidence are kept separate:

   | Kind | How | Evidence class |
   |---|---|---|
   | **Policy inspection** | H3 (read-only verification actions, §4.1) lists `/drtest/` roles and their attached policies: every role shows `drtest-stop`. H3 lists running tasks: zero (Phase 2) | configuration record (E-cfg) |
   | **Policy simulation** | **Not performed during the stop.** H4 is denied by the stop SCP by design. A simulation may be run later, after the owner lifts the stop SCP, and is then recorded as SIMULATED_POLICY_EVALUATION | — |
   | **Real authorization** | the **stop probe** (below): real requests with fresh grants of the **same grant pattern** that was proven to work before the stop (X-08) | VERIFIED_REMOTE_SYNTHETIC, "denied, cause unproven", or INCONCLUSIVE |

   **The stop probe:**
   - **Prefix:** `<STG>/stop-probe/<RUN_ID>/`, an isolated prefix that `upl` is explicitly allowed to write
     (R1).
   - **Request:** a bound PUT of a fixed 16-byte synthetic payload, with its signed length and SHA-256, to a
     unique key per grant. It has no encryption header (default SSE-KMS K-STG, so no key-id condition
     applies) and no `If-None-Match`, so no conditional-write semantics apply.
   - **Positive control before the stop:**
     - At run start (X-08), the harness mints a grant and PUTs it once. It must return 200 and add one
       version; this is recorded.
     - While tests run, the harness re-mints a **set of 3 fresh grants**, each for a distinct key, every 5
       minutes (lifetime 15 minutes; the signing `upl` session must outlive them). It does **not** use them.
       After step 3, `upl` can no longer be assumed, so no new grant can be minted for a retry.
     - Grants are held **in memory only**: never logged, written to disk or put in evidence (only "probe grant
       age N s" is recorded).
   - **When to probe:** right after step 3, once H3's inspection confirms that `drtest-stop` is attached. The
     result is then attributed to `drtest-stop`. A later probe after the stop SCP lands is optional and is
     recorded separately. This keeps the probe within the grant window even if the SCP is delayed.
   - **Use:** the grants of the newest set, **one PUT per grant**, at most 3 attempts about 1–2 minutes apart.
     Each grant must be younger than 10 minutes, so it is valid, inside the 900 s `UploadGrantAge` bound, and
     has more than 5 minutes left.
   - **Pass** (stop effective): HTTP 403 `AccessDenied` **and** the error's policy-type context (when AWS
     provides it) names an explicit deny in an identity-based policy (`drtest-stop`) or a service control
     policy. The identical grant pattern succeeded at X-08, so the stop controls are the only change.
   - **"Denied, cause unproven":** `AccessDenied` without that context. It could also be a KMS
     `GenerateDataKey` denial surfaced as `AccessDenied`. It is recorded as such, not as a pass. Verification
     then rests on the policy inspection.
   - **Still succeeds:** the next grant is tried after 1–2 minutes. If all 3 succeed, the stop is reported as
     **not yet effective**, and the operator escalates to the owner (stop SCP).
   - **INCONCLUSIVE** (never a pass): `SignatureDoesNotMatch`, `BadDigest`, expired request, `ExpiredToken`,
     transport, DNS or TLS errors, timeouts, or a grant older than 10 minutes.
   - **Accounting:**
     - probe requests, stored versions and bytes count against the run limits (resource budget §2.1);
     - each used grant writes at most one version to its own key; at most 1 (X-08) + 3 per stop, and at most
       10 probe objects per run;
     - probe objects are deleted by cleanup like every other version under `<STG>`.
   - **Examples only:** no real signed URL is issued or executed in this preparation.
6. **Record** the time, the reason, the last completed case and the probe results.
7. **Clean up** (§9) as H3.
   - **Credential expiry:** the cleanup set is never unassigned; a new H3 session is started from the access
     portal.
   - **Partial setup:** cleanup follows the setup log.
   - **Last resort:** if cleanup is blocked, the owner uses `sts:AssumeRoot` with `S3UnlockBucketPolicy`
     (§4.3).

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
- **Stop SCP** (attached by the owner in the management account; it does not restrict the management account
  itself): `Deny *` with a condition exempting **only** the cleanup set:
  `"Condition": {"ArnNotLike": {"aws:PrincipalArn": "arn:aws:iam::<ACCOUNT_ID>:role/aws-reserved/sso.amazonaws.com/*AWSReservedSSO_DrSandboxCleanup_*"}}`.
  - **No exception for diagnostics (H4) or any other set.** A narrowly constrained H4 exception was
    considered and **rejected**: H3's read-only inspection plus the probe give the needed verification, and
    an extra exemption would widen the identities that survive the stop.
  - `sts:GetCallerIdentity` keeps working regardless (it cannot be denied), so identity checks remain
    possible.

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
2. **Runtime roles** (no further writes are possible). Per role, in this order:
   - detach every managed policy **except** `drtest-stop`;
   - delete the inline policies;
   - detach `drtest-stop` last, when the role holds no permission;
   - immediately delete the role.

   This applies to roles R1–R8 and R10–R12.
3. **Objects:**
   - list object versions **and delete markers**;
   - delete each exact version;
   - abort incomplete multipart uploads (including in the trail's delivery bucket).
4. Delete the bucket policies (if they would block cleanup), then the buckets, including the trail delivery
   bucket and any G-03 contingency bucket.
5. Revoke KMS grants (if any). Delete the aliases. Schedule deletion of each key (7 days); the state becomes
   `PendingDeletion`.
6. Delete `drtest-observer` last; cleanup does not depend on it.
7. **After the whole program:**
   - delete `drtest-stop` and `drtest-boundary` (bootstrap set);
   - delete the Access Analyzer analyzer (and optionally its service-linked role);
   - remove Identity Center assignments and permission sets;
   - delete the phase budgets once billing verification (§9.6) is complete.

### 9.3 Failure variants
| Situation | Procedure |
|---|---|
| Setup failure (any stage of §6.2) | Clean up what the setup log recorded as created, in reverse stage order; then run the tag-filtered and prefix-filtered inventory to catch anything unrecorded. Keys created in stage 3 are scheduled for deletion even if no bucket was created |
| Test failure | Finish recording the failure evidence; then normal cleanup |
| Timeout / harness hang | Stop the harness; attach `drtest-stop`; normal cleanup |
| Credential expiry mid-run | Re-authenticate with `DrSandboxCleanup` (new session); continue from the last confirmed step. Cleanup steps are idempotent: deleting a deleted version is a no-op |
| Operator stop | §6.5, then normal cleanup |
| Cleanup action denied | Record it; check that the deny is from a bucket policy; delete that policy with the cleanup set; if still blocked, the owner uses the `sts:AssumeRoot` / `S3UnlockBucketPolicy` path (§4.3) as the emergency path |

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
# KMS: describe each key ARN from the run manifest and setup log (H3 holds kms:ListKeys/ListAliases for discovery); expect PendingDeletion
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
1. The account exists as an Organizations **member** account (required), with root MFA and no root keys.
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
- Setup preflight and setup gates: G-00, G-00b, G-01, G-02 (by construction), G-03..G-09 PASS/FAIL (booleans only); I-01, I-02 recorded
- Execution preflight: X-00..X-08 PASS/FAIL; manifest SHA-256 (not the manifest)
- Emergency stop (if triggered): policy inspection result; probe result per attempt (PASS / denied, cause unproven / still allowed / INCONCLUSIVE, with error code, policy-type context if given, and grant age); simulation (not performed during the stop)

| Case / subcheck | Evidence class | Configuration summary | Positive control | Negative control | Expected | Actual | HTTP status | Safe error code | Attributed cause (denying policy or control) | Versions stored | Integrity (SHA-256 match) | Duration | Retries | Result |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|

- Resource usage: requests, bytes, objects, task-hours (counters)
- Cost: estimated <USD>; actual by service <USD rounded> (date checked)
- Cleanup: deleted / pending deletion (with date) / cannot yet delete / retained / unresolved
- Remaining risks: <R-ids and new findings>
- Reviewer conclusion: <name/role, date, conclusion>; owner decision pending
```

**Evidence classes:** `DOCUMENTED_BY_PROVIDER`, `VERIFIED_LOCAL`, `VERIFIED_REMOTE_SYNTHETIC`,
`CHARACTERIZED_LIMITATION`, `FAILED`, `NOT_TESTED`, `BLOCKED`, `HUMAN_APPROVAL_REQUIRED`, plus:
- `SIMULATED_POLICY_EVALUATION`: IAM policy simulator output. It is never remote evidence.
- `INCONCLUSIVE`: a negative test ended in a transport, DNS, timeout, TLS, throttling or credential error.
  It is never a pass. A composite case is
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
