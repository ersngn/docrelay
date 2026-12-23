# ADR-016 — Global dispatch queue, the `docrelay_scheduler` role and worker authorization (F04)

- **Status:** **Accepted** by the owner on 2026-11-29, revision 3. It was conditionally approved with two
  mandatory corrections, both incorporated here:
  - the dedicated `messaging.jobs.attempt_fence` (§2a, §4);
  - fencing for `FinalizeDeadJob` (§4 step 7).
- **Revision history:**
  - **Revision 2:** scheduler terminal transitions (§3), worker orchestration (§5), fencing, recovery and
    at-least-once semantics (§4, §8).
  - **Revision 3:** the attempt fence is separate from `version`; `FinalizeDeadJob` is fenced; tests
    Q28–Q33.
- **Date:** 2026-11-29
- **Amendment A1 (consumer catch-up):** approved by the owner on 2026-12-21 with the U01 design (revision 2.2,
  `15a299c`); applied in U01-T01. See the section at the end of this ADR.
- **Amendment A2 (external provider step and queue lanes):** approved by the owner on 2026-12-23 with the N01 design
  (revision 4, `549b4ed`); applied in N01 PR 1. See its section at the end of this ADR. It amends §1–§8 where it says so.
- **Amendment A3 (monotonic lease renewal):** authorized by the owner on 2026-12-23 in the review of N01 PR 1 (finding N01-R1). It
  amends §4.3's statement only. See the last section.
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
These are the columns from Database Design §08 (no payload, no PII). **Amendment A2** adds `lane`:

| Column | Type / default | Notes |
|---|---|---|
| `id` | `uuid` PK, app UUIDv7, `CHECK (COALESCE(uuid_extract_version(id), 0) = 7)` | |
| `workspace_hint_id` | `uuid NOT NULL` | Tenant pointer; a hint, never authority on its own |
| `job_id` | `uuid NOT NULL` | Opaque tenant job id |
| `status` | `varchar(48) NOT NULL DEFAULT 'queued'`; see the status CHECK below | A subset of `job_status` (Database Design §09) |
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
- `CHECK (status = 'running' OR (lease_token IS NULL AND lease_until IS NULL))`: queued and terminal rows
  carry no lease.
- `CHECK (status <> 'queued' OR attempt_count < max_attempts)`: a queued row always has an attempt left,
  so only an expired `running` row can be exhausted.
- `CHECK (status IN ('queued','running','succeeded','dead','cancelled'))`. The queue never uses `failed`:
  a retry goes back to `queued`.
- **Composite binding FK** (owner requirement): `FOREIGN KEY (workspace_hint_id, job_id) REFERENCES messaging.jobs (workspace_id, id) ON DELETE RESTRICT`.
  - `messaging.jobs` has `UNIQUE (workspace_id, id)`.
  - Referential-integrity checks bypass RLS by design. So the database itself guarantees that **every
    pointer names a real job of exactly that workspace**, whichever role inserts it.
  - A forged or cross-tenant `(hint, job)` pair cannot exist.
- **Registry FK:** `FOREIGN KEY (workspace_hint_id) REFERENCES workspace.workspaces (id) ON DELETE RESTRICT`
  (Database Design §08).
- **Indexes:** `(available_at, id) WHERE status = 'queued'` (**Amendment A2:** `(lane, available_at, id)`) and `(lease_until, id) WHERE status = 'running'`.

### 2a. Additive schema amendment: `messaging.jobs.attempt_fence` (revision 3)
- **The bug fixed:** Database Design §08 defines `messaging.jobs.version bigint DEFAULT 1` as the
  ordinary optimistic-concurrency token, while `dispatch_queue.attempt_count` starts at 0 and is 1 after
  the first claim. Revision 2 reused `version` as the attempt fence, so `version < N` failed on the
  first attempt.
- **The new column:** `attempt_fence integer NOT NULL DEFAULT 0`, with `CHECK (attempt_fence >= 0)`. It is
  the highest attempt number that `StartJob` (or `FinalizeDeadJob`) accepted for this job. It is
  monotonic: it is only ever raised, never lowered.
- **`version` keeps its meaning:** the ordinary concurrency token, incremented by 1 on **every** change
  to the job row (start, complete, retry, finalize), like every other versioned table.
- **The runtime grant on `messaging.jobs`:** UPDATE (status, attempt_fence, last_error_code, version).
- **Documentation:** the amendment is recorded in Database Design §08 and in `schema.reference.sql`.

### 3. Exact policies and grants (no `TO PUBLIC`, no OR-combination surprises)
Table settings: ENABLE + FORCE RLS. `scope` = `NULLIF(current_setting('app.workspace_id', true), '')::uuid`.

**Revision 2: terminal transitions.**
- **The problem:** an UPDATE that reads columns (in WHERE or RETURNING) is also checked against the role's
  SELECT policies. Revision 1's SELECT policy hid terminal rows, which could make legitimate transitions
  into `succeeded` / `dead` / `cancelled` fail (for example, a RETURNING on completion).
- **The fix:** the scheduler gets **metadata-only SELECT on every queue row, whatever its status**. UPDATE
  stays limited to `queued` / `running` rows, with explicit WITH CHECK targets.
- **Claim SQL** still selects only eligible statuses (§4). Widening SELECT exposes no tenant payload: the
  table holds only ids, status, times and counters, and the scheduler still has no privilege on any other
  relation.

| Policy (PERMISSIVE) | Command | Roles | USING | WITH CHECK |
|---|---|---|---|---|
| `dispatch_enqueue` | INSERT | `docrelay_app` | n/a | `workspace_hint_id = scope AND status = 'queued' AND lease_token IS NULL AND lease_until IS NULL AND attempt_count = 0` |
| `dispatch_scheduler_select` | SELECT | `docrelay_scheduler` | `status IN ('queued','running','succeeded','dead','cancelled')`, i.e. every row the status CHECK allows | n/a |
| `dispatch_scheduler_update` | UPDATE | `docrelay_scheduler` | `status IN ('queued','running')` | `status IN ('queued','running','succeeded','dead','cancelled') AND attempt_count <= max_attempts` |

- **Lease and status consistency** is enforced by the table CHECKs in §2 for every role. The policy
  WITH CHECK adds the role-specific target set.
- **The SELECT predicate is not `USING (true)`.** It is the status domain, written out so the catalog can pin
  it exactly. It is the reviewed exception that lets the scheduler see all rows of this one metadata-only
  table (§6).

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

### 4. Claim, fencing, renewal, completion and recovery (scheduler connection; every statement parameterized)
**Fences.** A worker's attempt is identified by two values:
- **Lease token `T`** (queue, scheduler side): replaced on every claim, eligible or exhausted.
- **Attempt number `N`** = the claim's `attempt_count` after the claim (tenant side). The first eligible
  claim yields `N = 1`, while `attempt_fence` starts at 0.

**`StartJob(N)`** runs in its own unit of work. It first locks the job row:
```sql
SELECT status, attempt_fence FROM messaging.jobs WHERE id = $job FOR UPDATE
```
Then, under the lock:

| Job state | Result |
|---|---|
| `status IN ('succeeded','dead','cancelled')` | `AlreadyTerminal(status)`; nothing changes (step 8) |
| `attempt_fence > N` | `Superseded`; nothing changes; the worker abandons |
| `attempt_fence = N` and `status = 'running'` | `AlreadyStarted`. This is the **same claim** repeating `StartJob` (for example after a lost response). The fence does not move, no effect runs, and the same descriptor is returned |
| `attempt_fence < N` and `status IN ('queued','running','failed')` | Lease is re-verified under the lock (step 4); then `UPDATE messaging.jobs SET status = 'running', attempt_fence = $N, version = version + 1 WHERE id = $job` → `Started` |

On the first claim, `attempt_fence` is 0 and N is 1, so the last row applies. That is the documented
database default, and test Q28 checks it.

1. **Eligible claim** (never returns exhausted rows; **Amendment A2:** one lane per claim, in both branches):
   ```sql
   WITH candidates AS (
     SELECT id FROM messaging.dispatch_queue
     WHERE attempt_count < max_attempts
       AND ((status = 'queued' AND available_at <= now()) OR (status = 'running' AND lease_until < now()))
     ORDER BY available_at, id
     LIMIT $batch
     FOR UPDATE SKIP LOCKED)
   UPDATE messaging.dispatch_queue q
   SET status = 'running', lease_token = $token, lease_until = now() + $lease, attempt_count = q.attempt_count + 1
   FROM candidates c WHERE q.id = c.id
   RETURNING q.id, q.workspace_hint_id, q.job_id, q.attempt_count;
   ```
2. **Bounded exhausted claim**, a separate statement each cycle with its own small quota
   (`$finalize_batch`, default 10, configurable):
   ```sql
   WITH candidates AS (
     SELECT id FROM messaging.dispatch_queue
     WHERE status = 'running' AND lease_until < now() AND attempt_count >= max_attempts
     ORDER BY lease_until, id
     LIMIT $finalize_batch
     FOR UPDATE SKIP LOCKED)
   UPDATE messaging.dispatch_queue q
   SET lease_token = $token, lease_until = now() + $lease
   FROM candidates c WHERE q.id = c.id
   RETURNING q.id, q.workspace_hint_id, q.job_id, q.attempt_count;
   ```
   - These rows go only to **dead-letter finalization**, step 7; they are never executed.
   - **Implementation note (found by test Q24):** both claims use a locking CTE, which PostgreSQL evaluates
     exactly once. The earlier `WHERE id IN (SELECT … LIMIT … FOR UPDATE SKIP LOCKED)` form could be planned
     as a join that re-evaluates the subquery, and so claimed more rows than `LIMIT`: 50 instead of 10 in the
     test.
   - **Why poison jobs can't starve eligible work:**
     - the eligible claim never sees exhausted rows (the candidate predicate excludes them);
     - finalization is bounded per cycle and uses `SKIP LOCKED`;
     - finalization loads no payload, so it cannot itself be poisoned by payload content.
3. **Renewal:** long jobs heartbeat every `lease / 3` (**Amendment A3:** a renewal never shortens a lease; before: `now() + $lease`):
   ```sql
   UPDATE … SET lease_until = GREATEST(lease_until, now() + $lease)
   WHERE id = $id AND lease_token = $token AND status = 'running';
   ```
   If that affects 0 rows, the lease was lost. The worker abandons the attempt and runs `CompleteJob` for
   nothing.
4. **Lease verification** (`ILeaseVerifier`, scheduler connection, read-only):
   ```sql
   SELECT 1 FROM messaging.dispatch_queue
   WHERE id = $id AND workspace_hint_id = $hint AND job_id = $job
     AND status = 'running' AND lease_token = $token AND lease_until > now() + $margin;
   ```
   `$margin` defaults to `lease / 3`.
5. **Queue completion:**
   ```sql
   UPDATE … SET status = $terminal, lease_token = NULL, lease_until = NULL
   WHERE id = $id AND lease_token = $token AND status = 'running';
   ```
   `$terminal` is `succeeded`, `dead` or `cancelled`. Retry is
   `SET status = 'queued', available_at = now() + $backoff, lease_token = NULL, lease_until = NULL`, with
   the same fence.
   - **Backoff:** full jitter, `random(0, min(cap, base · 2^(N−1)))`, with base 2 s and cap 15 min, both
     configurable.
   - **Retry is allowed only when `N < max_attempts`.** Otherwise the worker finalizes as dead.
6. **Completion fencing: closing the "re-claim before the new version increment" race.**
   - **The race:** worker A holds attempt N, and its lease expires. Worker B re-claims with N+1 but has not yet
     run `StartJob`. A's tenant `version` is still N, so the version fence alone would accept A's late
     completion.
   - **The rule:** `CompleteJob` (§5) therefore enforces both fences, in this order, inside its tenant
     transaction:
     1. `SELECT status, attempt_fence FROM messaging.jobs WHERE id = $job FOR UPDATE` takes the **job row
        lock**. It requires `status = 'running' AND attempt_fence = $N`:
        - a newer attempt (`attempt_fence > N`) → reject (`Superseded`);
        - a terminal job → `AlreadyTerminal`, with no effect.
     2. Apply the database effect (inbox + effect, or the result of an external call).
     3. **Re-verify the lease** (step 4) **while holding the job row lock.** If the token was replaced or the
        lease is within `$margin` of expiry → reject and roll back the whole transaction.
     4. Set the job `status = 'succeeded'`, `version = version + 1`, and commit. Then complete the pointer
        (step 5). A **retryable** outcome instead sets `status = 'failed'` (retry scheduled) with a redacted
        `last_error_code`, under the same fences, before the pointer is re-queued.
   - **Why both fences are needed:**
     - A re-claim requires `lease_until < now()`. With a margin of `lease / 3`, the lease cannot expire
       between the successful re-verification and the commit, short of a stall longer than the margin.
       A stall after the lease check is still caught, because B's `StartJob` blocks on A's row lock.
     - If A committed first, B's `StartJob` sees a terminal job and reconciles (step 8).
     - If B started first, `attempt_fence = N+1 ≠ N`, so A's completion is rejected.
   - **Accepted narrow risk:** a commit delayed by more than `$margin` after lease verification (an extreme
     database or process stall). Then A and B both executed. For DB-only effects, the inbox and
     unique keys deduplicate. For external effects, this is the at-least-once case in §8. It is documented,
     not claimed impossible.
7. **Dead-letter finalization, fenced (revision 3).** `FinalizeDeadJob(N, code)` runs either from the bounded
   exhausted claim (step 2: N is the pointer's `attempt_count`, which equals `max_attempts`) or after a
   permanent failure of a started attempt (N is that attempt). In its own unit of work:
   1. `SELECT status, attempt_fence FROM messaging.jobs WHERE id = $job FOR UPDATE` takes the job row lock.
   2. **Terminal job** → `AlreadyTerminal(status)`: there is nothing to change. The orchestrator reconciles
      the pointer to that status, with no effect repeated.
   3. **`attempt_fence > N`** → `Superseded`: a newer attempt owns the job. Roll back and leave it alone.
   4. **`attempt_fence ≤ N`.** This includes `attempt_fence < N`, where the latest claimed attempt crashed or
      expired **before** `StartJob` committed. Re-verify the lease (step 4) **while holding the lock**.
      - The exhausted claim replaces the token, so a stale finalizer whose lease was replaced fails here and
        rolls back.
      - Otherwise: `UPDATE messaging.jobs SET status = 'dead', attempt_fence = GREATEST(attempt_fence, $N), last_error_code = $code, version = version + 1 WHERE id = $job`.
        Commit.
   5. Complete the pointer as `dead` (step 5). If that fails, the next exhausted claim reconciles through
      step 2 of this list.
   - `$code` is a **redacted stable code**: `attempts_exhausted`, `handler_failed`, `payload_invalid`,
     `timeout`, `scope_mismatch`, `outcome_unknown`.
   - Then the pointer is completed as `dead`.
   - No exception text, stack trace, payload, PII or token is ever written to queue metadata,
     `last_error_code` or logs.
8. **Crash recovery and reconciliation.** If the tenant job committed terminal but the queue completion
   failed (crash, network, lease loss after commit), the pointer stays `running` until the lease expires.
   Then it is re-claimed: by the eligible claim, or by the exhausted claim if attempts are used up.
   - `StartJob` or `FinalizeDeadJob` finds the job already terminal (`succeeded`, `dead` or `cancelled`)
     and returns `AlreadyTerminal(status)`. Neither the fence nor `version` moves, and no effect runs.
   - The orchestrator completes the pointer with that same terminal status.
   - The business effect is never repeated.

### 5. Worker orchestration, authorization and transaction boundaries
Workers do not bypass the ADR-013 / ADR-014 rule that **only `AuthorizationBehavior` enters a scope after
an authorizer allowed it**.

**Layers:**

| Layer | Transaction | Responsibility |
|---|---|---|
| `JobOrchestrator` (Worker host, hosted service) | **None.** It never opens a tenant unit of work | Claims (scheduler connection), renewal, lease verification, calling commands, external provider calls, backoff decisions, queue completion |
| `StartJobCommand(ClaimedPointer)` | Its own short tenant unit of work | Fence the job (`version = N`) or report `AlreadyTerminal`; return a **reference-only job descriptor** (type, resource id, payload references; no secrets) |
| *External step*, if the job type has one | **No database transaction** | Provider call by an `IJobExecutor` running in the orchestrator. It receives only the descriptor and an idempotency key `job:{jobId}`, which is stable across attempts |
| `CompleteJobCommand(ClaimedPointer, N, Outcome)` | Its own short tenant unit of work | §4 step 6: job row lock, effect (inbox + consumer effect for events; recording the external outcome), lease re-verification, mark terminal |
| `FinalizeDeadJobCommand(ClaimedPointer, code)` | Its own short tenant unit of work | §4 step 7 |

- **One DI scope per command.** Each command runs in a **new DI scope**, so each has its own
  `WorkspaceScope`, entered exactly once by `AuthorizationBehavior`, and its own unit of work. The
  orchestrator never holds a tenant transaction across commands or across an external call.
- **The System actor:**
  - `ActorAudience.System` (Database Design `actor_type = 'system'`) is created **only** by
    `WorkerActorFactory` in the Worker host, which registers `ICurrentActor` for its own scopes.
  - The API host never registers it, and `HttpCurrentActor` cannot produce it: `ActorClaims.ParseAudience`
    has no mapping for `system`.
  - **Guardrail tests:** `ActorAudience.System` is referenced only in the Worker host and the worker
    authorizer; the API host's `ICurrentActor` is never `System`.
- **`WorkerJobAuthorizer`** (for Start / Complete / FinalizeDead) allows only when:
  1. the actor is the System worker actor; and
  2. `ILeaseVerifier` confirms that pointer, hint, job and token hold a live lease (§4 step 4).

  It then returns `AllowWorkspace(workspaceHintId)`. The hint is **database-verified provenance**:
  - only `docrelay_app` can insert a pointer, and only with `workspace_hint_id = scope`;
  - the composite FK proves the job belongs to that workspace.

  Otherwise it returns `Deny(NotFound)`, and the orchestrator finalizes or retries.
- **DB-only jobs** have no external step: `Start` → `Complete`. Integration-event delivery to an in-process
  consumer is one of these, and the inbox row plus the consumer's effect commit with the job completion.

### 6. Catalog invariants: the reviewed exception (ADR-015 §9 extension)
`messaging.dispatch_queue` is added to ADR-015 §9 rule 3's list of **non-tenant tables**, pinned to:
1. ENABLE + FORCE RLS.
2. **Exactly** the three policies in §3 (`dispatch_enqueue`, `dispatch_scheduler_select`,
   `dispatch_scheduler_update`): name, command, `polroles` (one role each), and the exact USING / WITH CHECK
   deparse. No `TO PUBLIC`, and no other policy.
   - The scheduler SELECT over the full status domain is the **only** reviewed all-rows predicate in
     the database.
   - It is allowed because the table holds metadata only, and §6.5 pins the scheduler to this table.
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
| Q5 | Scheduler: `succeeded` / `dead` / `cancelled` pointers are **visible as metadata**, but an UPDATE of them affects 0 rows; the claim statements never return them |
| Q6 | Runtime with scope WA: enqueueing a pointer for WA's job succeeds. With `workspace_hint_id = WB` → WITH CHECK violation |
| Q7 | Runtime with scope WA: a pointer `(WA, job of WB)` → composite FK violation (cross-tenant reference) |
| Q8 | Runtime: a pointer for a non-existent job, or an unknown workspace → FK violation |
| Q9 | Runtime: SELECT, UPDATE or DELETE on `dispatch_queue` → permission denied; inserting `status = 'running'` or a lease → WITH CHECK violation |
| Q10 | **Forged hint:** a pointer row edited by the administrator to another workspace's hint → composite FK violation. The authorizer path denies a pointer whose lease was re-read with a mismatching hint or job (`scope_mismatch`) |
| Q11 | **Concurrent claims:** two scheduler connections get disjoint rows (`SKIP LOCKED`); attempt counts increment |
| Q12 | **Lease expiry:** re-claim gets a new token; the stale completion affects 0 rows; the tenant-side stale completion with the old `version` affects 0 rows and rolls back its effect |
| Q13 | **Renewal:** renewing with the right token extends the lease and never shortens it (A3); a lost lease affects 0 rows and the worker aborts without committing |
| Q14 | **Exhausted:** an expired `running` pointer with `attempt_count >= max_attempts` is returned **only** by the bounded exhausted claim, never by the eligible claim. Finalization sets the tenant job to `dead` with `attempts_exhausted`, then the pointer to `dead` |
| Q15 | **Connection isolation:** the scheduler data source refuses runtime credentials and vice versa; a preset `app.workspace_id` is refused at open; the two data sources never share a backend (`pg_backend_pid` sets are disjoint) |
| Q16 | **Catalog:** the §6 exception passes; negative fixtures (a `TO PUBLIC` queue policy, an extra scheduler grant, a missing composite FK, `ON DELETE CASCADE`) each fail |
| Q17 | **Redaction:** a poison job that throws with sensitive-looking text produces only a stable `last_error_code`; logs contain no payload or exception text |
| Q18 | **Terminal completion with real scheduler credentials:** `running → succeeded`, `→ dead` and `→ cancelled` each succeed with the right token, both with and without `RETURNING`; a wrong token affects 0 rows |
| Q19 | **Retry with real scheduler credentials:** `running → queued` with a later `available_at` and cleared lease succeeds; `queued` with an attempt count at the cap is rejected by the CHECK; a retry at `N = max_attempts` is refused, and the dead path is taken |
| Q20 | **Re-claim before version increment (the race):** A starts with N; its lease expires; B re-claims with N+1 but does not start; A's `CompleteJob` is **rejected** by lease re-verification and rolls back with no effect. B's later `StartJob` and `CompleteJob` succeed once |
| Q21 | **Started newer attempt:** B starts with N+1 before A completes; A's `CompleteJob` fails the version fence and rolls back with no effect |
| Q22 | **A commits first:** A completes while its lease is valid; B's re-claim then sees `AlreadyTerminal` in `StartJob`; no second effect; the pointer is reconciled to `succeeded` |
| Q23 | **Crash window:** the tenant job commits `succeeded` and the queue completion is skipped (fault injection); after lease expiry, the re-claim reconciles the pointer with **no** repeated effect (inbox count and effect count unchanged) |
| Q24 | **Starvation:** 50 exhausted expired pointers plus 1 eligible pointer; one cycle claims the eligible one; finalization processes at most `$finalize_batch` and never loads a payload; all exhausted pointers end `dead`, and their jobs `dead` with `attempts_exhausted` |
| Q25 | **Lease margin:** a lease inside the margin fails verification, and the completion is refused and rolled back |
| Q26 | **System actor:** the API host's actor resolution never yields `System`; a request crafted with a `docrelay:aud=system` claim is anonymous to the pipeline; `WorkerJobAuthorizer` denies non-System actors |
| Q28 | **First claim from database defaults:** a job inserted with the defaults (`version = 1`, `attempt_fence = 0`), claimed for the first time (`N = 1`) → `StartJob` returns `Started`; afterwards `attempt_fence = 1` and `version = 2` |
| Q29 | **Repeated `StartJob` with the same claim:** a second `StartJob(N)` with the same pointer and token → `AlreadyStarted`; `attempt_fence` and `version` unchanged; no effect; the same descriptor |
| Q30 | **Newer attempt supersedes an older worker:** A started N; B re-claims and starts N+1. A's `StartJob(N)` retry → `Superseded`; A's `CompleteJob(N)` → rejected; only B's completion applies the effect, exactly once |
| Q31 | **Stale `FinalizeDeadJob` after lease replacement:** finalizer F1 claims exhausted pointer P; its lease expires; F2 re-claims P (new token). F1's `FinalizeDeadJob` fails lease verification under the job lock and rolls back; F2's succeeds; job and pointer end `dead` exactly once |
| Q32 | **Exhausted-claim finalization, including never-started attempts:** (a) the last attempt started (`attempt_fence = max`) → dead; (b) the last claim never reached `StartJob` (`attempt_fence = max − 1`) → dead, and `attempt_fence` raised to `max`; (c) a `FinalizeDeadJob` with `N < attempt_fence` → `Superseded`, no change |
| Q33 | **Terminal reconciliation without a repeated effect:** a job committed `succeeded` (and, separately, `dead`), the pointer left `running` (fault injection). After expiry, the eligible re-claim's `StartJob` and the exhausted re-claim's `FinalizeDeadJob` both return `AlreadyTerminal`; the pointer is reconciled; inbox, effect and `version` counts unchanged |
| Q27 | **Transaction boundaries:** the orchestrator's external step runs with **no** open tenant transaction on any runtime connection (`pg_stat_activity` / `xact_start` probe); Start and Complete run in two different transactions (`txid_current` differs) and two different DI scopes |

### 8. Delivery semantics: at-least-once, never exactly-once
- **Integration events and DB-only jobs are at-least-once.** Duplicates are absorbed by the inbox
  `UNIQUE (workspace_id, consumer, message_id)` and by domain unique keys, so they produce **no second
  business effect**. This is the F04 criterion "Duplicate event ikinci business effect üretmez".
- **External provider effects** (email, storage, payment) are **at-least-once with deduplication where the
  provider supports it.**
  - Every external call carries the stable idempotency key `job:{jobId}`.
  - **DocRelay does not claim exactly-once external delivery.**
- **Ambiguous outcomes** (timeout, connection reset after send, an unknown provider status). Each job type
  must declare one `ExternalOutcomePolicy`:
  - `RetryWithProviderIdempotency`: the provider deduplicates on the key, so retry normally.
  - `ReconcileBeforeRetry`: before re-executing, query the provider for the key's outcome, then record
    it. Retry only if the provider says "not received".
  - `DeadLetterOnAmbiguous`: no dedup and no reconcile API. Finalize as `dead` with `outcome_unknown` for
    operator reconciliation (H05). **Never resend blindly.**
- **No default policy.** A job type without a declared policy fails closed: registration throws at
  startup. F04 ships only DB-only job types. Provider job types (I01-T04, N01, exports) declare their
  policy when they are introduced.
- **No external call runs inside a tenant unit of work or holds a job row lock** (§5; ADR-014 F04
  amendment A2).

## Implementation notes (post-merge)
- **Implemented by F04:** PR #10, merge commit `88de633`, 2026-11-29. Evidence is in `docs/evidence/F04.md`.
- **Outstanding items, with owners:**

| Item | Owner | Status |
|---|---|---|
| Retention and purge of terminal `dispatch_queue` pointers, published outbox rows and dead-lettered jobs (no DELETE grant, no purge job yet) | **D-05** (counsel + ops), implemented by the retention story | Open |
| Provisioning and rotation of the `docrelay_scheduler` credential (`ConnectionStrings:DocRelayScheduler`) per environment | **D-01** (cloud/region; IaC), with the first deployment environment | Open |
| System actor authorization restrictions: every Worker scope carries `ActorAudience.System`, so each future Worker-side module authorizer must reject it unless that is intended | **Each story that registers a Worker-side authorizer**, starting with I01-T04 and N01; checked in that story's security review | Open |
| Per-tenant fairness caps and throughput tuning of the one-claim-at-a-time orchestrator (SAD §09) | **D-09** (engineering + finance), via load testing before launch | Open |

## Consequences
- Cross-tenant work discovery is possible without any role that can read tenant data.
- **Workers enter a workspace only through the normal authorization pipeline,** based on:
  - a database-enforced binding (the composite FK, plus the enqueue WITH CHECK);
  - a live lease.
- **Introduces one new LOGIN role,** with a credential that must be provisioned and rotated like the
  others. This is a deployment item with D-01.
- **Pointer and outbox retention stays open under D-05;** terminal rows accumulate until it is decided.

## Amendment A1 — Consumer catch-up (owner-approved 2026-12-21, U01-T01)

- **Status:** approved with the U01 design (`docs/evidence/U01.md` revision 2.2 at `15a299c`, §5.4, Appendix A.1);
  applied in U01-T01. It is the reviewed mechanism required by ADR-015 A10.
- **Amends:**
  - **§1:** `docrelay_scheduler` additionally holds column `SELECT` grants on three messaging tables, metadata columns
    only, never payloads: `outbox_messages (id, workspace_id, event_type, status)`, `inbox_messages (workspace_id,
    consumer, message_id)` and `jobs (id, workspace_id, job_type, idempotency_key, status)`. "A worker uses the scheduler
    connection for queue metadata **only**" is extended to catch-up discovery and status metadata of subscribed pairs.
  - **§3:** on those three tables exactly one policy applies per role and command. `tenant_scope` changes from
    `TO PUBLIC` to `TO docrelay_app` (no behaviour change: `docrelay_app` is the only role with privileges there). One
    `catch_up_scheduler_select` policy (`FOR SELECT TO docrelay_scheduler`) per table is added, narrowed to the
    subscribed pair: `event_type = 'audit.audit_requested'`; `consumer = 'audit.recorder'`; `job_type = 'event.deliver'
    AND idempotency_key LIKE 'deliver:%:audit.recorder'`.
  - **§5:** a second System-actor authorizer, `CatchUpAuthorizer`, enters a workspace only after re-verifying on the
    scheduler connection that the workspace has catch-up work (missing rows) or rows to verify for a subscribed pair:
    database-verified provenance. Tenant writes remain `docrelay_app`'s only; "only `docrelay_app` inserts pointers"
    still holds.
  - **§6.2:** besides the queue policy, the scheduler's new predicates are restricted to the subscribed event type,
    consumer and delivery-key pattern; none is an all-rows predicate.
  - **§6.5** (`SchedulerScopeViolationsAsync`): the scheduler may additionally hold exactly the listed column `SELECT`
    grants on exactly these three tables.
  - **§7:** tests Q2 and Q16 are extended for these grants and policies.
  - **Consequences**, "without any role that can read tenant data": qualified. The scheduler sees cross-tenant
    **existence and timing metadata of subscribed audit events** (ids, workspace ids, statuses), never their content.
- **Mechanism** (`DocRelay.BuildingBlocks.Infrastructure.Jobs.ConsumerCatchUp`, Worker only):
  - reviewed subscriptions in code (the Worker host), equal to the pairs in the policies; a startup check and a catalog
    test keep them in step;
  - one shared delivery-job builder (`DeliveryJobs`) for `OutboxPublishJob` and the catch-up;
  - discovery on the scheduler connection under a session advisory lock (at start, then every 15 minutes; at most 500
    workspaces per pass, oldest missing row first);
  - per workspace, `ScheduleCatchUpCommand` creates the missing `deliver:{outbox:N}:{consumer}` jobs idempotently
    (namespaced transaction lock, `ON CONFLICT DO NOTHING RETURNING`), with pointers only for the jobs it created;
  - per workspace, `VerifyCatchUpQuery` (implementation decision: a read-only request, not a command; the same
    authorizer rule) compares the consumer's inbox ids with the consumer module's effect ids
    (`IConsumerEffectVerifier`) as sets, and counts dead publishes;
  - counts-only status in six exclusive buckets, checked against independently counted totals. This is a consistency
    check; completeness is defined by the adopting story. For U01 the backfill set is the rows whose UUIDv7 id is older
    than the cutover (computed as `id < CutoverBound(C)`, because PostgreSQL 17's `uuid_extract_timestamp` reads v1
    only), and a dead delivery or an unrecorded dead publish anywhere blocks the verdict (U01 §16.2).
- **Not included:** dead redelivery (`RECON-01`'s explicit, separately approved operator mode); any `SECURITY DEFINER`
  function or new role; any outbox purge.
- **Deployment:** stop-then-start for a consumer's introduction (U01 §5.4.9).
- **Adoption:** U01 adopts it for (`audit.audit_requested`, `audit.recorder`). `RECON-01` decides on
  `billing.trial-provisioning`.

## Amendment A2 — External provider step and lanes (owner-approved 2026-12-23, N01)

- **Status:** approved with the N01 design (`docs/evidence/N01.md` revision 4 at `549b4ed`, §4.5–§4.7, Appendix A.1), for
  development; applied in N01 PR 1. Its first module user is Automation (N01 PR 2: `automation.send_invitation`, and the database-only
  `automation.expire_notification`). The runtime additions of that PR (event 46012, a lane's state reported at the Worker's start, the gate
  asked before the pause) were approved by the owner on 2026-12-23 with PR #110 at `b8c0223` (N01 evidence §14.2, items 5 and 16).
- **§1, §2, §3, §6.3 (queue shape and grants).** `messaging.dispatch_queue` gains `lane varchar(16) NOT NULL DEFAULT
  'default' CHECK (lane IN ('default','email'))`, metadata only. The queued index becomes `(lane, available_at, id) WHERE
  status = 'queued'`. `docrelay_app` INSERT and `docrelay_scheduler` SELECT gain `lane`. Policies are unchanged.
- **§4.1.** The eligible claim takes one lane, in both branches of its predicate, and returns it.
- **§4.2, §4.7.** The exhausted claim is unchanged and takes every lane. Finalization now also calls the job type's
  `RecordAsync`, **without a result**. That code reads no payload, uses no key or provider and updates by id only, so the
  no-starvation argument still holds. It closes any open attempt marker, also one of an earlier attempt, as unknown. For
  a job type with an external step, `FinalizeDeadJob` is used only by the exhausted claim and for a job that cannot run; a
  permanent failure of a started attempt is recorded by `CompleteJob` (§4.6). New codes: `provider_refused`, `expired`.
- **§4.3.** After an external step has started, a lost lease does not stop it. The worker lets it end and tries to record;
  the fence refuses a late record. A failed renewal is retried at the next interval.
- **§4.5.** Attempts and backoff are declared per job type; the previous values stay the default. A result may ask for a longer
  minimum delay.
- **§4.6.** For a job type with an external step, `CompleteJob` records every result and sets the job status that the
  recorded (effective) result requires: `succeeded`, `failed` (retry scheduled) or `dead`. It may be repeated with the same
  result when its answer was lost. The step itself is never repeated.
- **§5.** `PrepareExternalStepCommand(ClaimedPointer)` runs between `StartJob` and the external step, in its own tenant unit
  of work, authorized by `WorkerJobAuthorizer`. It commits a durable attempt marker, or returns a result without a call,
  which `CompleteJob` records. Its result is a sealed, redacted, in-memory input for the `IJobExecutor`, never stored or logged. It replaces "receives only
  the descriptor": `StartJob`'s descriptor itself stays reference-only.
- **§8.** The start-up check is implemented: an external job type needs a supported policy, one handler and one executor.
  `DeadLetterOnAmbiguous` also applies when a later claim finds an open marker. The other policies are refused until
  implemented. For SMTP the key `job:{jobId}` is carried as `Message-ID: <{jobId}@{domain}>`.
- **§7.** Q3, Q14, Q16, Q24 and Q32 gain lane and external-type cases; Q27 runs with a real external step.
- **Implementation** (`DocRelay.BuildingBlocks.Infrastructure.Jobs`):
  - `ModuleJobType` declares a type; `IJobScheduler` inserts its job; `IExternalJobHandler` owns the module rows;
    `IJobExecutor` makes the one provider call; `JobLaneRunner` applies gate and backpressure; `JobTypeRegistry` holds the
    start-up check, which the Worker runs before any loop (`JobRuntimeCheckService`). A module's database-only job implements
    `IDatabaseJobHandler` and is bound to its declaration by registration, not by a name of its own. When such a job ends dead, the
    runtime writes event 46012 (Error; job id, type and code), because its module learns nothing of it (N01 PR 2, design §4.4). If the
    answer of that finalization is lost, event 46001 stands in its place. While the tenant database is unavailable the job cannot be finalized:
    46001 is written at every try, and 46012 only once it succeeds (accepted for development only, N01 evidence §15.8).
  - The runtime itself refuses a recording that would turn an accepted or unknown step into a retry: it is rolled back, the
    marker stays open and a later claim records the outcome as unknown.
  - An executor that cannot be created never called the provider: a definite result, and the lane pauses. An executor that
    ignores its time limit is no longer waited for after `JobRuntimeOptions.ExecutionGrace` (30 s); its outcome is unknown.
    **Residual:** that abandoned call is still the only one for its job, but it may still reach the provider, it can overlap
    with a later job's call, and it keeps its decrypted input in memory until it ends. The same holds for the memory and
    connections of an executor whose disposal does not end after its result. Event 46007 (Error) without a later 46008 for the
    same job, and event 46011 (Error), mean: restart the Worker.
  - **Minimum retry delay (§4.5; owner finding N01-R1):** before such a result is recorded, the runtime renews the pointer's lease
    for the whole delay, with the token-fenced renewal of §4.3 (as amended by A3) and a longer `$lease`. No grant, policy or
    column changes. Once the result is recorded, no Worker claims the job early, also after a lost commit answer, failing queue updates
    or the end of the Worker, and no attempt is used meanwhile. A recording cannot ask for a longer delay than its result.
    - **In operation:** a held pointer reads `running` for up to the delay although nothing runs, also when the job is already
      final and only its queue update was lost. A Worker restart does not shorten it, and it must not be expired by hand.
    - **Limits (accepted by the owner for development only, 2026-12-23):** the bound starts when the hold is confirmed. Before that, a Worker that ends, a scheduler connection that fails,
      or a Prepare whose own commit fails or stays unanswered costs one early attempt each time it happens. With an open attempt
      marker there is no early attempt but an unknown outcome, and nothing is sent again. A hold that was made but not confirmed
      still holds.
  - A type with an external step cannot be declared for the `default` lane, and its lane needs exactly one gate.
  - Migration `20261223101643_MessagingJobLanes`. Its rollback refuses while a pointer outside the `default` lane is open.
- **Deployment:** stop the old Worker before the new API and Worker start. An older Worker ignores the lane; from the first
  producer of `email` jobs on (K02), the Worker is forward-only.

## Amendment A3 — Monotonic lease renewal (owner-authorized 2026-12-23, N01-R1)

- **Status:** authorized by the owner in the review of N01 PR 1 at `2d06972`, for exactly this statement; applied in N01 PR 1.
- **§4.3.** The renewal becomes `SET lease_until = GREATEST(lease_until, now() + $lease)`. The predicate (`id`, `lease_token`,
  `status = 'running'`) and the meaning of the affected rows are unchanged: 1 row means the lease is held, 0 rows that it was lost.
- **Why.** A renewal can hold a pointer longer than the ordinary lease (A2, minimum retry delay). A heartbeat that the server ran
  only after that hold would have put the ordinary lease back and allowed an early retry. PostgreSQL now computes the later of
  both ends from the current row, also when the renewal waited for a concurrent one.
- **Unchanged:**
  - fencing: a replaced token affects no row, whatever the length;
  - an ordinary renewal still extends a running lease to `$lease` from now, and revives one that ran out and nobody claimed;
  - claims (§4.1, §4.2), completion and retry (§4.5) set their own values: a retry or a completion ends a hold, and the next claim
    starts with the ordinary lease;
  - roles, grants, policies and the table.
- **Consequence.** A confirmed lease can no longer be shortened by a renewal. It ends by retry, completion or time (the database's
  clock). So a lease that is too long, for example after a clock step, is not corrected by the next heartbeat either. That can
  delay one job, never run it twice.
- **Not promised.** The minimum retry delay is not guaranteed before its hold is confirmed (A2, limits; accepted for development
  only).
- **Tests:** the Q13 cases in `DispatchQueueSecurityTests`, with a negative control that restores the old expression.
