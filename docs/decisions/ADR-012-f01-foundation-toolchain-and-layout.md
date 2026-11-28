# ADR-012 — F01 foundation: toolchain pins, test stack and frontend layout

- **Status:** Proposed (requires owner review; does not supersede SAD v0.1 until Accepted)
- **Date:** 2026-11-28
- **Owner:** Product/engineering owner (approval pending)
- **Story:** F01 — Solution ve CI temeli
- **Impacted specs:** SAD §02, §04, §14, §16, §18 (D-02, D-08); MARKETING_PRD §Architecture; FIRST_DAY_START §4

## Context
F01 must establish an exact SDK pin, package manager, lockfiles, build/test scripts and CI (CLAUDE.md
"Build/test bootstrap"). CLAUDE.md also says not to pick new dependencies silently, and to record
architectural changes as ADR proposals. While scaffolding F01, the items below needed a choice or
showed a gap between documents.

## Decisions proposed

### 1. Frontend layout differs from SAD §04
SAD §04 shows a single Next.js project at `src/Web/` with `(marketing)`, `(business)`, `(recipient)`
and `(platform)` route groups. The later v0.4 documents require that the **public site and the
authenticated portal are separate deployable apps that share only UI/tokens** (CLAUDE.md,
`docs/marketing/MARKETING_PRD.md` §16–17, `.claude/rules/marketing.md`, `FIRST_DAY_START.md` §4).
F01 follows v0.4:

```
apps/portal/              # business + recipient (+ platform until a separate ops origin is decided)
apps/marketing/           # public site; placeholder until MKT-01
packages/design-tokens/   # copies of docs/design tokens, drift-checked by tests
```
The .NET backend stays under `src/` exactly as in SAD §04. **Requested:** amend SAD §04 to reference
this layout. Whether the platform (ops) UI gets its own app/origin (API guide §1 "separate origins")
is left to the story that implements ADM-01.

### 2. Toolchain pins (verified locally on 2026-11-28)
| Item | Pin | Note |
|---|---|---|
| .NET SDK | `10.0.201` (`global.json`, `rollForward: latestPatch`) | Bundles runtime 10.0.5. Newer 10.0 patch releases exist; **recommend the owner install the latest 10.0 SDK patch and bump the pin** (security fixes) before any deployment. Packages are aligned to 10.0.5. |
| Test runner | Microsoft.Testing.Platform (`global.json` `test.runner`) | Required by xUnit v3 4.x on .NET 10; `dotnet test --solution DocRelay.slnx`. |
| Node.js | `22` (`.nvmrc`, `engines >=22.12.0`) | FIRST_DAY_START lists Node 26 LTS; 22 is what was available and verified. Bumping to 26 is a one-line change once installed. |
| pnpm | `9.15.9` (`packageManager`) | Lockfile `pnpm-lock.yaml`, CI `--frozen-lockfile`. |
| Next.js / React | `16.4.6` / `19.3.1` | |
| TypeScript | `6.0.3` | TS 7 (native compiler) deliberately not adopted yet; revisit after Next.js tooling support is confirmed. |
| Tailwind CSS | `4.3.5` | |
| ESLint | `9.39.5` + `eslint-config-next 16.4.6` | ESLint 10 deferred until the Next.js plugin set confirms support. |
| PostgreSQL (local) | `postgres:17.8-alpine` | SAD §02 allows 17 or 18; final version follows provider decision D-01. |

NuGet uses central package management (`Directory.Packages.props`) with committed `packages.lock.json`
and locked-mode restore in CI.

### 3. Test dependencies
| Package | License | Purpose |
|---|---|---|
| `xunit.v3` 4.0.3 | Apache-2.0 | .NET unit/architecture/integration tests |
| `Microsoft.AspNetCore.Mvc.Testing` 10.0.5 | MIT | In-process API host tests |
| Node built-in `node:test` | (Node.js) | Token drift and post-build app checks; no Jest/Vitest added |

Architecture tests are **implemented in-repo** (csproj graph + compiled assembly references) instead of
adding NetArchTest/ArchUnitNET, so no further third-party licence review is needed. Testcontainers
(F02), Playwright (E2E) and a CQRS dispatcher (D-08, MediatR vs custom) are **not** chosen here.

### 4. Module composition and dependency rules (as enforced by `tests/DocRelay.ArchitectureTests`)
- `Domain` → SharedKernel only; no packages or framework references.
- `Contracts` → **nothing** (plain DTOs/events). If a shared integration-event envelope type is
  needed, relaxing this to SharedKernel requires an ADR amendment.
- `Application` → own Domain + own Contracts + BuildingBlocks.Application + other modules' Contracts;
  no ASP.NET Core/EF Core/Npgsql/FluentValidation/MediatR.
- `Infrastructure` → own Application/Domain/Contracts + BuildingBlocks + other modules' Contracts.
- `Endpoints` → own Application/Contracts + SharedKernel, BuildingBlocks.Application and
  **BuildingBlocks.Endpoints**. Endpoints may not reference BuildingBlocks.Infrastructure, so HTTP code
  cannot compile against the persistence, outbox or storage primitives that F02/F04 add there.
- Hosts reference only module Infrastructure/Endpoints and building blocks; no host references another host.
- The module-level dependency graph must be acyclic.
- **Adds a fourth building block to SAD §04:** `src/BuildingBlocks/Endpoints` (`IEndpointModule`,
  ASP.NET Core shared framework only). `BuildingBlocks.Infrastructure` holds `IModule` and depends only
  on `Microsoft.Extensions.{DependencyInjection,Configuration}.Abstractions` 10.0.5. The Worker uses
  `Microsoft.Extensions.Hosting` 10.0.5, all of them Microsoft first-party and MIT-licensed.
- Rules are checked twice: on csproj references (including raw `<Reference>` items, case-insensitive
  package IDs, and a ban on nested `Directory.Build.*` files and `GlobalPackageReference`), and on
  **compiled** assembly references. The second check catches transitive leaks, for example Endpoints
  using its own Domain through Application.

### 5. Operational endpoint outside the OpenAPI contract
The API exposes `GET /health/live` (liveness, no dependency checks, SAD §14) outside `/api/v1`. It is
not in `docs/api/openapi.yaml`. **Requested:** confirm that health probes are infrastructure
endpoints excluded from the public contract, or add them to the spec. Readiness (DB, migration
compatibility) is deferred to F02. All API responses default to `Cache-Control: no-store`
(API guide §1); F03 owns the full pipeline (ProblemDetails catalogue, CSRF, ETag, idempotency).

### 6. Object storage for local development is deferred
Task F01-T03 asks to document the local PostgreSQL and storage environment. PostgreSQL is
provisioned via `infra/docker/compose.yaml`. **No S3-compatible emulator is selected**, because the
choice depends on open decision D-02 (version pinning, content-length enforcement), which spike D01
owns. Candidate evaluation criteria are listed in `docs/development/LOCAL_ENVIRONMENT.md`.

### 7. Secret and test-data guard
`scripts/check_repo_hygiene.py` (tests in `scripts/tests/test_repo_hygiene.py`) runs in CI. Path
matching is case-insensitive. It blocks:
- key, `secrets/` and dump paths, whatever their suffix;
- all env files except `*.example` templates;
- private-key, provider-token and literal connection-string passwords;
- files larger than 2 MB, which cannot be scanned;
- document, image and archive files outside `tests/fixtures/synthetic/`.

**Policy proposal:** images (not documents) under `apps/*/public/` are allowed as reviewed web assets,
for example MKT-01's OG images and logos. `.github/dependabot.yml` proposes weekly updates for actions,
NuGet and npm, all reviewed and none auto-merged. The guard is a first line of defence only.
**Recommended:** enable GitHub secret scanning and push protection on the repository. Gitleaks or
similar tools would need a separate review.

`AllowedHosts` defaults to `localhost;127.0.0.1;[::1]`. Deployments must set the real host names
through configuration (`AllowedHosts` environment variable), never `*`.

### 8. Licence notes for the frontend production tree
`pnpm licenses list --prod` returned MIT, Apache-2.0, ISC, BSD-3-Clause and 0BSD, plus
`@img/sharp-libvips-*` (LGPL-3.0-or-later; Next.js's optional image-optimisation dependency, loaded
dynamically) and `caniuse-lite` (CC-BY-4.0, data). Review these before distributing container images.

## Consequences
- Clean checkout → `dotnet build/test` and `pnpm verify` are reproducible locally and in CI without secrets.
- Adding a module or a cross-module reference outside Contracts fails the architecture tests.
- Every future dependency goes through `Directory.Packages.props` / package.json review.

## Open items for the owner
1. Accept/adjust the frontend layout and the SAD §04 amendment (§1).
2. Approve the test stack (§3) and the SDK patch-upgrade policy (§2).
3. Confirm the health endpoint contract treatment (§5).
4. Enable GitHub secret scanning/push protection and branch protection on `main`.
