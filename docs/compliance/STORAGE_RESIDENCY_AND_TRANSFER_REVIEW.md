# Document storage residency and transfer review: NOT legal advice (D01-T03)

**Status as of 2026-12-01:** research for owner and counsel review. **No region, provider, DPA, standard contract or
transfer is approved.** No real customer data may be processed until the checklist in §6 is complete and
approved by a qualified human, with evidence recorded as in `docs/compliance/APPROVALS.md`. This document
supports **ADR-017 (Proposed)** and decisions **D-01** (cloud, region, transfers, launch countries) and **D-05**
(retention), and does not decide them.

Sources were read on 2026-12-01 from official sites. Where a page could not be read in full, this is noted.

## 1. Region candidates
| Strategy | Description | Assessment (technical) | Legal questions |
|---|---|---|---|
| **A. Single EU region (proposed)** | Everything in one EU region: database, documents, scanner, backups (same Region, separate account), logs. Candidate: **AWS eu-central-1 (Frankfurt)**; alternative eu-south-1 (Milan, opt-in) | One deployment and lowest operational risk. Frankfurt is enabled by default and has GuardDuty malware protection. Latency to Turkey was not measured (NOT_TESTED) | Turkey→EU transfer under KVKK Art. 9 (no adequacy decision exists, see §3); EU processing under GDPR; onward US sub-processor transfers |
| B. Separate Turkey and international deployments | The same code deployed twice by configuration, one in a Turkish location | **No AWS Region in Türkiye** (the Istanbul Local Zone offers S3 only as One Zone-IA, which is unsuitable for primary documents). **No Azure region in Türkiye** in Microsoft's list. A Turkish provider was not researched (no evidence) | Would avoid TR→EU transfers for Turkish controllers but adds a second deployment, separate operations and possibly a different provider. Workspace-region routing is P2 and **not** part of the MVP |
| C. Other single region | e.g. Milan, Zurich (opt-in) or the AWS European Sovereign Cloud (GA January 2026, separate partition) | Similar to A; the Sovereign Cloud has a different partition and service availability (not evaluated) | Same as A |

Multi-region replication of documents is **not** proposed: SAD §12 says no cross-region document replication by
default, and multi-region storage is a P2 feature.

## 2. Data-location inventory (proposed Strategy A on AWS; every row needs approval)
| Data flow | Categories | Processing / storage location | Transfer to review | Sub-processor | Retention (proposed, D-05) | Owner | Status |
|---|---|---|---|---|---|---|---|
| PostgreSQL (application data, metadata, audit) | Workspace data, recipient contact data, file metadata (sanitized names, SHA-256, version ids), audit events | eu-central-1 (managed PostgreSQL candidate) | TR→EU (KVKK Art. 9) | Cloud provider | Per D-05 | Owner + counsel | HUMAN_APPROVAL_REQUIRED |
| Staging/quarantine objects | Unscanned uploaded documents (may include ID documents and special categories) | S3 eu-central-1 | TR→EU | Cloud provider | 2 days staging; 7 days quarantine (illustrative) | Owner + counsel | HUMAN_APPROVAL_REQUIRED |
| Clean objects | Accepted documents | S3 eu-central-1 | TR→EU | Cloud provider | 90 days after close (illustrative) | Owner + counsel | HUMAN_APPROVAL_REQUIRED |
| Exports | ZIP of authorized clean documents | S3 eu-central-1 | TR→EU | Cloud provider | 24 h | Owner | HUMAN_APPROVAL_REQUIRED |
| Scanner processing | Document bytes in memory and spooled to encrypted Fargate ephemeral storage (per task; wipe at stop not documented, ADR-017 D3) | eu-central-1 (self-managed); or GuardDuty in the same Region (if chosen) | As above; GuardDuty adds a service to the provider scope | Cloud provider | Spool only during a scan; wiped at task start; no other copy | Owner + security | HUMAN_APPROVAL_REQUIRED |
| Backups and replicas | Database snapshots; object backup copy of **clean** data only (same Region, separate account). Same-Region Replication does not replicate version-specific deletes, so erasure must also delete in the backup account | eu-central-1 | As above | Cloud provider | Backup schedule (D-05) | Owner + ops | HUMAN_APPROVAL_REQUIRED |
| Encryption keys | Customer-managed KMS keys (SSE-KMS with Bucket Keys is the proposed baseline; SSE-S3 would be a deviation) | eu-central-1 | — | Cloud provider | Key policy | Security | HUMAN_APPROVAL_REQUIRED |
| Storage access logs (S3 server access logs, CloudTrail data events) | **Personal data at the provider:** recipient IP addresses, user agents, object keys; server access logs may contain presigned query strings | eu-central-1 log bucket (proposed) | As above | Cloud provider | To be set (D-05); restricted access | Security + counsel | HUMAN_APPROVAL_REQUIRED |
| Application logs and telemetry | Pseudonymous ids, no file names or PII (SAD §16) | Monitoring backend region **undecided** | Depends on vendor | Monitoring vendor (undecided) | Undecided | Engineering | UNKNOWN |
| Control-plane metadata | Account and resource metadata at the provider | Provider-global (may leave the Region) | Provider DPA | Cloud provider | Provider | Counsel | UNKNOWN |
| Support access | Provider support staff; DocRelay support (metadata only, SAD §12) | Provider support locations per DPA | Provider DPA | Cloud provider | — | Counsel | UNKNOWN |
| Signature updates | No personal data (inbound CVD files only) | ClamAV CDN (Cisco Talos) | None (no personal data leaves) | — | — | Security | Not a transfer |
| Email provider | Recipient e-mail addresses, message metadata | Undecided (PRD D-05 email provider) | Depends on vendor | Email vendor | Undecided | Owner | UNKNOWN |
| Billing (Paddle, ADR-011) | Buyer billing data, not documents | Paddle (MoR) | Separate commercial gate | Paddle | Paddle terms | Owner + accountant | Pending (commercial gates) |

## 3. Turkey (KVKK, Law No. 6698): research notes
| Topic | Finding (official source) |
|---|---|
| International transfers (Art. 9, amended by Law No. 7499, Official Gazette 12.03.2024, in force 01.06.2024) | Three tiers: (1) adequacy decision; (2) appropriate safeguards (Board **standard contract**, BCRs, written undertaking with Board permission, agreements between public bodies); (3) incidental, non-continuous exceptions only. Source: https://www.kvkk.gov.tr/Icerik/2053/Yurtdisina-Aktarim |
| Adequacy decisions | **None issued**, including for EU/EEA. The KVKK page states the Board has not yet made a determination (checked 2026-12-01) |
| Transfer Regulation (Official Gazette 10.07.2024) | Four standard contract types (Board Decision 2024/959): controller–controller, **controller–processor**, **processor–processor**, processor–controller. The text must be used **without modification**. Each standard contract must be **notified to the Authority within 5 business days** of the last signature (also by the processor where it is the notifying party). Failure is fined under Art. 18(1)(d), applicable to controllers and other private-law processing persons. Sources: https://www.resmigazete.gov.tr/eskiler/2024/07/20240710-2.htm ; https://www.kvkk.gov.tr/Icerik/7929/Standart-Sozlesmeler ; notification module https://standartsozlesme.kvkk.gov.tr/ |
| Incidental exceptions | Must be interpreted narrowly; continuous SaaS storage abroad is unlikely to qualify. This is a question for counsel |
| Security (Art. 12) | The controller must take technical and organisational measures and is **jointly responsible with the processor** (Art. 12(2)). Confidentiality duties continue after the relationship ends |
| Breach notification | Controller to the Board "without delay and within 72 hours" (Board Decision 2019/10); the processor informs the controller without delay (per KVKK excerpts; full text not re-read). Online form: https://ihlalbildirim.kvkk.gov.tr/ |
| VERBIS | Controllers register (not processors). Exemptions: < 50 employees and annual balance sheet < 100m TL (Decision 2023/1154), unless the main activity is special-category processing (Decision 2025/1572 adds < 10 employees and < 10m TL for those). Source: https://www.kvkk.gov.tr/Icerik/8388/KAMUOYU-DUYURUSU |
| Special categories (Art. 6, amended 2024) | Includes religion, health, biometric data. Older Turkish ID cards show religion, and photos may be biometric. Collected documents can therefore contain special-category data |
| Data-subject rights and deletion | Art. 11 rights; 30-day answer (Art. 13). Deletion Regulation (Official Gazette 28.10.2017): periodic destruction interval ≤ 6 months; records kept ≥ 3 years |

## 3a. Two different transfer directions (do not conflate)
| Direction | Typical DocRelay situation | Regime | Research note (not a conclusion) |
|---|---|---|---|
| **Turkey → EU** | Turkish business customers (controllers) collect documents from Turkish recipients; DocRelay stores them in Frankfurt | **KVKK Art. 9** (amended 2024) and the 10.07.2024 Transfer Regulation | No KVKK adequacy decision exists (KVKK page checked 2026-12-01), so an appropriate safeguard is needed: typically a Board standard contract, used **without modification** and notified within 5 business days. Which parties sign and who notifies is a counsel question (§7, Q1–Q3). **Storing in Frankfurt does not by itself make the transfer lawful** |
| **EU → Turkey (or another third country)** | EU customers' data stored in Frankfurt but accessed from Turkey, for example by DocRelay staff, support or an operator located in Turkey; or processed by DocRelay as an entity established in Turkey | **GDPR Chapter V** (Arts. 44–49) | Turkey has **no EU adequacy decision** (Commission list checked 2026-12-01). Remote access from Turkey to EU-stored personal data is generally analysed as a transfer: SCCs (Decision (EU) 2021/914, the relevant module) plus a transfer impact assessment (EDPB Rec. 01/2020). Counsel question |
| **EU → US (onward)** | US-headquartered sub-processors or support (cloud provider, monitoring, email) | GDPR Chapter V | EU–US DPF adequacy (Decision (EU) 2023/1795). The *Latombe* appeal C-703/25 P was pending on 2026-12-01, so a fallback (SCCs + TIA) should be prepared |
| **Turkey → US (onward)** | The same US sub-processors for Turkish data | KVKK Art. 9 | No adequacy decision; a standard contract or another safeguard is needed for each relevant flow |

**Rules for this document:**
- No transfer is approved.
- Frankfurt residency is a **technical location**, not a legal basis.
- DPA, sub-processor, residency and legal-review gates all stay **open**.
- All references above were re-checked on official sites on 2026-12-01; the VERBIS thresholds, the decision
  numbers and the case status should be re-verified by counsel at the time of decision.

## 4. European Union (GDPR): research notes
| Topic | Finding |
|---|---|
| Processor contract (Art. 28(3)) | Documented instructions (including transfers), confidentiality, Art. 32 security, sub-processor conditions, assistance, deletion or return at the end, audits. Commission Art. 28 clauses: Decision (EU) 2021/915 |
| Sub-processors (Art. 28(2)/(4)) | Prior specific or general written authorisation, with notice and the right to object; obligations flow down |
| Transfers (Arts. 44–49) | Adequacy (Art. 45), SCCs (Decision (EU) 2021/914, modules 1–4), BCRs; derogations only under Art. 49 |
| EU–US Data Privacy Framework | Adequacy Decision (EU) 2023/1795. General Court dismissed *Latombe* (T-553/23) on 3 Sept 2025; **appeal C-703/25 P pending** (no ruling found). Relevant for US-headquartered sub-processors |
| Transfer impact assessments | EDPB Recommendations 01/2020 (v2.0, 18 June 2021) |
| Breach (Arts. 33/34) | Controller → authority within 72 h; processor → controller "without undue delay" |
| Turkey adequacy | **None** (Commission adequacy list) |

**Other global markets:** each launch country (for example the UK, US states, Gulf states) and each regulated sector
(health, finance, education, minors) needs a separate assessment. Healthcare, biometric, minors and other
highly regulated workflows stay **disabled by policy** pending assessment (SAD §12). DocRelay must not claim
universal compliance.

## 5. Provider legal references (collected; not reviewed by counsel)
| Provider | DPA | Sub-processors | Residency statement | Breach notice | Certifications | Open questions |
|---|---|---|---|---|---|---|
| AWS | https://d1.awsstatic.com/legal/aws-dpa/aws-dpa.pdf (part of Service Terms) | https://aws.amazon.com/compliance/sub-processors/ (30 days' notice per DPA) | "will not move or replicate your content outside of your chosen AWS Region(s)" except as necessary for the services or to comply with law (https://aws.amazon.com/compliance/data-privacy-faq/) | "without undue delay" (DPA) | ISO 27001/27017/27018, SOC 1/2/3 (provider-level; **not DocRelay compliance**) | SCC module used; support access locations; US parent and DPF/C-703/25 P; KVKK standard contract with AWS (unmodifiable text) |
| Microsoft Azure | https://www.microsoft.com/licensing/docs/view/Microsoft-Products-and-Services-Data-Protection-Addendum-DPA | Service Trust Portal | EU Data Boundary (https://learn.microsoft.com/en-us/privacy/eudb/eu-data-boundary-learn) | ≤ 72 h after declaring a breach (Microsoft compliance page) | ISO/SOC (not re-verified) | Same KVKK questions |
| Cloudflare R2 | DPA v6.3 (June 2025) | https://www.cloudflare.com/gdpr/subprocessors/ | EU jurisdiction guarantees storage location; processing scope UNKNOWN | UNKNOWN (PDF not readable) | ISO 27001/27018/27701, SOC 2 | Rejected technically (no versioning) |
| Backblaze B2 | https://www.backblaze.com/company/dpa.html (2022-09-20; SCC Module 2) | https://www.backblaze.com/company/policy/subprocessors | DPA states files "will be transferred outside of the EEA"; no region-pinning guarantee | "without undue delay" | SOC 2 Type 2 (on request) | Transfer outside the EEA |
| Wasabi | https://wasabi.com/legal/data-processing-agreement | https://wasabi.com/legal/sub-processors | May "access or process" EU-stored data from the US | UNKNOWN | ISO 27001; SOC 2 scope inconsistent | US access |

## 6. Pre-customer-data approval checklist (all **pending**; owner, counsel and security must approve)
1. [ ] Launch countries and the DocRelay role per data flow (processor for customers' documents; controller
   for its own account, billing and marketing data) confirmed by counsel.
2. [ ] Region strategy (A/B/C) and the concrete region approved (D-01).
3. [ ] Cloud provider DPA reviewed and accepted by an authorized person (not by an agent). Sub-processor list
   reviewed, and change notifications subscribed.
4. [ ] KVKK transfer mechanism chosen for every TR→EU flow (standard contract type, parties, notifying party,
   5-business-day notification process and evidence). Text used without modification.
5. [ ] GDPR transfer analysis for onward transfers (US sub-processors, support access), including a TIA where
   needed, and a fallback if the DPF changes.
6. [ ] Customer-facing DPA/terms (DocRelay as processor) with Art. 28 / KVKK Art. 12 allocation, breach
   timelines that let customers meet 72 h, sub-processor list and objection process.
7. [ ] Privacy notice and recipient-facing information (aydınlatma) templates; no bundled consent.
8. [ ] Retention, deletion and periodic destruction policy (D-05), compatible with object versioning,
   lifecycle and backups (deletion ledger, SAD §13), and the ≤ 6-month periodic destruction rule.
9. [ ] Special-category handling for identity documents and other sensitive documents (Art. 6 measures);
   blocked categories confirmed (health, biometric, minors).
10. [ ] Breach runbook (internal detection → controller notice → authority timelines) and DSAR workflow.
11. [ ] Encryption and key management decision: SSE-KMS with Bucket Keys is the proposed baseline (SAD §12); SSE-S3 would be a deviation. Also the access-logging scope (access logs contain personal data, §2).
12. [ ] Logging/telemetry and email vendors' regions and DPAs reviewed (currently UNKNOWN).
13. [ ] VERBIS registration need for DocRelay as controller assessed.
14. [ ] Remote provider verification (ADR-017 RV plan) passed with synthetic data before any real data.

## 7. Open questions for counsel (questions only)
1. For Turkish controllers storing documents in an EU region through DocRelay: is DocRelay the exporter? Which
   standard contract types apply (controller→DocRelay, DocRelay→cloud provider), and who notifies the
   Authority?
2. Can the cloud provider's own DPA or EU SCCs satisfy KVKK Art. 9, given that the KVKK standard contract text
   cannot be modified? Will the provider sign a KVKK standard contract?
3. Is there any basis other than a standard contract for continuous storage abroad?
4. How should KVKK Art. 12(2) joint responsibility, audit rights and indemnities be allocated with customers?
5. Must DocRelay register in VERBIS for its own controller processing, and does an exemption apply?
6. Do identity documents with a religion field or photos trigger special-category or biometric rules for the
   customers' processing, and which measures must DocRelay provide?
7. What breach-notice deadline should DocRelay commit to towards customers?
8. How does customer-configured retention interact with the ≤ 6-month periodic destruction rule?
9. Does GDPR apply to DocRelay directly (EU establishment or targeting), and is an Art. 27 representative
   needed?
10. What is the fallback if the EU–US DPF is affected by C-703/25 P?
11. Are there constraints on commercial use of ClamAV signature databases, or GPLv2 implications for
    socket-only use (not linked)?
12. What are the current revalued Art. 18 fine amounts?
