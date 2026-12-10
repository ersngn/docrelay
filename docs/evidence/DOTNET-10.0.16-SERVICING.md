# .NET 10.0.16 lockstep servicing (ADR-012 §4) and cloud-setup SDK provisioning

- **Work package:** owner-authorized servicing change ("Security Hotfix Closure, ADR-012 Lockstep Servicing and C01-T01
  Finalization", 2026-12-10). It is not a backlog story and gets no `progress.json` entry.
- **Branch:** `task/ADR-012-dotnet-10.0.16-servicing`, from main `a6373bb` (the merge of PR #48).
- **Risk:** MEDIUM. Dependency, toolchain and developer-setup change, no application code.
- **Purpose:** resolves the temporary §4 exception recorded by the CVE-2026-128145 hotfix
  (`docs/evidence/CVE-2026-128145.md`) and its review follow-up n2.

## 1. Baseline verified before branching

| Item | Verified |
|---|---|
| PR #48 | merged 2026-12-10 13:59 UTC as `a6373bb`; reviewed head `773b9d0`, identical to the merged head |
| `main` push CI on `a6373bb` | run 48562443918 **success** (backend scope: .NET job and hygiene green; frontend jobs skipped by change-aware policy; CI gate green) |
| `System.Formats.Cbor` | 11.0.1 |
| `global.json` | SDK 10.0.405, `rollForward: latestPatch` (runtime 10.0.16) |
| NuGet Audit | enabled: no `NuGetAudit`, `NoWarn`, `NU190x` or `auditSources` setting; `TreatWarningsAsErrors` true |

## 2. Version changes (all target versions verified on nuget.org before the change)

| Component | Before | After | Note |
|---|---|---|---|
| `Microsoft.AspNetCore.Mvc.Testing` | 10.0.15 | 10.0.16 | direct, test projects |
| `Microsoft.Extensions.Configuration.Abstractions` | 10.0.15 | 10.0.16 | |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | 10.0.15 | 10.0.16 | |
| `Microsoft.Extensions.Hosting` | 10.0.15 | 10.0.16 | |
| `Microsoft.EntityFrameworkCore` / `.Relational` / `.Design` | 10.0.15 | 10.0.16 | |
| `dotnet-ef` (`.config/dotnet-tools.json`) | 10.0.15 | 10.0.16 | `dotnet tool run dotnet-ef --version` prints 10.0.16 |
| Transitive Microsoft packages (`Microsoft.Extensions.*`, `Microsoft.EntityFrameworkCore.Abstractions` / `.Analyzers`, `Microsoft.AspNetCore.TestHost`, `System.Diagnostics.EventLog`) | 10.0.15 | 10.0.16 | taken by the lockfiles; 31 packages |
| `Npgsql`, `Npgsql.EntityFrameworkCore.PostgreSQL` | 10.0.4 | 10.0.4 | unchanged. The nuspec range `[10.0.15, 11.0.0)` for EF Core admits 10.0.16. The `[10.0.15, 11.0.0)` strings left in the lockfiles are that declared range, not resolutions |
| `System.Formats.Cbor` | 11.0.1 | 11.0.1 | unchanged (approved patched version) |
| `global.json` | 10.0.405 | 10.0.405 | unchanged |

**Lockfile review:**
- **Method:** a script compared every one of the 22 changed `packages.lock.json` files with its `a6373bb` version.
- **Packages:** 0 added, 0 removed, 41 changed. That is 38 NuGet packages (the 7 direct ones above plus 31 transitive)
  and 3 project entries (`docrelay.buildingblocks.infrastructure`, `docrelay.migrator`, `docrelay.worker`) whose
  dependency ranges moved.
- **Reviewer's R1:** `git diff --diff-algorithm=histogram a6373bb 634521c -- '*packages.lock.json'` leaves no changed line
  other than 10.0.15 → 10.0.16 and `contentHash`. The default diff algorithm also shows five `"dependencies": {` lines
  removed and five re-added. These are hunk-alignment pairs of the same key, not added or removed packages.
- **Nature of each change:** a `10.0.15` → `10.0.16` substitution in `resolved`, `requested` or a dependency range, or the
  matching `contentHash`.
- **Not touched:** the other 52 lockfiles are unchanged; no other version moved.

## 3. Cloud setup correction (`scripts/cloud-setup.sh`)

**Before:** an installed SDK was accepted when it was any 10.x version (`grep '^10\.'`), and otherwise the latest
`--channel 10.0` SDK was installed. A 10.0.404-only image therefore passed setup and then failed SDK resolution under
`global.json`. A channel install could also land in a different feature band.

**After:**
- **Source of the requirement:** the script reads it from `global.json`. No version is hard-coded in the script.
- **Finding `global.json`:**
  1. `DOCRELAY_GLOBAL_JSON`, if set. A missing file at that path fails.
  2. Otherwise the first of these directories that holds both `global.json` and `DocRelay.slnx`: the git top level,
     `$CLAUDE_PROJECT_DIR`, the working directory.
  3. Otherwise a bounded search for exactly one such checkout: depth ≤ 4, hidden directories and `node_modules` skipped,
     under `$HOME`, `/home`, `/workspace` and `/root` (the roots can be overridden with `DOCRELAY_SEARCH_ROOTS`).
  4. No match, or several matches, fails clearly.

  Why a search is needed: the official Claude Code cloud documentation states that the repository is cloned before the
  setup script runs. It does not state the script's working directory, and it states that the environment's variables
  are not set while the script runs. An override must therefore be written into the pasted script itself
  (`README_SETUP.md`).
- **Acceptance:** an installed SDK counts only if it satisfies the `rollForward` policy:
  - `patch` and `latestPatch`: same major.minor and feature band, with a patch at or above the required one;
  - `disable`: the exact version.

  Any other policy fails clearly, before anything is downloaded.
- **Where it looks:** the `dotnet` on `PATH`, then `$HOME/.dotnet`.
- **Provisioning:** when nothing compatible is found, the script installs **exactly** the `global.json` version
  (`dotnet-install.sh --version <version>`) into `$HOME/.dotnet`, then verifies it again.
- **Failure:** a failed download, a failed install, or an install that still leaves no compatible SDK each exits 1 with a
  clear message.
- **Runtime hint:** the script prints the `DOTNET_ROOT` and `PATH` to use (a symlinked `dotnet` is resolved to its real
  path) and lists the runtimes.
- **Unchanged:** the tool, Node, Python and Docker checks.

**Tests (`scripts/tests/test_cloud_setup.py`):**
- **Method:** 20 tests run the real script in a sandbox whose `PATH` holds only fakes (`dotnet`, `curl`, `git`, `node`,
  `npm`) and the utilities the script needs. Nothing is downloaded.
- **Coverage:**
  - a compatible SDK already installed (higher patch; exact version; a previously provisioned `$HOME/.dotnet`);
  - only incompatible SDKs (older patch, another band, another major);
  - no SDK at all;
  - a failed install, a failed download, and an install that leaves no SDK;
  - the version taken from `global.json` (a 10.0.412 fixture);
  - the `disable` policy and an unsupported policy;
  - the `patch` policy;
  - a missing explicit `global.json`;
  - discovery through the git top level, `CLAUDE_PROJECT_DIR`, the working directory and the bounded search. A
    `global.json` without `DocRelay.slnx` is ignored, and both several clones and no clone fail clearly. The search is
    confined to the sandbox;
  - the repository's real `global.json`.
- **Negative controls:**

  | Control | Mutation | Result |
  |---|---|---|
  | NC-CS-0 | the original `main` script, run against the first 13 tests | 13 / 13 fail. This is weak evidence: the tests assert the new messages, and the sandbox has no `grep`, which the old script used |
  | NC-CS-1 | feature band ignored (`k[:2]`) | 1 of 20 fails (`test_only_incompatible_sdks…`) |
  | NC-CS-2 | install with `--channel 10.0` instead of the `global.json` version | 4 of 20 fail |
  | NC-CS-3 | search accepts a `global.json` without `DocRelay.slnx` | 2 of 20 fail |
  | NC-CS-4 | `CLAUDE_PROJECT_DIR` not consulted | 1 of 20 fails |

  The fixed script was restored afterwards: byte-identical, 20 / 20 pass. NC-CS-1 to NC-CS-4 are the meaningful
  controls.
- **Static check:** `shellcheck scripts/cloud-setup.sh` passes.

## 4. SDK and runtime evidence (local)

**Environment:** `DOTNET_ROOT=$HOME/.local/share/dotnet-10.0.405`, with the same directory first on `PATH`. SDK
**10.0.405**; runtimes `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` **10.0.16**.

Under that environment, each test apphost started directly prints **`64-bit .NET 10.0.16`**: UnitTests,
ArchitectureTests, IntegrationTests, Spikes.StorageRemote and Spikes.StorageScanner.

**How the runtime is chosen.** I measured this locally for the reviewer's R2, with `DOTNET_ROOT` unset, SDK 10.0.405
first on `PATH`, and the machine-wide install still on 10.0.15:
- `dotnet run` of a throwaway console app: **10.0.16**;
- `dotnet <app>.dll`: **10.0.16**;
- `dotnet test` of ArchitectureTests (test platform diagnostic log, "Runtime information: osx-arm64 - .NET 10.0.16"):
  **10.0.16**;
- the same app's apphost started directly: **10.0.15**.

So a program started through `dotnet` uses that `dotnet`'s own root. A directly started apphost follows
`DOTNET_ROOT_<ARCH>`, then `DOTNET_ROOT`, then the registered `/etc/dotnet/install_location_arm64`
(`/usr/local/share/dotnet`), then the default location. This also suggests that the first CVE hotfix run (`dotnet test`,
`DOTNET_ROOT` unset) used 10.0.16, but that run kept no runtime log, so it stays "not proven".

**Control:** the same UnitTests apphost with `DOTNET_ROOT` unset prints `64-bit .NET 10.0.15`. That is the machine-wide
install, which shows why the pin is required (§6).

## 5. Verification (NuGet Audit enabled throughout; no suppression, exclusion or CI change)

| Check | Command | Result |
|---|---|---|
| Lockfile regeneration | `dotnet restore DocRelay.slnx --force-evaluate` | exit 0, 0 NU1xxx |
| Clean locked restore | `CI=true dotnet restore DocRelay.slnx --locked-mode --force` | exit 0, **0 NU19xx** |
| Vulnerability audit, transitive included | `dotnet list DocRelay.slnx package --vulnerable --include-transitive` | **74 / 74 projects: no vulnerable packages** |
| Clean Release build, warnings as errors | `CI=true dotnet build DocRelay.slnx -c Release --no-restore --no-incremental` | **0 warnings, 0 errors** |
| EF tooling and model compatibility | `dotnet tool run dotnet-ef migrations has-pending-model-changes --context <each> --startup-project src/Hosts/DocRelay.Migrator -c Release --no-build` | **13 / 13 DbContexts: "No changes have been made to the model since the last migration."** No migration or snapshot file changed |
| Full backend suite on runtime 10.0.16 (includes the migration, catalog and D01 storage tests on PostgreSQL 17.8) | `CI=true dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait "Category=RemoteAws"` | **2,426 / 2,426 passed**, 0 failed, 0 skipped. No D01 run-claim failure |
| Cloud-setup regression tests and negative controls | `python3 -m unittest scripts/tests/test_cloud_setup.py` | 20 / 20; NC-CS-1..4 killed (NC-CS-0 weak, §3) |
| Script tests, hygiene, backlog, dependency plan | `unittest discover -s scripts/tests`, `check_repo_hygiene.py`, `backlog.py validate`, `check_dependency_plan.py` | script tests 219 / 219 OK (after the review fixes); hygiene passed; backlog OK; dependency plan OK |

## 6. Owner instructions: updating the remaining 10.0.15 installs (not done by Claude)

Two installs on the development machine still provide runtime 10.0.15. Neither was changed: one needs administrator
rights, and both serve other worktrees.

1. **Machine-wide `/usr/local/share/dotnet`.** It is used whenever `DOTNET_ROOT` is unset. Install the official .NET
   **10.0.16** runtime, or SDK 10.0.405 (which includes it), from Microsoft's .NET 10 download page, using the macOS arm64
   installer package. Microsoft's installer adds the new version beside the existing ones. Then check:
   `/usr/local/share/dotnet/dotnet --list-runtimes` should list `Microsoft.NETCore.App 10.0.16` and
   `Microsoft.AspNetCore.App 10.0.16`. Removing 10.0.15 afterwards is optional: apphosts roll forward to the highest
   patch, 10.0.16. Remove it only when nothing else needs that exact version, using Microsoft's documented uninstall
   procedure.
2. **User-local `~/.local/share/dotnet-10.0.404`.** Worktrees on commits before PR #48 pin SDK 10.0.404 and use it.
   Either keep it for those worktrees, setting `DOTNET_ROOT` to `~/.local/share/dotnet-10.0.405` whenever running
   current `main` code, or remove the directory once no worktree needs 10.0.404. It is a self-contained folder with no
   other registration.
3. **After either change:** run the banner check in `LOCAL_ENVIRONMENT.md` (Prerequisites, "Runtime selection").

## 7. Remaining limitations

- `global.json` does not enforce the deployed runtime. The deployment requirement (runtime ≥ 10.0.16, or a later
  non-vulnerable servicing release, verified on the host) is recorded in the ADR-012 servicing note and tracked in the
  production-readiness requirements of `P1_FOUNDATION_REMEDIATION_PLAN.md`. There is no deployment today.
- The cloud-setup tests use fakes. No real download was exercised, by design.
- The cloud setup's working directory is not documented, so the discovery chain above covers it. No real cloud
  environment was run. If the clone is not found, setup fails clearly, and per the documentation a session with a
  failing setup script does not start; fix it with `DOCRELAY_GLOBAL_JSON` in the pasted script.
- Remaining reviewer nits, not changed:
  - n3: under `patch` the log names the highest compatible SDK, while the SDK resolver prefers an exact match. This
    affects the message only.
  - n4: behind a `dotnet` wrapper or shim, the printed `DOTNET_ROOT` hint can point at the wrapper's directory.
- Search limits, from the confirmation round's N3 (the search runs only when none of the earlier discovery steps finds
  the clone):
  - On a large macOS `$HOME` it can take seconds, and it may trigger privacy prompts.
  - `DOCRELAY_SEARCH_ROOTS` is space-separated, so paths with spaces are not supported.
  - A whitespace-only value fails closed under bash 3.2.
  - A root given with a trailing slash is pruned one level early.
- The D01-T04 concurrency defect is untouched.

## 8. Security review

**Reviewer:** independent `security-reviewer`, on 634521c.

**Verdict:** no Blocker, no Major, 3 Minor, 7 Nit.

**Dispositions:**
- **m1 (runtime-selection wording stronger than the evidence):** reworded in `LOCAL_ENVIRONMENT.md` and ADR-012 using
  the R2 measurements in §4, including the precedence of `DOTNET_ROOT_<ARCH>`.
- **m2 (deployment minimum not in a tracked list):** added to the production-readiness requirements in
  `P1_FOUNDATION_REMEDIATION_PLAN.md`, with container and self-contained publishing included.
- **m3 (untested discovery, cloud working directory):** discovery reworked and tested (§3). R3 was answered from the
  official cloud-environment documentation (§3).
- **n1:** ASCII `[0-9]` instead of `\d`.
- **n2:** `curl --proto '=https' --proto-redir '=https' --tlsv1.2`.
- **n3:** `patch` test added.
- **n5:** NC-CS-0 marked as weak evidence.
- **n6:** package counts reconciled.
- **n7:** ADR-012 §4 now points to the servicing notes. `MANIFEST_v0.4.json` is an unenforced initialization baseline:
  27 of its 81 hashes were already stale before this change, so it was left unchanged.
- **n4:** recorded (§7), not changed.
- **R1:** confirmed (§2). **R2:** measured (§4).

**Confirmation round on e186a13:**
- m1–m3 and the nits: resolved, or recorded with an accepted disposition.
- No new Blocker, Major or Minor.
- New nits: N1 (the ADR deployment sentence moved to its own paragraph) and N2 (§7 now names the tracked list), both
  fixed; N3 recorded in §7.
