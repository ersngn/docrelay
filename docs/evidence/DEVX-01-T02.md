# DEVX-01-T02 — One-command local development environment

**Status: HIGH-risk design, awaiting owner approval. Nothing in this note is implemented.**
- **Authorization:** owner instruction of 2026-12-22: post-merge verification and design only.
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
                   ├─ Portal     next dev, 127.0.0.1:3444 (internal, decision O1) ─► API
                   ├─ Marketing  next dev, 127.0.0.1:3401
                   ├─ API        dotnet DocRelay.Api.dll, 127.0.0.1:5480 ─► PostgreSQL
                   └─ Worker     dotnet DocRelay.Worker.dll ─► PostgreSQL, Mailpit
Docker Compose project docrelay-dev (existing compose.yaml plus an override)
                   ├─ postgres   127.0.0.1:55470, volume docrelay-dev_postgres-data (external, labelled)
                   └─ mailpit    127.0.0.1:11470 (SMTP), 127.0.0.1:18470 (inbox)
```
- **Why a process host:** it alone starts children, each in its own process group. When the supervisor dies for any
  reason, the IPC channel closes and the host stops the children. Without it, a killed terminal would leave five
  processes behind.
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
| `default.run/` | lock, process record, logs, derived configuration files | disposable; configuration files are secret |
| `default.build/<checkout>/` | .NET build output and build stamp | disposable |

- **One source for secrets:** `secrets.json`. The files a process needs are derived from it at every start (§5.4) and
  removed at stop.
- **Backup unit:** `default/` together with the database volume. The disposable directories are never needed for it.
- `~/.docrelay` may already exist (it does on the owner's machine, with a manual environment's folder inside). T02
  changes neither its mode nor its other content.

### 3.3 State rules
**Before writing anything sensitive** (requirement 6), for `~/.docrelay`, `~/.docrelay/dev` and `default`: each must be a real
directory, not a link; owned by the current user; and not writable by others. `dev` and `default` must also be
inaccessible to others, **even when empty**. A directory that fails stops the start with a `chmod` or ownership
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
| any | Docker cannot answer | **stop**: unknown |

**First-time setup** is ordered so that every interruption is recognisable:
1. Write `secrets.json`, the two empty key directories and the manifest (`initializing`) into a temporary sibling directory,
   `fsync`, then rename it to `default`. State is therefore either complete or absent. The volume does not exist yet.
2. Create the volume with its label, then **read the label back**: `docker volume create` succeeds silently for an existing
   volume without changing its labels (measured).
3. Start the containers, bootstrap the roles with the saved passwords, migrate, start the API.
4. When everything is ready, record the inventory and set the phase to `ready` (atomic replace).

A leftover temporary directory was never used by any database. The next start, holding the lock, removes it only if its
name matches the pattern and it is ours.

**Key inventory:** the manifest records the file names per key directory. Rule: every recorded file must exist; additional
files are normal (the API rotates keys) and are added. It is updated when the environment becomes ready, every 30 seconds
while it runs, and at stop.
- `api-keys` holds at least one file before the phase becomes `ready`.
- `outbound-keys` stays empty until the first registration, because the API creates that key on first use. An empty inventory
  is therefore valid. **Residual gap:** a key that is created and lost within the same 30 seconds is not noticed.
- `GenerateKeys` is `true`, because this API is the one designated generating instance (ADR-015 A8.5). The inventory check
  runs before the API starts, so a lost ring stops the start instead of being replaced silently.

### 3.4 Startup sequence
One heavy step at a time (16 GB Mac). Each step has a time limit and prints one line.

| # | Step | Details |
|---|---|---|
| 1 | Lock | §3.6. If this environment already runs from this checkout: print the status, exit 0 |
| 2 | Checks | The Doctor's checks, called as functions. Every `FAIL` stops. These warnings also stop: certificate trust not full, saved state unknown, dependencies stale, containers of another checkout |
| 3 | Certificate | §3.5: identity, trust and key file |
| 4 | State | §3.3; first-time setup writes state and volume here |
| 5 | Infrastructure | `docker compose -p docrelay-dev -f infra/docker/compose.yaml -f packages/dev-env/compose.dev.yaml --env-file <derived> up -d --wait postgres mailpit` |
| 6 | Roles | §3.7 |
| 7 | Build | Skipped when the stamp matches; otherwise the three hosts one after another |
| 8 | Migrations | Refuse a database newer than this checkout, then run the Migrator once |
| 9 | API | Start, wait for `/health/live` |
| 10 | Worker | Start, wait for its evidence (§3.8) |
| 11 | Portal, then edge | Start `next dev`, then the edge; render `/tr/login` and `/en/login` through the edge |
| 12 | Marketing | Start `next dev`; render `/tr` and `/en` |
| 13 | End-to-end checks | §3.8; set phase and inventory; print the summary |

A failure in any step stops what this run started, in shutdown order, and exits 1. Containers that were already running
before this run are left running.

**Build reuse:** `dotnet build -c Debug --artifacts-path <build dir> -p:RestoreLockedMode=true --disable-build-servers
-nodeReuse:false`, with `DOTNET_GENERATE_ASPNET_CERTIFICATE=false`, because an SDK's first run may otherwise create a
certificate.
- Separate artifacts: `bin/` and `obj/` of the checkout, and tests running from them, are not touched.
- Locked restore: `packages.lock.json` is never rewritten.
- No build server stays in memory.
- Stamp: hash of path, size and modification time of all inputs (`src/**` without `bin`/`obj`, `global.json`,
  `Directory.*.props`, `.editorconfig`), the SDK version and the build arguments. Any difference builds; a doubt never
  skips.

Packages are not installed: missing or stale dependencies stop with the `pnpm install` command.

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
- **File checks before reading:** regular file, not a link, owned by the user, in a directory other users cannot enter. After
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
- Streams bodies, sets header and idle time limits, answers 502 while the Portal is down.
- Never sends HSTS: it would force HTTPS on every other `localhost` port. An upstream HSTS header is removed.
- Logs no URL, header or cookie.

The API still decides everything: HTTPS, exact origin, CSRF token, `__Host-` cookies. Only `127.0.0.1` is a known proxy. The
Portal's internal port can be reached on this computer without the edge; a request there can claim any forwarded header,
as with today's manual setup. It still needs the exact origin and a CSRF token.

### 3.6 Lock, process record and signals
**Lock:** numbered files `lock.<n>` in `default.run/`. A starter writes its content to a temporary file and hard-links it to
the next number; the link fails if the number exists. It then lists again and holds the lock only if its number is the
highest. A holder is alive if its recorded process identity (below) is alive. A clean exit marks the file as released; it is
not deleted, so a slow starter cannot reuse an old number. Older files are removed only by the current holder.

**Process identity:** process id, process group and the start time reported by the system (`ps` on macOS, `/proc` on Linux).
The host writes the record atomically right after each start.

**Signal rule (AC7):** a signal goes to a process group only if its leader is alive with the recorded start time, leads that
group and belongs to this user. Otherwise nothing is signalled and the remaining processes are reported with their ids.
There is no search by name or port.

| Event | Result |
|---|---|
| Supervisor killed, terminal closed | the host sees the closed channel and stops all children; the next command stops the containers |
| Host killed | the supervisor stops the children from the record, then stops the containers |
| Both killed at once | the next `pnpm dev` or `dev:stop` stops recorded children that pass the signal rule |
| Host killed between starting a child and recording it, together with the supervisor | the child is unknown; the next start reports its port as a conflict and signals nothing |
| One application process exits | the run is reported as failed with its log file, everything stops, exit 1 |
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
| PostgreSQL, Mailpit | Compose health checks; volume label; role check |
| API | live; `GET /api/v1/auth/csrf` through edge and Portal answers 200 with a `__Host-`, `Secure`, `HttpOnly` cookie (key ring, HTTPS chain) |
| API database path | one `POST /api/v1/auth/email/verify` with a malformed token answers 400 `VALIDATION_FAILED`. The shared rate limit runs first in the database, so 400 proves the `docrelay_control` connection. A database fault answers 5xx |
| Worker | process alive and an authenticated `docrelay_scheduler` session in `pg_stat_activity`. The email relay must not report event 43002, except `key_ring_unavailable` while `outbound-keys` is still empty. Once a key exists, a `docrelay_mailer` session is required |
| Portal | `/tr/login` and `/en/login` through the edge: 200, matching `lang`, certificate verified with that certificate as the only authority |
| Marketing | `/tr` and `/en`: 200, matching `lang` |

The database probe creates no user and no email. It writes one rate-limit counter per start.

### 3.9 Shutdown
Ctrl+C, `pnpm dev:stop`, `SIGTERM` and a closed terminal do the same:
1. Edge (5 s), then Marketing and Portal together (10 s).
2. API and Worker together (40 s; their own shutdown limit is 35 s).
3. Inventory update; derived configuration files removed.
4. `docker compose stop` for the two containers (30 s). Never `down`, never `-v`.
5. Lock released.

A process that exceeds its limit is killed (own group only) and named in the output. A second Ctrl+C skips the remaining waiting for
application processes; the database still stops normally. `dev:stop` is safe to repeat and exits 0 when nothing runs.

### 3.10 Commands

| Command | Exit codes |
|---|---|
| `pnpm dev` | 0 after a clean stop, or when it already runs from this checkout; 1 failure; 2 usage or internal error |
| `pnpm dev:stop` | 0 stopped or nothing to stop; 1 something could not be stopped; 2 as above |
| `pnpm dev:status` | 0 ready; 1 starting or degraded; 2 as above; 3 stopped |
| `pnpm dev:doctor` | unchanged |

`dev:status` is read-only: per service the state, address, uptime and log file; the checkout that runs it; phase and volume match.
No command takes options in T02. In particular, no option deletes data, resets credentials or skips a check.

## 4. Invariants and what enforces them

| # | Invariant | Enforced by |
|---|---|---|
| I1 | A secret is generated only when neither state nor volume exists | state rules; matrix S |
| I2 | An existing volume is never recreated, removed or relabelled | external volume; command allowlist has no `rm`, `down` or `prune` |
| I3 | A volume is used only if its label equals the manifest's instance id | state rules |
| I4 | A signal reaches only a verified own process group | one signalling function; matrix P |
| I5 | At most one start or stop acts at a time | lock |
| I6 | "Ready" is printed only after every check of §3.8 | supervisor state machine; matrix R |
| I7 | HTTPS only; client-sent forwarded headers never reach the Portal through the edge | edge; matrix E |
| I8 | The TLS key is never written by T02 | edge reads only; import guard (no write function in the edge) |
| I9 | Every listener is on loopback | constants; listener check in the acceptance suite |
| I10 | Secrets are not in arguments, output, logs or environments (exception §5.4) | configuration files; leak scan |
| I11 | Resources outside the project `docrelay-dev` are never changed | exact command allowlist with the project name; before/after comparison |

**Convention, not enforced:** the developer does not edit `~/.docrelay/dev` or change the containers by hand while the environment runs, and
backs up `default/` together with the volume.

**Command allowlists:** T01's read-only list stays as it is for the Doctor and `dev:status`. Commands that change something are in a second list that
only the start and stop modules can import; a test enforces this.

## 5. Security and failure handling

### 5.1 Traceability: mandatory requirements

| Requirement (`DEVX-01-T01.md` §9) | Design | Tests |
|---|---|---|
| 1 Prerequisite files | The Doctor checks `infra/docker/compose.yaml` and `infra/db/bootstrap-roles.sql` again. Both files become frontend CI inputs as well (decision O2), so the scope guard passes without an exception | D1, D2; `test_ci_scope` |
| 2 Volume identity | Random instance id as volume label and in the manifest; read back after creation | S1–S8, A9 |
| 3 Certificate trust | Start requires full trust itself; no HTTP fallback | T1–T4, A5 |
| 4 Private key | No export; .NET's own PFX read into memory; no `dev-certs` run on macOS | T5–T8, A12 |
| 5 Existing environments | Own project, ports, state and build output; signal rule; external volume | P4, P5, A11 |
| 6 State directory | Link, owner and mode checks before the first write, also for empty directories and parents | S9–S11 |
| 7 Own processes | Identity record; port owner compared with recorded groups | P6, D3 |

| T01 open finding | Design | Tests |
|---|---|---|
| Readable empty state directory | §3.3 | S10 |
| Owner of parent directories not checked | §3.3 | S11 |
| Expected key files per directory | Inventory in the manifest | S6, S7 |
| pnpm guards tested with one version only | `pnpm dev` never runs pnpm; the running version comes from the user agent. Stays an accepted limit of the directly started Doctor | – |
| Portal accessibility failure (transient) | Out of scope; recorded in T01 | – |

### 5.2 Failure modes

| Failure | What happens | What the developer is told |
|---|---|---|
| Docker not running | Nothing starts. T02 does not start Docker Desktop: that would also start other projects' containers | start Docker |
| Reserved port taken | Nothing starts, nothing is stopped | port, process name and id |
| Two starts at once | One wins; the other reports the running one | already starting |
| Crash during first setup | Every step leaves "absent" or "`initializing`, complete" | next start resumes |
| Database initialisation interrupted, container never healthy | Stop after the time limit; volume kept | log file; recovery section |
| Role password differs | Stop before migrations | role name; recovery section |
| Migration fails | Applications do not start; containers stop if this run started them | Migrator's exit code and log file |
| Database newer than the checkout | Stop before the Migrator | switch back to the newer branch |
| Build fails | Stop | log file, compiler error lines |
| Portal or Marketing does not compile | The rendering check fails; stop | log file |
| `next dev` already runs for this app in this checkout | Next.js itself refuses; stop | which app |
| API answers live, database path broken | Not ready; stop | failed check |
| Worker alive but idle because of configuration | No scheduler session; not ready; stop | failed check |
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
| Edge | TLS key | reads .NET's file |
| Portal, Marketing | none | – |

- **Isolated user secrets:** ASP.NET Core in `Development` reads user secrets that every checkout shares. T02 points `APPDATA` to its own
  directory, where .NET looks first. A manual environment's secrets are then neither read nor changed (measured).
- **Child environments** are built from a short list, not inherited.
- **Logs:** EF Core command logging is set to `Warning`. Verification links carry the token after `#`, so it never reaches a request log.
- **Output:** the CLI prints its own messages. From logs it shows at most compiler errors, after replacing every known secret value and
  applying the Doctor's sanitizer. Otherwise it names the log file.

These measures protect against other users, accidental sharing and repository leaks. They do not protect against another program running as the
same user.

### 5.5 ADRs, CI and scope
- **ADR amendments: none.** ADR-015 A7.5 accepts an HTTPS portal origin; ADR-015 A6.5 and the deferred edge row of ADR-014 ask for an edge that
  overwrites both headers; ADR-015 A8.5 allows one designated generating instance. The production edge stays open; this development edge is
  no evidence for it.
- **CI classifier: one change, decision O2.** The workflow file does not change.

## 6. Exact file changes

| File | Change |
|---|---|
| `package.json` | scripts `dev`, `dev:stop`, `dev:status` |
| `packages/dev-env/package.json` | script `acceptance` |
| `packages/dev-env/compose.dev.yaml` | new: external volume, `restart: "no"` |
| `packages/dev-env/src/settings.mjs` | instance description (project, ports, directories), internal Portal port |
| `packages/dev-env/src/run.mjs` | second allowlist for changing commands |
| `packages/dev-env/src/state.mjs` | manifest version 2, label instead of `CreatedAt`, inventory, directory safety |
| `packages/dev-env/src/docker.mjs`, `ports.mjs`, `certificate.mjs`, `workspace.mjs`, `doctor.mjs`, `cli.mjs` | label query, own ports, fingerprint and result codes, prerequisite files, new commands |
| `packages/dev-env/src/{lock,processes,process-host,edge,secrets,database,build,services,readiness,start,stop,status}.mjs` | new |
| `packages/dev-env/test/*.test.mjs` | new and extended tests |
| `packages/dev-env/acceptance/*.mjs` | new: real-service suite, started only by its own command |
| `scripts/ci_scope.py`, `scripts/tests/test_ci_scope.py` | decision O2 |
| `docs/development/LOCAL_ENVIRONMENT.md`, `docs/development/CI_EXECUTION_POLICY.md` (if it lists the rule), `README.md` | documentation |
| `docs/evidence/DEVX-01-T02.md` | implementation evidence |

The acceptance suite drives a browser with the Playwright version already pinned for the Portal; it is resolved from `apps/portal`, so no dependency
is added.

## 7. Test matrix
**U** = unit or process test with fake tools; runs in CI on Linux through `pnpm verify`. **A** = real services; runs locally on request. "Control" is
the deliberate fault that must make the test fail.

| Id | Kind | Scenario | Expected | Control |
|---|---|---|---|---|
| S1 | U | no state, no volume | setup in the order of §3.3 | write the manifest last, after the volume |
| S2 | U | crash injected after each setup step | next start resumes with identical secrets, or starts fresh only if no volume exists | generate secrets on resume |
| S3 | U | volume without state | stop before any changing command | treat as first setup |
| S4 | U | label missing, different, or volume created by someone else between check and creation | stop | skip reading the label back |
| S5 | U | `ready` state, no volume | stop | recreate the volume |
| S6 | U | recorded key file missing | stop before the API starts | compare only "not empty" |
| S7 | U | new key file after rotation | accepted and recorded | exact comparison |
| S8 | U | Docker cannot answer | stop, "unknown" | map to "absent" |
| S9 | U | link in any of the three directories | stop, nothing written | remove the link check |
| S10 | U | empty state directory readable by others | stop, nothing written | check only when not empty |
| S11 | U | parent owned by another user or writable by others | stop, nothing written | mode check only |
| L1 | U | two starters released at the same moment, 50 rounds | exactly one holder | omit the second listing |
| L2 | U | stale lock, reused process id with another start time | taken over; the other process untouched | compare the id only |
| P1 | U | supervisor killed (`SIGKILL`) | no process of any group remains, including grandchildren | host ignores the closed channel |
| P2 | U | host killed | supervisor stops all children | – |
| P3 | U | both killed, then `dev:stop` | recorded children stopped | skip recovery |
| P4 | U | recorded id now belongs to a foreign process | not signalled, reported | drop the start-time check |
| P5 | U | foreign process on a reserved port | start refused, process alive | – |
| P6 | U | Doctor while the environment runs | own ports `PASS`, foreign listener `FAIL` | treat every busy port as ours |
| P7 | U | child ignores `SIGTERM` | killed after its limit, reported, exit 1 for `dev:stop` | – |
| T1 | U | trust none, partial, unknown | start stops for each | accept a warning |
| T2 | U | expired, missing, wrong host | start stops | – |
| T3 | U | plain HTTP to the edge port | no page, no redirect | – |
| T4 | U | no code path opens an HTTP listener for the Portal address | source and listener check | – |
| T5 | U | PFX is a link, foreign-owned, or in an open directory | stop, file not read | remove the check |
| T6 | U | PFX with another fingerprint | stop | skip the comparison |
| T7 | U | PFX missing | stop with instruction; no `dev-certs` call | – |
| T8 | U | edge module imports no writing function; no `dev-certs` command in any allowlist except T01's Linux query | source check | – |
| E1 | U | client sends `Forwarded`, `X-Forwarded-*`, `X-Real-IP`, repeated and mixed case | upstream sees only the edge's values | append instead of overwrite |
| E2 | U | wrong `Host`, IP address as host | 421 | – |
| E3 | U | upgrade: right path and origin; wrong path; wrong origin; client closes early | forwarded; refused; refused; both sides closed | drop the origin check |
| E4 | U | upstream down, slow or closing early; client aborts | 502 or closed; no leaked socket; edge survives | – |
| E5 | U | upstream sends HSTS | removed | – |
| R1 | U | each readiness check fails in turn | never "ready"; stop; exit 1 | ignore one check |
| R2 | U | Worker reports 43002 with each reason, ring empty and not empty | only `key_ring_unavailable` with an empty ring passes | accept every reason |
| B1 | U | unchanged inputs; changed, added, deleted input; other SDK | skip; build for each other case | stamp by commit id |
| M1 | U | applied migration unknown to the checkout | stop before the Migrator | – |
| M2 | U | Migrator exits 1 or 2 | applications not started | – |
| D1 | U | a prerequisite file is missing | Doctor `FAIL` | – |
| D2 | U | the real Compose file and script still have the services, health checks, variables and password settings T02 uses | pass | rename a setting |
| D3 | U | Doctor and `dev:status` issue only read-only commands; they cannot import the changing list | pass | import it |
| C1 | U | Ctrl+C, twice, and `SIGHUP`, in each startup step | clean stop in order, lock released | – |
| X1 | U | known secrets in child output and errors, plain, Base64 and URL-encoded | never printed | sanitizer off |

| Id | Kind | Scenario (real PostgreSQL, Mailpit, API, Worker, `next dev`, required SDK, synthetic data) |
|---|---|---|
| A1 | A | first start on a clean instance; every listener on loopback; duration and peak memory recorded |
| A2 | A | Portal `/tr` and `/en` pages and Marketing `/tr` and `/en` render in Chromium without certificate override |
| A3 | A | registration, email in Mailpit, link opens the Portal address, verification, sign-in, sign-out, old cookie refused; TR and EN |
| A4 | A | workspace creation, then its audit entry visible: the Worker processed it |
| A5 | A | cookies are `__Host-`, `Secure`, `HttpOnly` and invisible to scripts; missing token, foreign origin and direct HTTP to the internal port refused |
| A6 | A | hot reload of a Portal page through the edge's WebSocket (temporary edit in a scratch copy) |
| A7 | A | stop and start: same user signs in, session still valid, workspace present, no secret or key file changed, build skipped |
| A8 | A | second `pnpm dev`; `dev:status` in each state; `dev:stop` twice |
| A9 | A | kill supervisor; kill host; kill both; stop the database container; then recover with data intact |
| A10 | A | each broken state of matrix S on real volumes; compare volume and state before and after: identical |
| A11 | A | before/after comparison of all other containers, volumes, networks, listeners, user secrets and `~/.docrelay` content; a dummy manual environment keeps answering |
| A12 | A | scan output, logs, arguments, environments and `$TMPDIR` for every secret, emailed token, cookie and new keychain file |
| A13 | A | Safari on the owner's Mac: sign in once (manual, owner) |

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

## 9. Owner decisions

| # | Decision | Recommendation |
|---|---|---|
| O1 | An internal port for the Portal's `next dev` behind the edge. It was not in the approved list, and `next dev` cannot listen on a socket file | `127.0.0.1:3444` |
| O2 | `infra/docker/compose.yaml` and `infra/db/bootstrap-roles.sql` additionally select the frontend CI jobs (two paths in `scripts/ci_scope.py`, with their test). This is stricter, not looser; changes to these two files then run more jobs | Approve |
| O3 | Partial certificate trust, which is common on Linux when one browser store is missing, blocks `pnpm dev` | Block |
| O4 | Prerequisites for final acceptance, done by the owner: install SDK 10.0.405 and run `dotnet dev-certs https --trust` once | Before the acceptance runs |
| O5 | One final run of the real default instance on the owner's Mac. It creates `~/.docrelay/dev/default` and the volume `docrelay-dev_postgres-data`, which then stay | Approve |

## 10. Risks and estimate
- **Limits:** Linux gets the U tests in CI, not the real-service suite. Memory with both `next dev` servers is not measured yet (A1 does).
  The internal PFX location can change in a later .NET version (the start then stops).
- **Estimate** (the main session's own working time, without CI, reviews and owner steps): implementation and U tests about 45–75 minutes;
  acceptance runs and fixes about 45–90 minutes. One PR.

## 11. Architect review
Pending.

## 12. Owner approval
Pending. To be recorded with date, commit of this note and the main commit it was reviewed against.
