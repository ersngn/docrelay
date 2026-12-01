# Storage and scanning cost model and FinOps note (D01-T03)

**Status:** planning model for **ADR-017 (Proposed)**. **Pricing date:** 2026-12-01. **Currency:** USD, list prices,
**taxes excluded**, no discounts, no promotional credits or free tiers (including AWS's permanent 100 GB/month
egress allowance, which is excluded to stay conservative). **Not** a quote, budget approval or pricing change:
DocRelay prices, plan limits, trials, quotas and entitlements are unchanged.

Reproduce: `python3 scripts/storage_cost_model.py [--json out.json]`; tests:
`python3 -m unittest scripts/tests/test_storage_cost_model.py` (30 tests, also run by CI's script job).
§4 is the **reference estimate**; §7 is the **expanded security architecture estimate** for the proposed architecture.

## 1. What is and is not included
| Included (document infrastructure) | Excluded (listed, not silently dropped) |
|---|---|
| Staging, clean, quarantine, export and backup-copy storage (GB-month, provider tiers) | Whole-platform compute (API, web, worker host), PostgreSQL, email, billing fees, CDN/WAF, support: **platform context, not document cost** |
| Write/read/list/delete requests, mapped per provider | (KMS is now in the expanded security architecture estimate, §7: SSE-KMS with Bucket Keys is the proposed baseline) |
| Internet egress (downloads + export downloads) with provider tiers and allowances | NAT gateways: the design avoids them (S3 gateway endpoint; interface endpoints for ECR and Logs; scanner subnet without internet). If a NAT were used, its hourly + per-GB charges would apply ($0.052/h + $0.052/GB in Frankfurt; one option for updater egress in §7) |
| Storage→scanner transfer where storage is not co-located with compute | Monitoring/telemetry backend, secrets manager (platform) |
| Compute-host egress when the worker writes to a non-AWS store | Azure/R2/B2/Wasabi audit-log costs (UNKNOWN, not researched) |
| Self-managed scanner compute (autoscaled, never zero) + signature updater | One-time costs: IaC setup, the remote verification spike (estimated separately, ≤ $5), and engineering for a second adapter or a migration |
| **Scanner networking** for the isolated design: 3 interface endpoints (ECR api, ECR dkr, Logs) × 2 AZ + endpoint data + 1 public IPv4 for the updater ≈ **$56/month** (AmazonVPC price list, 2026-11-30) | Interface endpoints shared with API/worker tasks are attributed to the scanner here (conservative); a single-AZ design would halve them |
| Managed scanner alternative (GuardDuty, Defender) | Restore-drill compute time (platform); restore-drill requests are priced in §7 |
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
| Backup copy factor (clean) | 1 | 1 | 1 | SAD §13: encrypted backups in a separate account (required). 0 is only a sensitivity (§4.5) |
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

## 4. Nine workload scenarios (reference estimate)
These are **reference estimates**: storage and scanner core, including the isolated scanner networking. §7 adds the expanded-estimate components.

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

### 4.2 Monthly and annual totals (USD; reference estimate, self-managed ClamAV incl. scanner networking)

| Profile | WS | S3 FRA month / year | Azure GWC month / year | R2 EU month / year | B2 EU month / year | Wasabi EU month / year |
|---|---:|---|---|---|---|---|
| low | 100 | $116 / $1,390 | $116 / $1,389 | $116 / $1,389 | $116 / $1,388 | $124 / $1,484 |
| low | 1,000 | $118 / $1,418 | $118 / $1,416 | $118 / $1,412 | $117 / $1,404 | $125 / $1,495 |
| low | 10,000 | $142 / $1,702 | $140 / $1,683 | $137 / $1,641 | $130 / $1,563 | $134 / $1,608 |
| base | 100 | $120 / $1,435 | $119 / $1,433 | $118 / $1,415 | $117 / $1,408 | $125 / $1,497 |
| base | 1,000 | $156 / $1,871 | $154 / $1,848 | $140 / $1,677 | $133 / $1,599 | $138 / $1,653 |
| base | 10,000 | $519 / $6,231 | $500 / $5,999 | $358 / $4,291 | $292 / $3,509 | $337 / $4,049 |
| high | 100 | $278 / $3,337 | $274 / $3,282 | $219 / $2,623 | $201 / $2,416 | $210 / $2,526 |
| high | 1,000 | $1,301 / $15,615 | $1,255 / $15,064 | $706 / $8,467 | $534 / $6,403 | $625 / $7,498 |
| high | 10,000 | $10,915 / $130,981 | $10,488 / $125,853 | $5,660 / $67,922 | $3,941 / $47,288 | $4,853 / $58,237 |

### 4.3 Unit costs (USD per month, reference estimate)

| Profile | WS | S3 per workspace | S3 per active workspace | S3 per clean document | B2 per workspace | B2 per clean document |
|---|---:|---:|---:|---:|---:|---:|
| low | 100 | $1.1580 | $2.8949 | $0.17249 | $1.1568 | $0.17231 |
| low | 1,000 | $0.1182 | $0.2954 | $0.01760 | $0.1170 | $0.01743 |
| low | 10,000 | $0.0142 | $0.0355 | $0.00211 | $0.0130 | $0.00194 |
| base | 100 | $1.1957 | $1.9928 | $0.03025 | $1.1730 | $0.02968 |
| base | 1,000 | $0.1559 | $0.2598 | $0.00394 | $0.1332 | $0.00337 |
| base | 10,000 | $0.0519 | $0.0865 | $0.00131 | $0.0292 | $0.00074 |
| high | 100 | $2.7812 | $3.4765 | $0.00975 | $2.0136 | $0.00706 |
| high | 1,000 | $1.3012 | $1.6265 | $0.00456 | $0.5336 | $0.00187 |
| high | 10,000 | $1.0915 | $1.3644 | $0.00383 | $0.3941 | $0.00138 |

### 4.4 Component breakdown, base profile (USD per month, reference estimate)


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

### 4.5 Sensitivity, base profile at 1,000 workspaces (USD per month, reference estimate)

| Provider | base | 2x storage (file size) | 2x downloads | 2x scanner compute | scanner at measured PDF-like speed (0.075 s/MB) | 2x re-uploads | 365-day retention | 3x failed uploads and replays (abuse) | 3x exports (egress) | no separate backup copy (sensitivity only; backup is required) | +25% storage/request/egress prices |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| S3 FRA | 155.9 | 195.0 | 175.9 | 155.9 | 155.9 | 159.3 | 205.5 | 156.0 | 161.4 | 147.5 | 165.9 |
| Azure GWC | 154.0 | 191.6 | 174.6 | 154.0 | 154.0 | 157.2 | 196.6 | 154.0 | 159.7 | 146.8 | 163.6 |
| R2 EU | 139.7 | 163.2 | 139.8 | 139.7 | 139.7 | 141.7 | 172.3 | 139.8 | 145.2 | 134.2 | 142.6 |
| B2 EU | 133.2 | 150.9 | 133.2 | 133.2 | 133.2 | 134.6 | 148.3 | 133.2 | 138.7 | 130.7 | 134.5 |
| Wasabi EU | 137.7 | 159.9 | 137.7 | 137.7 | 137.7 | 139.4 | 155.1 | 138.1 | 144.7 | 136.2 | 140.1 |

### 4.6 Sensitivity, base profile at 10,000 workspaces (USD per month, reference estimate)

| Provider | base | 2x storage (file size) | 2x downloads | 2x scanner compute | scanner at measured PDF-like speed (0.075 s/MB) | 2x re-uploads | 365-day retention | 3x failed uploads and replays (abuse) | 3x exports (egress) | no separate backup copy (sensitivity only; backup is required) | +25% storage/request/egress prices |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| S3 FRA | 519.2 | 909.8 | 719.1 | 519.2 | 519.2 | 553.3 | 1,015.2 | 519.9 | 574.7 | 435.2 | 619.0 |
| Azure GWC | 499.9 | 875.8 | 706.5 | 499.9 | 499.9 | 532.1 | 925.9 | 500.4 | 557.0 | 428.0 | 596.0 |
| R2 EU | 357.6 | 592.5 | 357.8 | 357.6 | 357.6 | 377.0 | 683.6 | 358.0 | 412.5 | 302.4 | 386.4 |
| B2 EU | 292.4 | 469.2 | 292.4 | 292.4 | 292.4 | 306.0 | 443.4 | 292.5 | 346.8 | 267.7 | 304.9 |
| Wasabi EU | 337.4 | 559.3 | 337.4 | 337.4 | 337.4 | 354.4 | 511.1 | 341.4 | 407.2 | 309.0 | 361.2 |

The price sensitivity raises storage, request and egress prices only. "No separate backup copy" is a cost sensitivity, **not** approval to omit the production backup protection required by SAD §13.

### 4.7 12-month growth, S3 FRA, base profile, 1,000 workspaces (USD per month / billable GiB, reference estimate)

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

**Cross-check:** SAD §15 reference (100 workspaces × 50 recipients × 10 files × 3 MB, 90-day retention, no backup copy): 50,000 files and 150 GB (decimal) per month; steady-state clean data 450 GB, matching the SAD's ~450 GB; S3 FRA ≈ $152/month (reference estimate).

## 5. Financial conclusions (planning, not approval)
- **Use the expanded security architecture estimate (§7) for planning the proposed architecture.** At S3 Frankfurt with
  self-managed ClamAV it is about **$169 / $206 / $570 per month** for 100 / 1,000 / 10,000 base workspaces
  (low: $166 / $168 / $192; high: $328 / $1,352 / $10,979). The reference estimate (§4) is the
  storage/scanner core only.
- **Launch cost is dominated by fixed security infrastructure, not by storage.** The clamd task, signature
  updater, isolated-subnet endpoints, restricted updater egress, D8 task identities, KMS keys and monitoring
  come to ≈$165 of ≈$169 at 100 base workspaces. Storage, requests and egress cost cents to tens of dollars at
  ≤ 1,000 base workspaces.
- **Scanner alternatives:**
  - The managed GuardDuty path would cost less below the expanded-estimate break-even: about 1,650–11,800
    base workspaces, depending on the updater egress option (§7.4), with both paths charged for their required
    networking.
  - **It is not a viable production choice today.** It needs an EventBridge-consumer ADR (the no-broker
    rule), RV-17, and verdict-handling verification.
  - The ClamAV path also depends on owner approval of the proxy image or the choice of another egress option.
- **Lowest modelled reference cost at 1,000 and 10,000 workspaces:** Backblaze B2. It is not recommended:
  insufficient security evidence (evaluation §4), and its expanded-estimate costs were not modelled. Among
  eligible candidates, S3 and Azure references are within about 4 % of each other.
- **Dominant cost driver at scale (excluding the fixed floor):**
  - **S3 and Azure:** internet egress from downloads and exports (about 40 % of S3 expanded-estimate base at
    10,000).
  - **B2:** compute-host egress.
  - **R2 and Wasabi:** compute-host egress in the base profile, storage in the high profile.
  - **Wasabi:** additionally the 90-day minimum and 1 TB floor.
- **Encryption:** SSE-KMS with Bucket Keys (the proposed baseline, consistent with SAD §12) costs about
  $5/month more than SSE-S3 at 1,000 base workspaces, mostly key-months (incl. the mirror key). Without Bucket Keys, requests add
  about $1 at 1,000 and $11 at 10,000 base workspaces.
- **Switch break-even (reference only):** at base 10,000 workspaces, S3 → B2 saves ≈$227/month.
  - **Migration transfer:** ≈$300 (primary data only) to ≈$600 (including the backup copy) to leave S3.
  - **Excluded:** engineering and re-verification of a second adapter.
  - **Precondition:** B2's evidence gaps must first be closed.
- **Uncertainty:** workload assumptions dominate. At base 1,000 (reference):
  - doubling file size adds about 25 %;
  - 365-day retention adds about 32 %;
  - +25 % storage, request and egress prices adds about 6 %;
  - doubling scanner compute has no effect, because the fixed floor dominates.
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

## 7. Expanded security architecture estimate (CR-T03-03)
**Terminology (CR-T03-10):** "expanded security architecture estimate" means that more of the proposed
architecture is **priced**. It does **not** mean that security or cost verification is complete. Remote
verification is NOT_TESTED, and the unpriced items in §7.1 remain.

This section adds every component required by ADR-017's proposed architecture to the reference estimate of §4,
for **S3 Frankfurt only**, as separately identifiable items. It is computed by `expanded_security_estimate()` in the model.
Prices are from the AWS Price List API, eu-central-1, read on 2026-12-01; each price's publication date is in
the model source.

### 7.1 Four cost categories
| Category | Contents |
|---|---|
| 1. Reference estimate (§4) | Storage, requests, egress, audit logging, the clamd task, the signature updater, the isolated scanner networking |
| 2. Expanded-estimate additions (this section) | SSE-KMS keys and requests; the D8 task identities; the D4-c verifier (c1 only); restricted updater egress; signature mirror; Fargate ephemeral storage above 20 GiB; monitoring (alarms, logs); S3 Inventory reconciliation; restore-drill requests; the GuardDuty consumer (managed path only) |
| 3. Whole-platform costs (out of scope) | API/web/worker hosts for business features, PostgreSQL, email, billing fees, CDN/WAF, support, telemetry backend |
| 4. Unknown or unpriced | EventBridge delivery of AWS service events to the default bus and same-account rule delivery to SQS (AWS states management events are ingested free; GuardDuty result events are not named explicitly); A squid-type FQDN proxy image for the updater would be a new dependency (approval required; compute is priced); Engineering, operations and on-call time; security review; IaC; Remote verification spike (bounded by the sandbox plan, < $10); Customer-managed KMS key for Fargate ephemeral storage (optional; one more key-month if used) |

### 7.2 Assumptions for the additions
| Item | Assumption | Price source |
|---|---|---|
| SSE-KMS (proposed baseline, consistent with SAD §12) | 4 customer-managed document keys (staging, clean, export, backup; quarantine shares staging), plus 1 dedicated signature-mirror key on the ClamAV path (CR-T03-09). One KMS request per encrypted write and per read of an encrypted object (GET, finalize HEAD with checksum mode, promotion copy source, replication source). **Bucket Keys:** 10 % of those requests retained, a conservative value inside AWS's "up to 99 percent" reduction; not measured | awskms: $1/key-month, $0.03 per 10,000 requests |
| D8 identities | scan/verify task 0.25 vCPU / 0.5 GiB; promote/export task 0.5 vCPU / 1 GiB; both always on, one each; deletion task daily for 10 min | Fargate x86 |
| D4-c | c2 (job-mediated) adds no task; c1 (verifier host) adds 2 × 0.25 vCPU / 0.5 GiB | Fargate x86 |
| Updater egress | Proposed baseline: a self-managed FQDN proxy task (0.25 / 0.5); alternatives in §7.6 | Fargate; NAT $0.052/h + $0.052/GB; Network Firewall $0.395/endpoint-hour + $0.065/GB |
| Signature mirror | 1 GiB in S3 | S3 Standard |
| Fargate ephemeral storage | Scanner spool well under 1 GiB, so the included 20 GiB is kept and costs $0. Configurable in the model | $0.000132/GB-h above 20 GiB |
| Monitoring | 12 standard alarms; 2 GB/month of logs, retained 12 months (steady-state storage) | CloudWatch: $0.10/alarm, $0.63/GB ingested, $0.0324/GB-month |
| Reconciliation | S3 Inventory daily over the retained clean stock and its backup copy | $0.0027 per million objects listed |
| Restore drills | Quarterly restore of a 1 % sample of retained clean objects (GET + PUT); compute excluded | S3 requests |
| Backup | **The low profile now includes a backup copy (factor 1.0)**, because production backup is required (SAD §13). 0 remains only a sensitivity (§4.5) | — |
| GuardDuty consumer | EventBridge rule (AWS service events, assumed no charge) → SQS standard; 3 requests per result + long polling; 3 alarms; an SQS interface endpoint in 2 AZs. The D8 tasks' ECR/Logs endpoints are charged on this path too | SQS $0.40/M requests; endpoints $0.012/h |

### 7.3 Nine scenarios: reference vs expanded-estimate (USD per month)
| Profile | WS | Reference: S3 + ClamAV | Expanded estimate: S3 + ClamAV (SSE-KMS+BK, D4-c c2, FQDN proxy) | Expanded estimate: S3 + GuardDuty (cost comparison only) | Expanded estimate annual (ClamAV) | per clean document (ClamAV) |
|---|---:|---:|---:|---:|---:|---:|
| low | 100 | $115.80 | $165.58 | $109.48 | $1,987 | $0.24665 |
| low | 1,000 | $118.16 | $167.97 | $114.95 | $2,016 | $0.02502 |
| low | 10,000 | $141.83 | $191.84 | $169.61 | $2,302 | $0.00286 |
| base | 100 | $119.57 | $169.37 | $115.77 | $2,032 | $0.04286 |
| base | 1,000 | $155.90 | $205.83 | $177.77 | $2,470 | $0.00521 |
| base | 10,000 | $519.24 | $570.47 | $797.77 | $6,846 | $0.00144 |
| high | 100 | $278.12 | $328.04 | $256.81 | $3,937 | $0.01151 |
| high | 1,000 | $1,301.21 | $1,352.42 | $1,588.22 | $16,229 | $0.00474 |
| high | 10,000 | $10,915.10 | $10,979.08 | $14,126.55 | $131,749 | $0.00385 |

| Added component (base, 1,000 workspaces) | ClamAV path | GuardDuty path |
|---|---:|---:|
| d4c_verifier_host | 0.00 | 0.00 |
| d8_deletion_task | 0.07 | 0.07 |
| d8_promote_export_task | 20.72 | 20.72 |
| d8_scan_verify_task | 10.36 | 10.36 |
| document_task_endpoints | 0.00 | 52.61 |
| guardduty_consumer | 0.00 | 17.92 |
| inventory_reconciliation | 0.02 | 0.02 |
| kms_keys | 5.00 | 4.00 |
| kms_requests | 0.12 | 0.12 |
| monitoring | 3.24 | 3.24 |
| restore_drill_requests | 0.00 | 0.00 |
| scanner_ephemeral_storage | 0.00 | 0.00 |
| signature_mirror | 0.02 | 0.00 |
| updater_egress | 10.36 | 0.00 |
| **added total** | 49.93 | 109.07 |

| Encryption (base, ClamAV path) | 1,000 WS | 10,000 WS |
|---|---:|---:|
| SSE-S3 (deviation from SAD §12) | $200.71 | $564.24 |
| SSE-KMS + Bucket Keys (proposed baseline) | $205.83 | $570.47 |
| SSE-KMS without Bucket Keys | $206.94 | $581.59 |

| D4 variant (base) | 100 WS | 1,000 WS |
|---|---:|---:|
| c2 | $169.37 | $205.83 |
| c1 | $190.09 | $226.56 |

| Updater egress option | Base 100 WS total | Break-even low / base / high (workspaces) |
|---|---:|---|
| public_ipv4 | $159.00 | 13,500 / 1,650 / 300 |
| fqdn_proxy | $169.37 | 16,550 / 2,000 / 350 |
| nat_gateway | $197.22 | 24,650 / 3,000 / 400 |
| network_firewall | $447.68 | 97,900 / 11,800 / 1,150 |

**Rule:** the GuardDuty column is a cost comparison only. GuardDuty is **not** a viable production choice
while its consumer ADR, RV-17 and verdict handling are unresolved.

### 7.4 ClamAV vs GuardDuty break-even (expanded-estimate, both with their required infrastructure)
The ClamAV side includes the clamd task, updater, endpoints, mirror and restricted egress. The GuardDuty side
includes the per-GB and per-object charges and the consumer. Both include identical D8, KMS and monitoring
costs. **Networking is charged on both sides** (FinOps re-review): the ClamAV side has the scanner-subnet
endpoints and updater IPv4; the GuardDuty side has the same ECR/Logs endpoints, which the D8 tasks still need,
plus an SQS endpoint for the consumer. The table in §7.3 above gives the break-even ranges by updater option:
- base profile: about **1,650–11,800 workspaces** (≈2,000 with the FQDN proxy baseline);
- low profile: about 13,500–97,900;
- high profile: about 300–1,150.

Unresolved inputs that move the break-even:
- whether EventBridge delivery is free for GuardDuty events;
- the production scan cost per MB on the chosen instance (SB-02);
- the minimum scanner task count (1 vs 2 for availability);
- whether the proxy image is approved.

### 7.5 Dominant drivers after the additions
- **At launch,** the fixed security infrastructure dominates: scanner, endpoints, updater and proxy, D8 tasks
  and KMS keys come to ≈$165 of the ≈$169 base total at 100 workspaces.
- **At scale,** egress still dominates (base 10,000: about 40 %).
- **KMS** costs are small with Bucket Keys (≈$5/month for keys including the mirror key, cents for requests at 1,000 base).

### 7.6 Notes
- SSE-S3 vs SSE-KMS and the updater egress options are compared in the tables of §7.3.
- Network Firewall is the most expensive and most managed option for domain filtering.
- A NAT gateway gives no domain filtering by itself.
- The self-managed proxy is the cheapest option **with domain filtering** (public IPv4 alone is cheaper but
  unfiltered). It adds an image dependency and operational ownership.
- Network Firewall is priced with one endpoint (single-AZ updater; about double for two AZs). Internet egress
  still needs a NAT gateway, whose hourly and per-GB charges are waived when associated, or the updater's
  public IP.
- Reconciliation is conservative: the reference already bills LIST-based sweeps, and Inventory would replace
  most of them.
- GuardDuty object tagging is assumed **disabled**: results come only from EventBridge, and tags are never
  the verdict. Enabling tagging would add one PUT-class request per scanned object.
