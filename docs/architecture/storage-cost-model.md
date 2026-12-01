# Storage and scanning cost model and FinOps note (D01-T03)

**Status:** planning model for **ADR-017 (Proposed)**. **Pricing date:** 2026-12-01. **Currency:** USD, list prices,
**taxes excluded**, no discounts, no promotional credits or free tiers (including AWS's permanent 100 GB/month
egress allowance, which is excluded to stay conservative). **Not** a quote, budget approval or pricing change:
DocRelay prices, plan limits, trials, quotas and entitlements are unchanged.

Reproduce: `python3 scripts/storage_cost_model.py [--json out.json]`; tests:
`python3 -m unittest scripts/tests/test_storage_cost_model.py` (20 tests, also run by CI's script job).

## 1. What is and is not included
| Included (document infrastructure) | Excluded (listed, not silently dropped) |
|---|---|
| Staging, clean, quarantine, export and backup-copy storage (GB-month, provider tiers) | Whole-platform compute (API, web, worker host), PostgreSQL, email, billing fees, CDN/WAF, support: **platform context, not document cost** |
| Write/read/list/delete requests, mapped per provider | KMS customer-managed keys (default provider-managed encryption is free; S3 KMS would add $1/key-month + requests with Bucket Keys) |
| Internet egress (downloads + export downloads) with provider tiers and allowances | NAT gateways: the design avoids them (S3 gateway endpoint; interface endpoints for ECR and Logs; scanner subnet without internet). If a NAT were used, its hourly + per-GB charges would apply (price not retrieved) |
| Storage→scanner transfer where storage is not co-located with compute | Monitoring/telemetry backend, secrets manager (platform) |
| Compute-host egress when the worker writes to a non-AWS store | Azure/R2/B2/Wasabi audit-log costs (UNKNOWN, not researched) |
| Self-managed scanner compute (autoscaled, never zero) + signature updater | One-time costs: IaC setup, the remote verification spike (estimated separately, ≤ $5), and engineering for a second adapter or a migration |
| **Scanner networking** for the isolated design: 3 interface endpoints (ECR api, ECR dkr, Logs) × 2 AZ + endpoint data + 1 public IPv4 for the updater ≈ **$56/month** (AmazonVPC price list, 2026-11-30) | Interface endpoints shared with API/worker tasks are attributed to the scanner here (conservative); a single-AZ design would halve them |
| Managed scanner alternative (GuardDuty, Defender) | Restore drills (data transfer within the Region is free on S3; compute time is platform) |
| S3 CloudTrail data events (base/high profiles) | B2 Class D calls (operation mapping UNKNOWN; at most $0.004 per 10k above 2,500/day) |
| Minimum storage duration (Wasabi 90 days) and minimum billable storage (Wasabi 1 TB) | Taxes / VAT |

## 2. Provider price inputs (official, 2026-12-01)
| Provider / region | Storage | Requests | Internet egress | Minimums | Billing GB | Source |
|---|---|---|---|---|---|---|
| Amazon S3 Standard, eu-central-1 | $0.0245/GB-mo (first 50 TB), $0.0235, $0.0225 | $0.0054 per 1k PUT/COPY/POST/LIST; $0.00043 per 1k GET/HEAD; DELETE free | $0.09/GB first 10 TB, $0.085, $0.07, $0.05 | none | 2^30 (DOCUMENTED) | AWS Price List API (S3 2026-11-29, DataTransfer 2026-11-19), reproduced independently |
| Azure Blob Hot LRS, Germany West Central | $0.0196/GB-mo (first 50 TB) | $0.054 per 10k writes and lists; $0.0043 per 10k reads | $0.087/GB (after 100 GB, not applied) | none (Hot) | ASSUMPTION 10^9 | Azure Retail Prices API (calculator check pending) |
| Cloudflare R2 Standard | $0.015/GB-mo | $4.50/M Class A; $0.36/M Class B; deletes free | $0 | none | ASSUMPTION 10^9 | developers.cloudflare.com/r2/pricing |
| Backblaze B2 | $6.95/TB per 30 days | Class A/B/C free | free up to 3× average stored, then $0.01/GB | none | ASSUMPTION 10^9 | backblaze.com/cloud-storage/pricing |
| Wasabi PAYG | $7.99/TB-mo | none | $0 while egress ≤ stored (policy) | **90-day minimum per object; 1 TB minimum** | ASSUMPTION 10^9 | wasabi.com/pricing/faq |
| Scanner compute (reference) | AWS Fargate Linux/x86 eu-central-1: $0.04656/vCPU-h, $0.00511/GB-h | | Non-co-located writes: $0.09/GB from AWS | | | AWS Price List API AmazonECS (2026-11-25) |
| GuardDuty Malware Protection for S3 | $0.129/GB scanned, $0.000308/object | | | | 2^30 | AWS Price List API AmazonGuardDuty (2026-10-30) |
| Defender for Storage | $0.15/GB scanned + ≈$9.78/account-month | | | | | Azure Retail Prices API |

Where a provider does not document its billing GB, decimal GB is used because it gives more billable GB, which is
the conservative choice. The difference is 7.4 %.

## 3. Workload assumptions (planning hypotheses, editable in `PROFILES`)
| Input | Low | Base | High | Why |
|---|---:|---:|---:|---|
| Monthly active workspace ratio | 0.4 | 0.6 | 0.8 | Early B2B SaaS cohorts include idle trials; high = engaged base |
| Collections per active workspace / month | 4 | 10 | 30 | Plan caps 15/75/250 *active* collections (PRD §13 price table, unapproved); monthly throughput well below |
| Files per collection | 4 | 6 | 10 | Typical document checklists (ID, invoices, certificates) |
| Average file size | 1.5 MB | 3 MB | 6 MB | SAD §15 uses 3 MB; scans/photos vs office files |
| Re-upload ratio | 5 % | 10 % | 20 % | Rejections and corrections (FR-044) |
| Failed / abandoned staged uploads | 3 % | 5 % | 10 % | Network loss on mobile (NFR-03), abandoned sessions |
| Replayed grant versions | 1 % | 2 % | 5 % | Client retries within TTL; abuse in sensitivity |
| Quarantine ratio | 0.1 % | 0.2 % | 1 % | Mostly benign business documents; high includes limit-exceeded quarantines (finding F1) |
| Clean retention | 90 d | 90 d | 180 d | SAD/PRD illustrative 90 days (D-05 legal decision pending) |
| Staging / quarantine / export TTL | 2 d / 7 d / 1 d | same | same | SAD §13 illustrative values |
| Exports per active workspace / month; collections per export | 0.5; 2 | 1; 3 | 4; 5 | Async ZIP export (FR-046) |
| Reviewer downloads per new clean document (over its life; exports counted separately) | 1 | 2 | 4 | Reviewer and owner downloads |
| Storage ops per upload | staging PUT; finalize HEAD; scan GET; promotion PUT; read-back GET; deletes | | | D01 pipeline (VERIFIED_LOCAL flow) |
| Reconciliation LISTs per active workspace per day | 1 | 1 | 2 | Orphan sweeper (R6) |
| Backup copy factor (clean) | 0 | 1 | 1 | SAD §13: encrypted backups in a separate account; low = versioning only (owner choice) |
| Scanner cost | 0.55 s per MB + 0.05 s per file | same | same | **Worst measured type** (synthetic OOXML, 1 vCPU, Apple M2); production x86 not measured |
| Scanner instance; minimum | 1 vCPU / 4 GiB; 1 | 1 | 2 | ClamAV 3–4 GiB guidance; never scaled to zero (fail closed when absent) |
| Audit logging (S3 CloudTrail data events) | off | on | on | Owner decision |

**Formulas** (monthly, steady state):
- `uploads = workspaces × active × collections × files × (1 + reupload)`.
- `staged = uploads × (1 + failed + replay)`.
- `quarantined = uploads × q`.
- `clean = uploads − quarantined`.
- `GB-month = Σ objects × size × days_retained / 30 / billing_GB`. The Wasabi model uses `max(days, 90)` per object and bills at least 1 TB.
- `writes = staged + clean + quarantined + export parts (16 MB) + backup copies`.
- `reads = 3 × uploads + downloads + export source reads`.
- `egress = downloads × size + export bytes`. For a store not co-located with the worker, scan, read-back and export source reads are added.
- `compute-host egress` (non-AWS stores) = promotion, quarantine and export writes, in GiB, at AWS egress tiers.
- `scanner networking = 3 × 2 × 730 h × $0.012 + 5 GB × $0.01 + 730 h × $0.005` (self-managed only).
- `scanner hours = max(minimum × 730, scan CPU-seconds / 3600 / 0.7)`.
- `annual = 12 × monthly (steady state)`; the growth table below shows the first year separately.
- `per workspace = total / workspaces`; `per clean document = total / clean documents`.

## 4. Nine workload scenarios
### 4.1 Quantities (provider-independent)

| Profile | WS | Active | Uploads/mo | Staged objects/mo | Clean docs/mo | GB ingested/mo (10^9) | Clean retained GB (10^9, steady) | Reviewer downloads/mo | Internet egress GB/mo | Scan CPU-h/mo | Peak scanners (business / SAD burst) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| low | 100 | 40 | 672 | 699 | 671 | 1.0 | 3.0 | 671 | 1.2 | 0.2 | 1 / 1 |
| low | 1,000 | 400 | 6,720 | 6,989 | 6,713 | 10.5 | 30.2 | 6,713 | 12.5 | 1.6 | 1 / 1 |
| low | 10,000 | 4,000 | 67,200 | 69,888 | 67,133 | 104.8 | 302.1 | 67,133 | 124.7 | 16.3 | 1 / 3 |
| base | 100 | 60 | 3,960 | 4,237 | 3,952 | 12.7 | 35.6 | 7,904 | 27.0 | 1.9 | 1 / 1 |
| base | 1,000 | 600 | 39,600 | 42,372 | 39,521 | 127.1 | 355.7 | 79,042 | 269.5 | 18.7 | 1 / 3 |
| base | 10,000 | 6,000 | 396,000 | 423,720 | 395,208 | 1,271.2 | 3,556.9 | 790,416 | 2,695.2 | 187.0 | 4 / 27 |
| high | 100 | 80 | 28,800 | 33,120 | 28,512 | 198.7 | 1,026.4 | 114,048 | 780.3 | 26.8 | 2 / 4 |
| high | 1,000 | 800 | 288,000 | 331,200 | 285,120 | 1,987.2 | 10,264.3 | 1,140,480 | 7,802.9 | 268.0 | 6 / 39 |
| high | 10,000 | 8,000 | 2,880,000 | 3,312,000 | 2,851,200 | 19,872.0 | 102,643.2 | 11,404,800 | 78,028.8 | 2,680.0 | 53 / 383 |

### 4.2 Monthly and annual totals (USD, self-managed ClamAV incl. scanner networking)

| Profile | WS | S3 FRA month / year | Azure GWC month / year | R2 EU month / year | B2 EU month / year | Wasabi EU month / year |
|---|---:|---|---|---|---|---|
| low | 100 | $116 / $1,389 | $116 / $1,389 | $116 / $1,388 | $116 / $1,388 | $124 / $1,484 |
| low | 1,000 | $117 / $1,409 | $117 / $1,409 | $117 / $1,406 | $117 / $1,402 | $125 / $1,495 |
| low | 10,000 | $135 / $1,615 | $134 / $1,608 | $132 / $1,583 | $128 / $1,538 | $134 / $1,608 |
| base | 100 | $120 / $1,435 | $119 / $1,433 | $118 / $1,415 | $117 / $1,408 | $125 / $1,497 |
| base | 1,000 | $156 / $1,871 | $154 / $1,848 | $140 / $1,677 | $133 / $1,599 | $138 / $1,653 |
| base | 10,000 | $519 / $6,231 | $500 / $5,999 | $358 / $4,291 | $292 / $3,509 | $337 / $4,049 |
| high | 100 | $278 / $3,337 | $274 / $3,282 | $219 / $2,623 | $201 / $2,416 | $210 / $2,526 |
| high | 1,000 | $1,301 / $15,615 | $1,255 / $15,064 | $706 / $8,467 | $534 / $6,403 | $625 / $7,498 |
| high | 10,000 | $10,915 / $130,981 | $10,488 / $125,853 | $5,660 / $67,922 | $3,941 / $47,288 | $4,853 / $58,237 |

### 4.3 Unit costs (USD per month)

| Profile | WS | S3 per workspace | S3 per active workspace | S3 per clean document | S3 + GuardDuty per clean document | B2 per workspace | B2 per clean document |
|---|---:|---:|---:|---:|---:|---:|---:|
| low | 100 | $1.1572 | $2.8931 | $0.17238 | $0.00079 | $1.1566 | $0.17228 |
| low | 1,000 | $0.1174 | $0.2936 | $0.01749 | $0.00079 | $0.1168 | $0.01740 |
| low | 10,000 | $0.0135 | $0.0336 | $0.00200 | $0.00079 | $0.0128 | $0.00191 |
| base | 100 | $1.1957 | $1.9928 | $0.03025 | $0.00174 | $1.1730 | $0.02968 |
| base | 1,000 | $0.1559 | $0.2598 | $0.00394 | $0.00174 | $0.1332 | $0.00337 |
| base | 10,000 | $0.0519 | $0.0865 | $0.00131 | $0.00174 | $0.0292 | $0.00074 |
| high | 100 | $2.7812 | $3.4765 | $0.00975 | $0.00518 | $2.0136 | $0.00706 |
| high | 1,000 | $1.3012 | $1.6265 | $0.00456 | $0.00518 | $0.5336 | $0.00187 |
| high | 10,000 | $1.0915 | $1.3644 | $0.00383 | $0.00491 | $0.3941 | $0.00138 |

### 4.4 Component breakdown, base profile (USD per month)


**100 workspaces**

| Provider | storage | requests | egress_internet | compute_host_egress | audit_logging | scanner_compute | signature_updater | scanner_networking | total | billable GB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| S3 FRA | 1.65 | 0.09 | 2.26 | 0.00 | 0.05 | 48.91 | 10.36 | 56.26 | 119.57 | 67.1 |
| Azure GWC | 1.41 | 0.09 | 2.34 | 0.00 | 0.00 | 48.91 | 10.36 | 56.26 | 119.38 | 72.1 |
| R2 EU | 1.08 | 0.07 | 0.00 | 1.27 | 0.00 | 48.91 | 10.36 | 56.26 | 117.95 | 72.1 |
| B2 EU | 0.50 | 0.00 | 0.00 | 1.27 | 0.00 | 48.91 | 10.36 | 56.26 | 117.30 | 72.1 |
| Wasabi EU | 7.99 | 0.00 | 0.00 | 1.27 | 0.00 | 48.91 | 10.36 | 56.26 | 124.79 | 1,000.0 |

**1,000 workspaces**

| Provider | storage | requests | egress_internet | compute_host_egress | audit_logging | scanner_compute | signature_updater | scanner_networking | total | billable GB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| S3 FRA | 16.45 | 0.86 | 22.59 | 0.00 | 0.47 | 48.91 | 10.36 | 56.26 | 155.90 | 671.5 |
| Azure GWC | 14.13 | 0.86 | 23.45 | 0.00 | 0.00 | 48.91 | 10.36 | 56.26 | 153.97 | 721.0 |
| R2 EU | 10.81 | 0.71 | 0.00 | 12.67 | 0.00 | 48.91 | 10.36 | 56.26 | 139.73 | 721.0 |
| B2 EU | 5.01 | 0.00 | 0.00 | 12.67 | 0.00 | 48.91 | 10.36 | 56.26 | 133.22 | 721.0 |
| Wasabi EU | 9.51 | 0.00 | 0.00 | 12.67 | 0.00 | 48.91 | 10.36 | 56.26 | 137.72 | 1,190.6 |

**10,000 workspaces**

| Provider | storage | requests | egress_internet | compute_host_egress | audit_logging | scanner_compute | signature_updater | scanner_networking | total | billable GB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| S3 FRA | 164.51 | 8.56 | 225.91 | 0.00 | 4.73 | 48.91 | 10.36 | 56.26 | 519.24 | 6,714.7 |
| Azure GWC | 141.31 | 8.56 | 234.49 | 0.00 | 0.00 | 48.91 | 10.36 | 56.26 | 499.89 | 7,209.8 |
| R2 EU | 108.15 | 7.14 | 0.00 | 126.73 | 0.00 | 48.91 | 10.36 | 56.26 | 357.55 | 7,209.8 |
| B2 EU | 50.11 | 0.00 | 0.00 | 126.73 | 0.00 | 48.91 | 10.36 | 56.26 | 292.38 | 7,209.8 |
| Wasabi EU | 95.13 | 0.00 | 0.00 | 126.73 | 0.00 | 48.91 | 10.36 | 56.26 | 337.40 | 11,906.4 |

### 4.5 Scanner option on AWS (USD per month)

GuardDuty is charged for every staged object, including failed uploads that may never complete, so it is slightly overstated relative to ClamAV, which scans completed uploads only.

| Profile | WS | ClamAV: compute + updater + networking | GuardDuty: per GB + per object | S3 total with ClamAV | S3 total with GuardDuty |
|---|---:|---:|---:|---:|---:|
| low | 100 | $115.53 | $0.34 | $115.72 | $0.53 |
| low | 1,000 | $115.53 | $3.41 | $117.44 | $5.32 |
| low | 10,000 | $115.53 | $34.12 | $134.58 | $53.17 |
| base | 100 | $115.53 | $2.83 | $119.57 | $6.87 |
| base | 1,000 | $115.53 | $28.32 | $155.90 | $68.69 |
| base | 10,000 | $115.53 | $283.22 | $519.24 | $686.93 |
| high | 100 | $164.44 | $34.08 | $278.12 | $147.75 |
| high | 1,000 | $164.44 | $340.75 | $1,301.21 | $1,477.52 |
| high | 10,000 | $323.14 | $3,407.53 | $10,915.10 | $13,999.49 |

### 4.6 Sensitivity, base profile at 1,000 workspaces (USD per month)

| Provider | base | 2x storage (file size) | 2x downloads | 2x scanner compute | scanner at measured PDF-like speed (0.075 s/MB) | 2x re-uploads | 365-day retention | 3x failed uploads and replays (abuse) | 3x exports (egress) | +25% storage/request/egress prices |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| S3 FRA | 155.9 | 195.0 | 175.9 | 155.9 | 155.9 | 159.3 | 205.5 | 156.0 | 161.4 | 165.9 |
| Azure GWC | 154.0 | 191.6 | 174.6 | 154.0 | 154.0 | 157.2 | 196.6 | 154.0 | 159.7 | 163.6 |
| R2 EU | 139.7 | 163.2 | 139.8 | 139.7 | 139.7 | 141.7 | 172.3 | 139.8 | 145.2 | 142.6 |
| B2 EU | 133.2 | 150.9 | 133.2 | 133.2 | 133.2 | 134.6 | 148.3 | 133.2 | 138.7 | 134.5 |
| Wasabi EU | 137.7 | 159.9 | 137.7 | 137.7 | 137.7 | 139.4 | 155.1 | 138.1 | 144.7 | 140.1 |

### 4.7 Sensitivity, base profile at 10,000 workspaces (USD per month)

| Provider | base | 2x storage (file size) | 2x downloads | 2x scanner compute | scanner at measured PDF-like speed (0.075 s/MB) | 2x re-uploads | 365-day retention | 3x failed uploads and replays (abuse) | 3x exports (egress) | +25% storage/request/egress prices |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| S3 FRA | 519.2 | 909.8 | 719.1 | 519.2 | 519.2 | 553.3 | 1,015.2 | 519.9 | 574.7 | 619.0 |
| Azure GWC | 499.9 | 875.8 | 706.5 | 499.9 | 499.9 | 532.1 | 925.9 | 500.4 | 557.0 | 596.0 |
| R2 EU | 357.6 | 592.5 | 357.8 | 357.6 | 357.6 | 377.0 | 683.6 | 358.0 | 412.5 | 386.4 |
| B2 EU | 292.4 | 469.2 | 292.4 | 292.4 | 292.4 | 306.0 | 443.4 | 292.5 | 346.8 | 304.9 |
| Wasabi EU | 337.4 | 559.3 | 337.4 | 337.4 | 337.4 | 354.4 | 511.1 | 341.4 | 407.2 | 361.2 |

The price sensitivity raises storage, request and egress prices only. Compute, networking, logging and managed-scanner prices are unchanged.

### 4.8 12-month growth, S3 FRA, base profile, 1,000 workspaces (USD per month / billable GiB)

Both simplifications **overstate** storage (conservative). A filling month is billed at its end-of-month stock, and the ramp variant applies the current workspace count to the whole retention window. The FinOps review estimates the exact cumulative values about 1–3 % lower.

| Month | Fixed 1,000 WS, 90-day retention | Linear ramp 83→1,000 WS, 90-day | Fixed 1,000 WS, 365-day retention |
|---:|---:|---:|---:|
| 1 | $145.08 / 230 | $117.98 / 19 | $145.08 / 230 |
| 2 | $150.49 / 451 | $121.37 / 75 | $150.49 / 451 |
| 3 | $155.90 / 671 | $125.63 / 168 | $155.90 / 671 |
| 4 | $155.90 / 671 | $128.98 / 224 | $161.31 / 892 |
| 5 | $155.90 / 671 | $132.37 / 280 | $166.72 / 1,113 |
| 6 | $155.90 / 671 | $135.72 / 336 | $172.13 / 1,334 |
| 7 | $155.90 / 671 | $139.07 / 391 | $177.55 / 1,555 |
| 8 | $155.90 / 671 | $142.46 / 448 | $182.96 / 1,776 |
| 9 | $155.90 / 671 | $145.81 / 504 | $188.37 / 1,997 |
| 10 | $155.90 / 671 | $149.16 / 559 | $193.78 / 2,217 |
| 11 | $155.90 / 671 | $152.55 / 616 | $199.19 / 2,438 |
| 12 | $155.90 / 671 | $155.90 / 671 | $204.60 / 2,659 |

Cumulative 12-month totals: fixed $1,855; ramp $1,647; 365-day $2,098.

**Cross-check:** SAD §15 reference (100 workspaces × 50 recipients × 10 files × 3 MB, 90-day retention, no backup copy): 50,000 files and 150 GB (decimal) per month; steady-state clean data 450 GB, matching the SAD's ~450 GB; S3 FRA ≈ $152/month in this model (scan CPU 24 h/month; SAD burst peak 4 scanner tasks).

## 5. Financial conclusions (planning, not approval)
- **Launch cost is dominated by the fixed self-managed scanner, not by storage.** The always-on ClamAV task
  ($48.91), the signature updater ($10.36) and the isolated scanner networking ($56.26) come to **≈$115/month**
  for every provider. Storage, requests and egress cost cents to tens of dollars at ≤ 1,000 base workspaces.
- **Lowest viable launch cost:** among eligible candidates (evaluation §11), **Amazon S3 with GuardDuty Malware
  Protection** costs about **$7/month** at 100 base workspaces and **$69** at 1,000. S3 with self-managed ClamAV
  costs about $120 and $156. GuardDuty stays cheaper up to about **4,100 base workspaces**. Its trade-offs:
  - NOT_TESTED;
  - AWS-only;
  - verdicts arrive as at-least-once EventBridge events;
  - scanning is done by the provider.

  The scanner choice is therefore the owner decision with the largest cost impact (ADR-017 D3).
- **Lowest modelled cost at 1,000 and 10,000 workspaces:** Backblaze B2, at $133 and $292 in the base profile.
  Its security evidence is insufficient (evaluation §4), so it is not recommended. Among eligible candidates
  S3 and Azure are within about 4 % of each other ($156 / $154 at 1,000; $519 / $500 at 10,000).
- **Dominant cost driver (excluding the fixed scanner floor):**
  - **S3 and Azure:** internet egress from downloads and exports (≈44 % of S3 base at 10,000).
  - **B2:** compute-host egress, because the worker writes promoted files out of AWS.
  - **R2 and Wasabi:** compute-host egress in the base profile, but storage in the high profile.
  - **Wasabi:** the 90-day minimum on short-lived staging and export objects plus the 1 TB floor.
- **Switch break-even:** at base 10,000 workspaces, S3 → B2 saves ≈$227/month (≈$2.7k/year).
  - **Migration transfer:** leaving S3 costs about **$300** for the ≈3,300 GiB primary clean data (if B2 makes
    its own backup copy), or about **$600** with the backup copy (≈6,600 GiB × $0.09).
  - **Dual storage:** B2 storage while both copies exist is about $25–50/month.
  - **Payback:** about 2–3 months of savings, **excluding the engineering and re-verification cost of a
    second adapter**. It is only possible if B2's evidence gaps are closed, and they are not today.
  - Below about 1,000 base workspaces the saving is under $25/month and does not justify a second adapter.
- **Uncertainty:** workload assumptions dominate. At base 1,000 on S3:
  - doubling file size adds about 25 %;
  - 365-day retention adds about 32 %;
  - doubling downloads adds about 13 %;
  - +25 % on storage, request and egress prices adds about 6 %;
  - doubling scanner compute has no effect at this scale, because the floor dominates.
- **Not modelled as revenue:** no profitability claim is made; prices are unapproved (PRD, ADR-011).

## 6. Required budget alerts and cost controls (proposed for G02 / P01)
- Monthly budget alerts at 50/80/100 % of an owner-set document-infrastructure budget; anomaly alerts on
  egress and on request counts per day.
- Per-workspace storage counters (FR-064) and quota reservation (D02) to prevent unbounded growth; abuse caps
  for failed/replayed uploads (D-07).
- Lifecycle rules:
  - staging: expire current versions after 2 days, noncurrent after 1 day, abort multipart after 1 day;
  - exports: expire after 1 day;
  - quarantine: expire after 7 days;
  - all of these are subject to D-05.
- No public bucket, CDN or `r2.dev`-style endpoint that could create uncontrolled egress.
- Scanner autoscaling with a maximum task count (cost ceiling). Alerts on queue lag and on the age of the
  oldest pending scan; cost alerts on scanner task-hours. GuardDuty usage caps and alerts if it is chosen.
- S3 gateway endpoint (no NAT data-processing charges); keep the scanner and storage in one Region.
- Review the model quarterly against measured usage (requests, GB-month, egress by type).
