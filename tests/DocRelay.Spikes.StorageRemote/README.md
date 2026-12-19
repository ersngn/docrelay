# D01 remote storage contract harness (`DocRelay.Spikes.StorageRemote`)

**Status:** owner-authorized **offline** implementation. **Remote execution is NOT authorized**, and the harness
has **never** contacted AWS. Every case is `NotRun`. ADR-017 is Proposed; D01 is incomplete.

This project turns the merged remote-validation preparation into gated, test-only code. Its sources are:
- `docs/architecture/storage-remote-validation-work-package.md`: H-01..H-14;
- `docs/development/AWS_STORAGE_SANDBOX_RUNBOOK.md`: §6.1.2 X-00..X-08, §6.3 order and §6.5 stop;
- `docs/architecture/storage-remote-validation-matrix.md`: matrix §2.

It is isolated under `tests/`:
- no `src/` project references it;
- it does not reference the SeaweedFS/ClamAV spike or Testcontainers, so it cannot fall back to an emulator.

## Offline commands (no AWS, no network)
```sh
# offline harness tests (the remote entry test is Explicit: reported "not run")
dotnet test --project tests/DocRelay.Spikes.StorageRemote -c Release
# what CI runs (remote trait excluded entirely)
dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait "Category=RemoteAws"
# offline browser test-origin evaluation (approved Playwright from apps/portal; loopback only; no AWS)
node tests/DocRelay.Spikes.StorageRemote/Browser/origin-evaluation.mjs
# direct, non-opted-in invocation of the remote test: SKIPPED with
# "remote AWS execution is not authorized in this invocation (no opt-in); zero AWS requests were made"
dotnet test --project tests/DocRelay.Spikes.StorageRemote -c Release --filter-trait "Category=RemoteAws" --explicit only
```

## Architecture
| Area | Components | Requirements |
|---|---|---|
| Opt-in gate | `RemoteExecutionGate`, `RemoteRunConfiguration`, `RunConfigurationValidator`, `StrictJson` | H-01, H-02, H-03(a), X-00 |
| Target and credential checks | `TargetValidator` | H-04, H-05 |
| Manifest | `ResourceManifest`, `ManifestValidator`, `CanonicalJson` | H-13, X-00 |
| Preflight | `ExecutionPreflight` (X-00..X-08), `StorageInspector` (X-03, S3 part of X-05) | H-03, H-13 |
| Clients | `IS3Port`; `AwsSdkS3Port`; `AwsTransport` (the single hardened SDK configuration; production clients are counted); `ControlPlane` (stop, deadline, budget, journal, cancellation and sanitized errors for every control-plane call); `OperatorCredentialResolver` (Identity Center profile, SDK `SSOAWSCredentials`, no interactive login; reviewed but **not connected** to the remote entry point, offline synthetic tests only); `ExplicitCredentials` (no client without explicit credentials, so no default-chain fallback); `StsIdentityVerifier`, `StsRoleCredentialSource` (manifest-bound AssumeRole, Allow-only session policies); `KmsKeyInspector`, `IamRoleInspector`, `TagInventoryInspector`, `AccessAnalyzerInspector`, `S3ControlAccountPrivacyReader`; `RoleSessionPool`, `CachedRoleCredentials`; `Blocked*` fail-closed placeholders | H-04, H-05, H-12, H-13 |
| Budget | `RequestBudget`, `BudgetedS3Port`; `IRunStore`/`FileRunStore` (immutable run attempt, write-ahead journal) | H-11 |
| Results | `RemoteErrorClassifier`, `CaseEvaluator`, `ProviderResponse`, `ErrorCodes` | H-06 |
| Evidence | `EvidenceWriter`, `EvidenceSanitizer` | H-10 |
| Stop | `StopController` (atomic dispatch gate), `StopMonitor`, `StopProbe`, `ProbeGrant` | H-14 |
| Cases | `Phase1Cases` (66 implemented: 59 complete, 2 complete but operator-dependent, 5 partial), `ContractCaseRegistry` (all 91 matrix §2 rows) | matrix §2 |
| Ordering and scope | `RemoteRunCoordinator` (runbook §6.3 plan, aggregation, continuation); `RunScope` (structure and readiness validation, continuation rules) | runbook §6.3 |
| Entry | `RemoteTests/Phase1RemoteRunTests` (Explicit + trait + gate) and `RemoteHarness` (composition root) | H-01, H-02, H-08 |

## Remote opt-in (future, separately authorized run only)
All of the following are required. No single variable is sufficient, and a partial opt-in **fails closed**.
1. `DOCRELAY_REMOTE_HARNESS_MODE=phase1-execute`.
2. `DOCRELAY_REMOTE_RUN_CONFIG=<path>`: the operator's run configuration. See
   `Fixtures/example-run-config.synthetic.json` for its shape. Schema version 2 contains: run id, expected
   account, operator profile, Region `eu-central-1`, phase, owner authorization reference, manifest path, case
   scope, limits, plus:
   - `runKind`: `full-phase1` or `characterization`;
   - `selectedMechanismSets`: any of `D8`, `D2D4`, `conditional-writes`, `POST`, `optional`.

   **Scope rules:**
   - a full run must contain runbook groups 1–10 plus every selected set exactly;
   - every case's prerequisites (matrix dependencies and earlier decisive cases) must be in scope;
   - every scoped case must have code, and every decisive case must be **completely** implemented.

   **Operator evidence:** when the scope contains RV-01 or RV-07.3, `operatorEvidencePath` must name a valid,
   human-reviewed operator evidence file (below). Otherwise the gate refuses the run.
3. `DOCRELAY_REMOTE_INVOCATION=<RUN_ID>`: the dedicated invocation token, which must equal the run id.
4. **A manifest:** an approved, in-window manifest (`Fixtures/example-manifest.synthetic.json`). It stays on the
   operator workstation and is never committed.
5. **Environment restrictions:**
   - no CI context;
   - no static or environment credentials;
   - no `AWS_ENDPOINT_URL*`, CA bundle, proxy, credential-file, container or web-identity overrides;
   - `AWS_PROFILE` absent or equal to the approved profile;
   - `AWS_REGION` / `AWS_DEFAULT_REGION` absent or `eu-central-1`.
6. **Run directory:** the run configuration's explicit absolute `runDirectory` holds evidence, the attempt
   marker, the journal and the stop channel.
   - **Same claim:** it is canonicalized (symbolic links resolved), so an alias or a copied configuration reaches
     the same claim.
   - **Location:** it must be **outside** the repository working tree; the test refuses otherwise.
   - **No overwrite:** evidence files are created new and never overwritten.
   - **Local only:** the no-resume guarantee is local to that directory on that machine (README "Limits").
   - **Operator profile:** an IAM Identity Center profile (`sso_account_id` = the manifest account,
     `sso_role_name = DrSandboxTestRunner`, `sso_region` and `region` eu-central-1), with no static keys,
     credential process, role chaining or web identity. The operator signs in **before** the run; the harness
     never starts a login.
7. **The explicit test invocation:**
   `--filter-trait "Category=RemoteAws" --explicit only`, run in an OS account that no AI agent controls.

**Future command (documentation only; requires separate owner authorization; do not run):**
```sh
DOCRELAY_REMOTE_HARNESS_MODE=phase1-execute DOCRELAY_REMOTE_RUN_CONFIG=<operator-path>/run-config.json \
DOCRELAY_REMOTE_INVOCATION=<RUN_ID> DOCRELAY_COMMIT_SHA=$(git rev-parse --short HEAD) \
  dotnet test --project tests/DocRelay.Spikes.StorageRemote -c Release --filter-trait "Category=RemoteAws" --explicit only
```

**Today such a run stops at X-01 (BLOCKED) before any profile is read or anything is sent.** The SDK's internal
Identity Center credential retrieval cannot be constrained by the harness ("Known limitations").
- The STS, SSO, IAM, KMS, tagging, Access Analyzer and S3 Control adapters are now implemented with the approved
  packages (evidence §6) and verified offline through a synthetic transport only.
- **Nothing has been executed against AWS. The package approval does not authorize a remote run.**

## Manifest schema (version 1)
| Area | Contents |
|---|---|
| Identity and scope | `runId`, `accountId`, `region`, `phase`, `authorizationReference`, `authorizedCaseIds` |
| Time | `window` (≤ 48 h), `lastSetupChange` |
| Governance | analyzer `ACTIVE`, zero active findings, all resources analyzed, `analyzedAt` newer than the last setup change |
| Resources | `buckets` STG/CLN/EXP, with names `drtest-<RUN_ID>-…`, KMS key, tags and configuration hashes; `keys` K-STG/K-CLN/K-EXP/K-DEC, with ARNs in the account and Region, tags and key-policy hash; `roles`, all 12 Phase 1 roles on `/drtest/`, with boundary `drtest-boundary`, trust hash and policy hashes |
| Limits | `limits`, which must not exceed the approved maxima |

- **Parsing:** strict. Unknown members, duplicates, comments and trailing commas are rejected.
- **Configuration hashes** are SHA-256 of `CanonicalJson`: members sorted, whitespace removed, array order kept,
  duplicates rejected.
  - This is format normalization only. It does not establish semantic policy equivalence; any difference fails
    the gate and needs human review.
  - **Configuration projections:**
    - the bucket policy is the provider JSON;
    - versioning, encryption, public-access block, ownership, CORS, lifecycle and tags use the projections in
      `AwsSdkS3Port`.
  - The setup tooling must compute the manifest hashes with the same projections. That tooling is future
    work, not included here.

## Operator evidence handoff (RV-01, RV-07.3)
- **Why:** the harness never mutates a policy, so two required subchecks are operator steps (runbook §6.1.3):
  - the setup admin's public-policy attempt for RV-01, before any object exists, with account and bucket BPA on;
  - the H4 simulation for RV-07.3.
- **File:** `Fixtures/example-operator-evidence.synthetic.json`. It binds to `runId`, `manifestSha256` and
  `authorizationReference`.
  - **`review`:** a role, not a name; `reviewedAt`, `reviewReference`, `rawRecordsReviewed`.
  - **`publicPolicyAttempts`:** one per bucket, carrying:
    - setup state and object count;
    - account and bucket BPA flags;
    - policy/BPA hashes before and after, which must equal the manifest;
    - a positive control (re-applied reviewed policy, 2xx);
    - the attempt (403 AccessDenied with attribution `BlockPublicPolicy`);
    - the observation time.
  - **`policySimulations`:** one per runtime role: without the boundary, 8 actions evaluated, the number allowed.
- **Trust boundary:** validation proves completeness and binding only, not that the action happened. The human
  review of the operator's raw records is the proof.
  - Generic IAM, SCP or RCP denials never count.
  - Stale (more than 24 h), unreviewed or inconsistent evidence is refused before any network stage.
- **Recording:** the operator part is recorded as its own evidence record, OPERATOR_OBSERVED or
  SIMULATED_POLICY_EVALUATION, never as harness-observed provider evidence. The registry status
  `ImplementedOperatorDependentRemoteNotRun` means the workflow is implemented, not that the prerequisite is
  verified.

## Browser bridge (RV-10.1–10.3, RV-11.1–11.2, RV-21.1)
- **Process:** `NodeBrowserBridge` starts `node Browser/browser-runner.mjs` once per request, using the
  repository's approved Playwright from `apps/portal`.
- **Grant handling:** the grant URL, body and headers go **only over stdin**. Arguments are fixed, the child
  environment is reduced to PATH, HOME, TMPDIR and PLAYWRIGHT_BROWSERS_PATH, and no files are written.
- **Output:** stdout must be one known JSON line (names only); stderr is discarded; anything else is an
  UNEXPECTED_RESPONSE.
- **Controls:** every request is budgeted (the request plus a conservative preflight charge), passes the dispatch
  gate, and is killed on stop, cancellation or timeout.
- **Runner:**
  - two reserved origins (`https://allowed.docrelay-test.invalid`, `https://disallowed.docrelay-test.invalid`);
  - only the document is intercepted, then all routes are removed, so the real preflight happens;
  - TLS validation is never weakened, and tracing, HAR and video are off;
  - remote mode accepts only HTTPS S3 hosts in eu-central-1 and never grants local-network access.
- **Required operator CORS rule on the staging test bucket** (captured in the manifest CORS hash, X-03):
  - AllowedOrigins `https://allowed.docrelay-test.invalid`;
  - AllowedMethods `PUT`;
  - AllowedHeaders `content-type`, `x-amz-checksum-sha256` (a typed File adds Content-Type to the preflight);
  - ExposeHeaders `x-amz-version-id`.
  - CLN and EXP have no CORS.
- **Offline regression:** `node tests/DocRelay.Spikes.StorageRemote/Browser/origin-evaluation.mjs` runs in CI in
  the portal Playwright job (loopback stand-in only).

## Operator stop and verification (H-14)
- **Stop:** press Ctrl-C, or create a file named `STOP` in the run directory.
  - **Detection:** the signal is monitored every second **during** cases.
  - **What stops:** the harness cancels case waits and in-flight requests, refuses new grants, and refuses
    non-probe requests at the final dispatch boundary.
  - **Residual requests:** a request already transmitted may still complete at AWS. Their count
    (`InFlightAtStop`) is recorded in the journal and in `RUN-SUMMARY`.
  - **Other triggers:** budget exhaustion, a journal failure and the deadline also stop the run.
- **Verify:**
  1. Attach `drtest-stop` (runbook §6.5) and confirm it is attached.
  2. Create a file named `VERIFY-STOP` in the run directory within about 9 minutes.
  3. The harness, still holding its in-memory grants, runs the probe and writes a `STOP-PROBE` evidence record.
  - Without `VERIFY-STOP`, real-authorization verification is recorded as INCONCLUSIVE.
- **Grants:** never persisted. If the process ends, they are gone.

## Limits (H-11)
- **Approved maxima** (resource budget §2.1), decimal bytes:
  - 40,000 PUT-class requests (LIST counts as PUT) and 100,000 GET-class requests;
  - 200 stored objects, of which up to 10 are reserved for the stop probe;
  - 5,000,000,000 stored bytes and 10,000,000,000 downloaded bytes;
  - 100,000 *estimated* KMS requests;
  - 48 hours.
- **When it is enforced:** before every request.
- **Retries:** SDK retries are disabled (`MaxErrorRetry = 0`), so every attempt is budgeted.
- **KMS** is an upper-bound estimate (1 per SSE-KMS read or write, 2 per copy), never an observed count.
- **Not a cap:** these are not AWS billing caps.
- **Deadline:** the earlier of start + MaxRunMinutes and the manifest window end minus a 4-hour cleanup reserve.
  Probes keep a 30-minute grace.
- **One immutable attempt, no resume:**
  - The run identity (run id and manifest hash) is claimed once, before any client exists (D01-T04): an exclusive
    create of `claim-<RUN_ID>.lock` decides the claim, and `attempt-<RUN_ID>.json` is then published complete
    (written to a temporary `.claim-<RUN_ID>-*.tmp`, flushed, and moved into place without overwriting). A second
    invocation is refused whether the first completed, stopped or crashed, and so is any unreadable marker.
  - Every reservation is written and flushed to `journal-<RUN_ID>.jsonl` **before** dispatch. If the journal
    cannot be written, the request is refused and the run stops.
- **Operator recovery after an interrupted or stopped run:**
  1. Do not rerun the same run id. A `claim-<RUN_ID>.lock` without its `attempt-<RUN_ID>.json` (a claim interrupted
     before publication) keeps that run id refused until the operator has reconciled and removed it with any
     `.claim-<RUN_ID>-*.tmp`, and only while no harness process is running. Never delete an `attempt-*.json` marker
     or a `journal-*.jsonl`. The harness itself never removes another claim's files. The run directory must be on a
     filesystem with hard links (APFS, ext4, …); otherwise every claim is refused ("cannot publish the marker
     atomically").
  2. Reconcile with `FileRunStore.Reconcile(<journal>)`. It is conservative: a truncated last line counts as one
     more PUT, and corruption elsewhere requires manual review.
  3. Clean up per runbook §9 with the operator's cleanup identity. Cleanup never depends on harness state.
  4. Obtain a new owner-approved run id, manifest and limits that account for what was already used.
- **Exhaustion:** any exhausted limit stops the run.
- **Residual billing uncertainty:**
  - The counters are per run directory and invisible to AWS Budgets, which lag by hours.
  - Stored-object charges count versions until cleanup; deletes are not credited.
  - Refused requests from inside the account are still billed.
  - Cleanup requests and the future Chromium cases (including CORS `OPTIONS`) are not counted.
  - SocketsHttpHandler may transparently retry once on a stale pooled connection.
- **Upload size:** the application limit stays 25,000,000 bytes. 25,000,001-byte payloads exist only for the
  named RV-04 boundary cases (`Payloads.Synthetic` refuses anything larger).

## Target binding
- **Endpoint:** the SDK client pins Region eu-central-1 and disables FIPS, dualstack, ARN-region and Multi-Region
  Access Point resolution. It ignores configured endpoint URLs, uses no proxy (system or environment) and does
  not follow redirects.
- **Bucket owner:** every SDK request carries `ExpectedBucketOwner` = the manifest account.
- **Hosts:** grants and raw requests may target only the three manifest bucket hosts.
- **Shared config file (design, not connected):** the reviewed resolver reads a profile through the SDK's profile
  model (`SharedCredentialsFile`) to validate it, and the SDK's own SSO client would then resolve the session from
  the operator's sign-in cache. **Today no code path can open the default profile files:** the production
  delegate returns an unconditional BLOCKED result, no default profile location exists, and the only location
  (`SyntheticProfileStoreLocation`) refuses anything outside the temporary directory (credential containment,
  evidence §16).
  - The harness overrides every endpoint-relevant setting in code and never reads, copies or logs credential
    caches itself.
  - **Residual:** the SDK's internal SSO portal client does not use the harness transport (no-proxy factory).
    Proxy environment variables are refused by the gate, but a system proxy setting could still apply to that
    one call.
- **IAM:** a global service (`iam.amazonaws.com`); all other clients use eu-central-1 endpoints.

## Known limitations (fail closed)
- **SDK-internal Identity Center retrieval:** `SSOAWSCredentials` (a `RefreshingAWSCredentials`) builds its own
  SSO and SSOOIDC clients for the first retrieval and every refresh. Only a proxy is configurable, and the methods
  that accept a client are private.
  - Those calls bypass the harness transport (no-proxy handler, no retries, timeout), the budget and the journal,
    and a refresh can happen inside any later STS call.
  - A custom credential provider is not allowed, so the production adapter environment declares the operator
    credentials uncontrolled. **X-01 is BLOCKED before any profile is read**, pending an operator-safe solution.
  - **Second, independent control (evidence §16):** the production credential delegate itself is an unconditional
    BLOCKED result. Removing or breaking the `OperatorCredentialsControlled` guard still yields no credentials.
    `CredentialContainmentTests` prove this structurally from the compiled IL, without invoking any resolver.

## Cleanup handoff
- **Prefixes:** the harness writes only under these prefixes in the manifest buckets:
  - `ws/<RUN_ID>/`
  - `rv27-control/<RUN_ID>/`
  - `exports/<RUN_ID>/`
  - `stop-probe/<RUN_ID>/`
- **Summary:** a `RUN-SUMMARY` evidence record lists the budget counters at the end of the run.
- **Cleanup:** runbook §9, by bucket and run tag. The harness never creates or deletes buckets, keys, roles or
  policies.

## Results (H-06)
- **Statuses:** Passed, Failed, Inconclusive, NotTested, Blocked, CharacterizedLimitation, DeniedCauseUnproven,
  and the aggregate-only **Incomplete**.
- **Three facts per case:** the subcheck outcome, the implementation completeness and the aggregate outcome.
  - A partial row whose implemented subchecks pass is **Incomplete**, never Passed.
  - A characterization establishes only rows whose canonical expectation is a recording; elsewhere it is
    Inconclusive.
- **Continuation:**
  - a decisive stop-rule case (RV-01, 26, 04.2, 05.2, 05.3, 31.1) must be Passed, or the run halts;
  - another mandatory case halts on Failed;
  - other rows are recorded.
- **When a negative case passes:** only if all of these hold:
  - its positive control passed in the same run;
  - the operation was attempted;
  - the status and code are in the case's explicit expectation table;
  - the required attribution holds;
  - the side effects (version counts) are unchanged.
- **Never security evidence:** transport, DNS, TLS, timeout, throttling and credential outcomes.
- **Expected codes are hypotheses** until observed on AWS.

## Evidence (H-10)
- **Format:** JSON lines of `EvidenceRecord`, a fixed set of typed safe fields.
- **Sanitization:** identifiers are validated; free text is sanitized before writing; provider codes are
  allowlisted.
- **Fakes:** results from fakes are `OfflineFakeOnly`. The writer refuses to label anything not from the real
  provider `VerifiedRemoteSynthetic` or `PartialRemoteSynthetic`.
- **Partial rows:** `VerifiedRemoteSynthetic` requires a complete, Passed case. A partial row never carries
  Passed; it carries `PartialRemoteSynthetic` with `missingSubchecks`.
- **Acceptance level:** every record is `acceptanceLevel: provider-native-only`, never application acceptance.
- **What evidence never contains:** grant URLs, signatures, tokens, `Authorization`, cookies, account ids, ARNs,
  raw provider messages or exception text.

## Stop (H-14)
- **What `StopController` does:** it cancels in-flight work, refuses non-probe requests and refuses new grants.
- **What it never does:** call AWS policy operations. Attaching `drtest-stop`, the stop SCP, revocation,
  compute and cleanup stay with the operator.
- **`StopProbe`:**
  - positive control at X-08;
  - 3 fresh grants re-minted every 5 minutes, used within 10 minutes, at most 3 attempts.
- **Verdicts:**
  - StopEffective only on 403 `AccessDenied` attributed to an identity-policy explicit deny or an SCP;
  - DeniedCauseUnproven otherwise;
  - StillAllowed if the probe succeeds;
  - Inconclusive for unrelated refusals and stale grants;
  - NoGrantAvailable if the process lost its grants.

## Limitations and blocked items
- **No remote run has happened.** The offline suite uses fakes, and `FakeS3World` models only a small subset of
  S3. Passing offline tests are **not** provider verification.
- **Adapters verified offline only:** the SDK adapters are verified against an in-memory synthetic control plane
  (`OfflineTests/FakeAws.cs`). Real provider behaviour is unverified.
- **Gaps, recorded per case in `ContractCaseRegistry`:**
  - the browser cases are implemented through the bridge; they need the operator CORS rule above and a separate
    remote-browser authorization;
  - RV-12 stays BLOCKED: a grant over plain HTTP would leak a session token (evidence §12);
  - the bucket-policy variants need operator-prepared policies;
  - RV-23b–e are not yet implemented (they depend on RV-23a, which is blocked).
  - 5 implemented cases are **partial**. Their missing parts are listed in the registry:
    - RV-04.6, RV-24c and RV-36.2a are not expressible with the approved SDK or HTTP stack without a custom
      signer;
    - RV-24e and RV-25.1 need operator-provisioned roles.
  - RV-01 and RV-07.3 are complete but operator-dependent.
  - RV-13.3 uses special grant lifetimes longer than the age bounds, for that case only.
- **Not here:** provisioning and setup tooling (including manifest-hash computation) is not part of this
  project. The harness never creates, modifies or deletes AWS resources.
