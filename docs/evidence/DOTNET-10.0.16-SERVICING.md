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
| Transitive Microsoft packages (`Microsoft.Extensions.*`, `Microsoft.EntityFrameworkCore.Abstractions` / `.Analyzers`, `Microsoft.AspNetCore.TestHost`, `System.Diagnostics.EventLog`) | 10.0.15 | 10.0.16 | taken by the lockfiles; 34 packages |
| `Npgsql`, `Npgsql.EntityFrameworkCore.PostgreSQL` | 10.0.4 | 10.0.4 | unchanged. The nuspec range `[10.0.15, 11.0.0)` for EF Core admits 10.0.16. The `[10.0.15, 11.0.0)` strings left in the lockfiles are that declared range, not resolutions |
| `System.Formats.Cbor` | 11.0.1 | 11.0.1 | unchanged (approved patched version) |
| `global.json` | 10.0.405 | 10.0.405 | unchanged |

**Lockfile review:**
- **Method:** a script compared every one of the 22 changed `packages.lock.json` files with its `a6373bb` version.
- **Packages:** 0 added, 0 removed, 41 changed (38 NuGet packages and 3 project entries whose dependency ranges moved).
- **Nature of each change:** a `10.0.15` → `10.0.16` substitution in `resolved`, `requested` or a dependency range, or the
  matching `contentHash`.
- **Not touched:** the other 52 lockfiles are unchanged; no other version moved.

## 3. Cloud setup correction (`scripts/cloud-setup.sh`)

**Before:** an installed SDK was accepted when it was any 10.x version (`grep '^10\.'`), and otherwise the latest
`--channel 10.0` SDK was installed. A 10.0.404-only image therefore passed setup and then failed SDK resolution under
`global.json`. A channel install could also land in a different feature band.

**After:**
- **Source of the requirement:** the script reads it from `global.json`. It finds the file through
  `DOCRELAY_GLOBAL_JSON`, then the git top level, then `./global.json`. No version is hard-coded in the script.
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
- **Method:** 13 tests run the real script in a sandbox whose `PATH` holds only fakes (`dotnet`, `curl`, `git`, `node`,
  `npm`) and the utilities the script needs. Nothing is downloaded.
- **Coverage:**
  - a compatible SDK already installed (higher patch; exact version; a previously provisioned `$HOME/.dotnet`);
  - only incompatible SDKs (older patch, another band, another major);
  - no SDK at all;
  - a failed install, a failed download, and an install that leaves no SDK;
  - the version taken from `global.json` (a 10.0.412 fixture);
  - the `disable` policy and an unsupported policy;
  - a missing `global.json`;
  - the repository's real `global.json`.
- **Negative controls:**

  | Control | Mutation | Result |
  |---|---|---|
  | NC-CS-0 | the original `main` script | 13 / 13 fail |
  | NC-CS-1 | feature band ignored (`k[:2]`) | 1 fails (`test_only_incompatible_sdks…`) |
  | NC-CS-2 | install with `--channel 10.0` instead of the `global.json` version | 4 fail |

  The fixed script was restored afterwards and passes 13 / 13.
- **Static check:** `shellcheck scripts/cloud-setup.sh` passes.

## 4. SDK and runtime evidence (local)

**Environment:** `DOTNET_ROOT=$HOME/.local/share/dotnet-10.0.405`, with the same directory first on `PATH`. SDK
**10.0.405**; runtimes `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` **10.0.16**.

Under that environment, each test apphost started directly prints **`64-bit .NET 10.0.16`**: UnitTests,
ArchitectureTests, IntegrationTests, Spikes.StorageRemote and Spikes.StorageScanner.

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
| Cloud-setup regression tests and negative controls | `python3 -m unittest scripts/tests/test_cloud_setup.py` | 13 / 13; NC-CS-0..2 killed |
| Script tests, hygiene, backlog, dependency plan | `unittest discover -s scripts/tests`, `check_repo_hygiene.py`, `backlog.py validate`, `check_dependency_plan.py` | script tests 212 / 212 OK; hygiene passed; backlog OK; dependency plan OK |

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

- `global.json` does not enforce the deployed runtime. The deployment requirement (runtime ≥ 10.0.16 or a later
  non-vulnerable servicing release, verified on the host) is recorded in the ADR-012 servicing note as a
  production-readiness gate item. There is no deployment today.
- The cloud-setup tests use fakes. No real download was exercised, by design.
- The D01-T04 concurrency defect is untouched.
