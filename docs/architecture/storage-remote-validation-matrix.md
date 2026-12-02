# Remote validation traceability matrix (D01 remote validation preparation)

**Status:** proposed. **Not authorized, not executed.** Every case and subcheck below is **NOT_TESTED**.
Prepared 2026-12-02 on `main` `fa997d4`. It assigns no backlog id and changes no acceptance-test status.

This matrix maps every case of the verification plan
(`docs/architecture/storage-provider-verification-plan.md`) to one of five validation categories, a phase, a
harness and an owner. It also maps risks R1–R22, scanner findings F1–F3 and the downstream acceptance tests.

**Composite cases.** A case that mixes provider-native behaviour with application behaviour is split into
numbered subchecks (for example RV-03.1, RV-03.2):
- The original case id and wording stay authoritative in the verification plan.
- A subcheck never changes the meaning of its case.
- **Case status is reported per category.** Example: "RV-03: A VERIFIED_REMOTE_SYNTHETIC; C NOT_TESTED →
  case PARTIAL".
- A case is PASS only when **every non-optional** subcheck is PASS. One passing native subcheck never passes a
  composite case.
- **Tier-A provider acceptance for D1** (verification plan §3) needs every **Category A** subcheck of the
  tier-A cases to pass. Their C/D subchecks are tracked to Phase 3A, and the cases stay PARTIAL until then.
  This is why the categories are kept apart: provider acceptance can be decided without pretending that
  application behaviour was proven.
- Subchecks marked **"additional characterization"** go beyond the original case wording. They are optional
  and excluded from the composite rule.
- Items that are related but outside a case's wording (hostname choice, mobile browsers, deletion ledger,
  product API-10) are listed in §7, not as subchecks.

## 1. Legend

**Categories** (the five categories required by the D01-T03 research acceptance record):

| Code | Category | What can prove it |
|---|---|---|
| **A** | Provider-native AWS contract | Real S3, KMS and IAM calls from a local test client. No DocRelay Documents module needed |
| **B** | Fargate scanner | An authorized, disposable ECS/Fargate environment |
| **C** | Application-level feasibility | A disposable test harness that models finalize, pinning, proof and promotion logic. Native S3 success alone never proves these |
| **D** | Database-backed | Real PostgreSQL with representative API/Worker behaviour: RLS, jobs, fencing, idempotency, latency |
| **E** | Downstream implementation acceptance | Only the responsible product story (D02, D03, D04, P01, G02 …). No harness result substitutes for it |

**Phases** (work package §3):
- **P1:** S3/KMS contract verification.
- **P2:** Fargate/ClamAV.
- **P3A:** local application and PostgreSQL harness.
- **P3B:** representative remote latency harness.
- **P4:** decision and closeout.
- **DS:** downstream story.
- **X:** excluded unless separately authorized.

**Existing implementation.** Classifications are explained in the preparation evidence §4. Spike test ids are
listed in `docs/evidence/D01-T02.md` and `D01-T01.md`.
- **RAI:** REUSE_AS_IS
- **RWC:** REUSE_WITH_CONFIGURATION
- **RWA:** REUSE_WITH_ADAPTER
- **LO:** LOCAL_ONLY
- **NEW:** NEW_DISPOSABLE_HARNESS_REQUIRED
- **DSI:** DOWNSTREAM_IMPLEMENTATION_REQUIRED

**Harness:**
- **H-NET:** the future opt-in .NET remote test project.
- **H-CHR:** the Chromium probe with the remote adapter.
- **H-OBS:** read-only operator/observer checks (AWS CLI or SDK).
- **H-FG:** Fargate tasks plus the benchmark driver.
- **H-PG:** the local PostgreSQL Testcontainers harness.
- **H-LAT:** the representative latency harness.
- **H-DS:** downstream product tests.

**Resources** (resource and budget plan §2):

| Phase | Resources |
|---|---|
| P1 | `STG`, `CLN` and `EXP` buckets; KMS keys `K-STG`, `K-CLN`, `K-EXP` and `K-DEC` (decoy). `EXP` and `K-EXP` are included in the recommended packet (§1a) |
| P2 | `MIR` mirror bucket, `K-MIR` key, `VPC`, `EP` (interface endpoints), `ECS`, `ECR`, `LOG`, `IP4` |
| P3 | `PG` (local or remote) |

**Identities:** role names from the runbook §4, all with the `drtest-` prefix omitted:
- `upl`: upload signer; `upl-alt`: alternate upload signer.
- `sv`: scan/verify without `s3:GetObject`; `sv-disc`: scan/verify with discovery option (i), which adds `s3:GetObject`.
- `pe`: promote/export; `dl`: download signer; `api`: the API composite (`upl` + `dl`, as one production task role).
- `del`: deletion; `obs`: observer (list and config reads only).
- `gp`: grant probe (full object rights on the test buckets only, to separate signature binding from IAM).
- `kp`: KMS probe (narrowed per experiment); `anon`: no credentials.
- `clamd-task`, `clamd-exec`, `upd`: scanner task role, scanner execution role, updater.

**Evidence:**
- **E-std:** request kind, HTTP status, safe provider error code, stored version count, evidence class.
- **E-int:** SHA-256 and length of the bytes read back by exact version.
- **E-cfg:** sanitized configuration document compared with the expected document.
- **E-perf:** sample count, median, p95 and p99, and resource usage.

**Cost drivers:**
- **req:** requests.
- **B:** bytes (egress or storage).
- **cmp:** compute time.
- **fix:** fixed resource-hours (keys, endpoints, IPv4).

**Blocking classification:**
- **M:** mandatory, tier A.
- **MS:** mechanism-specific, tier B. Mandatory if that mechanism is selected or is the fallback actually used.
- **O:** optional, tier C.

**Status:** all cases are **NOT_TESTED**. In the tables, `BLK-AUTH` means blocked by the missing owner
authorization, and `BLK-HAR` means also blocked by a missing harness.

## 1a. Optional resources and the subchecks they affect
Not authorizing a resource leaves its subchecks **BLOCKED** (NOT_TESTED). It never passes them.

| Resource | Status in the recommended Phase 1 packet | Subchecks that need it | If not authorized |
|---|---|---|---|
| `EXP` bucket + `K-EXP` | **Included.** About $0.07 incremental, and needed for meaningful negative controls on the combined promote/export role | RV-25.2; the export rows of RV-07.1 (cross-bucket denials for `sv`, `upl`, `dl`), RV-15.2 (export version deletion) and RV-19 (export listing) | These rows are BLOCKED. The D8 promote/export role is reported as "promote path only". Its export half is unverified |
| Optional CloudTrail data-event trail (+ delivery bucket) | Optional | none mandatory: S3 attribution uses error codes and paired controls; KMS counts (RV-30) use the free event history | no case blocked; S3 request logs are absent |
| Bucket Key revocation measurement | Optional characterization, no extra resource | RV-28 | BLOCKED |
| STS-expiry and revocation characterizations | Optional, no extra resource | RV-13.6, RV-13.7 | BLOCKED |
| Asymmetric KMS key | **Not** in Phase 1 (separate authorization) | the R4 feasibility row (§4) | BLOCKED |
| GuardDuty | Excluded | RV-17 | excluded |

**Reporting rule for D8.** Phase 1 can at most report the **"D8 provider-native subset"**: RV-22.2, RV-24a–f,
24g.0, 24g.1, 24h.1 and RV-25.2. It never reports D8 approval.
- The D8 handoff stays **CONDITIONAL** until the C/D rows (RV-24g.2, 24h.2, 24i) pass in Phase 3A **and** an R4
  decision is made.
- If RV-24b shows that CopyObject does not evaluate source tags, the D8 design must change (Phase 4) whatever
  the other results.
- Likewise, a provider-architecture outcome is reported per mechanism (D2, D4 discovery, D8 subset), never as
  provider approval.

## 2. Category A: provider-native S3/KMS/IAM cases (Phase 1)
All rows use resources `STG`/`CLN` and keys `K-STG`/`K-CLN` unless stated otherwise. Cost is req and B unless
stated otherwise. Positive controls must succeed in the same run, and every denial must be attributable to the
control under test (runbook §6.3).

**Dependency correction (2026-12-02, owner-authorized focused correction; no invariant, id or acceptance
criterion changed).**
- **Removed cycle:** RV-26 listed RV-05.4 under "Deps" while RV-05.4 listed RV-26.
- **Now:** RV-26 has no case dependency. Its positive fixture is a synthetic object written by `upl` in the same
  run, with a known version id, bytes and SHA-256. It characterizes the minimum KMS/S3 combination without
  relying on a completed RV-05.4.
- **Unchanged:** RV-05.4 keeps "RV-05.1, RV-26", because it depends on the capability RV-26 verifies (checksum
  retrieval under the designed `sv` permissions).
- **No circular assumption in the early positive controls:** RV-05.1 and RV-02.1 use the designed role
  permissions (§4.1), not the narrowed combinations RV-26 characterizes.

| Case | Security invariant | Cat | Ph | Existing | Harness | Identity | Positive control | Negative control | Expected (invariant) | Evidence | Deps | Class | Future owner | Status |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| RV-01 | Buckets are private; Block Public Access (BPA) holds | A | P1 | StorageProviderTests, IAM-14: RWC / NEW | H-NET, H-OBS | anon, obs, sv | `sv` GET by version: 200 | anonymous GET/PUT/LIST/HEAD; public bucket policy attempted by setup admin | All anonymous requests denied; a public policy is refused while BPA is on | E-std, E-cfg (BPA account + bucket; no public grant). Anonymous denials are over-determined (BPA, bucket policy, RCP), so privacy is attributed by E-cfg and the RCP is recorded as an additional layer | setup verified | M | P1 | BLK-AUTH, BLK-HAR |
| RV-02.1 | Every write yields a concrete version; HEAD/GET by version return those bytes | A | P1 | VersionPinningTests: RWA | H-NET | upl, sv | two PUTs → two version ids; each GET by version returns its bytes | — | Concrete, distinct ids; E-int matches | E-std, E-int | RV-01 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-02.2 | Unknown, malformed and deleted version ids never return data | A | P1 | ProviderBehaviourTests (`NoSuchVersion`): RWC with S3 expectations | H-NET | sv | valid id: 200 | nonexistent, malformed, deleted-version, other-key ids | Rejected; S3 codes recorded (UNKNOWN today; not SeaweedFS codes) | E-std | RV-02.1 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-02.3 | A bad version id never falls back to the latest version | A | P1 | VersionPinningTests: RWA | H-NET | sv, dl | as RV-02.2 | bad id while a newer latest exists | No response body equals the latest bytes | E-std, E-int | RV-02.2 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-03.1 | A replayed grant adds a version but never alters a pinned version | A | P1 | VersionPinningTests, PromotionTests (storage part): RWA | H-NET | upl, sv | first PUT pinned by id | re-PUT the same key with the still-valid grant | New version created; GET by the first id returns the original bytes | E-std, E-int, version count | RV-02.1 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-03.2 | Finalize pins one verified version; scan and download use it | C | P3A | DSI | H-PG | harness | — | re-PUT after finalize | Pinned id unchanged in the harness records | harness log | RV-03.1 | M | P3A | BLK-AUTH, BLK-HAR |
| RV-04.1 | Exactly 25,000,000 bytes are accepted by a bound PUT | A | P1 | SIZE-02: RWA | H-NET | upl | — (this is the control) | — | 200; stored length 25,000,000; E-int | E-std, E-int | RV-05.1 | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-04.2 | A 25,000,001-byte body with the actual body's checksum is rejected when the signed length is 25,000,000 (length isolated) | A | P1 | SIZE-02a: RWA | H-NET | upl | RV-04.3 | 25,000,001 bytes, actual SHA-256, signed length 25,000,000 | Rejected; **0 new versions** | E-std, version count | RV-04.3 | MS (D2), decisive for R1 | P1 | BLK-AUTH, BLK-HAR |
| RV-04.3 | Positive control: signed length 25,000,001 with the same body is accepted | A | P1 | SIZE-02b: RWA | H-NET | upl (test-only signer bound) | itself | — | 200 (proves RV-04.2 is length-caused) | E-std | — | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-04.4 | Realistic oversize: 25,000,001 bytes against a genuine 25,000,000 declaration | A | P1 | SIZE-02c: RWA | H-NET | upl | RV-04.1 | as described | Rejected; 0 versions | E-std | RV-04.1 | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-04.5 | Declared ≠ sent length (N ± 1) with the checksum header unchanged | A | P1 | SIZE-04: RWA | H-NET | upl | N bytes: 200 | N−1, N+1 | Rejected; 0 versions | E-std | RV-04.1 | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-04.6 | Empty body, missing length, `Transfer-Encoding: chunked` | A | P1 | SIZE-05: RWA (empty body: NEW) | H-NET | upl | RV-04.1 | each variant | Rejected; 0 versions | E-std | — | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-04.7 | A PUT grant cannot start a multipart upload | A | P1 | SIZE-06: RWA | H-NET | upl | RV-04.1 | `POST ?uploads` with the grant | Rejected; no multipart upload listed (obs) | E-std, multipart count | — | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-04.8 | Out-of-range declarations are never signed (25,000,001, 0, −1) | C | existing local | SIZE-03: LO (injected; application validation, **not provider evidence**) | H-PG / local unit | — | valid declaration signed | each value | No SDK call | test log | — | MS (D2) | D02 | already VERIFIED_LOCAL in the spike; product: D02 |
| RV-05.1 | The bound PUT signs `x-amz-checksum-sha256`; correct bytes stored with that SHA-256 | A | P1 | SIZE-01: RWA | H-NET | upl, sv | itself | — | 200; HEAD checksum by version = declared | E-std, E-int | — | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-05.2 | Same length, other bytes, declared checksum → rejected | A | P1 | SUM-01: RWA | H-NET | upl | RV-05.1 | other bytes | 400 `BadDigest` (documented) or recorded code; 0 versions | E-std | RV-05.1 | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-05.3 | Replaced or missing signed checksum header → rejected | A | P1 | SUM-02: RWA | H-NET | upl | RV-05.1 | other bytes and their checksum; no header | Rejected; 0 versions | E-std | RV-05.1 | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-05.4 | Exact-version checksum metadata is retrievable independently of ETag | A | P1 | SUM-05 (semantics): RWA | H-NET | sv | HEAD `?versionId` with checksum mode | HEAD of another version | Value equals the declared SHA-256 for that version only; ETag is not used (ETag ≠ SHA-256 under SSE-KMS) | E-std | RV-05.1, RV-26 | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-05.5 | A malformed digest is never signed | C | existing local | SUM-04: LO (injected) | local | — | valid digest | `""`, non-hex, short | No SDK call | test log | — | MS (D2) | D02 | VERIFIED_LOCAL in the spike; product: D02 |
| RV-06.1 | The presigner's signed header set is deterministic (`WHEN_REQUIRED` vs `WHEN_SUPPORTED`) | A | P1 (presign is local; acceptance needs S3) | `WHEN_REQUIRED` is set in `Fixtures/SeaweedFsFixture.cs:199-200` (lost with a new fixture unless required): NEW | H-NET | upl | `WHEN_REQUIRED` grant accepted | `WHEN_SUPPORTED` grant inspected for an added CRC header | Signed headers exactly `content-length;host;x-amz-checksum-sha256` (or the recorded set) | signed-header **names** only, never the URL | — | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-07.1 | Runtime role × operation matrix: only intended actions allowed | A | P1 | IAM-01..11, 17, 18: NEW | H-NET | upl, sv, pe, dl, del, api | each role's own operations | all other rows (120+ rows) | Matrix matches the role design; pinned data unchanged after every row | E-std per row, E-int | runbook roles | M | P1 | BLK-AUTH, BLK-HAR |
| RV-07.2 | No runtime role lists buckets (R18) | A | P1 | IAM-13: NEW (SeaweedFS gap row inverted) | H-NET | all runtime roles R1–R8 (the observer, a test instrument, is excluded: it lists buckets for the execution preflight) | obs lists `drtest-*` only if granted | `ListBuckets` | Denied | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-07.3 | Runtime roles cannot reconfigure their own buckets (versioning, policy, lifecycle, CORS, ACL, BPA, ownership, encryption) | A | P1 | IAM-12, 17: NEW | H-NET | all runtime | setup admin can read the config (obs) | each config write | Denied (403); config unchanged (E-cfg before/after). Under BucketOwnerEnforced, ACL writes may return 400: recorded as rejected, not as allowed | E-std, E-cfg, the live denial is recorded as real evidence (the boundary may be its cause); separately, H4 (diagnostics) simulates the role policy **without** the boundary, recorded as SIMULATED_POLICY_EVALUATION, not as remote evidence (runbook §4.3, §4.5) | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-07.4 | Bucket-policy principals match reliably (R19) | A | P1 | IAM-16: NEW | H-NET, H-OBS | setup admin | valid ARN principal deny applies | malformed principal | `MalformedPolicy` (expected per verification plan) or recorded | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-07.5 | Write does not imply delete (R19) | A | P1 | IAM-11: NEW | H-NET | upl, pe | PutObject allowed | DeleteObject, DeleteObjectVersion with only PutObject | Denied | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-08 | Prefix-scoped credentials stay in their prefix (WS-01..06, 08); prefixes are not tenant authorization (WS-07, R5) | A | P1 | WS-01..08: NEW | H-NET | upl with session policy `ws/A/*` | A read/write | B key, B version, traversal encodings, altered grant | Denied; nothing written outside `ws/A/` | E-std, version count | RV-07.1 | M | P1 (R5 authorization: D02/D04) | BLK-AUTH, BLK-HAR |
| RV-09.1 | `s3:GetObjectVersion` allows both HEAD and GET by version (R20 on S3) | A | P1 | IAM-04, SUM-05: NEW | H-NET | sv | HEAD and GET by version | — | Both 200 (confirms R20: a HEAD-only role is impossible) | E-std | RV-35 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-09.2 | The verifier-only finalize design works end to end | C | P3A | DSI | H-PG | harness | — | — | Verified pin without an API staging read | harness log | RV-31.1 | M | P3A | BLK-AUTH, BLK-HAR |
| RV-10.1 | A bucket without CORS refuses cross-origin reads (R17) | A | P1 | CORS-09: RWA (expectation inverted for S3) | H-CHR | dl | same request from a non-browser client: 200 | preflight from any origin to `CLN` | Preflight 403 (documented) | E-std (browser error class) | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-10.2 | Staging CORS: allowed origin PUT succeeds | A | P1 | CORS-01: RWA | H-CHR | upl | itself | — | 200; 1 version; only `x-amz-version-id` exposed | E-std | RV-04.1 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-10.3 | Disallowed origin, unlisted header, DELETE never reach storage | A | P1 | CORS-02..04: RWA | H-CHR | upl, gp (DELETE grant) | RV-10.2 | each | Preflight blocks; 0 new versions; object intact | E-std, version count | RV-10.2 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-10.4 | CORS drift check | A | P1 | NEW | H-OBS | obs | expected document | — | Live config equals the reviewed document | E-cfg | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-11.1 | `credentials: 'omit'` uploads carry no cookies | A | P1 | CORS-01: RWA | H-CHR | upl | upload succeeds | — | No `Cookie` header observed | E-std, header **names** | RV-10.2 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-11.2 | Application cookies are never sent to the storage host (R16) | A | P1 | CORS-07: RWA (app cookies on `127.0.0.1`; cannot be planted on `amazonaws.com`) | H-CHR | upl | cookies present on the app origin | `credentials: 'include'` PUT | No app cookie reaches S3; the ACAC response is recorded | E-std, header names | RV-11.1 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-12 | HTTPS only (R14) | A | P1 | NEW (spike is HTTP-only) | H-NET | upl, dl | HTTPS request: 200 | HTTP request to the same object | Denied; attribution: the same request over HTTPS succeeds, and the policy contains the `aws:SecureTransport` deny (E-cfg) | E-std, E-cfg | — | M | P1; app refusal of `http:` endpoints: D02/D04 | BLK-AUTH, BLK-HAR |
| RV-13.1 | Upload grant expiry is enforced | A | P1 | TTL-04: RWA | H-NET | upl | within lifetime: 200 | after a short (60 s) lifetime | Rejected; 0 versions | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-13.2 | Download grant expiry is enforced (1–5 min) | A | P1 | TTL-05: RWA | H-NET | dl | within lifetime | after expiry | Rejected | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-13.3 | `s3:signatureAge` bucket-policy bound (upload 900,000 ms, download 300,000 ms) | A | P1 | NEW | H-NET | upl, dl (signer sessions of 1 hour, so session expiry cannot cause the denial) | age within the bound | grant with `X-Amz-Expires` longer than the bound, used after the bound | Denied by the staging (900,000 ms) or clean (300,000 ms) policy | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-13.4 | Tampering: method, bucket, key, version, signature, date, signed headers | A | P1 | TMP-01..04, 06, 08: RWA | H-NET | upl, dl, gp | the unmodified grant | each tampered field; `gp`-signed grants separate binding from IAM | Rejected; 0 new versions; object intact | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-13.5 | Credential swap with an equally authorized signer | A | P1 | TMP-07, 09: RWA | H-NET | upl, upl-alt | `upl-alt` signs its own grant: 200 | `upl` grant with `upl-alt` access key | `SignatureDoesNotMatch` (both are authorized, so the failure is the signature) | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-13.6 | Additional characterization (not in RV-13's wording): a grant stops working when the signing STS session expires (R21) | A | P1 | NEW | H-NET | upl (900 s session) | before session expiry: 200 | after session expiry, inside `X-Amz-Expires` | Rejected | E-std | — | O | P1 | BLK-AUTH, BLK-HAR |
| RV-13.7 | Additional characterization (not in RV-13's wording): removing the signer's permission (or revoking older sessions) invalidates outstanding grants (R21 characterization) | A | P1 | NEW | H-NET | upl, setup admin | grant works before revocation | same grant after revocation | Recorded; INFERRED expectation: rejected | E-std, delay | — | O | P1 | BLK-AUTH, BLK-HAR |
| RV-14 | POST policy bounds and fully conditioned fields | A | P1 (only if POST is selected or the fallback) | SIZE-08..17, SUM-03: RWA (region hardcoded) | H-NET, H-CHR | upl | in-range POST | unconditioned field, out-of-range size | Recorded per field (R22) | E-std | — | MS (POST) | P1 optional | BLK-AUTH, BLK-HAR |
| RV-15.1 | Lifecycle rules exist (noncurrent expiry, abort multipart, current-version expiry > grant TTL) | A | P1 | NEW | H-OBS | obs | — | — | Config matches (timing is not awaited) | E-cfg | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-15.2 | Exact-version deletion only by the deletion identity | A | P1 | IAM-11: NEW | H-NET | del, all others | `del` deletes one exact version | all other runtime roles (`gp` and the cleanup set are exempt by design: `gp` creates delete markers for RV-15.3) | Others denied; only the target version is gone | E-std, version count | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-15.3 | A delete marker does not remove the pinned version | A | P1 | NEW | H-NET | gp (creates marker), sv | GET by the pinned id after the marker | latest GET | Pinned id: 200; latest: 404 + delete marker | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-16 | Download grant: exact version, `attachment`, `no-store`; `nosniff` not settable (R11) | A | P1 | TMP-04, ProviderBehaviourTests (overrides): RWC | H-NET | dl | overrides honoured | grant without `versionId` (denied: `dl` has no `s3:GetObject`) | Headers as signed; `nosniff` recorded as absent | E-std, header names/values | — | M | P1 (R11: D04) | BLK-AUTH, BLK-HAR |
| RV-18 | Unsigned extra headers on a bound PUT are rejected (tagging, SSE-C, storage class, website redirect, object lock, ACL, metadata) | A | P1 | SIZE-15: RWA | H-NET | upl, gp | the plain grant: 200 | each extra header; repeated with a `gp`-signed grant so that a denial caused by IAM (`upl` lacks `s3:PutObjectTagging`) is separated from signature binding | Rejected; 0 versions; cause recorded | E-std | — | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-19 | No runtime role can list keys or versions | A | P1 | IAM-10: NEW | H-NET | all runtime | obs can list | ListObjectsV2, ListObjectVersions | Denied | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-20.1 | HEAD by version returns size and SHA-256 with no list permission | A | P1 | NEW | H-NET | sv | itself | — | Both values present | E-std | RV-26 | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-20.2 | Pin exactly the stated version only after size and SHA-256 verification; nothing pinned unverified | C | P3A | DSI | H-PG | harness | — | mismatching size or SHA-256 | Not pinned; contract error code | harness log | RV-20.1 | MS (D2) | P3A, then D02 | BLK-AUTH, BLK-HAR |
| RV-21.1 | CORS preflight with the checksum header (and `If-None-Match` if used) from a real `File` body; only `x-amz-version-id` exposed | A | P1 | CORS-01, 10: RWA | H-CHR | upl | allowed origin | other origin | As configured | E-std, header names | RV-10.2 | MS (D2) | P1 | BLK-AUTH, BLK-HAR |
| RV-22.1 | Scan/verify cannot read, list or delete in clean | A | P1 | IAM-05: NEW | H-NET | sv | `sv` staging read by version | clean GET/HEAD/LIST/DELETE | Denied | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-22.2 | The promoter cannot read untagged staging versions | A | P1 | NEW | H-NET | pe | tagged version: 200 (RV-24a) | untagged version | Denied | E-std | RV-24a | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-23a | `If-None-Match: *` with a presigned PUT, signed and unsigned; a bucket policy requiring `s3:if-none-match` rejects a PUT without it | A | P1 | ProviderBehaviourTests (If-None-Match): RWC | H-NET | upl | first conditional PUT: 200 | PUT without the header | Recorded (UNKNOWN today); policy denies the plain PUT | E-std | — | O (MS if D2 depends on it) | P1 | BLK-AUTH, BLK-HAR |
| RV-23b | A second PUT with the same grant onto an existing current object → 412, nothing stored | A | P1 | RWC | H-NET | upl | first PUT | second PUT | 412; version count unchanged | E-std, version count | RV-23a | O / MS | P1 | BLK-AUTH, BLK-HAR |
| RV-23c | Concurrent PUTs with the same grant | A | P1 | NEW | H-NET | upl | one 200 | the others | Others 412 (documented) | E-std | RV-23a | O / MS | P1 | BLK-AUTH, BLK-HAR |
| RV-23d | After a delete marker, a still-valid conditional grant succeeds again: **not single-use** | A | P1 | NEW | H-NET | upl, gp | — | PUT after the delete marker | 200 recorded (documents that it is not single-use) | E-std | RV-23b | O / MS | P1; control: D02/P01 | BLK-AUTH, BLK-HAR |
| RV-23e | A racing delete during a conditional PUT → 409; a retry within the TTL succeeds | A | P1 | NEW | H-NET | upl, gp | retry: 200 | racing request | 409 `ConditionalRequestConflict` then 200 (timing-dependent; recorded if not reproducible) | E-std | RV-23b | O / MS | P1 | BLK-AUTH, BLK-HAR |
| RV-23f | Current-version expiry is longer than grant TTL plus finalize margin | A | P1 | NEW | H-OBS | obs | — | — | Config check | E-cfg | RV-15.1 | O / MS | P1 | BLK-AUTH, BLK-HAR |
| RV-24a | The promoter reads a staging version only when tagged `docrelay-scan=clean` (`sv` writes it together with `docrelay-scan-proof=<id>`) | A | P1 | NEW | H-NET | pe, sv (tags) | tagged: 200 | untagged, other tag value | Denied when not clean | E-std | — | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24b | Whether CopyObject evaluates the source version's tags; whether the COPY tagging directive needs `s3:GetObjectTagging` | A | P1 | NEW | H-NET | pe | tagged source copy | untagged source copy | **UNKNOWN today**; recorded. If not enforced, D8's tag gate does not protect copy, and the D8 design must change (P4) | E-std | RV-24a | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24c | A non-copy PutObject to clean is denied for **every** principal by the clean bucket-policy deny (`s3:x-amz-copy-source`, including a missing header; leading `/`, encoding and `?versionId=` forms recorded) | A | P1 | NEW | H-NET | pe, gp | `pe` copy: 200 | plain PUT; PUT with an empty or foreign copy source | Denied | E-std | — | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24d | A copy from an untagged, unrelated or other version is denied | A | P1 | NEW | H-NET | pe | exact tagged version | each variant | Denied (depends on RV-24b) | E-std | RV-24b | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24e | Only `sv`/`sv-disc` can put or delete staging tags (staging bucket-policy deny; role policies as a second layer) | A | P1 | IAM-18: NEW | H-NET | upl, pe, gp | `sv` tags: 200 | `upl`, `pe`, `gp` tag writes | Denied | E-std | — | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24f | Copy returns `ChecksumSHA256`; HEAD checksum on the clean version matches | A | P1 | NEW | H-NET | pe | copy with SHA-256 requested | — | Values equal | E-std, E-int | RV-24a | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24g.0 | The promoter can read the proof-id tag of the exact staging version (`GetObjectVersionTagging`); the value is what `sv` wrote | A | P1 | NEW | H-NET | sv, pe | read of the tagged version | read by `upl` | `pe` reads `docrelay-scan-proof`; `upl` denied | E-std | RV-24a | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24g.1 | S3 accepts a tag write from any `sv` session, whatever its database lease state (tags are not fenced) | A | P1 | NEW | H-NET | sv (two sessions) | — | — | Recorded: S3 has no lease awareness (characterization) | E-std | — | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24g.2 | A worker whose lease expired cannot cause promotion: the tag's proof id (read as in RV-24g.0) ≠ latest database proof, so the promoter refuses | D | P3A | job fencing: RAI; proof table: NEW | H-PG (+ S3 variant) | harness | latest proof promotes | stale worker tags after a newer commit | Refused | harness log | RV-24g.1 | MS (D8) | P3A, then D03 | BLK-AUTH, BLK-HAR |
| RV-24h.1 | Removing the tag (DeleteObjectVersionTagging by `sv`) makes the promoter's gated read fail | A | P1 | NEW | H-NET | sv, pe | tag present: 200 | after removal | Denied | E-std | RV-24a | MS (D8) | P1 | BLK-AUTH, BLK-HAR |
| RV-24h.2 | A newer non-clean proof removes the tag before commit and promotion is refused | D | P3A | NEW | H-PG | harness | — | — | Refused | harness log | RV-24h.1 | MS (D8) | P3A, then D03 | BLK-AUTH, BLK-HAR |
| RV-24i | An ambiguous copy plus retry leaves one verified recorded version and reconcilable orphans (R6, R15) | C | P3A (S3 variant) | S3Interceptor fault injection: RAI; reconciliation: NEW | H-PG + S3 | harness, pe | single copy | response dropped after success; retry | One recorded version; orphans listed by the reconciler | harness log, version count | RV-24f | MS (D8) | P3A, then D03 | BLK-AUTH, BLK-HAR |
| RV-25.1 | KMS per role for document keys (upload `GenerateDataKey` staging; `sv` Decrypt staging; `pe` Decrypt staging and clean, `GenerateDataKey` clean; `dl` Decrypt clean; `del` none; admin: no data use) | A | P1 | NEW | H-NET | all | each role's own path | each cross-key use | Only the designed paths work | E-std (KMS error codes) | RV-29 | M | P1 | BLK-AUTH, BLK-HAR |
| RV-25.2 | The promote/export role writes and reads back export objects with `K-EXP` only; the export bucket is closed to the download signer, scan/verify and upload roles; the KMS layer alone refuses a reader without K-EXP rights | A | P1 | NEW | H-NET | pe, dl, sv, upl, gp | `pe` export PUT and read-back | `dl`/`sv`/`upl` export GET or PUT → S3 `AccessDenied` (no S3 permission); `gp` export GET (S3 allowed, no K-EXP permission) → KMS access denied, which isolates the KMS layer | Only the designed paths work | E-std (S3 and KMS codes) | RV-25.1 | MS (D8: one promote/export role, ADR-017) | P1 | BLK-AUTH, BLK-HAR |
| RV-25.3 | Updater and scanner task use the mirror key only | B | P2 | NEW | H-FG | upd, clamd-task | own key | document keys | As designed | E-std | RV-37 | MS (D3) | P2 | BLK-AUTH, BLK-HAR |
| RV-26 | Minimum KMS and S3 permissions for checksum retrieval: 4 KMS combinations (none, Decrypt, GenerateDataKey, both) × {HEAD checksum by version, GetObjectAttributes by version} × with/without `s3:GetObjectVersionAttributes`; the API role always denied | A | P1 | NEW | H-NET | kp (session-policy narrowed) + one dedicated-role cross-check | the minimum combination that works | each smaller combination | Minimum recorded; expected per docs: Decrypt only. **Never broadened to make a test pass** | E-std, KMS codes | — (positive fixture: a synthetic object written by `upl` in the same run, with a known version id, bytes and SHA-256; no case dependency) | M | P1 | BLK-AUTH, BLK-HAR |
| RV-27.1 | A role without key permission fails PUT/GET/HEAD-checksum | A | P1 | NEW | H-NET | kp (no KMS) | with permission | without | KMS access denied | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-27.2 | The download signer cannot decrypt staging objects | A | P1 | NEW | H-NET | dl | clean read | staging read | Denied (IAM or KMS, attribution recorded) | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-27.3 | A PUT naming another KMS key is denied by the bucket policy (`s3:x-amz-server-side-encryption-aws-kms-key-id`) | A | P1 | NEW | H-NET | upl (allowed to use `K-DEC` for attribution) | same PUT naming `K-STG`: 200; `K-DEC` usable on the `rv27-control/` prefix | PUT naming `K-DEC` | Denied by the bucket policy (not by KMS) | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-28 | Bucket Key: delay before a revoked key-policy grant takes effect | A | P1 optional | NEW | H-NET | sv | before revocation | after revocation, polled | Delay recorded (R21) | E-std, timings | RV-25.1 | O | P1 optional | BLK-AUTH, BLK-HAR |
| RV-29 | Default encryption SSE-KMS with the expected key ARN and Bucket Key; key in this account; rotation enabled | A | P1 | NEW | H-OBS, H-NET | obs, sv | HEAD shows SSE-KMS and the Bucket Key | — | As configured (key ARN redacted in evidence) | E-cfg | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-30 | KMS request count for a fixed synthetic workload vs the model's Bucket Key assumption | A | P1 optional | NEW | H-OBS (CloudTrail event history) | obs | — | — | Count recorded; cost model note | counts only | RV-29 | O | P1 optional | BLK-AUTH, BLK-HAR |
| RV-31.1 | The API composite role and the upload signer cannot GET, HEAD or HEAD-checksum any staging object | A | P1 | IAM-02: NEW | H-NET | api, upl | `sv` can | each read by `api`, `upl` | Denied | E-std | — | M | P1 | BLK-AUTH, BLK-HAR |
| RV-31.2 | The verifier reads only the session's exact key and version (key and size from the database, never the caller) | C | P3A | DSI | H-PG | harness | — | caller-supplied key | Rejected | harness log | RV-31.1 | M | P3A, then D02 | BLK-AUTH, BLK-HAR |
| RV-34.1 | HEAD without versionId by the discovery-enabled role returns the current version id, size and SHA-256 | A | P1 | NEW | H-NET | sv-disc | itself | `sv` (no `s3:GetObject`) | `sv-disc` 200; `sv` denied | E-std | RV-35 | MS (D2 per plan §3; uses D4 discovery option i) | P1 | BLK-AUTH, BLK-HAR |
| RV-34.2 | Finalize without `storageVersion` pins the current version only if size and SHA-256 match; mismatch → `FILE_CHECKSUM_MISMATCH` / `DOMAIN_VALIDATION_FAILED` | C | P3A | DSI | H-PG | harness | match | mismatch | As described | harness log | RV-34.1 | MS (D2 per plan §3) | P3A, then D02 | BLK-AUTH, BLK-HAR |
| RV-35 | HEAD `?versionId` with only `s3:GetObjectVersion` succeeds; plain HEAD with only that permission fails | A | P1 | NEW | H-NET | sv | HEAD by version | plain HEAD | As stated (INFERRED rule confirmed or refuted) | E-std | — | MS (D4) | P1 | BLK-AUTH, BLK-HAR |
| RV-36.1 | Discovery (HEAD without versionId) works only for the role holding `s3:GetObject` | A | P1 | NEW | H-NET | sv-disc, sv, api | `sv-disc` | `sv`, `api` | Only `sv-disc` succeeds | E-std | RV-35 | MS (D4) | P1 | BLK-AUTH, BLK-HAR |
| RV-36.2a | Native identification: `null`, empty or missing version ids and delete markers produce recognizable responses (404/405, delete-marker header) | A | P1 | NEW | H-NET | sv-disc | concrete id | each | Responses recorded | E-std | RV-36.1 | MS (D4) | P1 | BLK-AUTH, BLK-HAR |
| RV-36.2b | Application rejection of non-concrete ids (`IsConcreteVersion`) | C | P3A | `Digest.IsConcreteVersion`: RAI | H-PG | harness | concrete id pinned | `null`, empty, delete marker | Rejected, never pinned | harness log | RV-36.2a | MS (D4) | P3A, then D02 | BLK-AUTH, BLK-HAR |
| RV-36.3 | After pinning, the code makes only version-specific reads (an interceptor fails the test on any latest GET or HEAD) | C | P3A (provider-agnostic; can run locally) | S3Interceptor: RAI; harness: NEW | H-PG | harness | version-specific reads | any latest read | Test fails on a latest read | harness log | — | MS (D4) | P3A, then D02 | BLK-AUTH, BLK-HAR |

## 3. Category B: Fargate scanner cases (Phase 2)
Resources: `MIR`, `K-MIR`, `VPC`, `EP`, `ECS`, `ECR`, `LOG`, `IP4`. Harness H-FG. Cost: cmp and fix. All rows
are MS (D3), owned by P2 and BLK-AUTH, BLK-HAR. ClamAV image approval for remote use is required first (work
package §6).

| Case | Security invariant | Cat | Existing | Identity | Positive control | Negative control | Expected (invariant) | Evidence | Deps |
|---|---|---|---|---|---|---|---|---|---|
| SB-01.1 | The proposed task definition is accepted by Fargate: non-root `user`, `readonlyRootFilesystem`, drop ALL, `initProcessEnabled`, `pidMode: task`, `nofile` ulimit, bind mounts | B | ClamAvFixture hardening: LO | setup admin | registration succeeds | settings Fargate does not support | Registration result recorded per setting. DOCUMENTED_BY_PROVIDER expectation (2026-12-02): only `nofile` is tunable, so the case's `nproc` ulimit is expected to be unavailable. The case wording is unchanged; any change to ADR-017 D3 goes to the Phase 4 revision proposal. tmpfs is not relied on (docs ambiguous) | E-cfg | — |
| SB-01.2 | Image pull through ECR endpoints + S3 gateway with no internet route; cold start and readiness | B | LO | clamd-exec | ready | — | Times recorded | E-perf | SB-01.1 |
| SB-01.3 | The scanner task has no egress beyond the endpoints (R9): TCP to public addresses, **and DNS resolution of arbitrary public names** (a DNS-exfiltration path); security-group egress limited to the endpoint SG and the S3 prefix list | B | NEW | clamd-task | endpoint reachable | connection to a public address | TCP fails; DNS behaviour recorded (the VPC resolver is expected to resolve; Route 53 Resolver DNS Firewall is a recorded limitation or cost item, not priced) | E-std | SB-01.2 |
| SB-02 | Throughput and latency: x86 vs ARM64; 1 vCPU / 4 GiB and 2 vCPU / 8 GiB; concurrency 1 and 2; ≥ 20 distinct samples per type and size | B | `d01_scanner_benchmark.py`: LO (local Docker only) | driver | — | — | Median, p95, CPU, memory recorded | E-perf | SB-01.2 |
| SB-03 | Spool usage per type with realistic **deflated** PDF, DOCX and XLSX (1/10/25 MB); confirms or refutes the spool bound hypothesis | B | NEW (generator for deflated OOXML/PDF) | driver | — | — | Expansion factor k per type | E-perf | SB-02 |
| SB-04 | Limits: `MaxScanSize` candidates (100M, 150M); no false `Heuristics.Limits.Exceeded` at the allowed size; oversize streams refused (F1) | B | ScannerTests limits: LO | driver | allowed-size files clean | 31.5 MB stream | As described | verdicts | SB-02 |
| SB-05 | Overload above `MaxThreads`; spool near the threshold; classification transient vs permanent; health-check replacement (F2, F3). **Exhaustion is never a clean verdict** | B | NEW | driver | normal load | 2× and 4× `MaxThreads` | No clean verdict on any error or limit; classes recorded | verdict classes | SB-02 |
| SB-06 | Signature reload under load (`ConcurrentDatabaseReload`); stale-signature max-age readiness; release blocked (R8) | B | NEW | clamd-task, upd | reload succeeds | stale database | Memory peak and scan errors recorded; readiness fails closed when stale | E-perf | RV-37 |
| RV-37.1 | Inside the task, the task role can GET the mirror and decrypt with `K-MIR`, and is denied on document buckets, document keys and `ListBucket` | B | NEW | clamd-task | mirror GET | `STG`/`CLN` GET, `K-STG` decrypt, list | Denied | E-std | SB-01.2 |
| RV-37.2 | The sync sidecar receives the same task-role credentials (shared boundary, characterization) | B | NEW | clamd-task | — | — | Recorded (expected: shared, as documented) | E-std | RV-37.1 |
| RV-37.3 | Execution-role credentials are not obtainable from the containers | B | NEW | clamd-exec | — | container credential endpoint queried for execution role | Not obtainable | E-std | SB-01.2 |
| RV-37.4 | The updater can only PutObject to the mirror (`GenerateDataKey` on `K-MIR`); denied on document buckets and keys. **Multipart uploads with SSE-KMS also need `kms:Decrypt`**: record whether the updater's uploads are single-part, or whether Decrypt on `K-MIR` must be added (an owner decision, not a silent broadening) | B | NEW | upd | mirror PUT | document buckets and keys | As designed | E-std | — |

## 4. Categories C and D: application and database cases (Phase 3)
Harness H-PG (P3A, local Docker, no cloud cost) unless stated otherwise. P3B (H-LAT) is used only where a
representative deployed measurement is needed. Status for all rows: BLK-AUTH, BLK-HAR.

| Case | Security invariant | Cat | Ph | Existing | Positive control | Negative control | Expected | Evidence | Class | Future owner |
|---|---|---|---|---|---|---|---|---|---|---|
| RV-32.1 | Result binding: workspace, session, declaration, candidate version, attempt; re-authorization and session recheck at commit | D | P3A | dispatch queue, fencing, idempotency: RAI; VerifyUpload job + result table: NEW | current attempt commits | stale attempt, expired session, revoked recipient grant, revoked workspace access, changed or aborted session | Rejected with contract codes | harness log | MS (D4) | P3A, then D02 |
| RV-32.2 | Concurrency: same session with different `Idempotency-Key`s; idempotent replay returns the stored outcome | D | P3A | U5 (32 concurrent same-key): RAI pattern | one winner | concurrent losers | Replay or `OPERATION_IN_PROGRESS` / `STATE_CONFLICT` | harness log | MS (D4) | P3A, then D02 |
| RV-32.3 | Timeout → `SERVICE_UNAVAILABLE` without consuming the idempotent retry; late results; cancellation; no transient cached beyond its attempt; no transaction held across external I/O | D | P3A | NEW | retry after timeout succeeds | late result for a changed session | As ADR-017 D4 | harness log | MS (D4) | P3A, then D02 |
| RV-32.4 | Job-claim latency **with a scan backlog present**: the current design (polling with `PollInterval` 1 s; FIFO claim `ORDER BY available_at, id` with no job-type filter or priority; serial drain of up to 20 jobs per cycle) vs a dedicated verify path or a PostgreSQL wake-up; local timing only | D | P3A | current queue: RAI for the baseline; priority/wake-up prototype: NEW test-only claim client (a production change would need an ADR-016 amendment) | — | — | Local distribution recorded; **not production latency evidence** | E-perf | MS (D4) | P3A |
| RV-32.5 | API p95 < 500 ms (SAD §15: 20 RPS sustained, 50 burst, 100-tenant dataset), plus PostgreSQL polling load; the ≤ 10 s wait is a timeout only | D | P3B | NEW | — | — | p95/p99 recorded; if > 500 ms, the owner chooses c1 or an explicit exception | E-perf | MS (D4) | P3B |
| RV-32.6 | Product implementation of finalize | E | DS | DSI | — | — | — | story evidence | MS | D02 (API-11, API-12, API-25) |
| RV-32.7 | RLS and workspace isolation of verification jobs and results: a cross-workspace result is invisible under FORCE RLS with the app role; a wrong or missing workspace setting fails closed; the scheduler role cannot read results; pool reuse does not leak the workspace setting | D | P3A | `TenantIsolationTests`, `FailClosedTests`, `ConnectionPoolReuseTests`, `DatabaseRoleTests`: RAI patterns; test-only tables: NEW | own workspace reads | other workspace, unset setting, scheduler role | Denied or empty; fail closed | harness log | MS (D4) | P3A, then D02 |
| RV-33.1 | (c1 only) The verifier endpoint is reachable only from the API security group | C (deployed-harness network check, not database-backed) | P3B | NEW | API SG | other SG, internet | Blocked | E-std | MS (c1) | P3B |
| RV-33.2 | (c1 only) Unauthenticated, replayed (nonce) or expired requests rejected; no arbitrary key requests | C | P3A | NEW | valid request | each | Rejected | harness log | MS (c1) | P3A |
| RV-33.3 | (c1 only) RV-32.1–32.3 correctness cases and the RV-32.5 p95 criterion | D | P3A / P3B | NEW | as RV-32 | as RV-32 | as RV-32 | as RV-32 | MS (c1) | P3A / P3B |
| R4 mitigation candidates | Feasibility only: (a) KMS-signed proof (`kms:Sign` scan role, `kms:Verify` promoter, asymmetric key); (b) dedicated database permissions for scan results. **Neither is accepted** | C/D | P3A (optional; (a) needs an asymmetric key: P1-type resource, separate authorization) | NEW | valid proof | forged row by the shared role | Recorded feasibility | harness log | O | P3A, then D03 |

## 5. Excluded or deferred cases

| Case | Reason | Status |
|---|---|---|
| RV-17 | GuardDuty Malware Protection for S3 is deferred; it needs its own ADR and separate authorization | X, NOT_TESTED, BLK-AUTH |

## 6. Risks R1–R22 and findings F1–F3
No risk is closed by this matrix. "Remote evidence" means the cases that can reduce uncertainty; product
closure stays with the owner named in D01-T01/T02.

| Id | Short form | Remote evidence (category) | Phase | Product owner (E) |
|---|---|---|---|---|
| R1 | Presigned PUT does not bound size | RV-04.1–04.7 (A) | P1 | D02 |
| R2 | Grant replay/leak places other bytes | RV-05, RV-23a–e (A); RV-20.2, RV-34.2 (C) | P1, P3A | D02 |
| R3 | Finalize binding, no HEAD-only role, declared digest | RV-09, RV-26, RV-31.1 (A); RV-31.2, RV-20.2 (C) | P1, P3A | D02 |
| R4 | Forgeable clean verdict | RV-24g.2, RV-24h.2 and the mitigation feasibility row (C/D) | P3A | D03 |
| R5 | No tenant authorization; prefixes are not authorization | RV-08 (A, prefix only) | P1 | D02, D04 |
| R6 | Ambiguous post-write outcomes leave orphans | RV-24i (C) | P3A | D03, P01 |
| R7 | Noncurrent versions accumulate | RV-15.1, RV-23b/d/f (A) | P1 | P01 |
| R8 | Signature freshness | SB-06 (B) | P2 | D03, G02 |
| R9 | Scanner egress not blocked | SB-01.3 (B) | P2 | D03 |
| R10 | Emulator internal ports bypass IAM | No S3 case (a managed service exposes no internal ports). Stays tracked for any self-hosted provider | — | owner |
| R11 | `nosniff` not settable | RV-16 (A, recorded) | P1 | D04 |
| R12 | Archive bombs, OOXML parsing, file-type validation | SB-03, SB-04 (B, partial) | P2 | D03 |
| R13 | Provider, region, DPA | Human and legal gate; no test | — | owner, counsel |
| R14 | Grants over plain HTTP | RV-12 (A) | P1 | D02, D04 |
| R15 | Retries not idempotent; cancellation reported as fault | RV-24i (C) | P3A | D03 |
| R16 | Credentialed CORS and cookie leakage | RV-11.1, 11.2, RV-21.1 (A); RV-11.3 (E) | P1 | D02 |
| R17 | Permissive CORS fallback | RV-10.1 (A) | P1 | D04 |
| R18 | Bucket-name listing | RV-07.2 (A) | P1 | owner |
| R19 | Write-implies-delete; principal matching | RV-07.4, 07.5, RV-15.2 (A) | P1 | D03, P01 |
| R20 | HEAD permission also allows GET | RV-09.1, RV-35 (A) | P1 | D02 |
| R21 | Expiry is not revocation | RV-13.6, 13.7, RV-28 (A) | P1 | D02, D04 |
| R22 | Unconditioned POST fields / unsigned PUT headers | RV-14, RV-18 (A) | P1 | D02 |
| F1 | False positives at the allowed size | SB-04 (B) | P2 | D03 |
| F2 | Spool caps concurrency | SB-03, SB-05 (B) | P2 | D03 |
| F3 | Overload reported as a detection | SB-05 (B) | P2 | D03 |

## 7. Downstream acceptance tests (Category E; unchanged, all `Not run`)
No synthetic harness result may be recorded as any of these.

| Acceptance test | Stories | Related remote cases (evidence only) |
|---|---|---|
| API-10 Signed upload URL overwritten after finalize | D01 D02 D03 | RV-03, RV-20, RV-34, RV-36 (formerly listed as RV-03.3) |
| API-11 Wrong hash / oversize / malware / timeout | D02 D03 D04 | RV-04, RV-05, SB-04, SB-05, RV-32.3 |
| API-12 Finalize replay + stale scan event | D02 D03 R01 | RV-32.1, 32.2, RV-24g.2 |
| API-25 Session rotation/revocation during upload | A02 D02 | RV-13.6, 13.7, RV-32.1 |
| API-02, API-03, AT-05 Cross-workspace and permission scope | F02 W04 D04 | RV-08 (prefix only), RV-31 |
| API-26 Response includes a prohibited token/key | A01 D04 H04 H05 U01 | evidence sanitization rules (runbook App. B) |
| AT-03 Mobile PDF upload to preview | A03 R00 D02 D03 R01 D04 R03 | RV-21.1 (Chromium only; mobile Safari and Chrome behaviour is a D02 device-test item, not an RV subcheck) |
| AT-04 Malicious file quarantined | D03 G01 | SB-04, SB-05 |
| AT-12, API-21 Retention and legal hold | P01 P02 | RV-15 (deletion ledger and legal hold are P01 items, not RV subchecks) |
| AT-14 Role removal and old signed URLs | W04 I04 D04 | RV-13.7 |

**Related design items (not RV subchecks):** the production storage hostname must not be same-site with the
application (R16; D02/D04 configuration review).

## 8. Coverage check
- **Cases accounted for:**
  - RV-01..RV-37, including RV-23a–f and RV-24a–i;
  - SB-01..SB-06;
  - R1–R22 and F1–F3.
  - RV-17 is excluded (§5).
- **Composite cases** (native and application or database parts in one case), each split into subchecks:
  RV-03, 04 (04.8), 05 (05.5), 09, 20, 24g, 24h, 31, 34, 36, 37 and SB-01. RV-32 and RV-33 are split by
  environment: local correctness, local timing, representative latency, network.
- **Other splits** (all subchecks in one category, kept separate for clarity): RV-02, 10, 11, 13, 15, 21,
  22, 25, 27.
- **Row counts** (counted mechanically from this document on 2026-12-02; recount after any edit):
  - **§2:** 91 rows.
    - 78 Category A rows in P1. Some are optional characterizations (RV-13.6, RV-13.7, RV-28, RV-30), and
      RV-14 is conditional on the POST mechanism;
    - 10 C/D rows in P3A;
    - 2 already-local C rows (RV-04.8, RV-05.5: application validation, VERIFIED_LOCAL in the spike, not
      provider evidence);
    - 1 B row in P2 (RV-25.3).
    - Classes over all 91 rows: 40 M, 41 MS, 10 O.
  - **§3:** 12 B rows in P2: SB-01.1–01.3, SB-02..SB-06 and RV-37.1–37.4.
  - **§4:** 11 rows.
    - 7 rows in P3A, including RV-33.2 (c1 only) and the optional R4 feasibility row;
    - 2 rows in P3B;
    - 1 row in P3A/P3B (RV-33.3);
    - 1 E row.
  - **§5:** 1 excluded row (RV-17).
- **No case passes yet:** every row is NOT_TESTED.
