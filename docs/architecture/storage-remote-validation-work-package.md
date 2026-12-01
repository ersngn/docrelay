# Proposed work package: remote synthetic validation of the storage and scanner design

**Status:** proposal only (D01-T03 closeout preparation, 2026-12-01). **No backlog task id is assigned**; the
owner decides whether and where it enters the backlog. **Nothing here is authorized or started.** No AWS
account, credential, resource or spend is approved.

## 1. Purpose
Execute the verification plan (`docs/architecture/storage-provider-verification-plan.md`) against the real
candidate provider with **synthetic data only**, so that ADR-017's conditional directions can be accepted,
revised or rejected on remote evidence (VERIFIED_REMOTE_SYNTHETIC) instead of documentation.

## 2. Scope
| In scope | Out of scope |
|---|---|
| Tier A cases; the tier-B cases of the mechanisms the owner wants evaluated: bound PUT (RV-04/05/06/18/20/21/34), D4-c (RV-32/35/36, or RV-33 for c1), D8 handoff (RV-22/24), ClamAV on Fargate (SB-01..SB-06, RV-37); optional tier C (RV-23a–f, RV-28, RV-30, RV-17 GuardDuty) | Any production account, data, deployment or DNS; D02/D03/D04 implementation; schema, API or contract changes; selecting a provider, scanner or region |
| A minimal, reviewed, disposable infrastructure definition (script or IaC) kept in the repository, without credentials | Long-lived credentials; shared or personal AWS accounts; real customer documents |
| An evidence file (new `docs/evidence/` entry) and updates to ADR-017's evidence columns | Marking D01 or any acceptance test complete; approving gates |

## 3. Required owner authorization (each explicit and written)
1. A dedicated, empty AWS account under the owner's organization, created and billed by the owner. The agent
   never creates accounts, enters payment details or accepts terms.
2. The resource list in §4 and the cost bound in §5.
3. Use of the D01 test dependencies against AWS, and of pinned ClamAV images in a sandbox ECR repository:
   1.5.5 (test-approved), plus 1.4.x if the LTS line is to be benchmarked.
4. A decision on whether a squid-type FQDN proxy image may be used in the sandbox. If not, updater egress uses
   a public IPv4 only for the test.
5. Short-lived credentials (STS, ≤ 1 h) held only by the human operator's session. Nothing is committed,
   logged or sent to third-party tools.
6. Synthetic data only. The EICAR test string is assembled at runtime.
7. Assignment of the work to a backlog item and an owner.

## 4. Resource limits (only these)
- **Region:** eu-central-1 only; an SCP or IAM permission boundary denies other Regions and services where
  possible.
- **Storage:** S3 buckets for staging, clean, export, probe and signature mirror, all with versioning, Block
  Public Access, ACLs disabled, SSE-KMS with Bucket Keys, and lifecycle rules.
- **KMS:** 5 customer-managed keys (staging, clean, export, probe, mirror). Optionally 1 asymmetric key, only
  if a KMS-signed scan proof is to be tested.
- **IAM:** roles for the upload signer, scan/verify, promote/export, download signer, deletion, clamd task,
  task execution and an admin for setup.
- **Compute and network:**
  - one ECS cluster with Fargate task definitions per ADR-017 D3/D8, run for at most 10 task-hours in total;
  - a private subnet with ECR (api, dkr) and Logs interface endpoints and an S3 gateway endpoint with a
    restricted policy;
  - an updater task in a public subnet with an internet gateway and one public IPv4, plus a proxy task only if
    its image is approved (§3.4);
  - no NAT gateway, no Network Firewall, no public load balancer.
- **Logging:** one CloudWatch log group (≤ 7-day retention) and one ECR repository.
- **GuardDuty Malware Protection for S3:** only if RV-17 is authorized; on the probe bucket only.

## 5. Expected cost and stop procedure
- **Expected total:** **< $10**.
  - S3 under $1;
  - KMS ≤ $5 (one key-month each, because charges for keys pending deletion are UNKNOWN);
  - Fargate about $1.30;
  - interface endpoints for a day about $1;
  - GuardDuty, if used, under $1.
- **Budget:** an AWS Budget alerts at $2, $5 and $10. **A budget is not a hard cap.** Optional hard stops: a
  Budget Action that attaches a deny policy, or an SCP.
- **Stop procedure:** the operator watches spend during the run, and stops immediately on completion, on any
  unexpected service charge, or at the $5 alert:
  1. stop the tasks;
  2. delete the endpoints;
  3. run the cleanup.

## 6. Cleanup and verification of cleanup
1. **S3:** delete every object version and delete marker; abort multipart uploads; delete the buckets.
2. **Compute:** stop the tasks; deregister the task definitions; delete the cluster, the ECR repository and
   its images, and the log group.
3. **Network and protection:** delete the VPC endpoints; disable any GuardDuty malware-protection plan.
4. **Identity and keys:** delete the IAM roles and policies; schedule KMS key deletion (7-day minimum waiting
   period).
5. **Verify** an empty resource inventory the same day and check Cost Explorer on the next two days.
6. **Record** the cleanup in the evidence file.

## 7. Deliverables and exit criteria
- **Evidence:** one evidence file per run, recording for every case the request kind, the response status,
  the S3 or KMS error code and the stored version count. It contains **no URLs, signatures, keys or
  credentials**.
- **Exit criteria:**
  - every authorized tier-A case and every authorized tier-B case has passed, **or** its failure is recorded
    with an alternative and that alternative's own tier-B cases (a failed test plus an alternative is not a
    verified alternative);
  - ADR-017 is updated with the results.
- **What it does not decide:** any acceptance remains an owner decision. Legal gates (DPA, transfers, region)
  are separate and are not closed by this work.
