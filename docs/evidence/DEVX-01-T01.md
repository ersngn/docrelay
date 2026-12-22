# DEVX-01-T01 — Read-only local development environment Doctor

**Status: implementation evidence for a PR awaiting owner review. Not a completion record.**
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
| `node --test` in `packages/dev-env` | 47 passed, 0 failed, 0 skipped |
| `pnpm verify` (lint, typecheck, build, tests; all packages) | exit 0 |
| Negative controls: 15 single-line faults in the checks, guards and redaction | 13 caught at first; the other 2 led to stronger tests; all 15 now caught |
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
- the trusted and the Linux certificate paths with a real certificate: they are proven with synthetic tool output only,
  because certificate trust may not be changed and no .NET 10 SDK for Linux was at hand;
- a complete Doctor run on Linux: the Linux CI job runs the package's tests;
- backend tests locally: the pinned SDK 10.0.405 is not installed; CI runs them.

## 5. Acceptance criteria

| Criterion | Proof |
|---|---|
| All listed diagnostics | `toolchain`, `docker`, `ports`, `certificate`, `state` and `workspace` tests; the real run above |
| Versions from canonical files | `requirements come from the canonical repository files` |
| First-time setup versus damaged environment | `state.test.mjs` |
| PASS/WARN/FAIL, remediation, summary, blocking issues, exit codes | `doctor.test.mjs` |
| Read-only | allowlist, import and snapshot tests in `doctor.test.mjs`; the before/after comparison |
| No remote Docker engine or database | `a remote endpoint fails before any engine is contacted`; the Doctor has no database access |
| No sensitive output | redaction, manifest, variable and `.env` tests |
| macOS and Linux | platform-specific certificate tests; local macOS run; Linux CI |

## 6. Known limits
- A local socket that someone forwards to a remote engine looks local.
- Port 55470 is inside the range that macOS and Linux use for outgoing connections, so another program can occasionally
  hold it. The Doctor then reports it; T02 should expect it.
- The Doctor checks the `dotnet` on `PATH` only.

## 7. Reviews
Pending.

## 8. CI
Pending.
