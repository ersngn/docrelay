# ADR-012 — F01 foundation: toolchain pins, test stack and frontend layout

- **Status:** Accepted, with the owner's conditions below (2026-11-28). It supersedes SAD v0.1 §04
  where the two conflict; SAD §04, §14 and §17 are amended accordingly.
- **Date:** proposed 2026-11-28; accepted 2026-11-28
- **Owner:** product/engineering owner. Accepted on review of PR #1 "subject to the following changes";
  every condition is implemented in this PR (see the implementation note).
- **Story:** F01 — Solution ve CI temeli
- **Impacted specs:** SAD §02, §04, §14, §17, §18 (D-01, D-02, D-08); API Specification §1.1;
  MARKETING_PRD §Architecture; FIRST_DAY_START §0/§4
- **Amended by ADR-019 (accepted 2026-12-20):** decision 2's "The module graph must be acyclic" admits only a
  component registered under ADR-019 §2.2; the project-reference and compiled assembly-reference graphs stay acyclic
  (ADR-019 §2.1). Effective since the enforcement was merged (ADR019-T01, PR #113, 2026-12-25). No component is
  registered, so every module cycle still fails.

## Context
F01 must establish an exact SDK pin, package manager, lockfiles, build/test scripts and CI (CLAUDE.md
"Build/test bootstrap"). CLAUDE.md also says not to pick new dependencies silently. While scaffolding
F01, the items below needed a choice or showed a gap between documents.

## Decisions

### 1. Separate frontend applications (accepted)
SAD v0.1 §04 showed a single Next.js project at `src/Web/`. The v0.4 documents require that the
**public site and the authenticated portal are separate deployable apps that share only UI/tokens**
(CLAUDE.md, `docs/marketing/MARKETING_PRD.md` §16–17, `.claude/rules/marketing.md`).

```
apps/portal/              # business + recipient (+ platform until a separate ops origin is decided)
apps/marketing/           # public site; never calls tenant APIs; placeholder until MKT-01
packages/design-tokens/   # copies of docs/design tokens, drift-checked by tests
```
The .NET backend stays under `src/`. SAD §04 is amended.

### 2. BuildingBlocks.Endpoints and dependency boundaries (accepted)
A fourth building block, `src/BuildingBlocks/Endpoints` (`IEndpointModule`), holds HTTP-only route
registration. The boundaries are documented in SAD §04 and enforced by `tests/DocRelay.ArchitectureTests`:
- `Domain` → SharedKernel only. No packages, framework references or raw `<Reference>` items.
- `Contracts` → **nothing** (plain DTOs/events). Relaxing this to SharedKernel, for example for an
  event-envelope type, requires an amendment to this ADR.
- `Application` → own Domain and Contracts, BuildingBlocks.Application, and other modules' Contracts.
  No ASP.NET Core, EF Core, Npgsql, FluentValidation or MediatR. Package IDs are matched case-insensitively.
- `Infrastructure` → own Application/Domain/Contracts, BuildingBlocks.Infrastructure/Application,
  SharedKernel, and other modules' Contracts. Never BuildingBlocks.Endpoints.
- `Endpoints` → own Application/Contracts, BuildingBlocks.Endpoints/Application, SharedKernel.
  **Never** BuildingBlocks.Infrastructure, its own Domain/Infrastructure, or any other module.
- `BuildingBlocks.Endpoints` → SharedKernel, BuildingBlocks.Application and the ASP.NET Core shared
  framework. Never BuildingBlocks.Infrastructure.
- `BuildingBlocks.Infrastructure` → SharedKernel, BuildingBlocks.Application and reviewed packages
  (`Microsoft.Extensions.{DependencyInjection,Configuration}.Abstractions`). No ASP.NET Core.
- Hosts reference only module Infrastructure/Endpoints and building blocks, never another host.
- The module graph must be acyclic, except a module-level component registered under ADR-019 §2.2 (amended by
  ADR-019, accepted 2026-12-20; effective since ADR019-T01 was merged on 2026-12-25; no component is registered). The
  project-reference and compiled assembly-reference graphs stay acyclic (ADR-019 §2.1).
- Rules are checked twice: on csproj references, with nested `Directory.Build.*` files and
  `GlobalPackageReference` banned, and on **compiled** assembly references, which catches transitive leaks.

### 3. Test stack (accepted)
| Package | Licence | Purpose |
|---|---|---|
| `xunit.v3` 4.0.3 | Apache-2.0 | .NET unit, architecture and integration tests |
| Microsoft.Testing.Platform (`global.json` `test.runner`) | MIT (part of the SDK/xUnit tooling) | `dotnet test --solution DocRelay.slnx` |
| `Microsoft.AspNetCore.Mvc.Testing` 10.0.15 | MIT | In-process API host tests |
| Node built-in `node:test` | Node.js | Token drift and post-build app checks |

Architecture tests stay **in-repo** (no NetArchTest/ArchUnitNET).

### 4. Toolchain pins (accepted; upgraded per the owner's conditions)
| Item | Pin | Basis |
|---|---|---|
| .NET SDK | **`10.0.404`** (`global.json`, `rollForward: latestPatch`) | Latest .NET 10 SDK in Microsoft's release metadata; ships runtime **10.0.15**, a security release published 2026-11-10. .NET 10 is LTS and in its active support phase. |
| Microsoft packages | **`10.0.15`**: Mvc.Testing, Extensions.Hosting, Extensions.DependencyInjection.Abstractions, Extensions.Configuration.Abstractions | Kept in lockstep with the SDK runtime in `Directory.Packages.props`. Lockfiles regenerated. `dotnet list package --vulnerable --include-transitive` reports no vulnerable packages in 69 projects. |
| Node.js | **`26.13.1`** (`.nvmrc`, `engines >=26.13.1`); `@types/node` 26.6.11 | Node 26 is LTS ("Lithium") and 26.13.1 is a security release (2026-11-10). It was validated before the pin changed: a fresh `pnpm install --frozen-lockfile` and `pnpm verify` passed with no warnings, and Next.js 16.4.6 requires `node >=20.9.0`. |
| pnpm | `9.15.9` (`packageManager`) | Unchanged; works on Node 26. Lockfile `pnpm-lock.yaml`, CI `--frozen-lockfile`. |
| Next.js / React | `16.4.6` / `19.3.1` | Unchanged |
| TypeScript | `6.0.3` | TS 7 (native compiler) deferred until Next.js tooling support is confirmed |
| Tailwind CSS / ESLint | `4.3.5` / `9.39.5` + `eslint-config-next 16.4.6` | ESLint 10 deferred |
| PostgreSQL (local) | `postgres:17.8-alpine` | SAD §02 allows 17 or 18; the final version follows D-01 |

**Servicing policy** (the versions in the tables above are the F01 baseline; later servicing is recorded in the
"Servicing note" sections below): on every .NET 10 servicing release, bump `global.json`, every Microsoft
`10.0.x` package in `Directory.Packages.props` and the lockfiles together in one PR. Bump `.nvmrc`
and `engines` with Node 26 security releases. Dependabot raises NuGet, npm and Actions updates;
it does not update `global.json` or `.nvmrc`.

### 5. Health endpoint is infrastructure, not business contract (accepted)
`GET /health/live` (liveness, no dependency checks) is an infrastructure probe outside the versioned
`/api/v1` business API. It is not listed in `openapi.yaml`, carries no compatibility guarantee, and
is not routed through the public edge. This is documented in API Specification §1.1 and SAD §14.
Readiness arrives with F02. All API responses default to `Cache-Control: no-store`. F03 owns the
ProblemDetails, CSRF, ETag and idempotency pipeline.

### 6. Object-storage emulator deferred to D-02 (accepted)
No S3-compatible provider or emulator is introduced. The choice belongs to open decision D-02 and
spike D01. Evaluation criteria are in `docs/development/LOCAL_ENVIRONMENT.md`.

### 7. Secret and test-data guard
`scripts/check_repo_hygiene.py` runs in CI, with case-insensitive path matching. It blocks:
- key, `secrets/` and dump paths;
- env files other than `*.example`;
- private-key, provider-token and literal connection-string passwords;
- unscannable files over 2 MB;
- document, image and archive files outside `tests/fixtures/synthetic/`.

Images (not documents) under `apps/*/public/` are allowed as reviewed web assets. `.github/dependabot.yml`
opens reviewed weekly updates and never auto-merges. `AllowedHosts` defaults to loopback; deployments
set real host names through configuration, never `*`.

### 8. Frontend licence obligations
Documented for production review in `docs/development/FRONTEND_LICENSES.md`: the production tree,
LGPL `sharp-libvips`, CC-BY `caniuse-lite`, and the build-only MPL-2.0 packages.

## Implementation note (PR #1, branch `task/F01-foundation`)
| Owner condition | Implementation |
|---|---|
| 1. Separate apps + SAD amendment | `apps/portal`, `apps/marketing`, `packages/design-tokens`; SAD §04 tree, amendment note and boundary table |
| 2. Keep and document BuildingBlocks.Endpoints | §2 above; SAD §04 boundary table; architecture tests |
| 3. xUnit v3, MTP, current architecture tests | Unchanged |
| 4. Patched .NET 10 SDK and Microsoft deps | SDK 10.0.404 / runtime 10.0.15; Microsoft packages 10.0.15; lockfiles regenerated; CI `setup-dotnet` reads `global.json` |
| 5. Node 26 LTS if compatible | Validated, then pinned to 26.13.1; CI `setup-node` reads `.nvmrc` |
| 6. Health endpoint documentation | API Specification §1.1; SAD §14 |
| 7. Storage emulator deferred | No provider added; §6 |
| 8. Licence obligations | `docs/development/FRONTEND_LICENSES.md` |
| 9. ADR Accepted with note | This document; moved from `docs/decisions/proposed/` to `docs/decisions/` |

Verification evidence: `docs/evidence/F01.md`.

## Servicing note (2026-12-10, CVE-2026-128145 security hotfix)

- **SDK floor:** `global.json` moves from 10.0.404 to **10.0.405**, which ships runtime **10.0.16** (the .NET 10 security
  release of 2026-12-08). Runtime 10.0.15 and earlier are affected by CVE-2026-128145 / GHSA-jhxf-6qff-p2jg (JSON/CBOR DoS).
- **Unchanged:** `rollForward: latestPatch`, the 10.0.4xx band, LTS.
- **Package:** `System.Formats.Cbor` (test-only, D01 remote harness) moves from 11.0.0 to 11.0.1.
- **Temporary exception to the §4 servicing policy (owner-authorized narrow scope):** §4 bumps `global.json`, every
  Microsoft `10.0.x` package, the `dotnet-ef` tool and the lockfiles together. This hotfix bumps only `global.json` and
  `System.Formats.Cbor`. The Microsoft first-party packages and `dotnet-ef` stay at 10.0.15 because the advisory does not
  list them and none resolves an affected package. **Tracked follow-up:** the 10.0.16 lockstep bump, pending owner
  approval. Until then, Dependabot NuGet PRs that bump these packages one at a time should not be merged outside that
  lockstep.
- **Runtime selection:** `global.json` sets the SDK floor only. The runtime a host or test apphost uses follows the
  active dotnet root (`DOTNET_ROOT` or the global install location), so every environment must also install runtime
  ≥ 10.0.16.
- **Evidence:** `docs/evidence/CVE-2026-128145.md`.

## Servicing note (2026-12-10, .NET 10.0.16 lockstep; resolves the temporary exception above)

- **Owner decision (2026-12-10):** restore §4 compliance now. The exception above is kept as the historical record of
  why the CVE hotfix was narrower than §4. It is **resolved** by this servicing change.
- **Packages (10.0.15 → 10.0.16):** every Microsoft first-party package in `Directory.Packages.props`
  (`Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.Extensions.Configuration.Abstractions`,
  `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Hosting`, `Microsoft.EntityFrameworkCore`,
  `.Relational`, `.Design`), plus `dotnet-ef` in `.config/dotnet-tools.json`.
- **Lockfiles:** regenerated. They change only the transitive Microsoft 10.0.x packages these pull in. No package was added
  or removed.
- **Unchanged:** `global.json` (10.0.405), `System.Formats.Cbor` 11.0.1, Npgsql 10.0.4 (its EF Core range
  `[10.0.15, 11.0.0)` admits 10.0.16), and the frozen migrations.
- **Cloud setup:** `scripts/cloud-setup.sh` now reads the SDK requirement from `global.json` and honours `rollForward`,
  instead of accepting any 10.x SDK.
- **Runtime minimum for deployment:** `global.json` does not enforce the deployed runtime. A framework-dependent host runs
  on the runtime of the root it resolves:
  - started through `dotnet`: that `dotnet`'s own root;
  - apphost started directly: `DOTNET_ROOT_<ARCH>`, then `DOTNET_ROOT`, then the registered install location, then the
    default location (`LOCAL_ENVIRONMENT.md`, "Runtime selection").

  Every deployment of the API, Worker or Migrator, however it is started, must therefore provide `Microsoft.NETCore.App`
  (and `Microsoft.AspNetCore.App` where the host uses it) at **≥ 10.0.16**, or a later non-vulnerable .NET 10 servicing
  release, and must verify it on the host (`dotnet --list-runtimes`). The requirement is tracked in the
  production-readiness requirements of `docs/development/P1_FOUNDATION_REMEDIATION_PLAN.md`.
- **Evidence:** `docs/evidence/DOTNET-10.0.16-SERVICING.md`.

## Decisions that remain open (not decided by this ADR)
- **D-01** cloud/region and the managed PostgreSQL major version (17 vs 18).
- **D-02 / D01** object-storage provider and local emulator.
- **D-08** CQRS dispatcher (MediatR vs custom); FluentValidation adoption.
- **Platform (ops) UI:** whether it gets its own app/origin separate from `apps/portal` (decided with ADM-01).
- **TypeScript 7 and ESLint 10:** adoption once Next.js tooling supports them.
- **Production licence review:** sign-off on the LGPL/CC-BY items before distributing images or
  containers (legal/owner; no legal conclusion is made here).
- **Repository settings (owner action):** enable GitHub secret scanning, push protection and branch
  protection on `main`.

## Consequences
- A clean checkout runs `dotnet build/test` and `pnpm verify` reproducibly, locally and in CI, without secrets.
- A cross-module reference outside Contracts, or an Endpoints → Infrastructure/Domain leak, fails the architecture tests.
- Every new dependency goes through `Directory.Packages.props` or `package.json` review.
- Developers need .NET SDK 10.0.405+ (10.0.4xx band; raised from 10.0.404 by the CVE-2026-128145 servicing note) and Node 26.13.1+. `engine-strict` rejects older Node.
