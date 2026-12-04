# P1-C — One role-verification helper

- **Type:** owner-authorized work package (2026-12-04; not a backlog story; no `progress.json` entry).
- **Status:** **design draft, incomplete.** The independent `architect-reviewer` review has **not** run yet (§3), so
  this is not yet at the owner design-approval gate. Nothing in `src/` or `tests/` changed.
- **Branch:** `task/P1-C-role-verifying-data-source`, created from main
  `e15d0dcf6a94220fc5717c4831706955cea8ed9c` before any file was written.

## 1. Ready check

**Risk level: HIGH** (workflow §2, by actual impact). The change restructures three things that table names:
- cross-module BuildingBlocks infrastructure (the three data-source factories every module's data access rests on);
- the mechanism that enforces the database **roles** when a connection is opened, on both data planes and the
  scheduler;
- the raw-SQL inventory (rows RS-05, RS-06 and RS-09 collapse).

The P1 plan's earlier label "Medium" predates the workflow. Only the owner may lower the level.

**Acceptance criteria (the owner's brief):**
1. One role-verification mechanism shared by `RuntimeDataSource`, `SchedulerDataSource` and `ControlPlaneDataSource`.
2. Per-role verification SQL, connection security settings and refusal semantics are preserved.
3. The least-privilege, role-drift, preset-role and superuser protections are preserved.
4. Inventory rows RS-05, RS-06 and RS-09 are consolidated as justified.
5. Public interfaces and runtime behaviour are unchanged.
6. The existing role-specific regression tests and the applicable acceptance checks pass.

**Non-goals:** no P1-D.2 timeout setting, ownership marker, outcome classification or retry change; no schema, grant,
RLS, dependency, public API or CI workflow change; no change to the Migrator's own role check.

**Environment:** local Docker is unavailable (unchanged since the P1-D.2 design). The role tests need PostgreSQL, so
they run in the change-aware CI of the eventual PR. The build, the unit tests and the architecture tests run locally.

## 2. Design

### 2.1 Current state (main `e15d0dc`) [source inspection]

The three factories repeat the same code: five forced connection flags (`Enlist`, `NoResetOnClose`, `Multiplexing`,
`IncludeErrorDetail`, `LogParameters`), a synchronous and an asynchronous physical-connection initializer, one
`new NpgsqlCommand` with the role name as a bind parameter, and a refusal that throws `InvalidOperationException`.

| | Runtime | Control plane | Scheduler |
|---|---|---|---|
| File | `Persistence/RuntimeDataSource.cs` | `ControlPlane/ControlPlaneDataSource.cs` | `Jobs/DispatchQueue.cs` |
| Role | `docrelay_app` | `docrelay_control` | `docrelay_scheduler` |
| Preset settings refused | `app.workspace_id` | `app.workspace_id`, `app.user_id` | `app.workspace_id`, `app.user_id` |
| Refusal message ends with | "refusing to open tenant connections" | "refusing to open connections" | "refusing to open scheduler connections" |
| Inventory row | RS-06 | RS-05 | RS-09 |
| Extra | `EffectiveSettings` (internal, used by tests) | | |

There are **two** SQL texts: the runtime text, and the control and scheduler text, which is the runtime text plus the
`app.user_id` line.

### 2.2 Proposed change

- **One internal static builder, `RoleVerifyingDataSource`,** in `BuildingBlocks/Infrastructure/Persistence`. It takes
  the connection string and a small internal description of the role (role name, check SQL, refusal message), forces
  the five flags, installs both initializers, and returns the `NpgsqlDataSource`. It holds the only
  `new NpgsqlCommand` of the role check.
- **The three public types keep their shape:** name, namespace, `sealed`, `Create(string)`, `IAsyncDisposable` and
  `IDisposable`, the internal `DataSource` property, the internal `RoleCheckSql` constant, and
  `RuntimeDataSource.EffectiveSettings`. Each `Create` becomes a call to the builder with its own description.
- **Per-role SQL and messages stay byte-identical.** The runtime check is **not** extended to `app.user_id`: that
  would be a behaviour change, and it is reported to the owner instead (§4).
- **Inventory:** one row for the builder's call site replaces RS-05, RS-06 and RS-09.
- **Not added:** timeouts, pool sizes, startup options, or any seam for them. P1-D.2 PR 1 adds those to this builder
  later, under its own approval.

### 2.3 Invariants

| # | Invariant |
|---|---|
| C-1 | Every physical connection of each of the three data sources is verified before use, on the synchronous and the asynchronous open path, and refused (fail closed) when the check is not true or fails |
| C-2 | Each data source verifies **its own** role: no source accepts another role's credentials |
| C-3 | The check SQL of each role is byte-identical to main |
| C-4 | The five forced flags hold for all three data sources, whatever the connection string says |
| C-5 | The refusal is an `InvalidOperationException` with the same role-specific message |
| C-6 | Public interfaces and DI registrations are unchanged; the Migrator is untouched |
| C-7 | The raw-SQL inventory matches the code exactly, with one reviewed row for the role check |

### 2.4 Failure modes

| # | What could go wrong | Guard |
|---|---|---|
| X-1 | A source is wired to another role's name or SQL | T-3 (every source against every other role's credentials) |
| X-2 | One initializer path is lost, so a synchronous open is unverified | T-4 |
| X-3 | A forced flag is lost for one role | T-1 |
| X-4 | The SQL text drifts while it is moved | T-2 |
| X-5 | A refusal message changes and a test or an operator alert no longer matches | T-2, and the existing message assertions |
| X-6 | The check query itself fails (permission, timeout) | unchanged: the exception propagates and the connection is refused |
| X-7 | The source-text guardrails (`Only_…_opens_raw_…_connections`) match the new file | the builder opens no connection and its file names no data-source type together with an open call; the existing guardrail tests stay green |
| X-8 | The inventory check goes stale | the existing inventory test fails on an unlisted site or a stale row |

### 2.5 Programming contract

| Rule | Enforced by |
|---|---|
| A role-verified data source is built only through the shared builder | the inventory test (one call site) and review |
| Each role's SQL and message are constants, never composed at runtime | T-2 |
| No timeout or pool setting is added here | review; P1-D.2 PR 1 owns them |

### 2.6 Test matrix (proposed; the architect's matrix is still to be added)

**Existing tests that must stay green unchanged** (real roles, in CI): `DatabaseRoleTests` (superuser, owning
migrator, BYPASSRLS, role switch through options, preset workspace, unsafe flags), `RoleDriftTests` (membership,
role defaults, reverse membership), `IdentityDatabaseSecurityTests` (other role, preset user),
`DispatchQueueSecurityTests` Q15 (runtime and scheduler refuse each other; preset), `TenantModelTests` (runtime
flags), `PersistenceGuardrailTests`, `BackendStandardsTests`.

**New tests:**

| ID | Invariant | Setup | Expected | Negative control |
|---|---|---|---|---|
| T-1 | C-4 | unit; each of the three factories with a connection string that sets all five flags unsafely | the effective settings are the safe values for all three | remove one forced flag in the builder |
| T-2 | C-3, C-5 | unit; each factory's role description | the role name is that role's constant; the SQL's hash equals the value recorded from main; the message ends as today | change one character of a SQL text; swap two descriptions |
| T-3 | C-2 | integration, real roles; each source with every other restricted role's credentials and with the superuser's; then with its own | every foreign credential is refused with that source's message; its own opens | wire one source to another role's description |
| T-4 | C-1 | integration; a synchronous open with foreign credentials, for each source | refused | pass no synchronous initializer |

## 3. Independent design review

**Not run yet.** The design above must be reviewed by `architect-reviewer` before it goes to the owner
(workflow §3). No implementation starts before the owner's design approval.

## 4. Reported to the owner, not changed

- The runtime check does not refuse a preset `app.user_id`; the control and scheduler checks refuse both settings.
  Keeping this is behaviour-preserving. Whether to align it is an owner decision outside P1-C.
- The control and scheduler sources' forced flags have no test on main; T-1 adds one.
