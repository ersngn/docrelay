# Remote validation resource inventory and budget plan (D01 remote validation preparation)

**Status:** proposed. **No spending, account or resource is authorized.** These figures are planning estimates
for owner decisions. They are not quotes and not caps.
- Sandbox costs are kept separate from the production cost model (`docs/architecture/storage-cost-model.md`),
  which is unchanged.
- The earlier combined "< $10" sandbox figure (verification plan §4, work package rev. 1) is **superseded**.
  It covered neither a load driver nor the application and database harness. It also did not check whether
  the benchmark matrix fits in 10 task-hours (it does not; §4.3).

## 1. Prices used (official, eu-central-1, USD, taxes excluded)
- **Source:** AWS Price List bulk files
  `https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/<service>/current/eu-central-1/index.json`
  (AmazonEC2 via `index.csv`), accessed 2026-12-02. Publication dates per file are in the table.
- **Billing rules:** quoted from the AWS pricing and documentation pages listed in §7.
- **Excluded:** taxes, credits, the new-account free plan and free tiers. The 100 GB/month free internet egress
  and the 20,000 free KMS requests would make real costs lower than modelled.

| Item | Price | Unit | Source (publication date) | Billing note |
|---|---:|---|---|---|
| S3 Standard storage | 0.0245 | GB-month (first 50 TB) | PL AmazonS3 (2026-11-29) | prorated |
| S3 PUT, COPY, POST, LIST | 0.0054 | per 1,000 requests | PL AmazonS3 | — |
| S3 GET and other requests | 0.0043 | per **10,000** requests | PL AmazonS3 | — |
| S3 DELETE, CANCEL | 0 | — | S3 pricing page | free |
| S3 GetObjectAttributes / tagging request class | **UNKNOWN** | — | not stated | modelled as PUT class (the higher one) |
| S3 object tags | 0.0065 | per 10,000 tags per month | PL AmazonS3 | negligible |
| Data transfer out to internet | 0.09 | GB (first 10 TB) | PL AWSDataTransfer (2026-11-19) | 100 GB/month free globally (not counted) |
| S3 → AWS service, same Region; inbound | 0 | — | S3 pricing page | — |
| KMS customer managed key | 1.00 | key-month, **prorated hourly** | PL awskms (2026-11-25); KMS pricing page | **keys scheduled for deletion are not charged** (KMS pricing page); a cancelled deletion is charged as if never scheduled |
| KMS symmetric requests | 0.03 | per 10,000 | PL awskms | 20,000/month free (not counted) |
| KMS asymmetric requests (non-RSA-2048) | 0.15 | per 10,000 | PL awskms | optional KMS-signed proof only |
| Fargate Linux x86 | 0.04656 / 0.00511 | vCPU-hour / GB-hour | PL AmazonECS (2026-11-25) | per second, 1-minute minimum, from image pull to task stop |
| Fargate Linux ARM64 | 0.03725 / 0.00409 | vCPU-hour / GB-hour | PL AmazonECS | same |
| Fargate ephemeral storage above 20 GB | 0.000132 | GB-hour | PL AmazonECS | 20 GB included |
| ECR private storage | 0.10 | GB-month | PL AmazonECR (2026-11-27) | same-Region pull to Fargate free |
| CloudWatch Logs ingestion (Standard) | 0.63 | GB | PL AmazonCloudWatch (2026-11-25) | Frankfurt rate (page examples show the us-east-1 rate) |
| CloudWatch Logs storage | 0.0324 | GB-month | PL AmazonCloudWatch | — |
| Interface VPC endpoint | 0.012 | endpoint-AZ-hour | PL AmazonVPC (2026-11-30) | **each partial hour billed as a full hour** |
| Interface endpoint data processed | 0.01 | GB | PL AmazonVPC | — |
| S3 gateway endpoint | 0 | — | VPC docs | free |
| Public IPv4 address (in use or idle) | 0.005 | address-hour | PL AmazonVPC | — |
| NAT gateway (comparison only; not used) | 0.052 + 0.052 | hour + GB | PL AmazonEC2 (2026-12-01) | — |
| CloudTrail management events (event history, 90 days) | 0 | — | CloudTrail pricing page | first copy free |
| CloudTrail data events (optional trail) | 0.10 | per 100,000 events | PL AWSCloudTrail (2026-11-25) | needs a delivery bucket |
| RDS PostgreSQL db.t4g.micro / db.t4g.small, Single-AZ | 0.019 / 0.037 | instance-hour | PL AmazonRDS (2026-12-01) | per second, **10-minute minimum** |
| RDS gp3 storage | 0.137 | GB-month | PL AmazonRDS | prorated |
| EC2 t4g.small / t4g.medium Linux | 0.0192 / 0.0384 | instance-hour | PL AmazonEC2 (2026-12-01) | per second, 60 s minimum. T-instance unlimited-mode surplus credits: $0.04 per vCPU-hour (EC2 pricing page; **re-verify at authorization**), or launch in `standard` credit mode and record possible throttling |
| EBS gp3 | 0.0952 | GB-month | PL AmazonEC2 | prorated |
| AWS Budgets (alerts) | 0 | — | Budgets pricing page | first 2 action-enabled budgets free, then $0.10 per budget-day |
| Secrets Manager (3B option 3 only) | 0.40 + 0.05 | secret-month (prorated) + per 10,000 API calls | Secrets Manager pricing page (**re-verify at authorization**) | under $0.05 for a run; RDS IAM authentication avoids it |
| ECR basic image scanning | 0 | — | ECR documentation | enhanced scanning bills through Amazon Inspector (not used) |
| IAM Access Analyzer external-access findings, SCPs, RCPs | 0 | — | IAM and Organizations documentation | — |
| Route 53 Resolver DNS Firewall | **not priced** | — | — | only if SB-01.3 leads to its evaluation |
| AWS Config, organization-wide GuardDuty | **UNKNOWN** | per configuration item / per event | — | not used; preflight checks they are not enabled for the account |

**Delayed and residual billing:**
- Charges appear in Cost Explorer and Budgets with a lag. Budgets update "up to three times a day", typically
  8–12 hours apart.
- A resource left running keeps accruing charges (§6), and a final invoice can show charges after cleanup.

## 2. Resource inventory reconciliation
Every resource needed by a case in the traceability matrix is listed here. Anything not listed is **not
authorized**. All resources are in eu-central-1, carry the tags in runbook §5, and are named
`drtest-<RUN_ID>-<purpose>` (S3 names have a random suffix and contain no account id or personal data).

### 2.1 Phase 1: S3, KMS and IAM contract verification
Lifetime: at most 48 hours from creation to cleanup completion. Cleanup ownership: operator (runbook §9).

| Resource | Purpose / cases | Max qty | Configuration | Access identities | Est. cost (expected) | Cleanup and verification | Approval |
|---|---|---:|---|---|---:|---|---|
| S3 bucket `STG` (staging) | RV-01..RV-36 native cases | 1 | Versioning; BPA (account + bucket); ACLs disabled (BucketOwnerEnforced); SSE-KMS `K-STG` with Bucket Key; `aws:SecureTransport` deny; `s3:signatureAge` bounds; KMS-key-id condition (`rv27-control/` excepted); CORS for the test origin only; lifecycle (noncurrent expiry, abort multipart, current expiry > grant TTL) | upl, upl-alt, sv, sv-disc, pe, del, gp, kp, obs, api (denied) | requests below | delete every version and marker, abort multipart, delete bucket; verify with `head-bucket` 404 and a tag-filtered inventory | owner |
| S3 bucket `CLN` (clean) | RV-10.1 (no CORS), RV-16, RV-22, RV-24, RV-25 | 1 | as STG without CORS; KMS `K-CLN`; copy-only PutObject for `pe` | pe, dl, del, gp, obs | (incl.) | as STG | owner |
| S3 bucket `EXP` (export) | RV-25.2; export rows of RV-07.1, RV-15.2, RV-19 (matrix §1a) | 1 | as CLN with `K-EXP`, without the copy-only deny | pe, del, dl/sv/upl (denied), obs | (incl.) | as STG | owner (included in the recommended packet) |
| KMS key `K-STG` | SSE-KMS staging; RV-25..27, RV-29 | 1 | symmetric; rotation on; key policy: admin = setup permission set (no data use); users per runbook §4.2; `kms:ViaService` S3 eu-central-1; bucket encryption context | upl, sv, sv-disc, pe, kp | 0.07 | schedule deletion (7 days); **pending ≠ deleted**; verify state `PendingDeletion` | owner |
| KMS key `K-CLN` | SSE-KMS clean | 1 | as K-STG | pe, dl | 0.07 | as K-STG | owner |
| KMS key `K-DEC` (decoy) | RV-27.3 attribution (a usable key that the bucket policy forbids) | 1 | as K-STG; `upl` may use it only on `rv27-control/` | upl | 0.07 | as K-STG | owner |
| KMS key `K-EXP` | RV-25.2 | 1 | as K-STG | pe | 0.07 | as K-STG | owner (included) |
| IAM roles (runtime and test) | runbook §4.1 (Phase 1 rows R1–R12; the observer R9 is created first, §6.2) | 12 | path `/drtest/`; permissions boundary `drtest-boundary`; trust: the test-runner permission set only; max session 1 h | — | 0 | delete inline and managed policies, then the roles; verify the `/drtest/` path is empty | owner |
| IAM managed policies | boundary, stop | 2 | `drtest-boundary`, `drtest-stop` (runbook §4.3, §8.2), created at bootstrap | — | 0 | delete after the whole program | owner |
| SCP and RCP (management account) | Region, service, no-long-lived-credential and outside-org limits | 1 + 1 | runbook §3.3 | owner | 0 | narrowed or detached after the program's cleanup is verified | owner |
| G-03 contingency bucket | only if the Region-restriction check wrongly succeeds | 0–1 | `drtest-<RUN_ID>-g03-*`, tagged, outside eu-central-1 | setup admin | ≈ 0 | delete immediately | covered by the Phase 1 authorization |
| Identity Center permission sets | bootstrap, setup admin, test runner, cleanup, diagnostics | 5 | session ≤ 1 h; MFA | humans | 0 | remove assignments after the program; deleted at account closure | owner |
| IAM Access Analyzer external-access analyzer (+ its service-linked role) | mandatory gate G-09 (runbook §3.4) | 1 | account zone of trust, eu-central-1; unused-access and internal-access analyzers **not** created | bootstrap creates it; setup admin and observer read it | 0 (external access analysis is free) | delete at program end (cleanup set); optionally delete the service-linked role | owner |
| AWS Budget | cost alerts | 1 | runbook §8.1 thresholds | owner | 0 | delete after billing verification | owner |
| CloudTrail event history | IAM/KMS attribution, RV-30 | — | built in, 90 days | obs | 0 | none | — |
| Optional trail with S3 data events | S3 request attribution | 0–1 trail + 1 delivery bucket | `drtest-` scoped selectors only | obs | ≤ 0.20 | delete trail, empty and delete bucket | owner, **optional** |
| Local: .NET SDK, Chromium (existing approvals), AWS CLI v2, operator workstation | H-NET, H-CHR | — | AWS CLI v2 with Identity Center **writes** token and credential caches (`~/.aws/sso/cache`, `~/.aws/cli/cache`); the shell runs in an OS account no AI agent controls | operator | 0 | `aws sso logout`; delete the CLI cache; verify the SSO cache is empty | existing (CLI: decision) |

Phase 1 does **not** need the signature-mirror bucket or key, the probe bucket, any network, compute or
database resource. The mirror bucket and key are deferred to Phase 2. The former probe bucket's role (a
bucket without CORS) is taken by `CLN`.

**Request and data limits (enforced by the future harness; exceeding any limit stops the run):**
- ≤ 40,000 PUT-class and ≤ 100,000 GET-class requests;
- ≤ 200 objects of 25 MB;
- ≤ 5 GB stored at any time;
- ≤ 10 GB downloaded;
- ≤ 100,000 KMS requests;
- emergency-stop probe: at most 10 probe objects of 16 bytes under `stop-probe/<RUN_ID>/` (runbook §6.5),
  counted within the limits above.

### 2.2 Phase 2: Fargate and ClamAV
Lifetime: at most 2 run days. Interface endpoints and the public IPv4 exist only during run windows.

| Resource | Purpose / cases | Max qty | Configuration | Identity | Cleanup |
|---|---|---:|---|---|---|
| VPC (dedicated, not default) | isolation | 1 | no default VPC use; DNS hostnames on | setup | delete last |
| Subnets | scanner/driver (private, no internet route); updater (public) | 2 (1 AZ) | sandbox only; production uses 2 AZs | setup | delete after ENIs are gone |
| Route tables, internet gateway | updater egress only | 2 RT, 1 IGW | private RT: S3 gateway endpoint only | setup | detach and delete the IGW |
| Security groups | scanner (inbound from the driver only), driver, endpoints, updater | 4 | no inbound from the internet; scanner egress only to the endpoint SG and the S3 prefix list | setup | delete |
| S3 gateway endpoint | image layers (same-Region layer pulls go through it at no charge; only manifests use `ecr.dkr`), mirror | 1 | policy: the ECR layer bucket `prod-eu-central-1-starport-layer-bucket` and the `MIR` bucket only | setup | delete |
| Interface endpoints | `ecr.api`, `ecr.dkr`, `logs` | 3 (1 AZ) | private DNS; endpoint policies restricted to the account; **created last, just before the first task** | setup | delete at the end of each run window; wait for their ENIs to disappear |
| ECS cluster, task definitions | scanner (clamd + sync sidecar), driver, updater; standalone `RunTask` only (no ECS service); `containerInsights=disabled` | 1 cluster, ≤ 6 revisions | per ADR-017 D3 as amended by SB-01.1 (only `nofile` ulimit) | setup | stop tasks, deregister, delete the cluster |
| ECR repository | pinned images | 1 repo, ≤ 4 images | immutable tags; **basic** scan on push (free); images referenced by digest | setup | delete images and repo |
| `MIR` bucket + `K-MIR` key | signature mirror; RV-37 | 1 + 1 | as STG without CORS; updater write only | upd, clamd-task | as Phase 1 |
| Public IPv4 | updater egress (no NAT) | 1, only while the updater runs | — | — | released with the task's network interface; verify no ENI remains |
| CloudWatch log group | task logs (no customer data) | 1 | 1-day retention | exec roles | delete |
| IAM roles | clamd-task, clamd-exec, driver-task (no AWS permissions), driver-exec, upd, upd-exec; boundary `drtest-boundary-p2` | 6 | trust `ecs-tasks.amazonaws.com` with `aws:SourceAccount` and `aws:SourceArn` | setup | delete |

**Fargate task-hour feasibility.** This is a hypothesis; §4.3 has the arithmetic.
- **Full SB-01..SB-06 matrix:** about 6.2 scanner task-hours, ×1.5 retry margin = 9.3. A driver task runs
  alongside (another 9.3), so the total is about **18.6 task-hours**. That **exceeds the earlier 10 task-hour
  limit**.
- **Minimum decisive benchmark:** about 2.8 × 1.5 = 4.2 scanner task-hours plus 4.2 driver = **8.4
  task-hours**. It covers one architecture, both sizes at concurrency = vCPU count, SB-01, SB-04, SB-05 and
  SB-06.
- **Extended benchmark:** the second architecture and the concurrency variants, under a separate
  authorization.

### 2.3 Phase 3A: local application and PostgreSQL harness
No cloud resource. Local Docker:
- PostgreSQL `postgres:17.8-alpine`, the existing fixture;
- SeaweedFS and Chromium (existing approvals).

The harness uses a **test-owned schema in a scratch database**, never the production migrations or roles. The
optional **3A-S3 variant** reruns RV-24i and RV-36.3 against S3. It needs a Phase-1-like resource set (2
buckets, 2–3 keys) under its own authorization, costing about the Phase 1 expected cost.

### 2.4 Phase 3B: representative remote latency harness (only if 3A shows c2 can plausibly meet 500 ms)

| Option | Resources | Fidelity | Security notes |
|---|---|---|---|
| 1. Local API/Worker/PostgreSQL + remote S3 | Phase-1-like S3/KMS set | Low for latency (WAN round trips to Frankfurt dominate). Useful for correctness only | as Phase 1 |
| 2. Co-located on EC2 (API, Worker, PostgreSQL containers on one t4g.medium; load driver on one t4g.small) | 2 EC2, 2 × 20 GB gp3, 2 public IPv4 (no inbound; SSM Session Manager or no shell) | Medium: same Region as S3; shared CPU; no managed-DB network hop; T-instance CPU credits may distort p95 | instance roles scoped like Phase 1; no SSH inbound |
| 3. RDS db.t4g.small + Fargate API/Worker tasks + driver task | RDS, 3 Fargate tasks, endpoints or public subnet | Highest (closest to the proposed deployment) | DB credentials via RDS IAM authentication or a temporary secret (§1). Delete with `--skip-final-snapshot` (or delete the snapshot), otherwise a retained snapshot is a silent residual |

**RDS is not part of any earlier "< $10" assumption.** Option 3 needs its own authorization.

## 3. Cost formulas
Notation:
- `H` = lifetime hours;
- `N_put`, `N_get` = requests;
- `G_out` = GB downloaded;
- `G_sto` × `D` = GB stored × days;
- `R_kms` = KMS requests;
- `T` = task-hours.

- **Phase 1** = `keys × H × 1/730` + `N_put × 0.0054/1000` + `N_get × 0.0043/10000` + `G_out × 0.09` +
  `G_sto × 0.0245 × D/30` + `R_kms × 0.03/10000` [+ `events × 0.10/100000` if a trail is used].
- **Phase 2** = `T_scan × rate(size, arch)` + `T_driver × rate(0.5 vCPU, 1 GB)` + `T_upd × rate(0.25, 0.5)` +
  `3 × H_ep × 0.012` + `GB_ep × 0.01` + `GB_log × (0.63 + 0.0324)` + `GB_ecr × 0.10 × D/30` +
  `H_key × 1/730` + `H_ip × 0.005` + S3.
  - `rate(v, m) = v × 0.04656 + m × 0.00511` (x86) or `v × 0.03725 + m × 0.00409` (ARM64).
  - Resulting rates: x86 1 vCPU/4 GiB $0.0670/h, 2 vCPU/8 GiB $0.1340/h; ARM64 $0.0536/h and $0.1072/h.

## 4. Estimates
Three numbers are kept separate for each phase:
- the **expected** cost (planned workload, cleanup on time);
- the **conservative maximum modelled** cost (limits reached, a 7-day total resource lifetime). A further
  2-day delay adds about $0.27 for Phase 1;
- the **residual** monthly cost if cleanup fails entirely.

None of them is a cap.

### 4.1 Phase 1

| Component | Expected | Conservative |
|---|---:|---:|
| Keys (4 for 48 h / 4 for a 7-day total lifetime) | 0.26 | 0.92 |
| S3 PUT-class (10,500 / 40,000) | 0.06 | 0.22 |
| S3 GET-class (31,000 / 100,000) | 0.01 | 0.04 |
| Egress (2 GB / 10 GB) | 0.18 | 0.90 |
| Storage (2.5 GB × 2 d / 5 GB × 7 d) | 0.00 | 0.03 |
| KMS requests (21,000 / 100,000) | 0.06 | 0.30 |
| CloudTrail data events (0 / 200,000) | 0.00 | 0.20 |
| **Total** (sum of unrounded components) | **≈ $0.58** | **≈ $2.61** |

Revision 2026-12-02 (CR-RVP-05): the export bucket and key are now in the recommended packet. This adds
≈ $0.07 to the expected cost. The conservative case already assumed 4 keys, so it is unchanged.

**Residual** if nothing is cleaned up: about **$4.12 per month** (4 keys plus 5 GB stored), continuing until
cleanup.

### 4.2 Phase 2

| Scenario | Fargate scanner | Driver | Updater | Endpoints | Endpoint GB | Logs | ECR | Mirror key | IPv4 | S3 | **Total** |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Minimum decisive, expected (4.2 + 4.2 task-h at the 2 vCPU/8 GiB x86 rate; endpoints 24 h) | 0.56 | 0.12 | 0.01 | 0.86 | 0.05 | 0.33 | 0.02 | 0.10 | 0.01 | 0.05 | **≈ $2.12** |
| Full matrix, expected (9.3 + 9.3 task-h; endpoints 48 h) | 1.25 | 0.26 | 0.01 | 1.73 | 0.10 | 0.66 | 0.02 | 0.13 | 0.01 | 0.05 | **≈ $4.22** |
| Conservative (full × 2 compute; endpoints left 7 days; logs 2 GB) | 2.49 | 0.53 | 0.01 | 6.05 | 0.20 | 1.32 | 0.15 | 0.23 | 0.12 | 0.05 | **≈ $11.16** |

**Residual monthly cost if cleanup fails:**
- **Tasks stopped**, but the endpoints, public IPv4, mirror key and images left: about **$31 per month**,
  dominated by the interface endpoints.
- **A task left running** (the worst and most likely failure): scanner 2 vCPU/8 GiB $97.82, driver $20.73 and
  updater $10.37 per month, so about **$160 per month** with the items above, plus log ingestion.

Hence the controls:
- standalone `RunTask` only;
- a harness-side `StopTask` timeout;
- a running-task count of 0 checked after every run window (runbook §7.4, §9.5).

**Fixed per-hour versus per-unit costs:**
- **Fixed per hour while provisioned:** endpoints $0.036/h, public IPv4 $0.005/h, keys $0.0014/h each.
  These make up most of the minimum benchmark's expected total.
- **Per unit:** task-hours, GB and requests.
- **Consequence:** shortening run windows saves more than cutting samples.

### 4.3 Benchmark arithmetic (hypothesis; replaced by measurements)
- **Assumptions:**
  - "20 samples" means 20 sets of the 9 shapes, so 180 scans per cell;
  - every scanner hour is priced at the 2 vCPU/8 GiB x86 rate, which is conservative for the 1-vCPU and
    ARM64 cells;
  - the 0.1 h setup per cell covers image pull, the 1-minute minimum and clamd's signature load at each
    restart;
  - SB-05's 0.33 h is two configurations × 10 minutes of overload;
  - SB-06's 0.5 h is three reloads × 10 minutes;
  - each also has 0.2 h of restarts;
  - the updater is 1 task-hour, about one authorized update attempt per run day with margin, scaled to the
    authorized attempt count.
- **Local medians:** D01-T03 local benchmark, `MaxScanSize 100M`, 1 vCPU:
  - PDF-like 1/10/25 MB: 0.077 / 0.755 / 1.349 s;
  - OOXML: 0.573 / 5.636 / 13.55 s.
- **Fargate slow-down:** assumed 2× per vCPU (a hypothesis).
- **Per sample set:** one set of 9 shapes (PDF, DOCX and XLSX at three sizes) = (2.18 + 2 × 19.76) × 2 ≈ 83.4
  s.
- **Per cell:** one cell = 20 samples ≈ 0.463 h at concurrency 1.
- **Full SB-02:**
  - per architecture: 1v-C1, 1v-C2 and 2v-C1 at 0.463 h each, 2v-C2 at 0.232 h, plus 0.1 h setup per cell;
  - × 2 architectures ≈ **4.04 h**.
- **Minimum SB-02:** one architecture, 1v-C1 and 2v-C2, plus setup ≈ **0.89 h**.
- **Other cases:**
  - SB-04: 2 limit candidates × 45 scans + restarts ≈ 0.43 h;
  - SB-05 ≈ 0.53 h;
  - SB-06 ≈ 0.70 h;
  - SB-01: 0.5 h (full) or 0.25 h (minimum).
- **Margin:** × 1.5 for retries and failed runs, and the driver task-hours equal the scanner task-hours.
- **Realistic deflated** DOCX/XLSX may scan more slowly than the stored OOXML measured locally. SB-03
  measures this; if the minimum benchmark overruns its task-hour limit, the operator stops and reports
  (runbook §7.4).

### 4.4 Phase 3

| Option | Expected (8 h run window, 2 days storage) | Notes |
|---|---:|---|
| 3A local | **$0** cloud | Local Docker only |
| 3A-S3 variant | ≈ $0.5 | Phase-1-like set |
| 3B option 1 | ≈ $0.5 | as 3A-S3 |
| 3B option 2 (EC2 co-located) | ≈ $1.95 | EC2 $0.46, EBS $0.25, IPv4 $0.24, S3/KMS ≈ $1. Unlimited-mode surplus credits add up to ≈ $1.28 (2 instances × 2 vCPU × 8 h × $0.04) unless `standard` mode is used |
| 3B option 3 (RDS + Fargate) | ≈ $4.02 (+ $0.12 if a public subnet with IPv4 is used instead of endpoints) | RDS $0.30 + storage $0.18, Fargate $1.36, endpoints $0.86, logs $0.32, S3/KMS ≈ $1. Secrets Manager under $0.05 |

**3B conservative and residual figures:**
- **Conservative:** the expected figure × 3 (a run window extended to 24 h with delayed cleanup): about $6
  for option 2 and about $12 for option 3. Recalculated when an option is chosen.
- **Residual if left running:** option 2 about **$53 per month** (two instances, EBS and IPv4); option 3
  about **$180 per month** (RDS $27.01, storage $2.74, endpoints $26.28, three Fargate tasks $124.35).

### 4.5 Optional enhancements (each separately authorized)

| Enhancement | Expected |
|---|---:|
| Export bucket + key (RV-25.2) | now included in Phase 1 (≈ $0.07) |
| Asymmetric key for the KMS-signed proof feasibility (key-hours + Sign/Verify ≤ 10,000 at $0.15/10k) | ≈ $0.22 |
| CloudTrail data-event trail | ≤ $0.20 |
| ARM64 / concurrency extension of SB-02 | ≈ $2 |
| GuardDuty RV-17 | **excluded** (needs its own ADR) |

## 5. Spending controls (no hard cap exists)
- **Expected vs authorized.** The owner authorizes a **spending ceiling** per phase. It is a decision limit,
  **not** something AWS enforces. Proposals:
  - Phase 1: **$5** (about twice the conservative estimate);
  - Phase 2: **$15** (about 1.3 × the conservative estimate);
  - Phase 3B: set at its authorization.
- **Per-phase budgets** are filtered by the `docrelay:phase` cost-allocation tag. The tag must be activated
  in the management account before the run, and is not retroactive.
- **Alerts.** An AWS Budget sends notifications at the thresholds in runbook §8.1. Budgets update up to three
  times a day, typically 8–12 hours apart. AWS states that costs can exceed a threshold before you are
  notified, so **alerts are not real-time and not a cap**.
- **Budget actions** can apply an IAM policy or an SCP after a threshold is reached, automatically or after
  approval. They act on the same delayed data, so they are a backstop only.
- **Operator stop threshold.** The run stops on any of:
  - an unexpected service line in billing;
  - any resource outside the inventory;
  - a harness limit reached;
  - Phase 1 cost above **$2.50 actual or $3 forecast**;
  - Phase 2 cost above **$12**, or any task running outside a run window.
- **Allowlists:** resource counts in §2, Region eu-central-1 only, the `drtest-` prefix and tags.
- **Region and service restriction.** In an Organizations member account, an SCP restricts the account to
  eu-central-1 and to the services of the current phase, with documented global-service exceptions (runbook
  §3.3). This is **not assumed effective until verified** by the preflight negative check G-03.
- **Stop controls never block cleanup.** The stop policy and any SCP exempt the cleanup permission set by
  `aws:PrincipalArn` (runbook §8.2).
- **Lower-cost alternatives:**
  - Phase 1 costs under $1 expected. Its main cost risk is forgotten keys.
  - Phase 2 can run the minimum decisive benchmark only.
  - Phase 3A is free.
  - Phase 3B option 1 is near-free but low fidelity.

## 6. Residual billing risk
- A KMS key **scheduled** for deletion is not charged, but it still exists for 7–30 days (plus up to 24 h). It
  is reported as *pending deletion*, never as deleted.
- Interface endpoints bill every started hour. A forgotten endpoint costs about $8.76 per month per
  endpoint-AZ.
- A forgotten Fargate task or RDS instance is the largest residual (§4.2, §4.4).
- An RDS final snapshot is billed until deleted.
- Invoices can show charges up to the end of the billing month. Billing is checked on the two days after
  cleanup and again at month end (runbook §9.6).

## 7. Sources (accessed 2026-12-02)
- **Price List files:** AmazonS3, awskms, AmazonECS, AmazonECR, AmazonCloudWatch, AmazonVPC, AWSCloudTrail,
  AWSDataTransfer, AmazonRDS, AmazonEC2 (eu-central-1).
- **Pricing pages** on aws.amazon.com: `/kms/pricing/`, `/fargate/pricing/`, `/ecr/pricing/`,
  `/cloudwatch/pricing/`, `/privatelink/pricing/`, `/cloudtrail/pricing/`, `/aws-cost-management/aws-budgets/pricing/`,
  `/s3/pricing/`, `/rds/postgresql/pricing/`, `/ec2/pricing/on-demand/` and `/free/`.
- **Documentation** on docs.aws.amazon.com:
  - `kms/latest/developerguide/deleting-keys.html`;
  - `cost-management/latest/userguide/budgets-managing-costs.html` and `budgets-controls.html`;
  - `vpc/latest/privatelink/gateway-endpoints.html`.
