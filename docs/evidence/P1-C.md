# P1-C — One role-verification helper

- **Type:** owner-authorized work package (2026-12-04; not a backlog story; no `progress.json` entry).
- **Status:** **design approved by the owner (2026-12-05); implementation in progress** (§6).
- **Risk level: HIGH** (§1).
- **Branch:** `task/P1-C-role-verifying-data-source`, created from main
  `e15d0dcf6a94220fc5717c4831706955cea8ed9c` before any file was written. Pushed; no PR.

## 1. Ready check

**Risk level: HIGH** (workflow §2, by actual impact). The change restructures three things that table names:
- cross-module BuildingBlocks infrastructure (the three data-source factories every module's data access rests on);
- the mechanism that enforces the database **roles** when a connection is opened, on both data planes and the
  scheduler;
- the raw-SQL inventory (rows RS-05, RS-06 and RS-09 collapse).

The P1 plan's earlier label "Medium" predates the workflow. Only the owner may lower the level. The architect review
confirmed HIGH.

**Acceptance criteria (the owner's brief):**
1. One role-verification mechanism shared by `RuntimeDataSource`, `SchedulerDataSource` and `ControlPlaneDataSource`.
2. Per-role verification SQL, connection security settings and refusal semantics are preserved.
3. The least-privilege, role-drift, preset-role and superuser protections are preserved.
4. Inventory rows RS-05, RS-06 and RS-09 are consolidated as justified.
5. Public interfaces and runtime behaviour are unchanged.
6. The existing role-specific regression tests and the applicable acceptance checks pass.

**Non-goals:** no P1-D.2 timeout setting, ownership marker, outcome classification or retry change, and no seam for
them; no schema, grant, RLS, dependency, public API or CI workflow change; no change to the Migrator's own role check.

**Environment:** local Docker is unavailable (unchanged since the P1-D.2 design). The role tests need PostgreSQL, so
they run in the change-aware CI of the eventual PR. The build, the unit tests and the architecture tests run locally.

**Evidence labels:** [S] repository source at `e15d0dc`; [P] Npgsql 10.0.4 source (tag `v10.0.4`); [E] executed, with
what ran. Nothing below is claimed as executed unless it says [E].

## 2. Design

### 2.1 Current state (main `e15d0dc`) [S]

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

There are **two** SQL texts. The control and scheduler texts are byte-identical; the runtime text is the same without
the `app.user_id` line. Recorded from the built assembly [E, local, no database], after normalizing line endings:

| Text | SHA-256 |
|---|---|
| Runtime | `16a4135073c647212ab9e8527d8fea3a06fc9470ca3c040a0e7128c55f412325` |
| Control plane and scheduler | `1c673c464d7ac8446900ba865ef0c9340217db37bbef5ee40e2c173addb79c8e` |

All three factories already turn all five flags off for an unsafe connection string, `Multiplexing` included [E, local,
no database]. Only the runtime one has a test for it today.

### 2.2 Proposed change

- **One internal static builder, `RoleVerifyingDataSource`,** in `BuildingBlocks/Infrastructure/Persistence`. It takes
  the connection string and an immutable description of the role (role name, check SQL, refusal message), forces the
  five flags, installs both initializers, and returns the `NpgsqlDataSource`. It keeps no reference to it.
- **One private command factory in the builder** creates the check command for both paths. It is the only
  `new NpgsqlCommand` of the role check (one inventory site).
- **The three public types keep their shape:** name, namespace, `sealed`, `Create(string)`, `IAsyncDisposable` and
  `IDisposable`, the internal `DataSource` property, the internal `RoleCheckSql` constant, and
  `RuntimeDataSource.EffectiveSettings`. Each `Create` keeps its own argument check and then calls the builder with
  its own description. The description is private to each type: **no new internal member is added for tests.**
- **Per-role SQL and messages stay byte-identical.** The check SQL comes only from the three `RoleCheckSql` constants.
  The runtime check is **not** extended to `app.user_id`: that would be a behaviour change (§4).
- **Not added:** timeouts, pool sizes, startup options, or any seam for them.

**Files that change:**

| File | Change |
|---|---|
| `Persistence/RoleVerifyingDataSource.cs` | new: the builder |
| `Persistence/RuntimeDataSource.cs`, `ControlPlane/ControlPlaneDataSource.cs`, `Jobs/DispatchQueue.cs` | `Create` delegates to the builder; the duplicated members go |
| `docs/development/RAW_SQL_INVENTORY.md` | §2.6 |
| `docs/development/BACKEND_ENGINEERING_STANDARDS.md` | the debt item "three copies of the role check" is marked resolved by P1-C |
| `docs/development/P1_FOUNDATION_REMEDIATION_PLAN.md` | the P1-C status row, and a note that the level is HIGH |
| tests | §2.7 |

### 2.3 Invariants

| # | Invariant |
|---|---|
| C-1 | Every **physical** connection of each of the three data sources is verified before use, on the synchronous and the asynchronous open path, and refused (fail closed) when the check is not true or fails. The check runs on every new physical connection; its result is never cached |
| C-2 | Each data source verifies **its own** role: no source accepts another role's credentials |
| C-3 | The check SQL of each role is byte-identical to main, and each source runs its own text |
| C-4 | The five forced flags hold for all three data sources, whatever the connection string says |
| C-5 | The refusal is exactly an `InvalidOperationException` with the same role-specific message. A check result that is false, NULL or missing is refused alike; an error of the check query propagates unwrapped |
| C-6 | Public interfaces, internal members used by tests, and DI registrations are unchanged. Each `Create` still validates its argument itself, so the exception and its parameter name stay the same. The Migrator is untouched |
| C-7 | The raw-SQL inventory matches the code exactly, with one reviewed row for the role check. The role name stays a positional bind parameter, never interpolated |
| C-8 | A **data source** is built only through the shared builder, and only the three factories call it. A connection opened from a raw connection string without a data source is outside this invariant (§2.5) |

### 2.4 Failure modes

| # | What could go wrong | Guard |
|---|---|---|
| X-1 | A source is wired to another role's name, SQL or message | T-3 (credentials), T-3b (preset matrix) |
| X-2 | One initializer path is lost, so a synchronous open is unverified | T-4 |
| X-3 | A forced flag is lost for one role | T-1 |
| X-4 | The SQL text drifts while it is moved | T-2 |
| X-5 | A refusal message changes and a test or an operator alert no longer matches | T-3 (full message equality) |
| X-6 | The check query itself fails (permission, timeout) | unchanged: the exception propagates and the connection is refused. The check keeps no cancellation token, the default command timeout and `ConfigureAwait(false)`; P1-D.2 owns any change to them |
| X-7 | The source-text guardrails (`Only_…_opens_raw_…_connections`) match a changed file. They are substring matches over whole files, comments included | **rule:** the substring `OpenConnection` appears in neither the new file nor the three edited files. The existing guardrail tests fail the build otherwise |
| X-8 | The inventory check goes stale | the existing inventory test fails on an unlisted site or a stale row |
| X-9 | **Concurrency:** the provider may run the initializer for several new connections at once | the builder holds no shared command and no mutable state: the closure captures only the immutable description, and each call creates and disposes its own command. Enforced by review |
| X-10 | **Memoization:** a verification result is cached per data source, so role drift after start goes unnoticed | T-5 |
| X-11 | **Ownership and lifetime:** a data source or a command is leaked or disposed twice | the wrapper owns and disposes the data source as today; the command is disposed on both paths; the provider discards a refused connection. Enforced by review and the existing disposal behaviour |
| X-12 | **Outcome truthfulness:** a refactor turns a refusal into another exception (for example a cast of a NULL result) | T-3, T-3b: exact exception type and message |
| X-13 | A future data source is built without the builder, or a fourth caller reuses the builder with unreviewed SQL | T-6. Not covered: a connection opened from a raw connection string without a data source (§2.5) |

### 2.5 Programming contract

| Rule | Enforced by | Or convention |
|---|---|---|
| A data source is built only by the shared builder; only the three factories call the builder | T-6 (architecture test, new) | |
| The check SQL comes only from the three `RoleCheckSql` constants; the role name is a bind parameter | T-2 for the texts; the inventory row's constraint | review, for the "only" |
| The builder is stateless and safe for concurrent initializer calls | | review (X-9) |
| Connections opened from a raw connection string (`new NpgsqlConnection`, EF `UseNpgsql(string)`) are confined to the Migrator and design time. T-6 does not see them | | review. Today: `MigrationRunner` and `ModuleDbContextOptions.UseModuleNpgsql(string, …)`, both outside P1-C |
| No timeout or pool setting is added here | | review; P1-D.2 PR 1 owns them |

### 2.6 Inventory consolidation

- **One new row, RS-25, status "New (P1-C)":** the builder's command factory, API `new Npgsql.NpgsqlCommand`, Sites 1.
  Its member is the exact owner string the IL scan reports. Its constraint column states: fail closed; the SQL comes
  only from the three `RoleCheckSql` constants; the role name is a bind parameter. Its evidence column cites tests that
  exist for all three roles (§2.7).
- **RS-05, RS-06 and RS-09 are removed** (a stale row fails the build). A short "Removed by P1-C" note maps them to
  RS-25, because earlier evidence files cite RS-06. This is the baseline shrinkage the P1 plan asks for.
- **Legend:** entries for "New (P1-C)" and for "New (P1-D.1)", which RS-23 and RS-24 already use.

### 2.7 Test matrix (from the architect review, §3)

**Existing tests that must stay green unchanged** (real roles, in CI): `DatabaseRoleTests` (superuser, owning
migrator, BYPASSRLS, role switch through options, preset workspace, unsafe flags); `RoleDriftTests` (membership, role
defaults, reverse membership); `IdentityDatabaseSecurityTests` (other role, preset user, and the pooled-reuse test of
the user setting); `DispatchQueueSecurityTests` Q15; `ConnectionPoolReuseTests`; `EfTenantLayerTests` (the synchronous
path); `TenantModelTests` (runtime flags); `PersistenceGuardrailTests`; `BackendStandardsTests`.

**New tests.** T-1 to T-5 describe today's behaviour, so they are added first and must pass on the unchanged
factories before the refactor.

| ID | Invariant | Setup | Expected | Negative control |
|---|---|---|---|---|
| T-1 | C-4 | unit, no database; each of the three factories with a connection string that sets all five flags unsafely, `Multiplexing` included; read through the data source's connection string, no new member | all five are off, for all three | remove one forced assignment in the builder |
| T-2 | C-3 | unit; each `RoleCheckSql`, line endings normalized | equals the hash recorded in §2.1; the runtime text has no `app.user_id` line | change one character in one constant |
| T-3 | C-1 (async), C-2, C-5 | integration, real roles; each source with: its own role; each other restricted role; the mailer; the migrator; the superuser; the superuser with a role switch to the source's role through options | its own credentials open and report that role; every other set throws exactly `InvalidOperationException` whose full message equals a test-owned literal for that source | swap two sources' descriptions; change one character of a message |
| T-3b | C-3 (wiring) | integration; each source with its own credentials and a preset `app.workspace_id`, then a preset `app.user_id` | `app.workspace_id` is refused on all three. `app.user_id` is refused on control and scheduler; **runtime opens** (a labelled characterization of §4) | give the scheduler the runtime text; give the runtime the control text |
| T-4 | C-1 (sync) | integration; a synchronous open for each source, with the superuser's and with its own credentials | the superuser is refused with the source's message; its own opens | make the synchronous initializer's body empty. (Passing none is not a valid control: the provider rejects a one-sided pair, §3) |
| T-5 | C-1 (no caching) | integration, in the serial role-drift collection; one source instance: open and close; an administrator gives the role a setting default; the pool is cleared; open again; cleanup in `finally` | the second open is refused | cache the verification result in the builder |
| T-6 | C-8 | architecture (IL); callers of the provider's data-source builder APIs and of the initializer registration; callers of the shared builder | the first set is exactly the builder; the second is exactly the three `Create` members | build a data source in another class; call the builder from a fourth member |
| Inventory | C-7 | the existing inventory tests | one row, Sites 1; RS-05, RS-06 and RS-09 absent | leave a stale row; create the command once per path (Sites 2) |

**Negative controls.** The unit and architecture controls (T-1, T-2, T-6, inventory) run locally. The integration
controls (T-3, T-3b, T-4, T-5) need PostgreSQL. With local Docker unavailable they need a remote run: decision PC-2.

**Not planned:** a concurrency smoke test. It would not be deterministic; X-9 stays a reviewed rule.

## 3. Independent design review (`architect-reviewer`)

**Round 1, on `ebf67f7`: revise.** The reviewer confirmed HIGH, confirmed the facts of §2.1, and judged the internal
static builder with a per-role description the smallest shape that meets "one shared mechanism" (a shared base class
would change the public type hierarchy; a check-only helper would leave the forced flags copied three times). It found
no scope creep toward P1-D.2. The owner decides; the reviewer approves nothing.

| # | Severity | Finding | Resolution |
|---|---|---|---|
| M-1 | Major | The contract claimed enforcement that did not exist: the inventory test cannot see a data source built without the builder, nor a fourth caller of the builder. The mailer role has no data source yet, so this matters | C-8, X-13, §2.5 and **T-6** (the reviewer's preferred option: one architecture test) |
| M-2 | Major | Which SQL, role and message each source is wired to had no test with a real negative control, and T-2 as written needed a new internal member | T-2 narrowed to the existing constants; T-3 revised (exact type, full message); **T-3b** added; no new internal member |
| m-1 | Minor | The failure-mode table lacked concurrency, memoization, ownership and outcome truthfulness | X-9 to X-12; T-5 |
| m-2 | Minor | Invariants missed argument validation, the bind parameter and "physical connections only" | C-1, C-6, C-7 |
| m-3 | Minor | The guardrail rule was imprecise | X-7 |
| m-4 | Minor | The inventory row was under-specified | §2.6 |
| m-5 | Minor | Documents that would go stale were not listed | §2.2, "Files that change" |
| m-6 | Minor | The regression list was incomplete; `Multiplexing` had no negative control | §2.7 |
| m-7 | Minor | §4 should add two facts on the `app.user_id` asymmetry | §4 |

**Reproduction requests (vetted; all read-only or without a database):**

| # | Question | Result |
|---|---|---|
| R-1 | Does the provider reject a one-sided initializer pair? | Yes: it throws when exactly one delegate is null (`NpgsqlSlimDataSourceBuilder.cs`, `UsePhysicalConnectionInitializer`) [P]. T-4's control is therefore an empty body |
| R-2 | Is an unsafe `Multiplexing` reflected as off for all three sources? | Yes, with the other four flags [E: a local script against the built assemblies, no database] |
| R-3 | Does a synchronous open call the synchronous initializer? | Yes (`NpgsqlConnector.cs:556-567`) [P] |
| R-4 | Can T-5 share the role-drift collection? | Yes: `RoleDriftCollection` disables parallelization and runs after the parallel suites [S] |

**Round 2, on `9e51da7`: ready for owner approval.** M-1 and M-2 are resolved, and there is no new Blocker or Major.
Two Minors touched a stated invariant and were folded in afterwards, without a further review: C-8 and X-13 now say
that a connection opened from a raw connection string is outside what T-6 enforces (§2.5), and PC-2 now says that
its second option is an exception to workflow §5 and names the invariants it would leave without an executed
control.

## 4. Reported to the owner, not changed

- **The runtime check does not refuse a preset `app.user_id`;** the control and scheduler checks refuse both settings.
  Keeping this is what "preserve per-role verification SQL" requires. Whether to align it is an owner decision outside
  P1-C.
  - The scheduler's refusal of a preset `app.user_id` has no test on main.
  - T-3b pins the runtime behaviour as a labelled characterization, so a later alignment is a deliberate test change.
- The control and scheduler sources' forced flags have no test on main; T-1 adds one.
- The inventory legend lacks "New (P1-D.1)"; §2.6 adds it.

## 5. Owner design-approval gate

| # | Decision | Recommendation |
|---|---|---|
| PC-1 | Approve the design of §2 (one internal builder; unchanged public types; byte-identical SQL and messages; RS-25 replaces RS-05, RS-06 and RS-09; the test matrix of §2.7) | approve |
| PC-2 | Negative controls of the integration tests while local Docker is unavailable. **Option 1:** one manual backend run on a throwaway, never-merged branch that carries the mutations. **Option 2:** accept the unit and architecture controls plus review. Option 2 is an **owner-accepted exception to workflow §5** ("each new invariant has a negative control, run on a freshly built binary"): the controls of C-1 (synchronous path, no caching), C-2, the wiring part of C-3, and C-5 would be specified but never run | option 1 |
| PC-3 | The runtime check's `app.user_id` asymmetry (§4) | keep it in P1-C; decide separately |

**Owner decisions (2026-12-05).** Approved design: `d3a2953c8e1ac4a58757daa18b43b52294c7c3ec`, reviewed against
main `e15d0dc` (workflow §3).
- **PC-1: approved.** Implement the design and the test matrix without expanding the scope. The risk level stays HIGH.
- **PC-2: one isolated remote backend CI run is authorized** for the integration negative controls. The mutation
  branch is never merged.
- **PC-3: the existing `app.user_id` behaviour is preserved.** The observation is recorded (§4); no new task is
  created.
