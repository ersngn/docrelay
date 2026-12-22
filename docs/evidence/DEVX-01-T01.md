# DEVX-01-T01 — Read-only local development environment Doctor

**Status: implemented and merged (PR #105, merge commit `6d2fb1f`). This is a work package: it has no `progress.json`
entry, and this file is its record.**
- **Where to look:** completed T01 work is in sections 1–5, 7 and 8; open findings are in section 6; requirements for the
  future DEVX-01-T02 are in section 9. Nothing in section 9 is implemented.
- **Authorization:** owner-authorized work package (owner instruction, 2026-12-22). `progress.json`,
  `amendment_progress.json` and the execution plan are unchanged.
- **Order:** the selector reports `NEXT N01`. The owner scheduled DEVX-01-T01 and DEVX-01-T02 before N01 and deferred
  DEVX-01-T03. This overrides plan order only.
- **Risk level:** MEDIUM, with a security review (owner decision): it looks at certificate and secret state.

## 1. Preflight
- **Main:** `origin/main` = `6ff6a71c4459b3c2c700e635d1c8f98cb840b678` (PR #104, the U01 completion record). Its push CI
  run 51031639891 succeeded. U01 is recorded with `mergedCommit` `4784af8`.
- **Open PRs:** Dependabot only (#31, #35, #64–#67). No DEVX branch existed.
- **Branch:** `task/DEVX-01-T01-doctor`, in its own worktree.
- **ADRs:** none changes. ADR-014 and ADR-015 (the TLS edge, `PortalOrigin`) concern DEVX-01-T02.

## 2. Plan
- **Scope:** `pnpm dev:doctor` in the private package `packages/dev-env`; Node.js built-ins only; documentation.
- **Non-goals:** starting, stopping or fixing anything (T02), .NET hot reload (T03), CI, product code, schemas, contracts.
- **Acceptance criteria:** the owner's instruction, sections 3–6. Section 5 below maps them to proof.

## 3. Design decisions

| Decision | Reason |
|---|---|
| One module (`src/run.mjs`) starts programs, and only exact command lines on an allowlist | "Read-only" is enforced in one place and testable |
| Children get a short list of variables and no error output is passed on | Unrelated secrets are not inherited; endpoints and paths do not leak through messages |
| The Docker endpoint is read first; only a `unix://` socket is contacted, and later commands are pinned to it | A remote engine is never contacted, also when the context changes during the run |
| On macOS the certificate is checked with `/usr/bin/security`, not with `dotnet dev-certs` | See the finding below |
| On Linux the certificate tool is started from the SDK folder, not as `dotnet dev-certs` | The SDK command's first run may create a certificate |
| "Unknown" is its own state; it never counts as "absent" | Otherwise a stopped Docker would look like a clean first-time setup |
| `pnpm --version` runs with downloads disabled | A Corepack shim or pnpm itself could otherwise install a version |

**Finding during design:** `dotnet dev-certs https --check --trust` and `--check-trust-machine-readable` (SDK 10.0.404,
macOS) left a `<random>.keychain` file in `$TMPDIR` on each run: .NET loads the certificate with its private key into a
temporary keychain. That contradicts "never export private keys during read-only checks". The Doctor does not use them on
macOS. T02's design must consider this for its own checks.

**Saved-state layout.** The Doctor needs to know what to look for, so `src/state.mjs` defines a provisional layout: a
manifest without secrets that names the entries, the phase and the volume with its creation time. T02 creates the state;
its HIGH-risk design may change this layout, and then changes the Doctor with it.

## 4. Verification
Local: macOS arm64, Node.js 26.13.1, pnpm 9.15.9, Docker 29.3.1.

| Check | Result |
|---|---|
| Tests first | the test files were written before `src/`; all failed on the missing modules |
| `node --test` in `packages/dev-env` | 54 passed, 0 failed, 0 skipped |
| `pnpm verify` (lint, typecheck, build, tests; all packages) | exit 0 locally at `64f2e54`; at the final head it ran in CI |
| Script unit tests (`scripts/tests`) with the package tracked by Git | 305 passed locally before `906528b` was committed, and in CI runs #425 and #427 |
| Negative controls: single-line faults in the checks, guards and redaction | first set of 15: 13 caught at once, the other 2 led to stronger tests; after the reviews 12 more. All 27 caught |
| Linux certificate tool in a disposable offline container (`aspnet:10.0.16-noble`, the tool of SDK 10.0.404) | without a certificate it reports `[]` and creates none; with a synthetic one it reports the fields the Doctor reads. No file left behind; only the timestamp of `/tmp` changed |
| pnpm 12.26.0 `--version` in a folder that pins 9.15.9 | without the guards it installs a pnpm into the home directory; with the Doctor's guards nothing is written |
| Machine state before and after a real run (containers, volumes, networks, Docker context, keychain list and files, temporary keychains, `~/.docrelay`, `~/.dotnet`, `~/.aspnet`, Node/.NET/Docker processes, Git status) | identical |
| `DOCKER_HOST` set to a remote address with credentials | FAIL, not contacted, address not printed |
| Duration | about 0.2 s |

**Actual output on the owner's machine** (`pnpm -s dev:doctor`, exit code 1; missing prerequisites are the expected
outcome here, not an implementation failure):
```
DocRelay development environment doctor (read-only)

PASS  Node.js            26.13.1 (requires 26.13.1 or later)
PASS  pnpm               9.15.9
FAIL  .NET SDK           no compatible SDK (global.json: 10.0.405, rollForward latestPatch); found 10.0.404, 10.0.201, 8.0.419
      Fix: Install .NET SDK 10.0.405 from https://dotnet.microsoft.com/download and make sure "dotnet" on PATH finds it.
PASS  Dependencies       installed and matching pnpm-lock.yaml
PASS  Configuration      required repository files are present
PASS  Docker context     local socket
PASS  Docker Engine      29.3.1
PASS  Docker Compose     5.1.1
PASS  Docker resources   no conflicts
PASS  Ports              free: 3443, 3401, 5480, 55470, 11470, 18470
FAIL  HTTPS certificate  valid until 2027-03-31, but not trusted on this computer
      Fix: Run this once yourself: dotnet dev-certs https --trust (creates the certificate if there is none; the Doctor never changes certificates).
PASS  Saved local state  none, and no database volume: ready for a first-time setup

Environment: first-time setup
Result: NOT READY (2 blocking issues, 0 warnings)
Blocking: .NET SDK, HTTPS certificate
```

**Not verified:**
- a real **trusted** certificate, on macOS or Linux: certificate trust may not be changed here. The trusted result is
  proven with synthetic certificates and tool answers only;
- a complete Doctor run on Linux: the Linux CI job runs the package's tests, including one start of the real command;
- backend tests locally: the pinned SDK 10.0.405 is not installed; CI runs them.

## 5. Acceptance criteria

| Criterion | Proof |
|---|---|
| All listed diagnostics | `toolchain`, `docker`, `ports`, `certificate`, `state` and `workspace` tests; the real run above. Exception: the Compose and database bootstrap files are not checked (sections 8 and 9) |
| Versions from canonical files | `requirements come from the canonical repository files` |
| First-time setup versus damaged environment | `state.test.mjs` |
| PASS/WARN/FAIL, remediation, summary, blocking issues, exit codes | `doctor.test.mjs` |
| Read-only | allowlist, import and snapshot tests in `doctor.test.mjs`; the before/after comparison |
| No remote Docker engine or database | `a remote endpoint fails before any engine is contacted`; the Doctor has no database access |
| No sensitive output | redaction, manifest, variable and `.env` tests |
| macOS and Linux | platform-specific certificate tests; local macOS run; Linux CI |

## 6. Remaining findings and known limits
**Open minor findings (not fixed in T01):**
- **Empty state directory:** an empty `~/.docrelay/dev/default` that other users can read passes as a first-time setup.
  Its permissions are checked only once it has content. No secret exists at that point.
- **Parent directories:** for `~/.docrelay` and `~/.docrelay/dev` the Doctor checks that they are not links and that other
  users cannot change them, but not who owns them. The owner of the state directory itself and of its entries is checked.
- **pnpm download guards:** tested with pnpm 12.26.0 only; pnpm 10 and 11 were not run.
- **Portal accessibility failure:** `mfa.spec.ts` M1 tr failed once, in run 51039695221, with a colour-contrast finding. It
  passed in the next two runs, #425 and #427, without any Portal change. The root cause is **not proven**. If it recurs,
  investigate it separately; this work package does not change Portal tests.

**Known limits:**
- A local socket that someone forwards to a remote engine looks local.
- Port 55470 is inside the range that macOS and Linux use for outgoing connections, so another program can occasionally
  hold it. The Doctor then reports it; T02 should expect it.
- The Doctor checks the `dotnet` on `PATH` only.
- `pnpm dev:doctor` itself: pnpm 10 and later may install the pinned pnpm before the Doctor starts (documented).

## 7. Reviews
Round 1, base `6ff6a71`, head `c82ebab`: `code-reviewer` (Sonnet) and `security-reviewer` (session model). No Blocker.

| Finding | Severity | Resolution |
|---|---|---|
| The macOS path from keychain answers to the trust decision had no test | Major (code) | Confirmed by a fault that no test caught. Fixed: synthetic public certificates drive the whole path |
| A volume that Docker lists but cannot describe, without saved secrets, ended as `READY` with a warning | Major (security) | Confirmed. Fixed: it stays "present", the failed query is a FAIL, and the state is `damaged` |
| `pnpm --version` may install another version | Minor (both) | The guard already worked with pnpm 12.26.0; names for newer versions and a closed registry added |
| Certificates from .NET 8 would pass although .NET 10 rejects them | Minor (security) | Confirmed in the ASP.NET Core sources (minimum 4, .NET 8 writes 2). Fixed |
| Own containers published on all interfaces passed | Minor (security) | Fixed: FAIL |
| Hidden files counted as keys | Minor (security) | Fixed; the exact file list is for T02 |
| Advice for a foreign volume mentioned removing | Minor (security) | Fixed: "Do not delete them" |
| On macOS the Doctor recommended the check command that leaves key material behind | Minor (security) | Fixed |
| `Admission__*`, `Kestrel__*` and `*_PORTS` variables not reported | Minor (both) | Fixed |
| A switched Docker context looks like a damaged environment | Minor (code) | Remediation and documentation name the context first |
| "Never reads the key" was too broad for Linux | Minor (code) | Wording narrowed; behaviour verified in a container |
| `CreatedAt` as volume identity | Minor (security) | Deferred: mandatory for T02 (section 9) |
| Nits: `PATH` with `node_modules/.bin`, writable parent directories, invisible characters, import guard, `.DS_Store` | Nit | Fixed. URL passwords containing `@` or `/` are only partly redacted; no check prints URLs |

Round 2, head `ac5d041`, same reviewers: **no open Blocker or Major**; both Majors confirmed closed.

| Finding | Severity | Resolution |
|---|---|---|
| Permission problems got advice about Docker contexts and backups | Minor (security) | Fixed: own message naming the path, with `chmod` |
| A linked `~/.docrelay` got a misleading message | Nit (both) | Fixed: named as a link |
| An empty answer for the volume counted as described | Nit (security) | Fixed: FAIL |
| Certificate version not used on Linux; two pnpm guards not asserted | Nit | Fixed |

**What the independent reviews cover.** The reviewers saw the change up to `ac5d041`. Two later commits are in the merged
result without another independent review; the tests, CI and the main session's final diff review checked them:

| Commit | Content | Independent review |
|---|---|---|
| `c82ebab` | the Doctor | round 1 |
| `ac5d041` | round 1 fixes | round 2 |
| `64f2e54` | round 2 fixes (table above) | none |
| `906528b` | paths removed for the CI scope guard; Compose files compared with the checkout folder (section 8) | none |

The security reviewer also asked for a run on the owner's machine to exercise the version check on a real certificate:
the line is unchanged ("valid until 2027-03-31, but not trusted on this computer").

**For the owner to accept:** with pnpm 10 or later, `pnpm dev:doctor` may let pnpm install the pinned version before the
Doctor starts. `node packages/dev-env/src/cli.mjs` avoids this.

## 8. CI
- **Run 51039695221 (head `64f2e54`): two failures.**
  - **Repository hygiene, script unit tests: caused by this change.** `test_ci_scope` requires that an `infra/` or `docs/`
    path named in frontend code selects the frontend scope or is a reviewed exception. The local run before the commit
    had passed only because the test reads tracked files and the package was not tracked yet.
    Resolution without touching the classifier or its exceptions: the Doctor no longer names such paths. It compares
    Compose files with the checkout folder instead (which also handles several Compose files), and it no longer checks
    that `infra/docker/compose.yaml` and `infra/db/bootstrap-roles.sql` exist. T02 uses those files and must decide
    their CI classification in its design.
  - **Portal end-to-end, `mfa.spec.ts` M1 tr: not caused by this change.** One axe colour-contrast finding on a button in
    the recovery-codes dialog; the other 72 tests passed. This branch changes nothing under `apps/`, `packages/ui`,
    `src/` or `tests/`. Likely cause, not proven: axe measured the button during its colour transition.
- **Validation gap behind the first failure:** some repository checks, among them `test_ci_scope` and the hygiene guard,
  read only files that Git tracks. New files must be added to the index before these checks count as evidence.

**Final result:**

| Step | Commit | CI |
|---|---|---|
| Final PR head | `906528bfa27923dfeace205f3d820b7ced98307a` | run #425 (51044422644): success, including the CI gate |
| Merge to main (PR #105, 2026-12-22) | `6d2fb1fdb046694168d99866fc844c6c09e6b294` | push run #427 (51047252688): success, including the CI gate |

In both runs 305 script tests, 54 Doctor tests and 73 Portal end-to-end tests passed. The OpenAPI comparison was skipped,
because the contract did not change. The merge commit's content equals the PR head's.

## 9. Mandatory requirements for DEVX-01-T02
Owner directive, 2026-12-22. **None of this is implemented.** The HIGH-risk T02 design must address every item before the
architecture review and the owner's design approval.

1. **Prerequisite files.** Check again that the Compose file and the database role bootstrap script exist, in a way that
   satisfies the CI scope guard without weakening CI safeguards (section 8).
2. **Volume identity.** Identify the database volume by something stable, for example a random label that is also in the
   manifest. Docker's `CreatedAt`, used today, may change when Docker's data is migrated or restored; a healthy
   environment would then be reported as `damaged` (it fails safe).
3. **Certificate trust.** Do not rely on Doctor exit code 0 alone. Partial or undetermined trust is a `WARN`, and warnings
   exit with 0. The start must establish for itself that the certificate is trusted, and there is no HTTP fallback.
4. **Private key.** State explicitly how a key export works: file permissions, lifecycle, cleanup and protection against
   disclosure. Include the temporary keychain files that `dotnet dev-certs` can leave in `$TMPDIR` on macOS (section 3).
5. **Existing environments.** Preserve all existing manual development environments: their containers, volumes,
   credentials and processes.
6. **State directory.** Establish safe permissions and ownership of the state directory and its parents before writing
   anything sensitive. This includes the first two open findings in section 6.
7. **Own processes.** Distinguish processes started by the orchestrator from unrelated port conflicts. Today the Doctor
   would report T02's own Portal, Marketing and API as conflicts.

From the T01 reviews, also for the design: record the expected key files per directory, because the Doctor only sees that
a key directory is not empty.
