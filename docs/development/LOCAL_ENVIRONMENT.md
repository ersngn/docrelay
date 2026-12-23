# Local development environment

Synthetic data only. Never connect local tools to production databases, buckets or provider accounts,
and never copy customer documents onto a development machine (`.claude/rules/data-boundaries.md`).

## Prerequisites
| Tool | Version | Check |
|---|---|---|
| .NET SDK | 10.0.405 or a later 10.0.4xx patch (`global.json`; runtime 10.0.16, the fix for CVE-2026-128145; 10.0.404 carries the affected runtime 10.0.15) | `dotnet --version` |
| Node.js | 26.13.1+ LTS (`.nvmrc`; `engine-strict` rejects older) | `node --version` |
| pnpm | 9.15.9 (`packageManager` in `package.json`; `corepack enable` installs it) | `pnpm --version` |
| Docker Engine + Compose v2 | recent | `docker compose version` |
| Python | 3.11+ (repository scripts) | `python3 --version` |

**Runtime selection.** `global.json` selects the SDK only. Where the runtime comes from depends on how a program
starts. Measured locally on 2026-12-10, with `DOTNET_ROOT` unset, SDK 10.0.405 first on `PATH`, and the machine-wide
install still on 10.0.15:
- **Started through the `dotnet` command** (`dotnet test`, `dotnet run`, `dotnet <app>.dll`): the program uses the
  runtime of that `dotnet`'s own root, and ran on **10.0.16**.
- **Apphost started directly** (a test executable, or a published framework-dependent host): the runtime comes from
  `DOTNET_ROOT_<ARCH>` (for example `DOTNET_ROOT_ARM64`), then `DOTNET_ROOT`, then the registered install location
  (`/etc/dotnet/install_location*`), then the default location. Here that resolved to `/usr/local/share/dotnet` and ran
  on **10.0.15**.

Before starting apphosts directly, point `DOTNET_ROOT` and `PATH` at an install that has runtime ≥ 10.0.16, then
check:

```sh
export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"   # any root with SDK 10.0.405+ and runtime 10.0.16+
dotnet --version && dotnet --list-runtimes
./tests/DocRelay.UnitTests/bin/Release/net10.0/DocRelay.UnitTests --help | head -1   # expect "64-bit .NET 10.0.16"
```

## One command: `pnpm dev`
```sh
pnpm dev          # start everything and keep it running; Ctrl+C stops it
pnpm dev:status   # what runs (from another terminal)
pnpm dev:stop     # stop it (from another terminal, or after a crash)
pnpm dev:doctor   # check this computer, read-only
```
It starts PostgreSQL and Mailpit (Docker), builds and starts the API and the Worker, applies pending migrations, and starts the Portal, its
HTTPS edge and Marketing. "Ready" is printed only after real checks: rendered pages, the CSRF chain through HTTPS, database sessions of this
run and the Worker's own evidence.

| Service | Address |
|---|---|
| Portal | `https://localhost:3443` (only this address; there is no HTTP version) |
| Marketing | `http://localhost:3401` |
| Emails (Mailpit) | `http://127.0.0.1:18470` |
| API | `http://127.0.0.1:5480` |
| PostgreSQL / SMTP | `127.0.0.1:55470` / `127.0.0.1:11470` |

- **Before the first start:** the tools above, `pnpm install --frozen-lockfile`, a running Docker, and once `dotnet dev-certs https --trust`. The certificate must be
  fully trusted; partial or unknown trust stops the start. No command creates, trusts or changes a certificate.
- **Commands take no options.** Exit codes: `pnpm dev` and `dev:stop` 0 success, 1 failure, 2 usage or internal error; `dev:status` 0 ready, 1 starting,
  stopping or degraded, 2 usage or internal error, 3 stopped.
- **Changes:** Portal and Marketing reload by themselves. After a C# change, stop and start again; unchanged builds are reused.
- **Invitation emails** (N01) use the same Mailpit. `pnpm dev` sets the key directory `notification-keys`, switches the Worker's email lane on and lets the links open the Portal.
  No screen sends an invitation yet (K02), and the page behind the link does not exist yet (A02). An environment from before N01 gets the new directory at its next start.
- **Registration** works with synthetic documents and Mailpit. `/{locale}/e2e-fixtures/error` is a page that fails on purpose. No user is created for you.
- **Several checkouts** share this one environment; only one can run it at a time. A database that a newer branch migrated is refused by an older one.
- **A manual environment** (below) keeps running beside it: other project, ports, volume, keys and user secrets. Open manual portals on `127.0.0.1`, not on
  `localhost`: browsers share cookies between ports of the same host name.
- **What an application starts belongs to the environment** and ends with it: for example an editor that you open from Next.js's error page, unless that editor was already running. A program that detaches
  itself completely within seconds may stay.
- **Logs** are in `~/.docrelay/dev/default.run/<n>/logs`, readable only by you. Port 3444 is internal; do not use it.
- **Which Docker engine:** each run records the local engine it started on (address and the engine's own id) before it creates anything. Stop and status use that engine, also when
  you have switched the Docker context since. Another engine is never searched or changed. (If the records were deleted, the engine that Docker selects is
  asked; there, only containers with the random id of your saved state are stopped, and the result stays "unknown".)
- **What a stop says** comes from looking at the processes and containers again at the very end: "Stopped." (nothing of this environment runs), "Not everything is stopped."
  (with the names of what runs) or "It is not known whether everything is stopped." (for example the recorded engine does not answer). Only the first can end with exit code 0, and
  a start that failed keeps exit code 1 even when it cleaned up completely. Unless everything was seen to be stopped, the run's record stays open and the next `pnpm dev:stop` continues.
- **Disk space:** 10 GB or more free is fine, 3 GB up to 10 GB is a warning, less than 3 GB stops the start. `dev:stop` and `dev:status` are never blocked by this check. A full disk can crash
  Docker with all its containers. The check looks at the file systems of your home directory, the checkout, the temporary files and, on Linux, Docker's data, as far as they can be read,
  and deletes nothing. On macOS Docker Desktop normally keeps its data in the home directory; if you moved it to another disk, watch that one yourself. It cannot see how full Docker Desktop's own virtual disk is: that disk has a separate limit (Docker Desktop, Settings, Resources), and
  `docker system df` shows its use.
- **Known limit:** an unsupported language such as `https://localhost:3443/de/login` answers 500 instead of the 404 page. That is a defect of the Portal behind HTTPS, proposed as
  PORTAL-FIX-01.

### Where your data is
| Place | Content | Lost if removed |
|---|---|---|
| Docker volume `docrelay-dev_postgres-data` | the database | all data |
| `~/.docrelay/dev/default` | generated passwords and keys that belong to exactly this volume | access to the data, sessions, two-step verification |
| `~/.docrelay/dev/default.run` | logs, and the record of what each run owns | nothing, but only while everything is stopped: without the record `dev:stop` cannot find processes |
| `~/.docrelay/dev/default.build` | build output | nothing |

**Identity and content are two things.** The label `com.docrelay.dev.instance` proves only that a volume belongs to the saved state. The data survives because
of how the volume is used:
- `pnpm dev` creates the volume once, outside Compose (`external`). Compose neither creates nor removes it.
- `pnpm dev:stop`, Ctrl+C, crashes, restarts, `docker compose stop`, `down` and even `down -v` for the project `docrelay-dev` leave it and its content in place. The
  acceptance suite proves this with a marker record on a throwaway instance.
- It is **not** protected against `docker volume rm`, `docker volume prune -a`, resetting Docker Desktop, or statements you run in the database.
- Mailpit keeps no data: its inbox is empty after the container is recreated.

A backup is the state directory **and** the volume, both taken while the environment is stopped.

### Recovery
When `pnpm dev` finds state that does not fit together, it stops. Everything that can refuse an existing database is checked before anything in
it is changed. Nothing is reset or deleted automatically.
- **"accessible to" or "can be changed by other users":** run the `chmod` that is shown.
- **"secrets are missing", "not the one these secrets were saved for", "volume is missing", "key … is missing":** first check `docker context ls`; another context has
  other volumes. Then restore `~/.docrelay/dev/default` or the volume from your backup.
- **"The saved password of docrelay_x is not the one in the database" or "has no password yet":** set the saved one again. Start only PostgreSQL with
  `docker start docrelay-dev-postgres-1`, look up the role in `~/.docrelay/dev/default/secrets.json`, and enter that value at the prompt of:
  ```sh
  docker exec -it docrelay-dev-postgres-1 psql -U docrelay_admin -d docrelay -c '\password docrelay_app'
  ```
- **"PostgreSQL did not answer":** this says nothing about your data. Delete nothing; try again, then restart Docker.
- **"The first setup of the database was interrupted before it was created":** only a first `pnpm dev` that never became ready shows this. The volume holds no data yet; start over (below).
- **"the volume no longer contains the database docrelay":** delete nothing. Something removed the database inside an existing volume; restore your backup or ask in the team.
- **"has no role docrelay_x" or "has more rights than it should":** run the role script again; it repairs roles and leaves passwords as they are:
  ```sh
  docker exec -i docrelay-dev-postgres-1 psql -U docrelay_admin -d docrelay -v ON_ERROR_STOP=1 -f - < infra/db/bootstrap-roles.sql
  ```
- **"containers of another saved state":** stop and remove the containers with the commands that are shown; the volume is not affected.
- **"queued emails, but the key that protects them is missing":** without a backup of `outbound-keys` those emails cannot be sent any more. Start over, or ask in the
  team before you change the table.
- **Start over (this deletes the development database for good):** only when you no longer need its data.
  ```sh
  pnpm dev:stop
  docker rm docrelay-dev-postgres-1 docrelay-dev-mailpit-1
  docker volume rm docrelay-dev_postgres-data
  mv ~/.docrelay/dev/default ~/.docrelay/dev/default.old
  ```
  `default.old` still holds the old passwords and keys. Delete it when you are sure that you do not need it.
- **"could not be proven to be ours":** processes of a crashed run whose identity is uncertain are never stopped for you. Look at them by their id
  (`ps -o pid,lstart,command -p <PID>`) and stop them yourself if they belong to this environment. Then run `pnpm dev:stop` again.
- **"still open on another Docker engine":** run `pnpm dev:stop`. It uses the earlier engine by itself; that engine must be running.
- **"Another Docker engine answers at the address this environment used":** nothing on it was touched. Start the earlier engine again, then run `pnpm dev:stop`. If the earlier engine is
  gone for good, for example after a reset of Docker Desktop, its containers and the database are gone too: close the record as in the next entry, then start over.
- **"record … is damaged", "records of earlier runs are missing":** nobody can tell any more which processes belong to this environment. Nothing is guessed: only processes and
  containers that are still provable are stopped, and the result stays "unknown".
  1. Look for leftovers and stop what belongs to this environment. API, Worker and edge: `ps -axo pid,lstart,command | grep -E "dev-env|\.docrelay"`. Portal, Marketing and everything else with a port:
     `lsof -nP -iTCP:3401 -iTCP:3443 -iTCP:3444 -iTCP:5480 -sTCP:LISTEN`. Containers: `docker ps --filter label=com.docker.compose.project=docrelay-dev`, for each engine you use (`docker context ls`).
  2. Move the damaged records away: `mv ~/.docrelay/dev/default.run ~/.docrelay/dev/default.run.old`. This does not touch your data.
  3. Run `pnpm dev`. It checks its ports and the database's sessions first, so most overlooked leftovers stop the start, and it notes that the records are missing.
- **"No file can be written", "could not be closed", ENOSPC:** the disk is full. `pnpm dev:stop` still ends everything that is provably part of this environment, but it cannot close its record and
  therefore ends with exit code 1. Without write access to the folder it is the same. Free some space or repair the permissions, then run `pnpm dev:stop` again. A start needs space from its first step.

### Security limits of the local environment
Local development with synthetic data only. None of this is acceptable for a shared or production environment.
- **Port 3444 (Portal, internal)** refuses requests without a key that the HTTPS edge and the Portal's server process share. The key is new for each run and stands in a
  file that only you can read. `pnpm dev` proves at the start and then every 5 seconds that the port refuses requests without the key and that the Portal answers with it. The
  HTTPS edge forwards only for at most 15 seconds after such a proof:
  - An answer without the key ends the environment at once. Until the check notices, up to about 10 seconds, the port could answer.
  - Without a proof, for example while Next.js restarts or hangs, the environment is "degraded", the edge answers 503 and ends requests and WebSockets that are under way. It resumes after both proofs, and
    after 60 seconds without them everything stops. Your data stays.
- **Port 5480 (API) accepts forwarded headers from any program on this computer** (`X-Forwarded-Proto`, `X-Forwarded-For`), because `127.0.0.1` is its known proxy. Such a program can use
  the anonymous operations; signed-in operations still need valid credentials, CSRF token and origin. Accepted by the owner for local development only (DEVX-01-T02, O6).
- **Programs that run as you** can read the key file, the saved secrets and the memory of these processes. Nothing here isolates against them.
- **On a computer with several users,** another user could listen on port 3444 during the short moment in which Next.js restarts its server, and would then
  receive what the edge forwards: the edge key, session cookies and submitted passwords. The checks above do not prevent this: such a program can imitate the expected answers.
  It would also receive the edge key without any browser activity, because the regular check sends the key to the port. The key stays valid until the environment stops.
- **Mailpit has no login.** On a computer with several users, every local user can read the inbox on port 18470, including verification and invitation links. Use synthetic addresses only.
- **The database administrator's password** is visible to you through `docker inspect`, because the PostgreSQL image takes it as a variable.

## Doctor: check this computer (read-only)
```sh
pnpm dev:doctor
```
It checks whether this computer can run `pnpm dev`: toolchain, dependencies, configuration, Docker, reserved ports, HTTPS
certificate and saved local state. `pnpm dev` runs the same checks first. A blocking result here does not mean that a manual
environment is broken.

If pnpm refuses to run anything because the Node.js or pnpm version is wrong, start it directly:
`node packages/dev-env/src/cli.mjs`. This is also the strictly read-only start with another pnpm version: pnpm 10 and
later can install the pinned pnpm by themselves before any script, including this one, begins.

| Result | Meaning |
|---|---|
| `PASS` | fine |
| `WARN` | works, or could not be checked; does not block |
| `FAIL` | blocks; the `Fix:` line says what to do |

Exit codes: 0 ready (warnings allowed), 1 at least one blocking issue (pnpm then also prints `ELIFECYCLE`), 2 usage error
or the Doctor itself failed.

**It never changes anything.** It starts, stops, installs, creates and deletes nothing, opens no secret file of the
environment and prints no value of a variable or file. It contacts a Docker engine only through a local socket; any other
endpoint is reported and not contacted. To test a port it opens a loopback connection and briefly binds the port, then releases it.

**HTTPS certificate.** If the certificate is missing, expired or untrusted, run `dotnet dev-certs https --trust` once yourself. The Doctor never does it.
- On macOS, `dotnet dev-certs https --check` can leave a temporary keychain file with a copy of the certificate's key in
  `$TMPDIR`. The Doctor uses macOS's own `security` queries instead, which read only public data.
- On Linux, the Doctor starts the SDK's own certificate tool in report-only mode. That tool opens the certificate store,
  including the key, in its own memory; the Doctor receives only the report.
- On Linux, trust depends on OpenSSL and each browser's store. "Only some programs trust it" is a warning here,
  but `pnpm dev` needs full trust.

**Environment** (saved state in `~/.docrelay/dev/default`, compared with the volume `docrelay-dev_postgres-data`):

| Shown | Meaning |
|---|---|
| `first-time setup` | neither exists: a clean start |
| `existing` | both exist and belong together |
| `interrupted setup` | a first setup stopped half-way and can resume |
| `damaged` | only one exists, something is missing or readable by other users, or they do not belong together |
| `unknown` | Docker could not be asked |

A different Docker context has different volumes: if you use several, check `docker context ls` first.

For `damaged`, **delete nothing**: the volume may hold the only copy of your data, and the state the only copy of its
passwords and keys. See [Recovery](#recovery).

## Manual environment: PostgreSQL
The sections below describe the single parts. You need them for a second, manual environment or to understand `pnpm dev`.

```sh
cp infra/docker/local.env.example infra/docker/local.env   # git-ignored; set a local-only password
docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env up -d --wait
docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env ps
```
- The image is `postgres:17.8-alpine`, published on `127.0.0.1:${DOCRELAY_PG_PORT:-5432}` only.
- **Minimum PostgreSQL version: 17.** The workspace registry's UUIDv7 CHECK uses `uuid_extract_version()`
  (W00, ADR-015 implementation notes). Migrations fail on PostgreSQL 16.
- Compose refuses to start if `DOCRELAY_PG_ADMIN_PASSWORD` is empty (fail closed).
- The container user is a **bootstrap superuser used only to create roles** (next step).
  Application code, the Migrator and tests never connect as this user.
- Stop: `docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env down`.
  Add `-v` to delete the local data volume.

### Database roles (once per database)
`infra/db/bootstrap-roles.sql` creates five LOGIN roles (ADR-013, ADR-015, ADR-016):
- `docrelay_migrator` owns schemas and tables and is used only by the Migrator.
- `docrelay_app` is the API/Worker runtime role. It owns nothing, cannot run DDL and has no
  BYPASSRLS. It gets explicit DML grants per table.
- `docrelay_scheduler` is the Worker's queue-claim role (F04). Same restrictions as `docrelay_app`; its only
  privileges are column grants on `messaging.dispatch_queue`, so it never sees tenant data.
- `docrelay_control` is the API control-plane role (I01-T01). Same restrictions; its only privileges are the
  reviewed column grants on `identity.users`, `identity.user_tokens` and `identity.outbound_messages`
  (ADR-015 I01-T01 amendment).
- `docrelay_mailer` is the Worker email-relay role. Same restrictions; only `identity.outbound_messages`
  delivery columns. It exists from I01-T01, but nothing uses it until I01-T04.

Run the script first without passwords, then set each password interactively with `\password`. It
prompts without echoing and sends only a SCRAM hash, so the plaintext never appears in `ps`, shell
history, server logs or error messages:
```sh
docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env exec -T postgres \
  psql -v ON_ERROR_STOP=1 -U docrelay_admin -d docrelay -f - < infra/db/bootstrap-roles.sql
docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env exec postgres \
  psql -U docrelay_admin -d docrelay -c '\password docrelay_migrator' -c '\password docrelay_app' \
  -c '\password docrelay_scheduler' -c '\password docrelay_control' -c '\password docrelay_mailer'
```
Automation (IaC) can instead pass a pre-hashed SCRAM verifier through the `docrelay.*_password`
session settings described in the script header.

The script is idempotent; run it again whenever drift is suspected. It does the following:
- re-asserts role attributes;
- removes role-level settings;
- revokes memberships, including those granted by other administrators, and any direct database or
  `public` schema privileges;
- **fails** if anything remains that it must not repair itself, for example default privileges for
  `docrelay_app` or a DocRelay role owning the database.

The API/Worker data source independently refuses connections whose login role has drifted.

### Migrations (Migrator job, DDL role)
API and Worker never change the schema. Apply all module migrations with the one-shot Migrator:
```sh
ConnectionStrings__DocRelayMigrator='Host=127.0.0.1;Port=5432;Database=docrelay;Username=docrelay_migrator;Password=<migrator-password>' \
  dotnet run --project src/Hosts/DocRelay.Migrator
```
Exit codes: 0 means success, 1 means failure, and 2 means the connection string is missing. The
Migrator refuses superuser, BYPASSRLS and runtime-role credentials.
To add a migration to a module (pinned local tool, `.config/dotnet-tools.json`):
```sh
dotnet tool restore
dotnet tool run dotnet-ef migrations add <Name> \
  --project src/Modules/<Module>/DocRelay.<Module>.Infrastructure \
  --startup-project src/Hosts/DocRelay.Migrator --context <Module>DbContext --output-dir Persistence/Migrations
```
Every tenant table migration must call `AddTenantTableSecurity(...)` (ENABLE + FORCE RLS, the
`tenant_scope` policy and the runtime grant), or `AddRegistryTableSecurity(...)` for the workspace
registry. It also needs `UNIQUE (workspace_id, id)` and composite `(workspace_id, parent_id)` foreign
keys for same-module children. `CatalogInvariantTests` fails the build for any `workspace_id` table
without forced RLS.

### Tenant data access rules (ADR-013)
- **Authorize first, then scope.** Call `WorkspaceScope.Enter(id)` only after application-level
  authentication and authorization succeeded for that exact workspace: a live membership with the
  required role, or a valid recipient grant. Never call it with an id taken directly from a route,
  query, header, cookie or body. **RLS does not replace authentication or authorization.** It only
  confines queries to the workspace that was entered.
- Read and write tenant data only through the module's tenant DbContext inside
  `ExecuteInTenantTransactionAsync(...)`. Commands outside a scoped transaction are rejected.
- Don't enable provider retries, DbContext pooling or a custom execution strategy, and never call
  `set_config('app.workspace_id', …)` yourself. Guardrail tests fail the build for each of these.
- Extra query filters must be **named** (`HasQueryFilter("Name", …)`) and configured in `ConfigureModel`.

### Runtime connection (API / Worker)
Set `ConnectionStrings:DocRelayRuntime` through user secrets or an environment variable. It must use
the `docrelay_app` role; nothing is committed. The runtime data source refuses superuser, BYPASSRLS
and object-owner credentials.
```sh
dotnet user-secrets --project src/Hosts/DocRelay.Api set ConnectionStrings:DocRelayRuntime \
  'Host=127.0.0.1;Port=5432;Database=docrelay;Username=docrelay_app;Password=<app-password>'
```

### Scheduler connection (Worker only, F04)
The Worker also needs `ConnectionStrings:DocRelayScheduler` for `docrelay_scheduler`, a separate credential
and pool. The scheduler data source refuses any other role, as well as preset `app.workspace_id` or
`app.user_id` settings. Without it the Worker runs no jobs (fail closed) and logs only the error type.
```sh
dotnet user-secrets --project src/Hosts/DocRelay.Worker set ConnectionStrings:DocRelayScheduler \
  'Host=127.0.0.1;Port=5432;Database=docrelay;Username=docrelay_scheduler;Password=<scheduler-password>'
```

### Verification email (Worker relay and Mailpit, I01-T04, ADR-015 Amendment A7)
The API queues verification emails in `identity.outbound_messages`. The Worker's relay sends them over SMTP. Locally
the SMTP server is **Mailpit**: it keeps every message for viewing and relays nothing, so no email leaves the machine.
Development and tests only; never configure a real provider or a real mailbox here.
```sh
docker compose -f infra/docker/compose.yaml --env-file infra/docker/local.env up -d --wait mailpit
open http://127.0.0.1:8025    # the Mailpit inbox (DOCRELAY_MAILPIT_PORT); SMTP is 127.0.0.1:1025 (DOCRELAY_SMTP_PORT)
```
Both ports listen on loopback only. If 1025 or 8025 is taken, set `DOCRELAY_SMTP_PORT` and `DOCRELAY_MAILPIT_PORT` in
`local.env` and use the same port below. Messages disappear when the container is removed (no volume).

The API and the Worker must use **the same key directory**. The API creates the key; the Worker only reads it and
never creates one. Set it in both hosts' user secrets; it must be an existing absolute directory outside the repository:
```sh
mkdir -p ~/.docrelay/outbound-keys
for host in Api Worker; do
  dotnet user-secrets --project src/Hosts/DocRelay.$host set Identity:OutboundProtection:KeyDirectory "$HOME/.docrelay/outbound-keys"
done
```
User secrets are per machine and shared by every checkout of the repository. The same keys work as environment
variables (`Email__Smtp__Host`, …) when a checkout needs its own values.
Worker settings (user secrets or environment; `Email:Smtp:Password` only through a secret store, never committed):
```sh
w() { dotnet user-secrets --project src/Hosts/DocRelay.Worker set "$1" "$2"; }
w ConnectionStrings:DocRelayMailer 'Host=127.0.0.1;Port=5432;Database=docrelay;Username=docrelay_mailer;Password=<mailer-password>'
w Email:Smtp:Host 127.0.0.1
w Email:Smtp:Port 1025
w Email:Smtp:Security None
w Email:Smtp:AllowUnencryptedLoopback true
w Email:Smtp:FromAddress no-reply@docrelay.example.test
w Email:Smtp:MessageIdDomain docrelay.example.test
w Identity:EmailDelivery:PortalOrigin http://127.0.0.1:3000   # the portal you open in the browser
```
Start the Worker with `DOTNET_ENVIRONMENT=Development dotnet run --project src/Hosts/DocRelay.Worker` (without it the
Worker runs as Production, reads no user secrets and refuses the plaintext Mailpit setup). It also needs its runtime and
scheduler connections (above). Register in the portal, then open the email in Mailpit and follow its link.
- **Rules the configuration enforces** (environment names compare case-insensitively; an unknown or empty name counts
  as a non-development environment):
  - plaintext SMTP (`Security: None`) only in `Development` or `Testing`, for a loopback IP address, with
    `AllowUnencryptedLoopback`; every other environment needs implicit TLS or STARTTLS;
  - never credentials without encryption;
  - in `Development`, a non-loopback host also needs `AllowExternalHost`;
  - `TrustedCertificateAuthorityPath` (an extra test root for local TLS) only in `Development` or `Testing`;
  - `PortalOrigin` is an origin only: https, or http for a loopback IP address in `Development` or `Testing`.
- **Not ready** (events name a check or settings, never a value; a not-ready relay claims nothing, and rows wait):
  - event 43001, once: no `Email:Smtp:Host`, so delivery is off;
  - event 43002 at Error, at most once a minute: `sender_disabled (invalid_configuration: …)` or
    `relay_configuration_invalid (…)` names the invalid settings;
  - event 43002 at Warning, at most once a minute: `mailer_connection_missing` means
    `ConnectionStrings:DocRelayMailer` is not set, and `key_ring_unavailable` means the directory is missing, unreadable
    or empty. It is empty when the API has not queued anything yet; the relay checks again every
    `Identity:EmailDelivery:KeyRingCheckInterval`, default one minute.
- **Delivery behaviour (owner decision D4):**
  - up to 8 attempts, each counted when its row is claimed;
  - transient failures retry after a random delay up to 1 min, 2 min, … capped at 2 h;
  - an unreachable server pauses the relay for 30 s, doubling to 15 min;
  - a message with less than 5 minutes of validity left is not sent (`expired`);
  - an older message for the same address is not sent once a newer one exists (`superseded`).

  A message whose submission outcome is unknown (connection lost after sending, Worker stopped mid-send) can be sent
  twice. That is a bounded, accepted development risk. The same single-use link and Message-ID are reused.
- **Inspecting rows** (local administrator only): `SELECT status, attempt_count, last_error_code FROM
  identity.outbound_messages ORDER BY created_at DESC LIMIT 20;`. Never select or copy `payload`.

### Invitation email (Worker email lane, N01, ADR-016 Amendment A2)
`pnpm dev` sets all of this. A manual environment needs it only to work on invitations. Without it the API answers "unavailable" to whoever queues an
invitation, the Worker's email lane stays closed (event 46101), and nothing else is affected.

The invitation emails have **a key ring of their own**. Both hosts name the same existing, absolute directory. Exactly one API creates keys; the
Worker never does. A host refuses the directory of every other ring that its own configuration names (the Worker does not know the API's session ring
unless `Api:DataProtection:KeyDirectory` is set there too):
```sh
mkdir -p ~/.docrelay/notification-keys
for host in Api Worker; do
  dotnet user-secrets --project src/Hosts/DocRelay.$host set Automation:NotificationProtection:KeyDirectory "$HOME/.docrelay/notification-keys"
done
dotnet user-secrets --project src/Hosts/DocRelay.Api set Automation:NotificationProtection:GenerateKeys true
w Automation:EmailDelivery:Enabled true                       # w() and the Email:Smtp settings: see the section above
w Automation:EmailDelivery:RecipientOrigin http://127.0.0.1:3000   # the portal you open in the browser
```
- `Enabled` is off by default and is the kill switch. `RecipientOrigin` follows the rules of `PortalOrigin` above.
- A message whose submission outcome is unknown is **never** sent again. This differs from the verification email.
- Events, statuses, the key ring's failure cases, stopping, restoring and restarting: `INVITATION_EMAIL_RUNBOOK.md`.

### Identity rate limits (I01-T03, ADR-015 Amendment A6)
Register, VerifyEmail and ResendVerification count each client's requests twice: per API process (built-in limiter)
and across all processes in `identity.request_quotas` (the same `Identity:RateLimits:{Operation}:PermitLimit` and
`WindowSeconds`; PermitLimit 1–1,000,000, WindowSeconds 1–86,400). The shared count survives API restarts; to start a
local database's windows again, delete its rows as the database administrator (never in a shared or production
database). The client is the connection's address, or the `X-Forwarded-For` value appended by a proxy listed in
`Api:ForwardedHeaders:KnownProxies`. A request from a listed proxy without a usable `X-Forwarded-For` (for example a
browser on the same machine when `127.0.0.1` is listed) shares the partition `unattributed`, and event 42102 says so at
most once a minute.

### Business sign-in and sessions (I02, ADR-015 Amendment A8)
The portal's sign-in page is `/tr/login` or `/en/login`. A successful sign-in sets the business session cookie
`__Host-dr-business` (HttpOnly, Secure, SameSite=Lax, host-only, path `/`). It is set through the portal's own origin
(`/api/v1/auth/*`), never by calling the API directly from the browser. Browsers store a `Secure` cookie over plain HTTP
only for `localhost` and `127.0.0.1`; open the portal on one of those, not on a LAN address or another hostname.

**The API's own key ring** (session cookie and antiforgery tokens; separate from the outbound-email ring above). It must
be an existing absolute directory outside the repository, and never the same directory as (or nested in or around)
`Identity:OutboundProtection:KeyDirectory`: the two rings must not share key files (nothing checks this pair yet; it is a
production gate. The ring of the invitation emails refuses both directories). Without it the API fails closed:
- `GET /auth/csrf` and `POST /auth/session` answer 503;
- registration, account completion and sign-in stop working.
```sh
mkdir -p ~/.docrelay/api-keys
dotnet user-secrets --project src/Hosts/DocRelay.Api set Api:DataProtection:KeyDirectory "$HOME/.docrelay/api-keys"
dotnet user-secrets --project src/Hosts/DocRelay.Api set Api:DataProtection:GenerateKeys true
```
- **Key generation is off by default; opt in explicitly.** `Api:DataProtection:GenerateKeys` defaults to `false`, also
  for a single local API. The one designated generating process sets it to `true` (the second command above). Without
  it, an API on an empty directory never creates a key and answers 503 to `GET /auth/csrf` and sign-in, so
  registration, account completion and sign-in stop working until a key exists. It never falls back to an ephemeral
  key.
- **Several API processes on one directory** (for example a timing run): exactly one sets `GenerateKeys=true`, and it
  must have created its key (its first antiforgery token does) before the others start without the opt-in. A process
  without the opt-in and without a usable key (none, or only expired or revoked ones) answers 503.
- **An existing manual environment** started before this change keeps working only if its API sets the opt-in (or its
  directory already holds a usable key).
- **Deleting the directory** ends every session and every open form's CSRF token; users sign in again. Never copy, commit
  or share its files. The Worker does not use this key ring.

**Lifetimes** (`Identity:Sessions`, validated at start):

| Setting | Default | Constraint |
|---|---|---|
| `IdleTimeout` | `00:30:00` | at least one minute, at most `AbsoluteLifetime` |
| `AbsoluteLifetime` | `08:00:00` | at most 24 hours |
| `LastSeenRefresh` | `00:01:00` | above zero, below `IdleTimeout` |

"Keep me signed in" only makes the cookie persistent, up to the absolute lifetime. Activity never extends the absolute
lifetime. Every request is checked against the database: revocation, idle and absolute expiry, account still active,
security stamp. A revoked or expired cookie is refused at once on every API process.

**Rate limits** (`Identity:RateLimits:{Operation}`, development values; owner decision Q7 — not accepted for
production):

| Operation | Limit | Partition |
|---|---|---|
| `SignIn` | 30 per 15 minutes | per client address |
| `SignInAccountClient` | 10 per 15 minutes | per account and client address |
| `SignInAccount` | 50 per 15 minutes | per account, across all clients |
| `GetSignInState` | 120 per minute | per client address |

The account limits apply before the password is checked, so a locked-out account refuses even the right password until
its window ends. To reset a local database's windows, delete its `identity.request_quotas` rows as the database
administrator (never in a shared database).

**The portal** needs `DOCRELAY_API_ORIGIN`. It is used for its own server-side session check, as well as the gateway.
Without it:
- a business route with a session cookie shows "Access can't be verified right now";
- without a cookie, the route still redirects to sign-in.

Sign out from the entry page or the workspace header. Sign-out revokes the session, and the old cookie is refused
afterwards.

**Events** (no value is ever logged; only a session id):

| Event | Level | Meaning |
|---|---|---|
| 44001 | Information | sign-in succeeded |
| 44002 | Information | sign-in refused: invalid credentials (unknown address, wrong password or account not activated) |
| 44003 | Warning | sign-in refused: the account has a second factor, which sign-in does not support yet |
| 44004 | Information | signed out |
| 44005 | Debug | a session cookie could not be read |
| 44006 | Debug | refreshing a session's last activity failed (ignored) |

**Inspecting sessions** (local administrator only):
```sql
SELECT id, user_id, persistent, created_at, last_seen_at, expires_at, revoked_at
FROM identity.sessions ORDER BY created_at DESC LIMIT 20;
```
Never select or copy `secret_hash` or `security_stamp_hash`. To end every session of a local database:
`UPDATE identity.sessions SET revoked_at = now() WHERE revoked_at IS NULL;` as the administrator.

### Workspaces: onboarding, selection and switching (W01, ADR-015 Amendment A9)
**Migrate first.** W01 adds the migration `20261209170844_WorkspaceOnboarding` (memberships, settings, creation
requests, the control-plane directory policies and grants). Run the Migrator against the database before starting the
new API; the API itself never migrates. An existing local database upgrades in place (existing registry rows are kept);
the W01 security tests prove the upgrade and the rollback to the W00 state.

**Use a separate environment for W01 testing.** Do not point a W01 build at a database or key directory another
environment is using: give it its own PostgreSQL database (or container and port), its own API and outbound-email key
directories (separate, not nested), free loopback ports, and its own Mailpit. Check what is listening before you start
(`lsof -nP -iTCP:<port> -sTCP:LISTEN`). An existing manual environment needs its own connection settings checked (for
example a changed PostgreSQL port) before it is used again; nothing here changes it.

**Configuration.** No new connection string: the API already has `ConnectionStrings:DocRelayControl` (I01) and
`ConnectionStrings:DocRelayRuntime`. The control role now also needs schema `USAGE` on `workspace`, which the migration
grants. Optional limits (`Workspaces:Bootstrap`, validated at start; development values — not a final production abuse
policy):

| Setting | Default | Meaning |
|---|---|---|
| `LeaseDuration` | `00:02:00` | how long an attempt holds its reservation (must cover the tenant transaction bound) |
| `ReplayWindow` | `1.00:00:00` | how long a key replays the same workspace; afterwards it is spent (409) |
| `MaxReservationsPerWindow` | `10` | new creation attempts per user per window (replays do not count); then 429 |
| `InProgressRetryAfter` | `00:00:02` | the `Retry-After` of a retryable 409 |

Per-client limits (`Workspaces:RateLimits:{ListWorkspaces|CreateWorkspace|GetWorkspace}:PermitLimit`, per replica): 120,
20 and 240 per minute.

**The flow in the portal** (`DOCRELAY_API_ORIGIN` set; the API, the Worker for verification email, Mailpit):
1. Register, open the link from the delivered email, complete the account, sign in.
2. Sign-in continues to `/{tr|en}/workspaces`; without a workspace it continues to `/{tr|en}/onboarding`.
3. Create a workspace: name, billing country (not verified; it does not set the language), workspace language, time zone.
   The currency is a preview only (TR → TRY, otherwise USD); no price, trial or billing is created.
4. The workspace home shows its name and your role. The switcher lists your workspaces; switching is a full page load.
5. Create another workspace from the switcher; `/{tr|en}/workspaces` lists both.
6. The theme control (Light, Dark, System) is in every header; the choice is the `dr-theme` cookie of this browser only.

**Inspecting a local database** (administrator only, synthetic data):
```sql
SELECT w.id, w.name, w.status, m.user_id, m.role, m.status
FROM workspace.workspaces w JOIN workspace.memberships m ON m.workspace_id = w.id ORDER BY w.created_at DESC LIMIT 20;
SELECT status, status_code, lease_until, expires_at, created_at FROM workspace.creation_requests ORDER BY created_at DESC LIMIT 20;
```
Never copy `request_hash`, `lease_token` or idempotency keys. `AuditRequested` and `WorkspaceCreated` outbox rows are
marked `published` without a delivery until U01 and B01 add consumers; do not delete them (U01 backfills from them).

**Events** (identifiers only):

| Event | Level | Meaning |
|---|---|---|
| 45001 | Information | a reservation was not completed by its creator (its lease fence no longer matched) |
| 45002 | Warning | marking a reservation completed failed after the workspace was created; a same-key retry repairs it |
| 45003 | Information | the workspace was already created by another attempt of the same reservation (409 to the caller) |

### Templates admission: development configuration (T02-T01)
The Templates routes run only when a `templates` admission pool is configured. Without one they fail closed (503).
- **Development** (`ASPNETCORE_ENVIRONMENT=Development`): `src/Hosts/DocRelay.Api/appsettings.Development.json` holds
  the owner-approved development configuration (option 2, owner directive of 2026-12-16):
  - pool M 480 MiB;
  - P_cap / P_u / W_cap / U_cap: 96 / 96 / 192 / 192 MiB;
  - R_max = R_top 80 MiB;
  - write k 10, read k 5, c 1 MiB;
  - S_max 11 534 336 bytes;
  - T_pre_max 120 s, T_resp_max 300 s;
  - baseline heap B 96 MiB, headroom h 0.25.

  The 15 s statement timeout is the pinned development and test default. Evidence: `docs/evidence/T02-T01.md` §20–§21.
- **Reference container:** 1.5 GiB (1 536 MiB) for the API.
  - Startup feasibility (FEAS-4) uses the runtime's default GC limit, 75 % of the container limit:
    480 MiB ≤ (1 152 − 96) × 0.75 = 792 MiB.
  - The startup check does not enforce the reference: it admits any container of about 981 MiB or more
    (480 ≤ (0.75 · C − 96) × 0.75).
  - 1 GiB therefore starts, but was not reliable under the combined maximal load. 512 MiB is refused at startup.
  - Without a container limit, the machine's memory applies.
  - Do not set GC limits for this.
- **Any environment other than `Development`, and any published host:** no pool.
  - The file is never published (`CopyToPublishDirectory="Never"`, guarded by a unit test), and no production value is
    approved.
  - Build outputs do contain it, including the test projects' through their project reference. A host started as
    `Development` from such an output loads it. For example, the Worker hosts that tests start as `Development` read its
    `Templates:Admission` values.
- Changing any value needs a new owner decision.

### Timing characterization (I01-T03, ADR-015 A4.13)
`scripts/timing/run_characterization.sh <work-dir> <label> [--apis N] [--gateway] [--samples n] [--warmup n]
[--limits relaxed|approved] [--rotate-client-address] [--enforcement] [--operation registration|signin]` starts its own
throwaway database container, the Migrator and API processes on free loopback ports (it refuses to run if a port is
served by any other process; the database container uses a free port too), measures, and removes everything; the
client refuses any target or database that is not on the loopback interface; `scripts/timing/analyze_timing.py` reports the
statistics. Release builds of the API, the Migrator and `tests/DocRelay.TimingCharacterization` and, for `--gateway`,
a production build of the portal are required. Synthetic data only; never point it at another database.
`--operation signin` (I02) measures the four sign-in classes instead of registration and resend. These are an unknown
address, a pending account, a wrong password and a success. With `--apis N` the first API process generates the key
ring and the others start after it, with generation off.

### Integration tests
`tests/DocRelay.IntegrationTests` starts its own throwaway `postgres:17.8-alpine` through
Testcontainers. It then runs the same bootstrap script and the Migrator with random per-run passwords,
and connects as `docrelay_app`. The tests need Docker but don't use the compose database. If Docker is
unavailable, that blocks the run; it is not a reason to skip the tests (CLAUDE.md).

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

**D01-T01 spike result:** `docs/evidence/D01-T01.md`.
- SeaweedFS 4.56 (Apache-2.0) and ClamAV 1.5.5 run through Testcontainers in
  `tests/DocRelay.Spikes.StorageScanner`.
- These are local test candidates only. Nothing is added to `compose.yaml`, and D-02 stays open.
**D01-T02 spike result:** `docs/evidence/D01-T02.md` (IAM, workspace prefixes, real-browser CORS, grant
expiry/tampering, provider-side size enforcement).

### Running the backend tests, including the D01 storage spike
`dotnet restore` alone is **not** enough for the whole backend suite. `tests/DocRelay.Spikes.StorageScanner`
needs Docker **and** a real Chromium driven through the repository's pinned Playwright, the same setup as
CI's backend job (`.github/workflows/ci.yml`).

| Requirement | Why | Version / source |
|---|---|---|
| .NET SDK and Docker | all backend tests; Testcontainers starts PostgreSQL, SeaweedFS and ClamAV | see Prerequisites; the images are pinned by digest in the fixtures |
| Node.js and pnpm | runs `tests/DocRelay.Spikes.StorageScanner/Browser/cors-probe.mjs` | `.nvmrc` 26.13.1; pnpm 9.15.9 (`packageManager`) |
| The `packages/ui` dependency tree | supplies the pinned `playwright` 1.65.1 package (no separate install, no new dependency) | `pnpm-lock.yaml` (frozen) |
| Playwright's Chromium | the real browser for the CORS tests | the build that matches `playwright` 1.65.1 |

```bash
# once per checkout (or after a lockfile change), from the repository root
pnpm install --frozen-lockfile --filter "@docrelay/ui..."
# macOS:
pnpm --filter @docrelay/ui exec playwright install chromium
# Linux: run this instead; it also installs Chromium's system libraries via apt (needs sudo), as CI does
pnpm --filter @docrelay/ui exec playwright install --with-deps chromium

# focused: the D01 storage/scanner spike only (real SeaweedFS, ClamAV and Chromium)
dotnet test --project tests/DocRelay.Spikes.StorageScanner -c Release

# full backend verification, as CI runs it (GitHub Actions sets CI=true itself; locally it is set explicitly)
CI=true dotnet restore DocRelay.slnx --locked-mode
dotnet build DocRelay.slnx -c Release --no-restore
dotnet test --solution DocRelay.slnx -c Release --no-build
```

**When a prerequisite is missing, the run fails; it never skips:**
- **Docker unavailable:** Testcontainers cannot start the fixtures, so every test in a fixture-backed spike or
  integration class fails (including that class's pure in-process tests). Classes without a fixture still run.
- **Node not on `PATH`:** the browser tests fail when `node` cannot be started. `DOCRELAY_NODE` can point to
  a specific Node binary.
- **`packages/ui/node_modules/playwright` missing:** the browser tests fail with an explicit "Playwright is
  not installed" message naming the install and Chromium commands (it shows `pnpm install --frozen-lockfile`;
  the filtered form above is sufficient and is what CI uses).
- **Chromium missing:** `chromium.launch` fails, the probe exits non-zero, and the browser tests fail.

**Disk and machine notes:**
- Approximate sizes observed on macOS arm64: the spike pulls two images on first use, SeaweedFS (about 1.1 GB
  unpacked) and ClamAV (about 0.6 GB unpacked, signatures included). Playwright's Chromium plus its headless
  shell need about 0.6 GB.
- Several 25,000,000-byte uploads run through the emulator's volumes. Keep a few GB free.
- Testcontainers removes its containers afterwards. Do **not** prune unrelated Docker volumes or images to
  free space.
- The browser tests start loopback servers on per-run free ports (`127.0.0.1` only) and nothing is exposed
  beyond loopback.
- Established platforms:
  - macOS arm64 locally (Docker Desktop; native arm64 images);
  - Linux x64 in CI (ubuntu-24.04).
  - Both images are multi-arch.

## Ports
| Service | Port |
|---|---|
| API (`dotnet run --project src/Hosts/DocRelay.Api`) | assigned by ASP.NET Core (`ASPNETCORE_URLS` to override) |
| Portal (`pnpm --filter @docrelay/portal dev`) | 3000 |
| Marketing (`pnpm --filter @docrelay/marketing dev`) | 3001 |
| PostgreSQL | 5432 (loopback) |
| Mailpit SMTP / inbox (compose, development and tests only) | 1025 / 8025 (loopback; `DOCRELAY_SMTP_PORT`, `DOCRELAY_MAILPIT_PORT`) |

`pnpm dev` uses its own ports, all on loopback, beside any manual environment above: Portal 3443 (HTTPS) and 3444 (internal),
Marketing 3401, API 5480, PostgreSQL 55470, Mailpit SMTP / inbox 11470 / 18470.
