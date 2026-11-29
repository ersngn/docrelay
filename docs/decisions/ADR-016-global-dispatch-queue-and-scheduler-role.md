# ADR-016 — Global dispatch queue, the `docrelay_scheduler` role and worker authorization (F04)

- **Status:** Proposed, for owner approval before the privileged scheduler path is implemented (F04,
  owner decision 1, 2026-11-29).
- **Date:** 2026-11-29
- **Owner:** product/engineering owner. A security review is required before the first production
  environment (ADR-013 deferred decisions).
- **Story:** F04 — Outbox, inbox ve job runtime (F04-T01..T04)
- **Impacted specs:**
  - ADR-013: decision 1 (roles) and the deferred row "Scheduler / worker claim role and the `messaging`
    schema → F04".
  - ADR-015 §9 (catalog invariants) and §10 (test conventions).
  - ADR-014 decision 1, as amended by "F04 amendment: transaction/unit of work".
  - Database Design §02 "Global scheduler" and §08 `messaging.*`.
  - SAD §09.

## Context
Database Design §02 and §08 require a **global, narrow scheduler envelope**: `messaging.dispatch_queue`,
with "workspace hint, job id, lease and retry metadata only", a "dedicated scheduler role only; API
enqueue capability separated", and "tenant payload opened only in a scoped transaction".

The tenant runtime role cannot discover work across workspaces, because RLS shows it one workspace at a
time. Some role must therefore see queue metadata across tenants without seeing any tenant data. ADR-013
assigned that role, and the `messaging` schema, to F04.

The queue is a **non-tenant table**, so ADR-015 §9 requires an explicit, reviewed catalog exception
and exact policies. This ADR defines them.

## Decisions

### 1. Role `docrelay_scheduler`
| Attribute | Value |
|---|---|
| Login | LOGIN, its own credential and connection string (`ConnectionStrings:DocRelayScheduler`) |
| Privilege attributes | NOSUPERUSER, **NOBYPASSRLS**, NOCREATEROLE, NOCREATEDB, NOREPLICATION, NOINHERIT |
| Memberships | none, in either direction |
| Ownership | owns nothing: no database, schema or relation |
| Database | `CONNECT` only; no `CREATE` and no `TEMP` |
| Schemas | `USAGE` on `messaging` only. No `public`, no module schema and no `workspace` schema |
| Tables | only the `messaging.dispatch_queue` column grants in §3 |
| Settings | no role or database defaults; `app.workspace_id` / `app.user_id` are never set |

- **Created by** `infra/db/bootstrap-roles.sql`, with ADR-013 decision 1 drift handling:
  - attributes, memberships, database privileges and settings are **repaired**, then asserted;
  - **fail closed** on default privileges granting it anything, or on it owning any object.
- **`SchedulerDataSource`** (BuildingBlocks.Infrastructure, `internal` raw source) refuses a physical
  connection unless all of the following hold:
  - `session_user = current_user = docrelay_scheduler`;
  - no SUPERUSER, BYPASSRLS, CREATEROLE or CREATEDB, and no memberships;
  - no ownership;
  - no preset `app.workspace_id` or `app.user_id`.

  Like `RuntimeDataSource`, it forces `Enlist`, `NoResetOnClose`, `Multiplexing`, `IncludeErrorDetail` and
  `LogParameters` off.
- **Separate connections:** the scheduler and runtime data sources never share a pool or connection. A
  worker uses the scheduler connection for queue metadata **only**, and opens tenant work exclusively on
  the runtime data source.

### 2. `messaging.dispatch_queue`: shape and database-enforced invariants
These are the columns from Database Design §08 (no payload, no PII):

| Column | Type / default | Notes |
|---|---|---|
| `id` | `uuid` PK, app UUIDv7, `CHECK (COALESCE(uuid_extract_version(id), 0) = 7)` | |
| `workspace_hint_id` | `uuid NOT NULL` | Tenant pointer; a hint, never authority on its own |
| `job_id` | `uuid NOT NULL` | Opaque tenant job id |
| `status` | `varchar(48) NOT NULL DEFAULT 'queued'`, `CHECK (status IN ('queued','running','succeeded','failed','dead','cancelled'))` | `job_status` (Database Design §09) |
| `available_at` | `timestamptz NOT NULL DEFAULT now()` | Due time |
| `lease_until` | `timestamptz NULL` | |
| `lease_token` | `uuid NULL` | Fencing token |
| `attempt_count` | `integer NOT NULL DEFAULT 0` | |
| `max_attempts` | `integer NOT NULL DEFAULT 8` | |
| `created_at` | `timestamptz NOT NULL DEFAULT now()` | |

**Constraints:**
- `UNIQUE (workspace_hint_id, job_id)` (Database Design §08).
- `CHECK (attempt_count >= 0 AND max_attempts > 0)`.
- `CHECK (status <> 'running' OR (lease_token IS NOT NULL AND lease_until IS NOT NULL))`.
- **Composite binding FK** (owner requirement): `FOREIGN KEY (workspace_hint_id, job_id) REFERENCES messaging.jobs (workspace_id, id) ON DELETE RESTRICT`.
  - `messaging.jobs` has `UNIQUE (workspace_id, id)`.
  - Referential-integrity checks bypass RLS by design. So the database itself guarantees that **every
    pointer names a real job of exactly that workspace**, whichever role inserts it.
  - A forged or cross-tenant `(hint, job)` pair cannot exist.
- **Registry FK:** `FOREIGN KEY (workspace_hint_id) REFERENCES workspace.workspaces (id) ON DELETE RESTRICT`
  (Database Design §08).
- **Indexes:** `(available_at, id) WHERE status = 'queued'` and `(lease_until, id) WHERE status = 'running'`.

### 3. Exact policies and grants (no `TO PUBLIC`, no OR-combination surprises)
Table settings: ENABLE + FORCE RLS. `scope` = `NULLIF(current_setting('app.workspace_id', true), '')::uuid`.

| Policy (PERMISSIVE) | Command | Roles | USING | WITH CHECK |
|---|---|---|---|---|
| `dispatch_enqueue` | INSERT | `docrelay_app` | n/a | `workspace_hint_id = scope AND status = 'queued' AND lease_token IS NULL AND lease_until IS NULL AND attempt_count = 0` |
| `dispatch_claim_select` | SELECT | `docrelay_scheduler` | `status IN ('queued','running')` | n/a |
| `dispatch_claim_update` | UPDATE | `docrelay_scheduler` | `status IN ('queued','running')` | `status IN ('queued','running','succeeded','failed','dead','cancelled')` |

**Why these policies can't combine badly:** every policy names exactly one role. For each role and
command, exactly one policy applies, so OR-combination cannot widen access.
- The runtime role has **no** SELECT or UPDATE policy, so it cannot read or modify any pointer, including
  its own.
- The scheduler has no INSERT or DELETE.

**Grants** (column-level; nothing else on any table):

| Role | Privileges on `messaging.dispatch_queue` |
|---|---|
| `docrelay_app` | INSERT (id, workspace_hint_id, job_id, available_at, max_attempts) |
| `docrelay_scheduler` | SELECT (id, workspace_hint_id, job_id, status, available_at, lease_until, lease_token, attempt_count, max_attempts); UPDATE (status, available_at, lease_until, lease_token, attempt_count) |
| PUBLIC | none |

- **`docrelay_scheduler` holds no privilege on any other relation**, including `messaging.jobs`,
  `outbox_messages`, `inbox_messages`, `idempotency_requests` and `workspace.*`. Its UPDATEs touch no FK
  columns, so they never trigger an RI lookup.
- **Pointer purging** is unresolved under **D-05**: no DELETE grant and no purge job. Terminal rows stay
  out of the claim indexes.

### 4. Claim, fencing, renewal and completion (scheduler connection, parameterized)
1. **Claim:**
   ```sql
   UPDATE messaging.dispatch_queue
   SET status = 'running', lease_token = $token, lease_until = now() + $lease, attempt_count = attempt_count + 1
   WHERE id IN (
     SELECT id FROM messaging.dispatch_queue
     WHERE (status = 'queued' AND available_at <= now())
        OR (status = 'running' AND lease_until < now())
     ORDER BY available_at, id
     LIMIT $batch
     FOR UPDATE SKIP LOCKED)
   RETURNING id, workspace_hint_id, job_id, attempt_count, max_attempts;
   ```
   **Exhausted rows are claimed too, never skipped.** A claim that returns
   `attempt_count > max_attempts` goes to **dead-letter finalization** (step 5), not execution. This
   matters because the tenant job row must also reach `dead`, and only a scoped tenant transaction can
   write it. A sweep that marked only the pointer would leave the job inconsistent. Finalization is
   cheap, so exhausted rows cannot starve eligible ones.
2. **Renewal:** long jobs heartbeat every `lease / 3` with
   `UPDATE … SET lease_until = now() + $lease WHERE id = $id AND lease_token = $token AND status = 'running'`.
   If that affects 0 rows, the lease was lost: the worker stops and does not commit tenant work.
3. **Completion:**
   ```sql
   UPDATE … SET status = $terminal, lease_token = NULL, lease_until = NULL
   WHERE id = $id AND lease_token = $token AND status = 'running';
   ```
   Here `$terminal` is `succeeded`, `dead` or `cancelled`.
4. **Retry:**
   ```sql
   UPDATE … SET status = 'queued', available_at = now() + $backoff, lease_token = NULL, lease_until = NULL
   WHERE id = $id AND lease_token = $token AND status = 'running';
   ```
   Backoff is full jitter, `random(0, min(cap, base · 2^(attempt−1)))`, with base 2 s and cap 15 min,
   both configurable.
5. **Dead-letter finalization:** in the tenant scope (§5), set `messaging.jobs.status = 'dead'` and
   `last_error_code` to a **redacted stable code** (`attempts_exhausted`, `handler_failed`,
   `payload_invalid`, `timeout`, `scope_mismatch`). Then complete the pointer as `dead`.
   - No exception text, stack trace, payload, PII or token is ever written to queue metadata,
     `last_error_code` or logs.
   - The tenant job keeps its reference-only payload (Database Design §08) for H05 operators.

**Tenant-side fencing:**
- **Start:** the job is started in its own scoped transaction:
  ```sql
  UPDATE messaging.jobs SET status = 'running', version = version + 1
  WHERE id = $job AND status IN ('queued','running')
  RETURNING version;
  ```
  The returned `version` is this attempt's fence.
- **Completion:** completing the job (and its business effect) requires `WHERE id = $job AND version = $fence`.
- **Result:** a stale worker whose lease expired and was re-claimed finds `version` advanced. Its
  completion affects 0 rows and its transaction rolls back. This holds even if its queue completion
  would also have failed.
- **No external call** (email, storage, provider) ever runs inside a database transaction. The pattern is:
  start (commit), external call, complete (commit).

### 5. Worker authorization before entering a workspace scope
Workers do not bypass the ADR-013 / ADR-014 rule that **only `AuthorizationBehavior` enters a scope after
an authorizer allowed it**.
- **The actor:** `ActorAudience.System` (new value; Database Design `actor_type = 'system'`). Subject is
  `worker:<job_type>`, and it is constructed only by the Worker host.
- **The request:** job execution is `ExecuteJobCommand(ClaimedPointer)`, dispatched through the normal
  pipeline. `ClaimedPointer` carries `pointerId`, `workspaceHintId`, `jobId` and `leaseToken`, and is
  created only from a scheduler claim result.
- **`WorkerJobAuthorizer`** allows only when **all** of these hold. Otherwise it returns
  `Deny(NotFound)`, and the worker dead-letters the pointer with `scope_mismatch`.
  1. The actor is the System worker actor.
  2. **The lease is still held,** re-read on the scheduler connection: `status = 'running' AND lease_token = $token AND lease_until > now()`
     for that `pointerId`, returning the same `workspace_hint_id` and `job_id`.
  3. The decision is then `AllowWorkspace(workspaceHintId)`. The hint is **database-verified provenance**:
     - only `docrelay_app` can insert a pointer, and only with `workspace_hint_id = scope`, the scope
       that `AuthorizationBehavior` entered for the producing request;
     - the composite FK proves the job belongs to that workspace.
- **The handler, once in scope,** loads the job under RLS. If it is missing (which should be impossible),
  that is `scope_mismatch`, and the handler fences on `version`.

### 6. Catalog invariants: the reviewed exception (ADR-015 §9 extension)
`messaging.dispatch_queue` is added to ADR-015 §9 rule 3's list of **non-tenant tables**, pinned to:
1. ENABLE + FORCE RLS.
2. **Exactly** the three policies above: name, command, `polroles` (one role each), and the exact
   USING / WITH CHECK deparse. No `TO PUBLIC`, and no other policy.
3. **Exactly** the column grants in §3 (`column_privileges`, `role_table_grants`), with no table-level grants.
4. **The FKs:** the composite `(workspace_hint_id, job_id)` FK to `messaging.jobs (workspace_id, id)` and the
   registry FK, **both `ON DELETE RESTRICT`** (`confdeltype = 'r'`).
5. **Role scope:** `docrelay_scheduler` holds privileges on **no other relation**, and USAGE on no schema
   except `messaging`.

The existing rules keep catching `TO PUBLIC` reachability and PUBLIC grants (W00).

**For every tenant `messaging.*` table:** the W00 registry-FK rule is extended to require
`ON DELETE RESTRICT` (`confdeltype = 'r'`), with a negative fixture that uses `ON DELETE CASCADE`.

### 7. Mandatory PostgreSQL tests (real role credentials; settings set directly with `set_config`)
| # | Test |
|---|---|
| Q1 | `pg_roles`: the scheduler has exactly the attributes in §1; no memberships; owns nothing; no TEMP / CREATE |
| Q2 | Scheduler: SELECT or any DML on `messaging.jobs`, `outbox_messages`, `inbox_messages`, `idempotency_requests`, `workspace.workspaces` → permission denied |
| Q3 | Scheduler: INSERT or DELETE on `dispatch_queue` → permission denied. UPDATE of `workspace_hint_id` or `job_id` → permission denied |
| Q4 | Scheduler with `app.workspace_id` set: sees the same rows as without it (no tenant policy applies) |
| Q5 | Scheduler: `succeeded` / `dead` / `cancelled` pointers are invisible and not updatable |
| Q6 | Runtime with scope WA: enqueueing a pointer for WA's job succeeds. With `workspace_hint_id = WB` → WITH CHECK violation |
| Q7 | Runtime with scope WA: a pointer `(WA, job of WB)` → composite FK violation (cross-tenant reference) |
| Q8 | Runtime: a pointer for a non-existent job, or an unknown workspace → FK violation |
| Q9 | Runtime: SELECT, UPDATE or DELETE on `dispatch_queue` → permission denied; inserting `status = 'running'` or a lease → WITH CHECK violation |
| Q10 | **Forged hint:** a pointer row edited by the administrator to another workspace's hint → composite FK violation. The authorizer path denies a pointer whose lease was re-read with a mismatching hint or job (`scope_mismatch`) |
| Q11 | **Concurrent claims:** two scheduler connections get disjoint rows (`SKIP LOCKED`); attempt counts increment |
| Q12 | **Lease expiry:** re-claim gets a new token; the stale completion affects 0 rows; the tenant-side stale completion with the old `version` affects 0 rows and rolls back its effect |
| Q13 | **Renewal:** renewing with the right token extends the lease; a lost lease affects 0 rows and the worker aborts without committing |
| Q14 | **Exhausted:** `attempt_count > max_attempts` after a claim goes to finalization: tenant job `dead` with a redacted code, pointer `dead`. Exhausted rows ahead of eligible ones do not starve them |
| Q15 | **Connection isolation:** the scheduler data source refuses runtime credentials and vice versa; a preset `app.workspace_id` is refused at open; the two data sources never share a backend (`pg_backend_pid` sets are disjoint) |
| Q16 | **Catalog:** the §6 exception passes; negative fixtures (a `TO PUBLIC` queue policy, an extra scheduler grant, a missing composite FK, `ON DELETE CASCADE`) each fail |
| Q17 | **Redaction:** a poison job that throws with sensitive-looking text produces only a stable `last_error_code`; logs contain no payload or exception text |

## Consequences
- Cross-tenant work discovery is possible without any role that can read tenant data.
- **Workers enter a workspace only through the normal authorization pipeline,** based on:
  - a database-enforced binding (the composite FK, plus the enqueue WITH CHECK);
  - a live lease.
- **Introduces one new LOGIN role,** with a credential that must be provisioned and rotated like the
  others. This is a deployment item with D-01.
- **Pointer and outbox retention stays open under D-05;** terminal rows accumulate until it is decided.
