# Local development environment

Synthetic data only. Never connect local tools to production databases, buckets or provider accounts,
and never copy customer documents onto a development machine (`.claude/rules/data-boundaries.md`).

## Prerequisites
| Tool | Version | Check |
|---|---|---|
| .NET SDK | 10.0.404 or a later 10.0.4xx patch (`global.json`; runtime 10.0.15) | `dotnet --version` |
| Node.js | 26.13.1+ LTS (`.nvmrc`; `engine-strict` rejects older) | `node --version` |
| pnpm | 9.15.9 (`packageManager` in `package.json`; `corepack enable` installs it) | `pnpm --version` |
| Docker Engine + Compose v2 | recent | `docker compose version` |
| Python | 3.11+ (repository scripts) | `python3 --version` |

## PostgreSQL
```sh
cp infra/docker/local.env.example infra/docker/local.env   # git-ignored; set a local-only password
docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env up -d --wait
docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env ps
```
- The image is `postgres:17.8-alpine`, published on `127.0.0.1:${DOCRELAY_PG_PORT:-5432}` only.
- Compose refuses to start if `DOCRELAY_PG_ADMIN_PASSWORD` is empty (fail closed).
- The container user is a **bootstrap superuser for local DDL only**. F02 introduces separate
  migration (DDL) and non-owner, non-`BYPASSRLS` runtime roles. Application code must never connect
  as this user.
- Stop: `docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env down`.
  Add `-v` to delete the local data volume.
- No connection string is committed. When F02 adds database access, it will read configuration from
  user secrets or environment variables.

Integration tests that need PostgreSQL (from F02 on) will use Testcontainers with their own throwaway
container. If Docker is unavailable, that is a blocker; it is not a reason to skip the tests
(CLAUDE.md).

## Object storage
Not provisioned yet. DocRelay requires private, versioned, S3-compatible storage with exact-version
pinning before scan and preview/download (SAD §08). Which provider and local emulator to use is open
decision **D-02**, which spike **D01** owns. Do not use public buckets or real provider credentials locally.

Criteria the D01 spike should evaluate for a local emulator:
- S3 object versioning and `VersionId` returned on PUT/HEAD/GET;
- presigned PUT/POST with enforced `content-length-range`;
- checksum headers (`x-amz-checksum-sha256`) and conditional writes;
- separate staging/quarantine and clean buckets with distinct credentials;
- licence compatible with commercial use and an exactly pinned, maintained image.

## Ports
| Service | Port |
|---|---|
| API (`dotnet run --project src/Hosts/DocRelay.Api`) | assigned by ASP.NET Core (`ASPNETCORE_URLS` to override) |
| Portal (`pnpm --filter @docrelay/portal dev`) | 3000 |
| Marketing (`pnpm --filter @docrelay/marketing dev`) | 3001 |
| PostgreSQL | 5432 (loopback) |
