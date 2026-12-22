# DocRelay

Multi-tenant B2B document collection SaaS ("DocRelay" is a provisional name). This repository is a
modular monolith: a .NET 10 API and Worker plus separate Next.js apps for the portal and the
marketing site. Status: **F01 foundation scaffold**. There is no product functionality yet.

- Agent/contributor rules: [`CLAUDE.md`](CLAUDE.md)
- Workspace and tooling setup: [`README_SETUP.md`](README_SETUP.md), [`FIRST_DAY_START.md`](FIRST_DAY_START.md)
- Local services: [`docs/development/LOCAL_ENVIRONMENT.md`](docs/development/LOCAL_ENVIRONMENT.md); start everything with `pnpm dev`, check this computer with `pnpm dev:doctor`
- Toolchain, layout and boundary decisions (accepted): [`docs/decisions/ADR-012-f01-foundation-toolchain-and-layout.md`](docs/decisions/ADR-012-f01-foundation-toolchain-and-layout.md)
- Frontend licence review notes: [`docs/development/FRONTEND_LICENSES.md`](docs/development/FRONTEND_LICENSES.md)

## Layout
```
DocRelay.slnx                 # .NET solution (all src/ and tests/ projects)
src/Hosts/DocRelay.Api        # HTTP composition root (/api/v1, /health/live)
src/Hosts/DocRelay.Worker     # background composition root
src/Hosts/DocRelay.Migrator   # one-shot migration job (DDL role); API/Worker never migrate
src/BuildingBlocks/           # SharedKernel, Application, Infrastructure (IModule), Endpoints (IEndpointModule)
src/Modules/<Module>/DocRelay.<Module>.{Domain,Application,Infrastructure,Contracts,Endpoints}
tests/DocRelay.UnitTests      # unit tests
tests/DocRelay.ArchitectureTests  # module boundary rules (SAD §03)
tests/DocRelay.IntegrationTests   # host tests + real-PostgreSQL RLS/pool tests (Testcontainers; Docker required)
apps/portal                   # authenticated business/recipient app (Next.js)
apps/marketing                # public site (Next.js, placeholder until MKT-01)
packages/design-tokens        # approved tokens from docs/design (drift-checked)
infra/docker/compose.yaml     # local PostgreSQL
infra/db/bootstrap-roles.sql  # creates docrelay_migrator / docrelay_app roles (run once per database)
scripts/check_repo_hygiene.py # secret/test-data guard (CI)
```
Modules: Identity, Workspaces, Contacts, Templates, Collections, Access, Documents, Automation,
Billing, Exports, Audit, Reporting. Cross-module references are allowed **only** to another module's
`Contracts` project. `tests/DocRelay.ArchitectureTests` enforces this.

## Build and verify (clean checkout)
Prerequisites: .NET SDK 10.0.405 or a later 10.0.4xx patch (see `global.json`; runtime 10.0.16, CVE-2026-128145), Node.js 26.13.1+ LTS
(`.nvmrc`), pnpm 9.15.9 (`corepack enable`),
Python 3.11+, Docker (local PostgreSQL only).

```sh
# Backend
dotnet restore DocRelay.slnx --locked-mode
dotnet build DocRelay.slnx -c Release --no-restore      # warnings are errors
dotnet test --solution DocRelay.slnx -c Release --no-build   # needs Docker (Testcontainers PostgreSQL)

# Frontend
pnpm install --frozen-lockfile
pnpm verify                                             # lint → typecheck → build → test

# Repository guards and scripts
python3 scripts/check_repo_hygiene.py
python3 -m unittest discover -s scripts/tests -p 'test_*.py'
python3 scripts/backlog.py validate
```
CI (`.github/workflows/ci.yml`) runs the same commands on every pull request, with read-only
permissions and no secrets.

## Run locally
```sh
dotnet run --project src/Hosts/DocRelay.Api          # GET /health/live → Healthy (AllowedHosts: localhost/127.0.0.1/[::1])
dotnet run --project src/Hosts/DocRelay.Worker
pnpm --filter @docrelay/portal dev                   # http://localhost:3000
pnpm --filter @docrelay/marketing dev                # http://localhost:3001
```

## Adding dependencies
NuGet versions live only in `Directory.Packages.props`; lock files (`packages.lock.json`,
`pnpm-lock.yaml`) are committed. Any new third-party package needs an explicit review or ADR
(CLAUDE.md). Never commit `.env` files, keys, dumps or real documents. Use synthetic fixtures under
`tests/fixtures/synthetic/`.
