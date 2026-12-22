# DEVX-01-T02 — One-command local development environment

**Status: implemented; pull request open for the owner's review. This is a work package: it has no `progress.json` entry, and this file is its record.**
- **Where to look:** sections 1–11 are the approved design, revision 4 (section 12). The owner's amendments during the implementation are in section 13 and take precedence. Results, reviews and open points are in
  section 14.
- **Authorization:** owner instructions of 2026-12-22: design, then implementation of revision 4 (section 12), then the amendments of section 13.
- **Order:** the selector reports `NEXT N01`. The owner scheduled DEVX-01-T02 before N01; this overrides plan order only.
  No backlog or plan record changes.
- **Risk level:** HIGH (owner decision): secret handling, TLS key use, a trusted-proxy edge, process control.

## 1. Baseline
- **Main:** `e21f6f95797a6f9168257e33ddecc95d5b2d758f` (PR #106). Push CI run #430 succeeded, including the CI gate.
- **DEVX-01-T01:** merged as `6d2fb1f` (PR #105); its evidence was completed by PR #106 and equals the reviewed head.
- **Open PRs:** Dependabot only. **Selector:** `NEXT N01`, no missing dependency.
- **Branch:** `task/DEVX-01-T02-dev-lifecycle`, in its own worktree.

## 2. Scope, acceptance criteria and non-goals
**Scope:** `pnpm dev`, `pnpm dev:stop` and `pnpm dev:status` in `packages/dev-env`, reusing the Doctor; Node.js built-ins
only; the changes to the Doctor that section 9 of `DEVX-01-T01.md` requires; documentation.

**Acceptance criteria:**
- **AC1** One command starts the complete environment from a clean machine state and from an existing one.
- **AC2** "Ready" is printed only after the checks in §3.8 succeeded.
- **AC3** Real HTTPS at `https://localhost:3443`, no HTTP fallback, every listener on loopback.
- **AC4** Data, credentials and keys survive stop, restart and crash. Nothing resets or regenerates them.
- **AC5** Inconsistent state stops the start before anything runs, with a recovery instruction.
- **AC6** Stop is graceful. No process is left behind after a stop or a crash.
- **AC7** Only processes and Docker resources of this environment are ever signalled or changed.
- **AC8** No secret appears in output, logs, process arguments or process environments (one exception: §5.4).
- **AC9** All seven mandatory requirements and the open T01 findings are closed (section 5 below).
- **AC10** The real-service acceptance matrix (section 7) passes on the SDK that `global.json` requires.

**Non-goals:** .NET hot reload (T03), seed data, dashboards, several instances side by side, object storage, starting
Docker Desktop, installing anything, production or staging use, changes to product code, schema, contracts,
`infra/` files or the CI workflow.

## 3. Design

### 3.1 Architecture
```
pnpm dev ── supervisor (foreground: checks, order, readiness, output)
              │ IPC channel
              └─ process host (starts and stops the application processes; owns the log files)
                   ├─ edge       https://localhost:3443 ─► Portal; reads the TLS key
                   ├─ Portal     next dev, 127.0.0.1:3444 (internal; answers only the edge, §3.11) ─► API
                   ├─ Marketing  next dev, 127.0.0.1:3401
                   ├─ API        dotnet DocRelay.Api.dll, 127.0.0.1:5480 ─► PostgreSQL
                   └─ Worker     dotnet DocRelay.Worker.dll ─► PostgreSQL, Mailpit
Docker Compose project docrelay-dev (existing compose.yaml plus an override)
                   ├─ postgres   127.0.0.1:55470, volume docrelay-dev_postgres-data (external, labelled)
                   └─ mailpit    127.0.0.1:11470 (SMTP), 127.0.0.1:18470 (inbox)
```
- **Why a process host:** it alone starts children, each in its own process group. When the supervisor dies for any
  reason, the IPC channel closes and the host stops the children. Without it, a killed terminal would leave five
  processes behind. The host runs in its own session, without terminal input or output, so closing the terminal cannot
  kill it together with the supervisor or break its writes.
- **Why the edge is its own process:** the TLS key is in the memory of one small program that does nothing else.
- **Cost:** three small Node.js processes besides the applications.

### 3.2 Files outside the repository
Everything is under `~/.docrelay/dev/`. T02 creates directories with `0700` and files with `0600`, and sets umask `077`
for every child.

| Path | Content | Kind |
|---|---|---|
| `default/manifest.json` | schema version 2, instance id (random UUID), phase, volume name, bootstrap-script hash, key-file inventory. No secret | precious |
| `default/secrets.json` | database administrator password, five role passwords, verification-token key | precious, secret |
| `default/api-keys/`, `default/outbound-keys/` | the two ASP.NET Core Data Protection rings, written by the API | precious, secret |
| `default.run/` | lock files; one folder per run number with the process record, logs, derived configuration files and the edge key (§3.11) | disposable; configuration files and edge key are secret |
| `default.build/<checkout>/` | .NET build output and build stamp | disposable |

- **One source for secrets:** `secrets.json`. The files a process needs are derived from it at every start (§5.4) and
  removed at stop. After a crash they stay, readable only by this user, until the next command removes them.
- **Backup unit:** `default/` together with the database volume. The disposable directories are never needed for it.
- `~/.docrelay` may already exist (it does on the owner's machine, with a manual environment's folder inside). T02
  changes neither its mode nor its other content.

### 3.3 State rules
**Before writing anything sensitive** (requirement 6), for `~/.docrelay`, `~/.docrelay/dev`, `default`, `default.run` and
`default.build` (it holds code that will be executed): each must be a real directory, not a link; owned by the current user;
and not writable by others. All except `~/.docrelay` must also be inaccessible to others, **even when empty**. A directory that fails stops the start with a `chmod` or ownership
instruction; T02 never changes the mode of a directory it did not create. The same function serves the Doctor, which closes
both open T01 findings.

**Volume identity** (requirement 2): the volume carries the label `com.docrelay.dev.instance=<instance id>`; the manifest holds the same id.
`CreatedAt` is no longer used.

| Saved state | Volume with our name | Result |
|---|---|---|
| none | none | first-time setup |
| `initializing`, complete | none, or label matches | resume with the same saved secrets |
| `ready`, complete | label matches | normal start |
| none | present | **stop**: secrets missing |
| any | present, label missing or different | **stop**: not our volume |
| `ready` | none | **stop**: database missing |
| manifest, secret or recorded key file missing, empty, unreadable or unsafe | any | **stop**: incomplete |
| `outbound-keys` holds no usable key file, but the database holds outbound messages | label matches | **stop**: email key missing |
| any | Docker cannot answer | **stop**: unknown |

**First-time setup** is ordered so that every interruption is recognisable:
1. Write `secrets.json`, the two empty key directories and the manifest (`initializing`) into a temporary sibling directory,
   `fsync`, then rename it to `default`. State is therefore either complete or absent. The volume does not exist yet.
2. Create the volume with its label, then **read the label back**: `docker volume create` succeeds silently for an existing
   volume without changing its labels (measured).
3. Start the containers, bootstrap the roles with the saved passwords, migrate, start the API.
4. Record the API key file immediately after the API created it. Set the phase to `ready` once the database, the keys, the API
   and the Worker are proven (step 10 of §3.4), before the Portal starts (atomic replace).

A leftover temporary directory was never used by any database. The next start, holding the lock, removes it only if its
name matches the pattern and it is ours.

**Key inventory:** the manifest records the file names per key directory. Rule: every recorded file must exist; additional
files are normal (the API rotates keys) and are added. It is updated when the environment becomes ready, every 30 seconds
while it runs, and at stop.
- `api-keys` holds at least one file before the phase becomes `ready`.
- `outbound-keys` stays empty until the first registration, because the API creates that key on first use. That is valid only while
  `identity.outbound_messages` is empty too (a table that does not exist yet counts as empty).
- **Order at a start:** every recorded file must exist; then usable files found on disk are added to the inventory; then, with the
  containers up and before the API starts, the message table is compared. A crash between creating and recording a key therefore never
  blocks a healthy environment, and a key lost before it was recorded is still noticed.
- `GenerateKeys` is `true`, because this API is the one designated generating instance (ADR-015 A8.5). The inventory check
  runs before the API starts, so a lost ring stops the start instead of being replaced silently.

### 3.4 Startup sequence
One heavy step at a time (16 GB Mac). Each step has a time limit and prints one line.

| # | Step | Limit | Details |
|---|---|---|---|
| 1 | Lock | 90 s | §3.6 |
| 2 | Checks | 30 s | The Doctor's checks, called as functions. Every `FAIL` stops. These warnings also stop: certificate trust not full, saved state unknown, dependencies stale |
| 3 | Certificate | – | §3.5: identity, trust and key file |
| 4 | State | – | §3.3; first-time setup writes state and volume here |
| 5 | Infrastructure | 10 min with image download, otherwise 2 min | `docker compose -p docrelay-dev -f infra/docker/compose.yaml -f packages/dev-env/compose.dev.yaml --env-file <derived> up -d --wait postgres mailpit`; then check that the database `docrelay` exists |
| 6 | Roles | 30 s | §3.7 |
| 7 | Build | 10 min | Skipped when the stamp matches; otherwise the three hosts one after another |
| 8 | Migrations | 5 min | Stop if any application role still has a database session (an unknown process uses this database; after a recovery, old sessions get 10 seconds to disappear). Refuse a database newer than this checkout. Then run the Migrator once |
| 9 | API | 60 s | Live; then the CSRF and database checks of §3.8 directly against the API; record the key file |
| 10 | Worker | 60 s | §3.8; then the phase becomes `ready` |
| 11 | Portal, then edge | 180 s for the first compile | Create the edge key; start `next dev` with the guard; check that the port refuses requests without the key (§3.11); start the edge; render `/tr/login` and `/en/login` through the edge; repeat the CSRF check through edge and Portal |
| 12 | Marketing | 180 s | Start `next dev`; render `/tr` and `/en` |
| 13 | Summary | – | Services, addresses, durations |

A failure in any step stops what this run started, in shutdown order, and exits 1. Containers that were already running
before this run are left running.

**Several checkouts:** they share the one instance. A start is refused only while another checkout's environment **runs**
(its lock is held). Stopped containers never block: the containers carry the instance label, not the checkout, and `up` reuses
or recreates them on the same volume. Recreating Mailpit empties its inbox.

**Build reuse:** `dotnet build -c Debug --artifacts-path <build dir> -p:RestoreLockedMode=true --disable-build-servers
-nodeReuse:false`, with `DOTNET_GENERATE_ASPNET_CERTIFICATE=false`, because an SDK's first run may otherwise create a
certificate.
- Separate artifacts: `bin/` and `obj/` of the checkout, and tests running from them, are not touched.
- Locked restore: `packages.lock.json` is never rewritten.
- No build server stays in memory.
- Stamp: removed before a build, computed from the inputs **before** the build and written only after success, so an edit during a
  build is never missed. It is the hash of path, size and modification time of all inputs (`src/**` without `bin`/`obj`, `global.json`,
  `Directory.*.props`, `.editorconfig`), the SDK version and the build arguments. Any difference builds; a doubt never
  skips.

Packages are not installed: missing or stale dependencies stop with the `pnpm install` command.

**Configuration.** Everything else keeps the product's defaults, including rate limits and Templates admission.

| Process | Setting | Value | Secret | Channel |
|---|---|---|---|---|
| API, Worker, Migrator | working directory | the host's own build output folder, because .NET reads `appsettings*.json` from there. From another folder the API would silently lose its development settings | no | process start |
| API, Worker | `APPDATA` | the run's own configuration folder (isolates user secrets, §5.4) | path only | environment |
| Migrator | `ConnectionStrings:DocRelayMigrator` | host, port, database, role; no password | no | environment |
| API | `ASPNETCORE_ENVIRONMENT`, `ASPNETCORE_URLS` | `Development`, `http://127.0.0.1:5480` | no | environment |
| API | `ConnectionStrings:DocRelayControl`, `…:DocRelayRuntime` | as above, with `Application Name=<run id>` | no | isolated user secrets |
| API | `Api:Csrf:AllowedOrigins:0` | `https://localhost:3443` | no | isolated user secrets |
| API | `Api:ForwardedHeaders:KnownProxies:0` | `127.0.0.1` | no | isolated user secrets |
| API | `Api:DataProtection:KeyDirectory`, `GenerateKeys` | `default/api-keys`, `true` | no | isolated user secrets |
| API, Worker | `Identity:OutboundProtection:KeyDirectory` | `default/outbound-keys` | no | isolated user secrets |
| API | `Identity:VerificationTokens:ActiveKeyVersion`, `Keys:1` | `1`, the saved key | **yes** (key) | isolated user secrets |
| API | `Identity:Consent:TermsVersion`, `MarketingVersion` | `synthetic-terms-1`, `synthetic-marketing-1` | no | isolated user secrets |
| Worker | `DOTNET_ENVIRONMENT` | `Development` | no | environment |
| Worker | `ConnectionStrings:DocRelayRuntime`, `…Scheduler`, `…Mailer` | as for the API | no | isolated user secrets |
| Worker | `Email:Smtp:*` | `127.0.0.1`, `11470`, `None`, `AllowUnencryptedLoopback`, the documented `example.test` sender and Message-ID domain | no | isolated user secrets |
| Worker | `Identity:EmailDelivery:PortalOrigin`, `KeyRingCheckInterval` | `https://localhost:3443`, 5 s (the default of 1 minute would delay the first email) | no | isolated user secrets |
| API, Worker | `Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command` | `Warning` | no | environment |
| API, Worker, Migrator | `PGPASSFILE` | path of the process's own password file | path only | environment |
| Portal | `DOCRELAY_API_ORIGIN` | `http://127.0.0.1:5480` | no | environment |
| Portal | `DOCRELAY_TERMS_VERSION`, `DOCRELAY_MARKETING_CONSENT_VERSION` | equal to the API's | no | environment |
| Portal | `DOCRELAY_TERMS_URL`, `DOCRELAY_PRIVACY_NOTICE_URL`, `DOCRELAY_PORTAL_E2E_FIXTURES` | the repository's synthetic document pages, `1` | no | environment |
| Portal | every other `DOCRELAY_*` variable the Portal reads | empty | no | environment |
| Portal | `NODE_OPTIONS` | `--import=<file URL of the guard>`; an inherited value is never passed on | no | environment |
| Portal | `DOCRELAY_DEV_EDGE_KEY_FILE` | path of the edge key file | path only | environment |
| Portal, Marketing | `NEXT_TELEMETRY_DISABLED` | `1` | no | environment |
| .NET build | `DOTNET_CLI_TELEMETRY_OPTOUT`, `DOTNET_GENERATE_ASPNET_CERTIFICATE` | `1`, `false` | no | environment |

`next dev` also reads `.env*` files of the app. A variable set by T02 wins over them, also when it is empty; the Doctor's warning about such
files stays a warning.

### 3.5 HTTPS edge and private key (requirements 3 and 4)
**No key is exported.** .NET already keeps the development certificate with its key as a PFX file in the user's profile. The edge
reads that file into memory with `https.createServer({ pfx })`:

| System | File |
|---|---|
| macOS | `~/.aspnet/dev-certs/https/aspnetcore-localhost-<fingerprint>.pfx` |
| Linux | `~/.dotnet/corefx/cryptography/x509stores/my/<fingerprint>.pfx` |

- **Lifecycle:** the key exists only in the edge's memory while it runs. T02 writes no copy, so there is nothing to clean up.
- **No keychain artifact:** neither `pnpm dev` nor the Doctor runs `dotnet dev-certs` on macOS, which is what leaves temporary
  keychain files.
- **File checks before reading:** regular file, not a link, owned by the user, in a directory other users cannot enter (otherwise the
  message names the exact `chmod`). After
  loading, the fingerprint must be the one that was checked for trust.
- **Dependency on .NET's storage layout:** the path is an implementation detail of .NET, not a contract. If it changes, the start
  stops with an instruction. It never falls back to an export or to HTTP.

**Trust** is established by the start itself, not by the Doctor's exit code: only full trust passes. On macOS, the
fingerprint must be in the system's list of valid identities for `localhost`. On Linux, the certificate tool must report
`Full`. Partial or undetermined trust stops the start (decision O3).

**Edge behaviour:**
- Listens on `127.0.0.1:3443` and `[::1]:3443`, TLS only. A plain HTTP request gets no page and no redirect.
- Accepts only `Host: localhost:3443`; anything else gets 421. This also stops DNS rebinding.
- Removes `Forwarded`, every `X-Forwarded-*` and `X-Real-IP` sent by the client, then sets `X-Forwarded-For` to the
  connection's address, `X-Forwarded-Proto: https` and `X-Forwarded-Host: localhost:3443` (the ADR-014 edge requirement).
- Forwards WebSocket upgrades only for `/_next/` paths with `Origin: https://localhost:3443`.
- Drops hop-by-hop headers and every header named in `Connection`, and refuses a repeated `Host`, so a client cannot remove or
  double the edge's own headers. Never rewrites `Location`.
- Streams bodies; header limit 30 s, idle limit 300 s (longer than a cold compile); answers 502 while the Portal is down.
- Never sends HSTS: it would force HTTPS on every other `localhost` port. An upstream HSTS header is removed.
- Logs no URL, header or cookie.

The API still decides everything: HTTPS, exact origin, CSRF token, `__Host-` cookies. Only `127.0.0.1` is a known proxy. The Portal's internal
port answers only the edge (§3.11).

Browser and proxy both use `127.0.0.1`, so the API counts all local requests in one shared rate-limit group and may log event 42102
once a minute (ADR-015 A6.5). This is expected and must not be "fixed" in the proxy setting.

### 3.6 Lock, process record and signals
**Lock:** numbered files `lock.<n>` in `default.run/`. A starter writes its content to a temporary file and hard-links it to
the next number; the link fails if the number exists. It then lists again and holds the lock only if its number is the
highest. A clean exit marks the file as released; it is not deleted, so a slow starter cannot reuse an old number. Older files
are removed only by the current holder.
- **Held** means: the supervisor **or** the process host of that run is alive. If an identity cannot be determined, the lock
  counts as held and nothing is signalled.
- The lock number is the **run number**. Record, logs and derived files live in `default.run/<n>/`. A process writes only in its own
  run's folder. A successor cleans an old run's folder only after both of its processes are gone.
- Only the supervisor writes the manifest.

**Who does what while a run exists:**

| Command | Run starting | Run ready | Supervisor dead, host still stopping | Both dead |
|---|---|---|---|---|
| `pnpm dev`, same checkout | "is starting", exit 1 | status, exit 0 | waits up to 90 s, then starts | recovers, then starts |
| `pnpm dev`, other checkout | refused, names the checkout, exit 1 | same | same as left | same as left |
| `dev:stop` | signals the supervisor (identity checked), waits for the release | same | waits for the host, then takes the lock and stops the containers | takes the lock, recovers, stops the containers |
| `dev:status` | starting, exit 1 | see §3.10 | stopping, exit 1 | stopped or left-over processes, exit 3 or 1 |

`dev:stop` never changes anything without either signalling the lock holder or holding the lock itself.

**Start gate:** the host starts every child as `sh -c 'read go && exec "$@"' gate <program> …` with a pipe. It writes the process record to disk first
and only then opens the gate. If the host dies before that, the pipe closes and the child exits without ever running the program.
`exec` keeps the process id, so no extra process stays.

**Process identity:** process id, process group and start time (macOS: `ps` with fixed `LC_ALL=C` and `TZ=UTC`; Linux:
`/proc` start ticks plus the boot id). The record also lists the members of each group, refreshed every 15 seconds and when a
service becomes ready.

**Signal rule (AC7):**
- **While the host lives:** its direct children are its own; it signals their groups. When a child exits, the host at once signals the rest
  of that group: the measured `next dev` leaves two processes behind when only its parent is killed.
- **Recovery without a host:** if a recorded leader still matches id **and** start time and leads its group, the whole group is proven ours
  and is signalled, including members started after the last refresh. If the leader is gone, only recorded members that still match are signalled,
  one by one. Everything else is reported with its id and left alone.
- There is no search by name or port.

**Terminal signals:** one Ctrl+C reaches the script twice when started through pnpm (measured, 6 ms apart). Signals are therefore merged
for one second. A second Ctrl+C counts only after the "stopping" message.

| Event | Result |
|---|---|
| Supervisor killed, terminal closed | the host sees the closed channel and stops all children; the next command stops the containers |
| Host killed | the supervisor stops the children from the record, then stops the containers |
| Both killed at once | the next `pnpm dev` or `dev:stop` recovers by the signal rule |
| Host killed between starting and recording a child | the child exits at the gate |
| One application process exits | its group is stopped, the run is reported as failed with its log file, everything stops, exit 1 |
| Computer restarted | recorded identities no longer match; a normal start follows. Containers do not start by themselves (`restart: "no"`) |

**Own processes in the Doctor (requirement 7):** a busy reserved port is "ours" if the listening process belongs to a recorded
group that passes the identity check. The listener is found with `lsof`, on Linux also through `/proc`. If it cannot be determined, the
port is reported as a conflict.

### 3.7 Database
- **Volume:** created by T02 and declared `external` in the override, so Compose neither creates nor deletes it, not even with
  `down -v` (measured).
- **Bootstrap on first setup:** the existing `bootstrap-roles.sql` over standard input, as the container's administrator. Role passwords are sent as
  SCRAM verifiers computed in Node.js; the script supports them, and plaintext never reaches the server.
- **Every later start only reads:** the stored verifiers are compared with ones computed from the saved passwords, and the role
  attributes are checked. A mismatch stops the start and names the role. No login attempt and no password is sent.
- **Changed bootstrap script** (hash differs from the manifest): it is run again **without passwords**. It is idempotent and leaves
  passwords unchanged (measured). If a newer script adds a role, that role has no password; the start then stops with the
  documented manual step instead of creating a credential on an existing database.
- **Migrations:** only through `DocRelay.Migrator`, as `docrelay_migrator`. Before it runs, the applied migration ids are compared with
  the migration files in this checkout. An unknown applied id means a newer branch used this database: stop, change nothing.
- T02 connects to no other database: host and port come from its own constants.

### 3.8 Readiness (AC2)
`/health/live` has no dependency checks; in the experiment the API was live with zero database sessions. "Ready" therefore needs all of:

| Component | Evidence |
|---|---|
| PostgreSQL, Mailpit | Compose health checks; database `docrelay` exists; volume label; role check |
| API | live; `GET /api/v1/auth/csrf` answers 200 with a `__Host-`, `Secure`, `HttpOnly` cookie: first directly, later through edge and Portal (key ring, HTTPS chain) |
| API database path | one `POST /api/v1/auth/email/verify` with a malformed token answers 400 **and** the database shows a `docrelay_control` session with this run's id. The status alone proves nothing: a body that does not bind also answers 400, without touching the database (measured) |
| Worker | process alive and a `docrelay_scheduler` session with this run's id. Email relay: with an empty `outbound-keys`, the log of this run must contain event 43002 `key_ring_unavailable`; that is the relay's last check, so it proves the other settings. With a key, a `docrelay_mailer` session with this run's id is required. Event 43001, any other reason, 43012 or silence is not ready |
| Portal | `/tr/login` and `/en/login` through the edge: 200, matching `lang`, certificate verified with that certificate as the only authority |
| Internal port closed | directly on 3444, without the key: a page and a CSRF request with forged HTTPS headers get 403 **with the guard's exact text** (Next.js and the API have their own 403 answers), and an upgrade on `/_next/hmr` with the right `Origin`, which an unguarded server accepts (measured), is closed. Counterpart, once the edge runs: the same upgrade through the edge answers 101 |
| Marketing | `/tr` and `/en`: 200, matching `lang` |

- **Direct API checks (step 9)** go from the supervisor over loopback HTTP and act as the known proxy: with `X-Forwarded-Proto: https`, and for the
  verify request also `Origin: https://localhost:3443`, the cookie and the CSRF token. They prove the key ring and the database only. The real HTTPS
  chain is proven in step 11, through edge and Portal.
- **Run id:** a random value in `Application Name` of every connection string. A session of an older, unknown process can therefore never count as
  evidence.
- **Not covered:** the `docrelay_app` connection of API and Worker. Its password and attributes are verified (§3.7), but no session is
  required, because nothing uses it before a user signs in.
- The database probe creates no user and no email. It adds one use to a rate-limit counter per start.

### 3.9 Shutdown
Ctrl+C, `pnpm dev:stop` and `SIGTERM` do the same:
1. Edge (5 s), then Marketing and Portal together (10 s).
2. API and Worker together (40 s; their own shutdown limit is 35 s).
3. Inventory update.
4. `docker compose -p docrelay-dev stop` for the containers (30 s), without Compose files: with them, Compose needs the password file even to
   stop (measured). Never `down`, never `-v`.
5. Derived configuration files removed, lock released.

A closed terminal ends the supervisor; the host then performs steps 1 and 2, and the next command performs the rest.

A process that exceeds its limit is killed (own group only) and named in the output. A second Ctrl+C (§3.6) skips the remaining waiting for
application processes; the database still stops normally. `dev:stop` is safe to repeat and exits 0 when nothing runs.

### 3.10 Commands

| Command | Exit codes |
|---|---|
| `pnpm dev` | 0 after a clean stop, or when it is already **ready** from this checkout; 1 failure, or another start in progress; 2 usage or internal error |
| `pnpm dev:stop` | 0 stopped cleanly or nothing to stop; 1 something had to be killed or could not be stopped; 2 as above |
| `pnpm dev:status` | 0 ready; 1 starting or degraded; 2 as above; 3 stopped |
| `pnpm dev:doctor` | unchanged |

`dev:status` reports "ready" only if the run reached ready, supervisor, host and all five application processes are alive with their recorded
identity, both containers are healthy, and the last monitor result is younger than 45 seconds. It is read-only: per service the state, address, uptime and log file; the checkout that runs it; phase and volume match.
No command takes options in T02. In particular, no option deletes data, resets credentials or skips a check.

### 3.11 Internal Portal port: edge only (new in revision 4)
**Problem.** The Portal's gateway passes `X-Forwarded-Proto` and `Origin` on, as ADR-014 intends behind an edge. A browser on
`http://localhost:3444` is refused, but a local program that sends both headers itself could sign in over plain HTTP. The owner's condition on O1
excludes that.

**Mechanism.** One random key per run, known to the edge and the Portal's server process.

| Part | Behaviour |
|---|---|
| Key | 32 bytes from the system's secure random source, new for every run, written once by the supervisor to the run's folder (`0600`). Not part of the saved state. Removed at stop; after a crash by the next command, like the other derived files |
| Edge | reads the file at start; removes every client header named `X-DocRelay-Dev-Edge`, in any spelling and number; then adds its own to every forwarded request and upgrade. Removes a response header of that name |
| Guard | `packages/dev-env/src/portal-guard.mjs`, loaded into the Portal's Node.js processes with `NODE_OPTIONS=--import`. It wraps the event dispatch of `http.Server` and checks `request`, `checkContinue`, `checkExpectation`, `upgrade` and `connect` before Next.js sees them |

**Guard rules:**
- Exactly one key header with the right value passes. The comparison uses SHA-256 digests and `timingSafeEqual`.
- Anything else: 403 with a constant text and `Connection: close`; upgrades and `CONNECT` are closed without an answer. Pages and assets are refused
  as well, so nothing is served over plain HTTP any more.
- The key header is removed from `rawHeaders`, `headers` and `headersDistinct` in every case. Next.js, its error overlay, the gateway and the API
  do not see it.
- The file is read on the first request, so helper processes that serve nothing never hold the key. If it cannot be read, everything is refused, also
  requests from the edge.
- The guard logs nothing and has no other function: no users, sessions, roles or options.

**The guard does not replace a check.** HTTPS, origin, CSRF and cookie rules of Portal and API stay unchanged and still apply to requests with the key.

> The intervals, the "degraded" behaviour and the end after silence were changed by the owner after approval: see section 13.1.

**Verified, not assumed.** The guard depends on Node.js internals (event dispatch) and on Next.js passing `NODE_OPTIONS` to its server process, also
when it restarts that process (measured: the first request after a restart was refused). The start proves the refusal (§3.8) before the edge opens. The
monitor then does two things every 15 seconds:

| Monitor request | Result | Meaning |
|---|---|---|
| directly, without the key | the guard's refusal | as designed |
| | any other answer | boundary broken: the environment stops and reports it |
| | port closed, or no answer within 5 s (compiling, restarting) | "degraded" |
| through the edge, one cheap request | normal answer | as designed |
| | refusal, error or no answer | "degraded": for example a restarted server that cannot read the key file refuses everybody while all processes live (measured) |

A lost guard can therefore stay unnoticed for up to 15 seconds.

**Never advertised:** the start summary and `dev:status` show only `https://localhost:3443` for the Portal. A conflict or breach message may name port 3444, but not
as a link. The one exception is the Portal's own log file, where `next dev` writes its local address.

**Development only:**
- **The protection is where it is switched on:** only `pnpm dev` sets the option, and only for its own `next dev` process. No application, package, build script, CI
  job or deployment refers to the guard, and no product file changes.
- **If the option ever leaked elsewhere, it fails closed:** without the key-file variable the guard refuses to load; with `NODE_ENV=production`, checked at load
  and again at the first request, it refuses every request. A check at load alone would not be enough, because `NODE_ENV` is still unset when `next start` loads
  it (measured).

**Exposure of the key:**

| Place | Exposed? |
|---|---|
| Process arguments and environments | no: only the file's path |
| Browser: pages, headers, scripts, error pages | no: removed before Next.js runs; not a `NEXT_PUBLIC_` variable and not in `process.env` |
| Logs, CLI output, build files | no: covered by the leak scans |
| Memory of the edge and the Portal's server process; key file | yes, by design |

**Residual risk:**
- **A malicious program running as the same operating-system user is not stopped.** It can read the key file, the saved secrets and the memory of these
  processes, or change the files that are executed. No local mechanism in this scope changes that.
- **Other users of this computer** cannot read the key file and are refused on 3444. But any local user can listen on 3444 while the Portal does not, for example
  during a Next.js restart. The edge would then send that program the key, cookies and submitted passwords. The window is short, because the restarted
  server fails on the busy port and the run stops. It matters only on computers with several users.
- **Code inside the Portal's server process,** including its packages, is not given the key, but could read the file or the memory. It belongs to the
  same-user risk.
- **The API port has the same property and is not covered:** `127.0.0.1:5480` accepts forged forwarded headers from any program on this computer, because
  the API's known proxy is `127.0.0.1`. This is the approved port and the existing trusted-proxy policy, and the same holds for every manual setup. Such a program
  can use the anonymous operations (register, resend, verify) and choose its own rate-limit group; signed-in operations still need valid credentials. It
  could be closed only by a product change or by a second guard for .NET, which is more scope (decision O6).
- The guard closes the plain-HTTP path and forged headers. It does not identify browsers: a local program with valid credentials can sign in through the
  edge like anyone else.
- Synthetic data only, so the value at risk is low.

## 4. Invariants and what enforces them

| # | Invariant | Enforced by | Tests with control |
|---|---|---|---|
| I1 | A secret is generated only when neither state nor volume exists | state rules | S1–S3, K1 |
| I2 | An existing volume is never recreated, removed or relabelled | external volume; allowlist without `rm`, `down`, `prune` | G1 |
| I3 | A volume is used only if its label equals the manifest's instance id | state rules | S4, S5 |
| I4 | A signal reaches only a verified own process | one signalling function | P3, P4, P9, P12 |
| I5 | At most one start or stop acts at a time, and an old run never changes a new run's files | lock, run folders | L1–L4 |
| I6 | "Ready" is reported only after every check of §3.8, for this run | supervisor state machine, run id | R1–R5, ST1, L5 |
| I7 | HTTPS only at the Portal address; client-sent forwarded headers never reach the Portal through the edge | edge | T3, T4, E1, E6, E7 |
| I8 | The TLS key is never written by T02 | edge and its imports have no writing function | G2, A12 |
| I9 | Every listener is on loopback | constants; listener check | G3, A1 |
| I10 | Secrets are not in arguments, output, logs or environments (exception §5.4) | configuration files | X1, CF1, A12 |
| I12 | The internal Portal port answers only requests with this run's edge key, and the key reaches neither Next.js, the API, a browser, a log nor an environment | guard, edge, start check, monitor | GU1–GU14, A5, A6, A12 |
| I11 | Resources outside the project `docrelay-dev` are never changed | exact command allowlist with the project name | G1, A11 |

**Convention, not enforced:** the developer does not edit `~/.docrelay/dev` or change the containers by hand while the environment runs, and
backs up `default/` together with the volume.

**Command allowlists:** the Doctor and `dev:status` use T01's read-only list, extended by further read-only queries (volume and container labels, container
health, process identities). Commands that change something are in a second list that only the start and stop modules can import; a test enforces this.

## 5. Security and failure handling

### 5.1 Traceability: mandatory requirements

| Requirement (`DEVX-01-T01.md` §9) | Design | Tests |
|---|---|---|
| 1 Prerequisite files | The Doctor checks `infra/docker/compose.yaml` and `infra/db/bootstrap-roles.sql` again. Both files become frontend CI inputs as well (decision O2), so the scope guard passes without an exception | D1, D2; `test_ci_scope` |
| 2 Volume identity | Random instance id as volume label and in the manifest; read back after creation | S1–S5, S8, A9 |
| 3 Certificate trust | Start requires full trust itself; no HTTP fallback | T1–T4, A2 |
| 4 Private key | No export; .NET's own PFX read into memory; no `dev-certs` run on macOS | T5–T8, A12 |
| 5 Existing environments | Own project, ports, state and build output; signal rule; external volume | P4, P5, A11 |
| 6 State directory | Link, owner and mode checks before the first write, also for empty directories and parents | S9–S11 |
| 7 Own processes | Identity record; port owner compared with recorded processes | P4–P6, P12 |

| T01 open finding | Design | Tests |
|---|---|---|
| Readable empty state directory | §3.3 | S10 |
| Owner of parent directories not checked | §3.3 | S11 |
| Expected key files per directory | Inventory in the manifest, plus the database check for the email key | S6, S7, K1, K2 |
| pnpm guards tested with one version only | `pnpm dev` never runs pnpm; the running version comes from the user agent. Stays an accepted limit of the directly started Doctor | – |
| Portal accessibility failure (transient) | Out of scope; recorded in T01 | – |

### 5.2 Failure modes

| Failure | What happens | What the developer is told |
|---|---|---|
| Docker not running | Nothing starts. T02 does not start Docker Desktop: that would also start other projects' containers | start Docker |
| Reserved port taken | Nothing starts, nothing is stopped | port, process name and id |
| Two starts at once | One wins; the other exits 1 | is starting |
| Another process uses this database | Start stops before the migrations | which role has a session |
| Crash during first setup | Every step leaves "absent" or "`initializing`, complete" | next start resumes |
| Database initialisation interrupted | Container never healthy, or healthy without the database `docrelay`: stop; volume kept | recovery section |
| Role password differs | Stop before migrations | role name; recovery section |
| Migration fails | Applications do not start; containers stop if this run started them | Migrator's exit code and log file |
| Database newer than the checkout | Stop before the Migrator | switch back to the newer branch |
| Build fails | Stop | log file, compiler error lines |
| Portal or Marketing does not compile | The rendering check fails; stop | log file |
| Internal port answers without the key (guard not loaded, changed Node.js or Next.js) | The edge does not open; while running: everything stops | the internal port is open |
| `next dev` already runs for this app in this checkout | Next.js itself refuses; stop | which app |
| API answers live, database path broken | Not ready; stop | failed check |
| Worker alive but idle, or email delivery off | Positive evidence missing; not ready; stop | failed check |
| Docker stops while running | Applications keep running; the monitor (every 15 s) reports "degraded" | which service |
| Disk full while writing state | Atomic replace fails; the old file stays | write error |
| Certificate expires or loses trust while running | The running edge continues; the next start stops | – |

### 5.3 Recovery (documented, always manual)
`docs/development/LOCAL_ENVIRONMENT.md` gets one section with four cases: restore `default/` from a backup; fix permissions; set a role's password
again to the saved value; start over with a new environment. The last one lists the exact volume and directory, states that the
data is lost, and is carried out by the developer. No command performs a recovery.

### 5.4 How secrets reach processes

| Process | Receives | How |
|---|---|---|
| PostgreSQL container | administrator password | Compose environment file (`0600`). **Exception to I10:** the image takes it as a container variable, so `docker inspect` shows it to this user, as in today's manual setup. The port is loopback only |
| Migrator | `docrelay_migrator` password | `PGPASSFILE` with one entry |
| API | control and runtime passwords, verification key | `PGPASSFILE` with two entries; key in an isolated user-secrets file |
| Worker | runtime, scheduler and mailer passwords | `PGPASSFILE` with three entries |
| Edge | TLS key; edge key | reads .NET's file; reads the run's key file |
| Portal | edge key | the guard reads the run's key file; the application code is not given it |
| Marketing | none | – |

- **Isolated user secrets:** ASP.NET Core in `Development` reads user secrets that every checkout shares. T02 points `APPDATA` to its own
  directory, where .NET looks first. A manual environment's secrets are then neither read nor changed (measured).
- **Child environments** are built from a short list, not inherited (CF1 compares them with the table in §3.4).
- **Logs:** EF Core command logging is set to `Warning`. Verification links carry the token after `#`, so it never reaches a request log.
- **Output:** the CLI prints its own messages. From logs it shows at most compiler errors, after replacing every known secret value and
  applying the Doctor's sanitizer. Otherwise it names the log file.

These measures protect against other users, accidental sharing and repository leaks. They do not protect against another program running as the
same user.

### 5.5 ADRs, CI and scope
- **ADR amendments: none.** ADR-015 A7.5 accepts an HTTPS portal origin; ADR-015 A6.5 and the deferred edge row of ADR-014 ask for an edge that
  overwrites both headers; ADR-015 A8.5 allows one designated generating instance. The production edge stays open; this development edge is
  no evidence for it.
- **Revision 4** needs no ADR amendment either: it adds a development-only check in front of the Portal's dev server and leaves the forwarding contract of
  ADR-014 and ADR-015 as it is.
- **CI classifier: one change, decision O2.** Two rows in `scripts/ci_scope.py`, the assertion in `test_repository_infrastructure_inputs` and the rule
  table in `CI_EXECUTION_POLICY.md`. The workflow file does not change.
- **Limit:** T02 also relies on backend facts: setting names, event ids, migration folders and `UserSecretsId`. Its tests do not read those files, so
  a backend-only PR that changes one does not run them. The effect is safe: the start fails a readiness check instead of reporting ready. The real-service
  suite must be run again after such a change, and after an upgrade of Next.js or Node.js. A version that no longer honours the guard stops the start instead
  of opening the port.

## 6. Exact file changes

| File | Change |
|---|---|
| `package.json` | scripts `dev`, `dev:stop`, `dev:status` |
| `packages/dev-env/package.json` | script `acceptance` |
| `packages/dev-env/compose.dev.yaml` | new: external volume, `restart: "no"`, instance label for the containers |
| `packages/dev-env/src/settings.mjs` | instance description (project, ports, directories), internal Portal port |
| `packages/dev-env/src/run.mjs` | second allowlist for changing commands |
| `packages/dev-env/src/state.mjs` | manifest version 2, label instead of `CreatedAt`, inventory, directory safety |
| `packages/dev-env/src/docker.mjs`, `ports.mjs`, `certificate.mjs`, `workspace.mjs`, `doctor.mjs`, `cli.mjs` | label query, own ports, fingerprint and result codes, prerequisite files, new commands |
| `packages/dev-env/src/{lock,processes,process-host,edge,portal-guard,secrets,database,build,services,readiness,start,stop,status}.mjs` | new |
| `packages/dev-env/test/*.test.mjs` | new and extended tests |
| `packages/dev-env/acceptance/*.mjs` | new: real-service suite, started only by its own command |
| `scripts/ci_scope.py`, `scripts/tests/test_ci_scope.py` | decision O2 |
| `docs/development/LOCAL_ENVIRONMENT.md`, `docs/development/CI_EXECUTION_POLICY.md`, `README.md` | documentation; includes that cookies ignore ports, so a manual environment should stay on `127.0.0.1`, and that the synthetic pages include one that fails on purpose (`/{locale}/e2e-fixtures/error`) |
| `docs/evidence/DEVX-01-T02.md` | implementation evidence |

The acceptance suite drives a browser with the Playwright version already pinned for the Portal; it is resolved from `apps/portal`, so no dependency
is added.

## 7. Test matrix
**U** = unit or process test with fake tools; runs in CI on Linux through `pnpm verify`, **and** once per final head on macOS, because the `ps` and
`security` branches never run on Linux. **A** = real services; runs locally on request. **Control** is the deliberate fault that must make the test
fail. Concurrency tests use barriers, not waiting times.

### State, keys and build
| Id | Scenario | Expected | Control |
|---|---|---|---|
| S1 | no state, no volume | setup in the order of §3.3 | write the manifest after the volume |
| S2 | crash injected after each setup step | next start resumes with identical secrets, or starts fresh only if no volume exists | generate secrets on resume |
| S3 | volume without state | stop before any changing command | treat as first setup |
| S4 | label missing, different, or volume created by someone else between check and creation | stop | skip reading the label back |
| S5 | `ready` state, no volume | stop | recreate the volume |
| S6 | recorded key file missing | stop before the API starts | compare only "not empty" |
| S7 | new key file after rotation | accepted and recorded | exact comparison |
| S8 | Docker cannot answer | stop, "unknown" | map to "absent" |
| S9 | link in place of any checked directory | stop, nothing written | remove the link check |
| S10 | empty state directory readable by others | stop, nothing written | check only when not empty |
| S11 | parent, run or build directory owned by another user or writable by others | stop, nothing written | mode check only |
| K1 | no usable email key file on disk but rows in `outbound_messages`; API key lost after its check but before Marketing | stop, no new key file | remove the row check; record the inventory only at the end |
| K2 | email key file present but not recorded, message rows present | start succeeds, key recorded | decide from the manifest alone |
| B1 | unchanged, changed, added, deleted input; other SDK | skip; build in every other case | stamp by commit id |
| B2 | input edited while the build runs; build fails | next start builds | hash after the build |

### Lock, processes and commands
| Id | Scenario | Expected | Control |
|---|---|---|---|
| L1 | two starters released together, 50 rounds | exactly one holder | omit the second listing |
| L2 | stale lock, reused process id with another start time | taken over; the other process untouched | compare the id only |
| L3 | supervisor killed, host held in shutdown; second start | second start waits; the first host changes none of its files | lock checks the supervisor only |
| L4 | `dev:stop` in each startup step; two `dev:stop` at once | one orderly stop, lock released, both exit 0 | `dev:stop` acts without the protocol |
| L5 | second `pnpm dev` while the first is starting and then fails | exit 1 | exit 0 whenever a lock exists |
| ST1 | after ready: kill each process in turn, stop a container, freeze the monitor | `dev:status` never 0 | status from the saved phase |
| P1 | supervisor `SIGKILL` | no process of any group remains, nor any new process outside the groups | host ignores the closed channel |
| P2 | host `SIGKILL` | supervisor stops all children | supervisor only exits |
| P3 | both killed, then `dev:stop`; one member forked after the last refresh, leader ignores `SIGTERM` | all stopped, including the new member | signal recorded ids only |
| P4 | recorded id now belongs to a foreign process | not signalled, reported | drop the start-time check |
| P5 | foreign process on a reserved port | start refused, process alive | signal the port's owner |
| P6 | Doctor while the environment runs | own ports `PASS`, foreign listener `FAIL` | treat every busy port as ours |
| P7 | child ignores `SIGTERM` | killed after its limit, reported, `dev:stop` exits 1 | wait without a limit |
| P8 | host killed between start and record; child without a port | child exits by itself | remove the gate |
| P9 | only the group leader killed; grandchild ignores `SIGTERM` | group gone, run reported as failed | signal only with a live leader |
| P10 | pseudo-terminal closed; whole foreground group signalled | no process left; host finishes the stop | host in the foreground group |
| P11 | real `pnpm dev` in a pseudo-terminal, one Ctrl+C, child needs 5 s | graceful stop, no forced kill | count raw signals |
| P12 | other `LANG` and `TZ`; identity query fails; same ticks with another boot id | same identity; lock held and no signal; not ours | compare the raw `ps` text |
| C1 | Ctrl+C, twice, and `SIGHUP`, in each startup step | clean stop in order, lock released | skip one stop step |
| W1 | checkout A stopped, start from B; A running, start from B | starts on the same volume; refused | treat stopped as running |
| Q1 | stop with the derived files missing | containers stopped, exit 0 | Compose call with files |

### HTTPS and edge
| Id | Scenario | Expected | Control |
|---|---|---|---|
| T1 | trust none, partial, unknown | start stops for each | accept a warning |
| T2 | expired, missing, wrong host name | start stops | skip the date and host check |
| T3 | plain HTTP to the edge port | no page, no redirect | answer plain HTTP |
| T4 | listeners of a started edge | TLS only on 3443, on both loopback addresses | add an HTTP listener |
| T5 | PFX is a link, foreign-owned, or in an open directory | stop, file not read | remove the check |
| T6 | PFX with another fingerprint | stop | skip the comparison |
| T7 | PFX missing | stop with instruction; no `dev-certs` call | fall back to an export |
| T8 | allowlists contain no `dev-certs` command except T01's Linux query | pass | add an export command |
| E1 | client sends `Forwarded`, `X-Forwarded-*`, `X-Real-IP`, repeated and mixed case | upstream sees only the edge's values | append instead of overwrite |
| E2 | wrong `Host`, IP address as host | 421 | accept every host |
| E3 | upgrade: right path and origin; wrong path; wrong origin; client closes early | forwarded; refused; refused; both sides closed | drop the origin check |
| E4 | upstream down, slow or closing early; client aborts | 502 or closed; no leaked socket; edge survives | remove the error handlers |
| E5 | upstream sends HSTS | removed | pass it on |
| E6 | `/`, a guarded page without a session, and `/de/login` (rewritten by the Portal) | redirect stays on `https://localhost:3443`; bilingual 404 page, no 403 or 502 | rewrite `Location` to 3444 |
| E7 | `Connection: x-forwarded-proto`; repeated `Host` | edge values reach the Portal; refused | forward `Connection` unchanged |

### Internal Portal port (revision 4)
| Id | Scenario | Expected | Control |
|---|---|---|---|
| GU1 | no key, wrong key, key twice, empty key, key of an earlier run | 403, constant text, handler never called | accept any non-empty value |
| GU2 | no key, with forged `X-Forwarded-Proto: https`, exact `Origin`, valid-looking cookie and CSRF token; GET, POST, `HEAD`, asset, `Expect: 100-continue` | 403; stub API receives nothing | check only `request` |
| GU3 | upgrade and `CONNECT` without, with wrong and with right key | closed; closed; upgrade forwarded | leave `upgrade` unchecked |
| GU4 | right key: handler inspects `headers`, `headersDistinct`, `rawHeaders` | key absent in all three, every other header unchanged | delete it from `headers` only |
| GU5 | client sends the key header to the edge: any spelling, repeated, named in `Connection`, on requests and upgrades | upstream sees exactly one, the edge's | append instead of replace |
| GU6 | key file missing, empty, unreadable, removed before the first request | everything refused | pass when the file is missing |
| GU7 | guard not loaded, also with a server that answers its own 403 and closes upgrades on unknown paths; guard lost while running | edge never opens; environment stops | accept any 403; probe another path than `/_next/hmr`; skip the monitor check |
| GU8 | `NODE_ENV=production` at load, and set only after load; key-file variable missing; search of `apps/`, other packages, workflow and build scripts for the guard, its variable and its header | refuses everything; does not load; no reference | check at load only; import the guard in an app |
| GU9 | two runs; arguments and environments of all children; output and logs | different keys of 32 bytes; only the path visible | put the key in an environment |
| GU12 | key file removed, then the server restarted | everything refused; `dev:status` 1, never 0 | monitor without the request through the edge |
| GU13 | port answers too slowly; port closed | "degraded", environment keeps running | treat a timeout as a breach |
| GU14 | output of `pnpm dev`, its summary and `dev:status` | no address with port 3444 | print the internal address |
| GU10 | upstream response, 403, 421, 502 and error texts | never contain the key or its header | echo the header in the 403 |

### Readiness, database, configuration and guards
| Id | Scenario | Expected | Control |
|---|---|---|---|
| R1 | each readiness check fails in turn | never "ready"; stop; exit 1 | ignore one check |
| R2 | key present: 43002 with each reason; mailer session missing or of another run | not ready | accept every reason |
| R3 | empty ring with: 43001, silence, 43012, 43002 `key_ring_unavailable` | only the last passes | "no 43002" is enough |
| R4 | verify probe answers 400 without a session of this run | not ready | accept the status alone |
| R5 | foreign application-role session before the migrations | start refused | skip the session check |
| M1 | applied migration unknown to the checkout | stop before the Migrator | skip the comparison |
| M2 | Migrator exits 1 or 2 | applications not started | ignore the exit code |
| CF1 | settings T02 sets compared with the table in §3.4; terms version equal in API and Portal | equal; no secret in an environment | drop one setting; put a password in an environment |
| D1 | a prerequisite file is missing | Doctor `FAIL` | remove the check |
| D2 | the real Compose file and script still have the services, health checks, variables and password settings T02 uses | pass | rename a setting |
| D3 | Doctor and `dev:status` issue only read-only commands and cannot import the changing list | pass | import it |
| G1 | changing allowlist called with `rm`, `down`, `-v`, `prune`, another project | rejected | add `down` |
| G2 | source check of the edge and everything it imports | no writing function | add a write import |
| G3 | listener check against a process on `0.0.0.0` | detected | check only `127.0.0.1` |
| X1 | known secrets in child output and errors, plain, Base64 and URL-encoded | never printed | sanitizer off |

### Real services (required SDK, synthetic data)
| Id | Scenario: PostgreSQL, Mailpit, API, Worker, `next dev`, Chromium | Control |
|---|---|---|
| A1 | first start on a clean instance; every listener on loopback; duration and peak memory recorded | bind a dummy service to all interfaces |
| A2 | Portal and Marketing pages in TR and EN render without certificate override | expect the other `lang` |
| A3 | registration, email in Mailpit, link opens the Portal address, verification, sign-in, sign-out, old cookie refused; TR and EN | reuse the cookie before sign-out: accepted |
| A4 | workspace creation, then its audit entry visible: the Worker processed it; one signed-in Templates request is not answered 503 | Worker stopped: entry missing; API started from `/`: 503 |
| A5 | cookies are `__Host-`, `Secure`, `HttpOnly`, invisible to scripts; missing token and foreign origin refused. Directly on 3444: Chromium gets no page; a program with forged headers and a real account's credentials cannot sign in, verify, create a workspace or open an upgrade | same requests through the edge: accepted |
| GU11 | real `next dev` restarts its server (temporary change of `next.config.mjs` in a scratch copy) | restarted server without `NODE_OPTIONS`: refusal check fails |
| A6 | hot reload of a Portal page through the edge with the guard active (temporary edit in a scratch copy); key absent in the browser's WebSocket headers | edge refuses upgrades: no reload |
| A7 | stop and start: same user signs in, session valid, workspace present, secrets and keys unchanged, build skipped; `docrelay_mailer` session with the new run id | change one key byte: comparison fails |
| A8 | second `pnpm dev`; `dev:status` in each state; `dev:stop` twice | – (exit codes are controlled by L4, L5, ST1) |
| A9 | kill supervisor; kill host; kill both; stop the database container; then recover with data intact | delete one row: data check fails |
| A10 | each broken state of S1–S11 on real volumes; volume and state identical before and after | touch the state: comparison fails |
| A11 | all other containers, volumes, networks, listeners, user secrets and `~/.docrelay` content identical; a dummy manual environment keeps answering | touch one dummy volume: comparison fails |
| A12 | output, logs, arguments, environments and `$TMPDIR` contain no secret, edge key, emailed token, cookie or new keychain file; pages, response headers, all loaded scripts and the Portal's `.next` folder contain no edge key | plant a known secret in a log: found |
| A13 | Safari on the owner's Mac: sign in once (manual, owner) | – |

**Isolation of the acceptance suite:** a random instance with its own project name, free ports and a state root in a temporary directory. It
removes only resources that carry its own random instance id. There is no option in `pnpm dev` that selects another instance. One additional run of
the real default instance needs the owner's agreement (decision O5).

Scratch experiments are not acceptance results.

## 8. Experiments behind the design
Throwaway containers, synthetic certificates and SDK 10.0.404 in a scratch copy; everything was removed. The owner's certificate file was not read
(only its name and mode were listed).

| Question | Result |
|---|---|
| Can Node.js serve TLS from .NET's PFX without a password? | Yes, for a PFX exported on macOS as .NET's certificate code does, and for the one .NET 10 wrote on Linux. Verified with the certificate as authority; a wrong host name is refused |
| External labelled volume | `up` fails if it is missing; creating it again keeps the first label; `down -v` keeps it |
| Role check without login | matches for five saved passwords, detects one wrong password, unchanged after a rerun of the bootstrap script |
| Isolated configuration | the API used the isolated file and ignored a conflicting one in the home directory; the key was in neither the process environment nor the logs |
| API readiness | live with 0 database sessions; the malformed-token request answered 400 and opened the `docrelay_control` session; 0 users created |
| Worker readiness | scheduler session after 1 s; relay event 43002 `key_ring_unavailable` with an empty ring |
| Build | first 43 s, unchanged rebuild 11 s, 118 MB; no source file changed |
| Migrator, API start | about 1.4 s and 0.7 s |
| Supervisor killed | all three groups gone, including a grandchild |
| Architect request R1: `docker compose … stop` without the password file | refused with the Compose files; works with only the project name |
| R2: one Ctrl+C through pnpm 9.15.9 | two `SIGINT`, 6 ms apart |
| R3: `next dev`, only the parent killed | two processes of the group stay |
| R4: stopping the `next dev` group with telemetry disabled | no process left and no detached process seen (sampled every 0.1 s) |
| R5: run id as `Application Name` | visible for the control and scheduler sessions |
| R6: verify request with an unknown member | 400 `VALIDATION_FAILED`, no database session, no counter |
| Revision 4: guard in the real Portal dev server | page with key 200. Without key: page, asset, forged CSRF request, forged sign-in, wrong key, key twice and `Expect: 100-continue` all 403, stub API reached 0 times. Upgrade without key closed, with key 101 |
| Revision 4: key exposure | not in the page, response headers, 27 scripts, 404 page, log, `.next` folder, nor in arguments or environments of the 3 processes; the stub API did not see the header |
| Revision 4: implementation trap | Node.js builds `headers` and `headersDistinct` lazily from `rawHeaders`. Changing `rawHeaders` first crashed the server; both must be read before |
| V-R1: Portal dev server without the guard | upgrade on `/_next/hmr` with the right origin: 101; on an unknown `/_next/` path: no answer |
| V-R2: Next.js restarts its server process with the guard | new process id; first direct request after the restart refused with the guard's text; page and upgrade with the key work |
| V-R3: key file removed before a restart | requests with the key refused as well, all processes alive |
| V-R4: `next start` with a preloaded script | `NODE_ENV` unset at load |
| Worker without an SMTP host | event 43001, with a scheduler session: the first design would have called it ready |

## 9. Owner decisions
O1–O5 were approved on 2026-12-22 for revision 3 (conditions in section 12).

| # | Decision | State |
|---|---|---|
| O1 | Internal Portal port `127.0.0.1:3444` | Approved with conditions. Revision 3 did not fully meet them; revision 4 does (§3.11) |
| O2 | Compose file and role script also select the frontend CI jobs | Approved |
| O3 | Partial or undetermined certificate trust blocks the start | Approved |
| O4 | Owner installs the SDK and establishes trust before final acceptance | Approved |
| O5 | One final run of the real default instance; its state and volume stay | Approved |
| **O6** | **New:** the API port `127.0.0.1:5480` keeps accepting forwarded headers from local programs (§3.11, residual risk) | Accepted for local development only, under the conditions in section 12 |

## 10. Risks and estimate
- **Limits:** Linux gets the U tests in CI, not the real-service suite. Memory with both `next dev` servers is not measured yet (A1 does).
  The internal PFX location can change in a later .NET version (the start then stops).
- **Estimate** (the main session's own working time, without CI, reviews and owner steps): implementation and U tests about 1–1.5 hours;
  acceptance runs and fixes about 1–1.5 hours. One PR.

## 11. Architect review
`architect-reviewer` (Opus), base `e21f6f9`.

**Round 1, note at `a1e9de4`: revise.** No Blocker, 10 Majors. It confirmed that no ADR amendment is needed and that the architecture holds.
The requested reproductions R1–R6 were run (section 8); R1, R2, R3, R5 and R6 confirmed the reviewer's expectation, R4 did not show the detached process.

| Finding | Severity | Resolution |
|---|---|---|
| M1 Lock ignores the process host; no protocol for stop, status and second start | Major | §3.6: held while either process lives, run folders, command table; §3.10 evidence for "ready" |
| M2 An unrecorded Worker is invisible and can falsify readiness | Major | Start gate; session check before migrations; run id in every connection |
| M3 Group members survive a dead leader | Major | Host signals the group at once; recorded members for recovery |
| M4 Terminal signals reach supervisor and host; Ctrl+C arrives twice | Major | Host in its own session; signals merged |
| M5 Worker with email off could pass | Major | Positive event required |
| M6 Status 400 does not prove the database path | Major | Session of this run required as well |
| M7 Stopped containers of another checkout block every start | Major | Only a running environment blocks |
| M8 Password file deleted before Compose needs it | Major | Stop by project name; files removed last |
| M9 Configuration not specified | Major | Table in §3.4 |
| M10 Invariants without negative control | Major | §4 and section 7 |
| m1 Key loss could still be replaced silently | Minor, invariant | Database check for the email key; API key recorded at once |
| m2 Start time depends on locale, time zone and boot | Minor, invariant | §3.6 process identity |
| m3 O1 understated | Minor, invariant | O1 and §3.5 state it |
| m4 Next.js environment and telemetry | Minor, invariant | Table in §3.4; P1 also looks for processes outside the groups |
| m5 Derived secrets after a crash; checks for all directories | Minor, invariant | §3.2, §3.3 |
| m6–m11 Rate-limit group, build stamp, time limits, interrupted `initdb`, CI statement, allowlist wording | Minor | §3.4, §3.5, §4, §5.2, §5.5 |
| Cookies ignore ports; exact `chmod` | Nit | Documentation; §3.5 |

**Round 2, revision 2 at `201a9a1`: ready for owner approval once N1–N4 are written into the note.** No open Blocker or Major; all round 1 findings closed.
The reviewer saw no need for a third round if only these corrections change. Revision 3 contains exactly them and has not been reviewed again.

| Finding (all Minor) | Resolution in revision 3 |
|---|---|
| N1 The email-key rule could block a healthy environment after a crash | §3.3 order at a start; K2 |
| N2 Working directory of the .NET hosts not specified | Table in §3.4; A4 |
| N3 Direct checks need forwarded HTTPS headers | §3.8 |
| N4 Recovery could miss processes started since the last refresh | §3.6 signal rule; P3 |
| Implementation notes: gate argument, old sessions after recovery, container label, exit code after a kill, failing synthetic page | §3.4, §3.6, §3.10, section 6 |

**Still unproven until the acceptance runs:** a really trusted certificate, memory use with both `next dev` servers, the mailer session with a run id, and
everything on SDK 10.0.405. Decision O5 is carried out only after W1 has passed.

**Round 3, revision 4 at `795199e`, focused on §3.11: ready for owner approval once V1–V6 are written into the note.** No Blocker, no Major. The reviewer confirmed
the mechanism against the Next.js sources, unchanged policies, no ADR amendment, and that revision 3 carries N1–N4 correctly. All four requested
reproductions (V-R1 to V-R4, section 8) gave the expected result, including V-R2, which was required before approval. The corrections below have not been reviewed again; the
reviewer stated that they do not change the mechanism.

| Finding (all Minor) | Resolution |
|---|---|
| V1 The refusal check could pass without the guard | Exact text; upgrade on `/_next/hmr`; counterpart through the edge (§3.8); GU7 |
| V2 The monitor could report ready while the Portal refuses everybody | Second monitor request; timeouts; 15-second window (§3.11); GU12, GU13 |
| V3 Production protection overstated | Reworded; second check; missing variable (§3.11); GU8 |
| V4 Exposure statements inaccurate | Residual risk for other local users and for code in the server process (§3.11, §5.4) |
| V5 "Never advertise the port" was lost | §3.11; GU14 |
| V6 The real combination is tested only on request | GU11, extended A6; limit in §5.5 |
| K1 wording; statements about O6 | Corrected |

## 12. Owner approval
**Revision 3 approved with conditions**, 2026-12-22: note commit `8415ac2179df6823b6819495be12baffcbbceedf`, baseline main
`e21f6f95797a6f9168257e33ddecc95d5b2d758f`. Conditions to carry into the implementation:
- **O1:** loopback only; the port is never shown as an address; direct HTTP access must not be able to authenticate or change protected state; existing
  CSRF, origin, cookie and forwarding rules stay; automated regression tests.
- **O2:** only stricter coverage; no exceptions.
- **Persistence:** document how the volume survives Compose operations; distinguish volume **identity** from **content**; prove content with a synthetic
  marker record across stop, restart and recovery (extends A7 and A9); destructive checks only on a separate throwaway instance.
- **Measurements:** cold start, warm start and memory on the 16 GB Mac (A1, A7).
- **Repository checks:** new files are staged first.

**Implementation paused on the same day.** Checking the O1 condition before any code showed the gap described in §3.11. The owner chose a new design round: the
edge-only guard is approved as the direction, limited to this trust boundary, with an architect review and a renewed approval before implementation.

**Revision 4 approved**, 2026-12-22: note commit `dcd5af576981e23e287e17a6a3821f87fe498f85`, baseline main
`e21f6f95797a6f9168257e33ddecc95d5b2d758f`. O1–O5 and the conditions above stay in force. In addition:
- **O6 accepted as a documented local-development limitation only:** loopback bindings, synthetic data, local Mailpit delivery, unchanged authentication,
  authorization, CSRF, origin and cookie protections. It is no acceptance of an equivalent production or shared-environment risk. No second guard.
- **Residual risks to document without claiming isolation:** programs running as the same operating-system user; takeover of the internal port during a
  Next.js restart on shared computers.
- **Fail closed:** losing the guard's verification stops the environment; "ready" needs both the refusal check and the positive check.
- **Measurements:** cold and warm start, peak and steady memory.
- **Prerequisites:** the owner reports SDK 10.0.405 and certificate trust as done; recheck in the implementation worktree.

## 13. Amendments after approval
Decided by the owner on 2026-12-22, during the reviews of the implementation. They replace the sections named here.

### 13.1 Suspension and recovery window (replaces the monitor rules of §3.11 and row GU13)
| Situation | Behaviour |
|---|---|
| Both proofs hold: the internal port refuses requests without the key, and with the key the Portal answers | the edge forwards; the permission ("lease") ends 15 s after the start of the proof and is renewed every 5 s |
| No answer, or only one proof | "degraded" at once, forwarding suspended: 503 for new requests; requests under way and open WebSockets are ended |
| Both proofs hold again within 60 s | forwarding resumes |
| No proof for 60 s | orderly stop, exit code 1 |
| The port answers without the key | immediate stop, exit code 1 |

"At once" and "immediate" count from the moment a check notices it: up to about 10 seconds for a port that answers without the key, and at most 15 seconds until forwarding ends. This replaces the 15 seconds of §3.11.

The lease is a time in a file of the run's folder. The edge treats a missing, unreadable, old or impossible (more than 15 s ahead) value as "no", so forwarding also ends when the
supervisor hangs or is gone, or the file cannot be written. `dev:status` reads the same file. The positive check sends the key to the internal port itself, like the edge does.
**Residual risk, wider than in revision 4:** a program that took over the port during a Next.js restart (§3.11) therefore receives the key within seconds, without any browser activity, and the key stays
valid for the whole run. It gives no more than the edge gives every local user, apart from plain HTTP; cookies and passwords still need real traffic. Database, volume and saved state are not touched in any of these cases.

### 13.2 One conclusion for start and stop (refines §3.9 and §3.10)
Review rounds 1 to 3 each found a way to report "Stopped" wrongly. Root cause: the final message was pieced together from what the command believed to have done. The owner approved
a rework within revision 4: `src/outcome.mjs` looks at Docker and the process list again at the very end, for `pnpm dev` and `pnpm dev:stop` alike, and derives
message and exit code only from that: "Stopped.", "Not everything is stopped." with names, or "It is not known whether everything is stopped.". The original
failure or cancellation still decides the exit code; an incomplete or unknown end is never 0. The end also waits for a Docker command that was interrupted.

**Completed after review round 4 (owner decision): the run record owns the resources.** Root cause of the round 4 findings: the last look was fresh, but where to look was not recorded reliably.
| Rule | How |
|---|---|
| The record says **where** to look | `lock.<n>` holds the Docker engine (local address and the engine's own id), the instance id and the state of the volume, written before anything is created. `processes.json` and `commands.json` name each process: the intention before the start, the identity right after it. A child waits at a gate until its identity is on disk |
| Fresh answers say **what** runs | `outcome.mjs` asks exactly the recorded engine and the process list; the context of Docker does not matter. Only when no record exists at all, the engine that Docker selects is asked; containers there are stopped only if they carry the random id of the saved state, and the result stays "unknown" |
| Engine identity | another id at the same address, a remote address, no answer, or a missing or foreign volume: "unknown", exit code 1, and nothing on that engine is stopped (with a missing volume on the right engine, our labelled containers are) |
| Processes | a signal from a record needs id, start time and user, or a group whose leader is proven; everything else is only reported |
| Closing | a record is closed only after a "stopped" conclusion. Otherwise it stays, and every later command continues with it |
| Damaged or missing records | nothing is guessed: stop and status say "unknown", a start refuses a damaged record. When all records are gone, a start is possible: it checks its ports and, twice, foreign database sessions, and prints a note. A leftover with neither can be missed (14.7) |
| Updates | temporary file, `fsync`, rename, `fsync` of the folder. No secret is in a record |
| While creating | the engine's id is compared again before and after the volume and the containers are created |
| Hanging process host | ended by its recorded identity: by the supervisor 15 s after its own limits, by `dev:stop` after about two minutes. Its applications are then found through the record |
| Process list | a signal to a **recorded** process needs a fresh list. The one exception, as in §3.6: the process host, and the supervisor for its Docker commands, signal their own direct child through its handle, and the rest of its group until the first clean-up after its end is over. Members of a group count as ours only while its recorded leader lives, or if they were recorded themselves |
| One implementation | `outcome.mjs` for start, stop and status; `ending.mjs` for start and stop |

**Full disk (owner decision):** writes for display never stop anything. The lock record, the process record and the key inventory must be written before something new starts, so a start ends in order. While
running, the lease cannot be renewed, which suspends forwarding and ends the environment after 60 s. The shutdown needs no successful write. `dev:stop` works without its lock when the lock file cannot be
created, for lasting errors only (full disk, no write access): no start can take the lock either, and all its actions may be repeated. It looks for a newer run before it stops containers and before it judges the end; if there is one, it ends that run like a normal `dev:stop`. The record stays open and the exit code is 1.
**Limitation:** closing the record, and any start, need some free space.

### 13.3 Disk space (new check)
10 GB or more: PASS; 3 GB up to 10 GB: WARN; less than 3 GB: FAIL, which blocks `pnpm dev` only. The Doctor always finishes its other checks. The file systems of the
home directory, checkout, temporary files and, on Linux, Docker's data are compared, and the smallest decides. Nothing is deleted or pruned. **Limitation:** the fill level of Docker Desktop's
internal virtual disk is not visible from outside, and its folder on macOS is not opened because it belongs to another app. Reason: during an acceptance run the nearly full disk of the owner's Mac filled up and Docker Desktop crashed (section 14).

### 13.4 Row E6: not met, known Portal defect
`/de/login` must show the 404 page, but answers 500 behind HTTPS. The owner accepts this as a known limitation of the Portal for this work package.
- **Independent of this work:** reproduced on an export of the unchanged main `e21f6f9`, without the edge, the guard or anything else of `packages/dev-env`:

  | Request to `next dev` and to `next build` + `next start` (16.4.6) | Expected | Actual |
  |---|---|---|
  | `/de/login`, `/de/w/x` | 404 | 404 |
  | the same with `X-Forwarded-Proto: http` | 404 | 404 |
  | the same with `X-Forwarded-Proto: https` | 404 | **500** |
  | `/en/login`, `/en/unknown-page` with `X-Forwarded-Proto: https` | 200, 404 | 200, 404 |

  Steps: `pnpm install --frozen-lockfile`, start the Portal, `curl -i -H "X-Forwarded-Proto: https" http://127.0.0.1:<port>/de/login`.
- **Cause as far as shown:** `apps/portal/proxy.ts` rewrites to an absolute address on `request.nextUrl.origin`, which is then `https://localhost:<port>`. Next.js treats it as another
  server and connects to its own plain-HTTP port with TLS: "Failed to proxy https://localhost:<port>/unsupported-locale … wrong version number". The production build
  shows the same, so a deployment behind an HTTPS proxy is probably affected; no deployment was tested.
- **Exception in the suite:** only `/de/login`, only status 500, only together with exactly one new log line of that text (`acceptance/known.mjs`, with its own tests). It is
  reported as "NOT MET", never as passed. Every other 500 fails the suite.
- **Proposed work package PORTAL-FIX-01** (needs its own authorization; order: DEVX-01-T02, PORTAL-FIX-01, N01): "Unsupported locale returns HTTP 500 behind HTTPS edge". Done when these
  addresses answer 404 with the approved not-found page behind HTTPS, the exception above is removed, and E6 passes.

## 14. Implementation evidence
Implemented 2026-12-22 on branch `task/DEVX-01-T02-dev-lifecycle`, baseline main `e21f6f95797a6f9168257e33ddecc95d5b2d758f`. **Delivered code: `2ed21b60b439c491112eac1e2fb666f125190986`**; later commits change
tests and this note only. Machine: owner's Mac (arm64, 16 GB), macOS, Node.js 26.13.1, pnpm 9.15.9, .NET SDK 10.0.405, Docker 29.3.1, Compose 5.1.1, trusted development certificate.

### 14.1 Acceptance criteria
| AC | State | Proof |
|---|---|---|
| AC1–AC3 | met | A1, A2, A7, A8, S1, S2; 14.4 and 14.5 |
| AC4, AC5 | met | A7, A9, A10, K1, K2, S1–S11. A wrong role password or a missing email key can be noticed only after the containers have started, as designed; the applications and migrations have not |
| AC6, AC7 | met | C1, L1–L5, P1–P12, `ownership.test.mjs`, `stopping.test.mjs`, A9, A11 |
| AC8 | met | A12, GU10, GU14, X1 |
| AC9 | met | §5.1; all seven requirements have the tests named there |
| AC10 | **met except E6** | 14.4. **E6 is not met:** existing Portal defect, deferred by the owner to PORTAL-FIX-01 (13.4). A13 (Safari sign-in): **PASS**, manual check done and reported by the owner on 2026-12-22 |

### 14.2 Automated tests
- **220 tests in `packages/dev-env`: 219 passed, 0 failed, 1 skipped** (P12, for Linux only; CI runs it). One other test runs on macOS only: "a group number is no proof any more". All 79 rows of section 7 for automated tests have at least one test that carries the row's id.
- Tests were written before or together with the code. For the two findings of review round 4 the failing tests came first and were run against the unchanged code: both failed as described.
- **Deliberate faults:** 196 single changes to the code, each in a throwaway copy; each must make a named test fail. **All 196 were caught** in the final round on the delivered code. Counter-check: the 140 different test selections used for this all pass in an unchanged copy. Along the way some faults were not caught at first; each led
  to a stronger or new test.
- **Repository checks:** 305 script tests, repository hygiene and the CI classification tests passed with all files tracked by Git.
- **Really full disk:** besides the fault injection, stop, waiting window and recovery after a crash were run on a 40 MB disk image that was completely full. Everything ended, exit code 1, no
  stack trace; with space again `dev:stop` closed the record. The owner's disk was not filled for this.

### 14.3 What changed against the approved design
Approved by the owner afterwards: section 13. Smaller differences, for the owner's information:
| Topic | Design | Implementation |
|---|---|---|
| Order of checks | §3.4 | an own step "Database checks" comes before anything that changes an existing database; sessions and migrations are checked again directly before the Migrator |
| Stopping containers | Compose command | `docker stop` by name, after comparing engine and instance label: needs no file and touches no other container |
| Missing database | – | only the server's own answer counts; a query to the database `postgres` asks for it |
| `dev:status` | uptime, log and phase per service | one address per service, the time since "ready", the log folder and notes |
| Limits | §3.4 | containers up to 10 minutes; "Checks" has no limit of its own, each command in it has one |
| SIGHUP | §3.9 | the same full stop as Ctrl+C |
| Files | §6 | also `change`, `disk`, `ending`, `engine`, `execute`, `failure`, `gate`, `host-client`, `identity`, `infrastructure`, `lease`, `outcome`, `reader`, `recovery`, `runs`, `safety`, `signal`, `web`, `write`; no `processes.mjs` |
| Controls of the real-service rows | A4: "Worker stopped", "API started from `/`"; A9: delete a row | not part of the suite. For A9 it asks for a marker that does not exist instead. That the Templates request needs the development configuration was seen in the design experiments (section 8), not in this suite |
| Broken states in A10 | "each of S1–S11 on real volumes" | eight states and the lost volume; the others, for example the link (S9), only in the automated tests |
| Edge key | run folder | in its `config` subfolder, which is removed at the end |

### 14.4 Real services
Complete run on the delivered code, on a disposable instance with its own project, ports, volume, state and copy of the checkout: **26 of 27 checks passed, 0 failed, E6 not met.**

| Id | Result |
|---|---|
| A1 | every listener on loopback only |
| A2 | Portal and Marketing, Turkish and English, trusted certificate, no override |
| **E6** | **not met:** `/de/login` answers 500 instead of 404 (13.4) |
| A3 | registration, email in Mailpit, verification, sign-in (tr, en); sign-out ends the session, the old cookie is refused |
| A4 | workspace, audit entry written by the Worker, Templates request accepted (tr, en) |
| A5 | `__Host-` cookies, Secure, HttpOnly; missing token and foreign origin refused; on port 3444 nine forged requests, several with real credentials, cookies and token, and an upgrade refused, nothing changed in the database |
| A6 | hot reload through the edge; the browser never sees the key |
| GU11 | real restart of Next.js's server: no direct request got past the guard |
| GU13 | frozen Portal: forwarding suspended, 503, status 1; resumed after both proofs. No suspension in normal use |
| A7 | stop and start: marker record, session, secrets and keys unchanged; build reused |
| B3 | another Docker selection in the terminal: status and stop use the recorded engine |
| A9 | supervisor killed; host killed; both killed; Portal silent for 60 s; database container stopped: marker, session, keys and volume unchanged after each |
| A10 | eight broken states refused without any change; the volume and its content survive `docker compose down -v`; a lost volume is reported, not replaced (disposable instance only) |
| A12 | no secret, key, emailed token or cookie in output, logs, arguments, environments, pages, scripts or build files |
| A13 | **PASS:** sign-in with Safari on the owner's Mac. Done by hand by the owner and reported on 2026-12-22; not part of the suite and not observed by the implementer |
| A11 | all other containers, volumes, networks and listeners, user secrets, certificates and `~/.docrelay` unchanged |

**Volume identity and content are proven separately:** identity by label and creation time, content by a marker workspace that is read back from the database after every restart, crash and Compose command.

**Measurements** (this run). Conditions: the container images and NuGet packages were already on the Mac, so no download is included; the suite's C1 had interrupted the setup once before, so the measured cold start resumes it.
Memory is the sum of resident sizes of all applications, so shared pages count more than once; the supervisor and Docker's own virtual machine are not included.
| | Result |
|---|---|
| Cold start (setup with the .NET build) | **59.7 s**, of which the build 39.3 s, containers 6.3 s, Portal and HTTPS 7.2 s |
| Warm start | **14.3 s** (another run under load: 40.2 s) |
| Applications, peak | **2.7 GB** |
| Applications, steady after the user flows | **2.2 GB** (1.3 to 2.2 GB in five runs) |
| Containers | PostgreSQL 50 MiB, Mailpit 18 MiB |
| Stop | about 3 s |

### 14.5 Real default instance (decision O5)
Once on the owner's Mac through `pnpm dev`, `pnpm dev:stop` and `pnpm dev:status`, synthetic data only:
- First start, a real first setup, 58.3 s (.NET build 41.1 s; from the run's own `run.json`), later starts 14.6 s and 13.6 s. Product code as delivered (`3089e86`); only the acceptance suite changed afterwards.
- Registration, email, verification, sign-in, workspace and the Worker's audit entry; then stop, start: marker, session, secrets, keys and volume identical; then Ctrl+C.
- Everything else on the Mac was unchanged, including the manual environment `docrelay-c01-manual` and its folder.
- **Kept as decided:** volume `docrelay-dev_postgres-data` and `~/.docrelay/dev/default`. The database holds two synthetic accounts and workspaces.
- The first attempt of this run stopped at the audit entry. The Worker had written it; the check itself looked before the page was drawn. The same mistake explained waits of up to 77 s in
  earlier suite runs. Corrected in both, then the run was completed.

Output of a later start:
```
Starting the DocRelay development environment

  Checks                          0.2 s
  Note: Disk space: only 5.5 GB free; needs 3 GB, better 10 GB
  Certificate                     0.0 s
  Saved state                     0.0 s  existing
  PostgreSQL and Mailpit          6.2 s
  Database checks                 0.2 s
  Database roles                  0.1 s
  .NET build                      0.3 s  unchanged, reused
  Migrations                      1.2 s
  API                             1.3 s
  Worker                          0.4 s
  Portal and HTTPS                1.9 s
  Marketing                       1.2 s
  Final check                     0.3 s

Ready after 13.6 s.

  Portal      https://localhost:3443
  Marketing   http://localhost:3401
  Emails      http://127.0.0.1:18470
  API         http://127.0.0.1:5480
  Logs        ~/.docrelay/dev/default.run/3/logs

Stop with Ctrl+C or pnpm dev:stop. Your data stays.

Stopping ...
Stopped. Your data stays.
```

### 14.6 Reviews
`code-reviewer` and `security-reviewer`, independent and read-only, on the actual diffs.
| Round | Head | Code review | Security review |
|---|---|---|---|
| 1 | `c2b0e2a` | 2 Blockers, 9 Minors | 1 Major (same as one Blocker), 8 Minors |
| 2 | `1432a23` | 1 Major, 5 Minors | no Blocker or Major, 4 Minors |
| 3 | `55ed799` | 1 Major, 2 Minors | 1 Major (a test that CI would reject), 1 Minor |
| – | – | owner decision: one shared conclusion (13.2) | |
| 4 | `b795692` | 1 Blocker, 1 Major, 3 Minors | 1 Major (same), 3 Minors |
| – | – | owner decision: the run record owns the resources (13.2) | |
| 5 | `320a5a3` | **no Blocker, no Major**, 6 Minors | **no Blocker, no Major**, 5 Minors |
| 6 (fixes) | `d56cac5` | no finding above nit | no Blocker, no Major, 2 Minors |
| 7 (fixes) | `8dd78df` | no finding above nit | no Blocker, no Major, 1 Minor |
| 8 (fixes) | `7c053d6` | no Blocker, no Major, 1 Minor | no Blocker, no Major, the same Minor |
| 9 (delivered code) | `2ed21b6` | delta correct, no Blocker or Major; 6 Minors in this note, corrected | no Blocker, Major or Minor in the code; corrections to this note and the guide, made |

Findings that mattered, all fixed:
- **Interrupted recovery lost the record of a crashed run;** unanswered Docker counted as stopped (round 1).
- **A failed query was reported as "database missing",** with advice to start over (round 2).
- **"Stopped" before the containers were examined** (round 3).
- **After a switched Docker context, stop looked at the wrong engine and said "Stopped";** a run gave up its record although a process was left (round 4).

**Found by an own test, not by a review:** `dev:stop` crashed with an internal error (exit code 2, records kept) when the process list stayed unreadable during a recovery, and it could then have used an outdated list for a
SIGKILL. It was in the code since the first version. Fixed in `8dd78df`: without a fresh list nothing is signalled.

### 14.7 Open points and known limits
**Deferred:** E6 stays **not met** until PORTAL-FIX-01, which needs its own authorization (13.4).

**Accepted by the owner on 2026-12-22, for local development only.** This is no acceptance for a shared or production environment:
- A lock file that somebody deletes by hand while a newer one exists is not noticed.
- Docker commands other than `up` are not in the run's record. They are short, but the supervisor enforces their time limit: after its crash one can go on until it ends by itself or its container stops.
- After a start without any records of earlier runs, a leftover process that has neither a port nor a database session stays unnoticed, and a later stop can say "Stopped.". The start prints a note about it.
- A helper process that moves to its own session within the first 15 seconds, before it was recorded, is neither known nor ended. No program of this environment is known to do that.
- The names of applications that had to be killed are saved only when a run ends as "stopped". If it ended as "unknown" (Docker silent) or its record could not be written (full disk), `pnpm dev` exits 1 and says so, but a
  later `dev:stop` that finds everything ended can exit 0.
- If the process list fails for several seconds, "Had to be killed" can name a process that was in fact left alone; the exit code is 1 and the final look is right.

**Further limits, covered by the same acceptance** (guide, "Security limits of the local environment"): forwarded headers on port 5480 (O6, local development only, no acceptance for a shared or production environment); programs of the same
user; takeover of port 3444 during a restart of Next.js on a shared computer, now including the key without browser activity (13.1). Mailpit has no login, so on a shared computer every
local user can read the synthetic emails with their links; it is the same in the manual environment.

**Not verified:** a real second Docker engine (simulated; the real run used another selection in the terminal); Linux beyond the automated tests in CI.

### 14.8 Incident during verification
At 16:15 on 2026-12-22 an acceptance run, together with other work on an already 98 % full disk, used up the free space. Docker Desktop's virtual machine crashed and all containers stopped. The owner chose that it
should be restarted; its normal quit hung, so the remaining Docker process was ended and Docker reopened.
- **Nothing was lost:** all 16 other containers and 126 volumes were there afterwards. The containers `docrelay-c01-manual-*` and `docrelay-i01t04-verify-mailpit-1` came back by themselves.
- **Still stopped,** because they have no restart rule: `t02t03-mail`, `t02t03-pg`, `docrelay-smoke-mail-1796825352`, `docrelay-smoke-pg-1796825352`, `docrelay-i01-1796709137`.
- **Consequence:** the disk check (13.3), and the suite now needs 4 GB, watches the space and removes its own instance also when it is interrupted.

### 14.9 Measurement (`DEVELOPMENT_WORKFLOW.md` §10)
| | |
|---|---|
| Owner interactions | 9: design instruction; approval of revision 3 with conditions; answer on port 3444 (new design round); approval of revision 4; Docker restart; decisions after review round 3; decisions after round 4; owner prerequisites (SDK, certificate); acceptance of the open points and the Safari check |
| Owner rounds that found a Blocker or Major | none so far |
| Blockers and Majors before implementation | architect review: 10 Majors in round 1, none later |
| Blockers and Majors after implementation | reviewers: 3 Blockers and 4 Majors in rounds 1–4 (counted once when both reported the same), none from round 5 on |
| Duration | approval of revision 4 at 15:44, first version for review 16:12, delivered code 19:45 (2026-12-22, local time; includes about 80 minutes of waiting for decisions) |
| Rework after the first version for review | 10 commits, 3 h 33 min |
| CI | three runs up to `e9cc377`, 108.7 job minutes: #431 failed (40.0), #432 (28.8) and #433 (39.9) passed; see 14.10 |

Results from a single task are anecdotal.

### 14.10 CI
**Run #431** (`dd681a0`): classification, hygiene, API contract, Portal, Marketing, UI and Identity end-to-end jobs passed. Two jobs failed:
- **Three tests of `packages/dev-env` on Linux.** They depended on speed: the stand-in checks report "ready" before the stand-in applications have started, and one helper read a program's output before all of it had arrived. The product code was
  not the cause and is unchanged. The helpers now wait for the applications and for the complete output. To find every such test, all lifecycle files were run with applications that start 0.7 s late; that showed two more, also corrected.
- **`AccountAdmissionTests.PC_1`**, one of 4,180 .NET tests: at one moment it counted one waiting database session instead of two (`AccountAdmissionTests.cs:239`). This work changes no file below `src/`, `tests/` or `infra/`. No earlier run with this
  failure was found among those looked at. The cause is **not proven**; the test was not changed. If it recurs, it needs its own investigation.

**Runs #432 and #433** (`e9cc377`): all jobs and the CI gate passed; #433 ran because the pull request was marked ready. `packages/dev-env` on Linux: 220 tests, 219 passed, 1 skipped (macOS only). `AccountAdmissionTests.PC_1` passed in both without a change.

The commit that records the owner's acceptance changes this file only. Its own CI result is in the pull request.
