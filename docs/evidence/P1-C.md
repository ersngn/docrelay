# P1-C — One role-verification helper

- **Type:** owner-authorized work package (2026-12-04; not a backlog story; no `progress.json` entry).
- **Status:** **implemented in PR #29** (§6), on the owner-approved design; reviewed (§7); ready for owner review.
  Not merged.
- **Risk level: HIGH** (§1).
- **Branch:** `task/P1-C-role-verifying-data-source`, created from main
  `e15d0dcf6a94220fc5717c4831706955cea8ed9c` before any file was written. PR #29.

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

## 6. Implementation evidence

Approved design `d3a2953` (main `e15d0dc`). The design note is unchanged since then except for the status lines, the
owner decisions in §5 and this section. The baseline is unchanged: main is still `e15d0dc`.

### 6.1 What changed

| File | Change |
|---|---|
| `src/BuildingBlocks/Infrastructure/Persistence/RoleVerifyingDataSource.cs` | new: the shared builder, with the five forced flags, both initializers and the one check command |
| `RuntimeDataSource.cs`, `ControlPlaneDataSource.cs`, `DispatchQueue.cs` (`SchedulerDataSource`) | `Create` validates its argument and calls the builder with a private, immutable description. The duplicated members are gone. `RoleCheckSql`, `DataSource`, `EffectiveSettings`, disposal and the public shape are untouched |
| `docs/development/RAW_SQL_INVENTORY.md` | RS-25 replaces RS-05, RS-06 and RS-09; a "Removed by P1-C" note; legend entries for "New (P1-C)" and "New (P1-D.1)" |
| `docs/development/BACKEND_ENGINEERING_STANDARDS.md` | the debt item "three copies of the role check" is marked resolved |
| `docs/development/P1_FOUNDATION_REMEDIATION_PLAN.md` | the P1-C status row, and a note that the level is HIGH |
| tests | the matrix of §2.7: 2 unit tests, 12 integration cases, 1 architecture test; after the reviews, T-7 and its negative control (§6.6) |

**Not changed:** the check statements and refusal messages (byte-identical), DI registrations, the Migrator, any
schema, grant, RLS, dependency, public API or CI workflow. No timeout, pool or startup-option setting was added.

### 6.2 Test-first order

1. **`c0c5dd4`: the characterization tests only** (T-1 to T-5), on the unchanged factories. PR CI run
   [47434939998](https://github.com/ersngn/docrelay/actions/runs/47434939998): the backend job passed, **1692 tests,
   0 failed, 0 skipped** (the 1678 of main plus the 14 new cases). So the tests describe the behaviour of main.
   - That run's `CI gate` was **red for another reason**: the script unit test for CI classification failed, because
     two test comments named a repository path, which that test treats as a file the code reads. The comments were
     reworded in `7ff14a8`; the classifier was not changed.
2. **`dd76f05`: the refactor**, with T-6 and the inventory change. **`7ff14a8`:** the comment fix.

### 6.3 Results

| Check | Result |
|---|---|
| PR CI on `7ff14a8` (the reviewed head), run [47436159397](https://github.com/ersngn/docrelay/actions/runs/47436159397) | **success.** Backend only: **1693 passed, 0 failed, 0 skipped**; hygiene and scripts: success; `CI gate`: success. 4.92 job minutes |
| PR CI on `8ff7d9a` (the last head that changes code or tests), run [47440931474](https://github.com/ersngn/docrelay/actions/runs/47440931474) | **success.** Backend only: **1695 passed, 0 failed, 0 skipped** (T-7 and its negative control added); hygiene and scripts: success; `CI gate`: success. 6.15 job minutes |
| PR CI on the final head | the commit that records this section changes documentation only. Its automatic run is recorded in the PR description |
| Unit tests, local, on the refactor | 237 passed, 0 failed |
| Architecture tests, local, on the refactor | 89 passed, 0 failed (the first local run failed 2: the inventory parser read the first version of the "Removed by P1-C" table as inventory rows; the table's columns were reordered) |
| Script unit tests, hygiene, backlog, dependency plan, problem resources, local | pass |
| Integration tests, local | **not run:** local Docker is unavailable. They ran in CI |

### 6.4 Negative controls

**Local, on freshly built binaries (unit and architecture tests): 14 of 14 killed.**

| Mutant | Test that failed |
|---|---|
| the builder no longer forces `Enlist`; `NoResetOnClose`; `Multiplexing`; `IncludeErrorDetail`; `LogParameters` (five mutants) | T-1 |
| one character added to the runtime, the control-plane, the scheduler check statement (three mutants) | T-2 |
| another class creates a data source builder | T-6 |
| another class calls the provider's static data-source factory (added on the code review's request) | T-6 |
| a fourth member calls the shared builder | T-6 |
| one factory calls the shared builder twice (after the security review's F-3) | T-6 |
| a removed inventory row is left in | the inventory test |
| the asynchronous path creates its own command (two sites) | the inventory test |

**Remote, integration tests (owner decision PC-2): 6 of 6 killed.** Branch `mutation/p1-c-role-verification` at
`b667d87` (the PR head plus one commit), manual backend run
[47436509215](https://github.com/ersngn/docrelay/actions/runs/47436509215). **The run failed by design and is not a
passing run:** 1693 tests passed, and the 7 mutation tests failed on purpose to surface their reports. One run; no
repeat. 4.47 job minutes. The branch is never merged.

- **Method:** on that branch only, the builder has a switch that selects one deliberate defect when a data source is
  built. Each mutation test selects a defect, runs the **same check code** as the real test, and reports whether the
  check failed.
- **Positive control:** with no defect, all twelve checks passed.

| Mutant | Expected to fail | Result |
|---|---|---|
| the runtime source is wired to another role's name | T-3 runtime | failed; T-3 control still passed |
| one character of the control-plane refusal changes | T-3 control | failed on the message comparison; T-3 scheduler still passed |
| the scheduler is given the runtime statement | T-3b scheduler | failed ("opened with a preset app.user_id"); T-3 scheduler passed, which is why T-3b exists |
| the runtime is given the control-plane statement | T-3b runtime | failed; T-3 runtime passed |
| the synchronous initializer does nothing | T-4, all three sources | failed for all three; T-3 runtime passed |
| a verification result is remembered | T-5, all three sources | failed for all three; T-3 runtime passed |

Raw report lines (run 47436509215; column padding inside one assertion message collapsed, nothing else edited):

```
MUTATION-REPORT mutant=message expectation=T-3-control-FAILED [T-3 control: FAILED(EqualException: Assert.Equal() Failure: Strings differ ↓ (pos 188) Expected: ···" / app.user_id; refusing to open connections (fail"··· Actual: ···" / app.user_id; refusing  to open connections (fai"··· ] [T-3 scheduler (unaffected): PASSED]
MUTATION-REPORT mutant=none expectation=all-PASSED [T-3 runtime: PASSED] [T-3b runtime: PASSED] [T-4 runtime: PASSED] [T-5 runtime: PASSED] [T-3 control: PASSED] [T-3b control: PASSED] [T-4 control: PASSED] [T-5 control: PASSED] [T-3 scheduler: PASSED] [T-3b scheduler: PASSED] [T-4 scheduler: PASSED] [T-5 scheduler: PASSED]
MUTATION-REPORT mutant=remember expectation=T-5-FAILED-for-all-three [T-5 runtime: FAILED(TrueException: the runtime data source opened with a role default set after the first open)] [T-5 control: FAILED(TrueException: the control data source opened with a role default set after the first open)] [T-5 scheduler: FAILED(TrueException: the scheduler data source opened with a role default set after the first open)] [T-3 runtime (a fresh data source per credential does not see it): PASSED]
MUTATION-REPORT mutant=role-wiring expectation=T-3-runtime-FAILED [T-3 runtime: FAILED(InvalidOperationException: Runtime database credentials must belong to the non-owner role 'docrelay_app' without SUPERUSER, BYPASSRLS, role memberships or a preset workspace setting; refusing to open tenant connections (fail closed).)] [T-3 control (unaffected): PASSED]
MUTATION-REPORT mutant=runtime-gets-control-sql expectation=T-3b-runtime-FAILED [T-3b runtime: FAILED(InvalidOperationException: Runtime database credentials must belong to the non-owner role 'docrelay_app' without SUPERUSER, BYPASSRLS, role memberships or a preset workspace setting; refusing to open tenant connections (fail closed).)] [T-3 runtime (credentials alone do not see it): PASSED]
MUTATION-REPORT mutant=scheduler-gets-runtime-sql expectation=T-3b-scheduler-FAILED [T-3b scheduler: FAILED(TrueException: the scheduler data source opened with a preset app.user_id)] [T-3 scheduler (credentials alone do not see it): PASSED]
MUTATION-REPORT mutant=sync-unverified expectation=T-4-FAILED-for-all-three [T-4 runtime: FAILED(TrueException: the runtime data source opened with superuser credentials on a synchronous open)] [T-4 control: FAILED(TrueException: the control data source opened with superuser credentials on a synchronous open)] [T-4 scheduler: FAILED(TrueException: the scheduler data source opened with superuser credentials on a synchronous open)] [T-3 runtime (asynchronous opens do not see it): PASSED]
```

### 6.5 Acceptance criteria

| # | Criterion | Evidence |
|---|---|---|
| 1 | One shared mechanism | `RoleVerifyingDataSource`; T-6 |
| 2 | Per-role SQL, connection settings and refusal semantics preserved | T-2 (texts), T-1 (flags), T-3 (exact type and message); the existing role suites green in CI |
| 3 | Least-privilege, role-drift, preset and superuser protections preserved | T-3, T-3b, T-4, T-5; `DatabaseRoleTests`, `RoleDriftTests`, `IdentityDatabaseSecurityTests`, `DispatchQueueSecurityTests` green in CI |
| 4 | RS-05, RS-06, RS-09 consolidated | RS-25; the inventory tests |
| 5 | Public interfaces and runtime behaviour unchanged | the three types' shape is untouched; 1678 pre-existing tests green; T-1 to T-5 pass before and after the refactor |
| 6 | Role-specific regression tests and applicable checks pass | PR CI runs 47436159397 and 47440931474 (§6.3) |

### 6.6 Added after the reviews

- **T-7 (security review F-1): the fail-closed clauses of C-1 and C-5.**
  `A_check_that_answers_null_or_nothing_or_fails_never_opens_a_connection` runs three statements owned by the test
  through the shared builder, with the runtime role's real credentials, on the asynchronous and the synchronous path:
  a NULL answer and no row are refused with exactly the given refusal; a failing statement surfaces as its own
  `PostgresException`, not wrapped and not swallowed.
- **Its negative control is in the suite**, because it needs PostgreSQL and the one authorized mutation run was
  already used: `The_fail_closed_checks_detect_a_builder_that_fails_open` runs the same checks against two deliberately
  wrong builders owned by the test (one accepts everything but a false answer, one swallows a failing check) and
  requires the checks to fail. **Limits of this control** (the security reviewer rates it partial):
  1. it runs look-alike builders; it does not mutate the production builder. T-7 itself does run the production
     builder through the same checks;
  2. it accepts any assertion failure and does not pin which check failed;
  3. it stops at the first failing check for each defect (the NULL answer on the asynchronous path, and the failing
     statement on the asynchronous path). That the no-row checks and the synchronous checks would also catch a defect
     is shown by reading, not by execution;
  4. nothing shows that the look-alike with both defects switched off passes.
- **T-6 tightened (security review F-3):** it now pins every call site of the builder, not only every owner.

## 7. Independent post-implementation reviews (base `e15d0dc`, head `7ff14a8`)

Both reviewers received the fixed inputs only (IDs, SHAs, the diff file, source paths, the approved design). Neither
approves or merges.

### 7.1 `code-reviewer` (Opus)

**No code defect, no scope creep, no open Blocker.** It compared the removed lines with the new code: the three
refusal messages are byte-identical, no `RoleCheckSql` line is in the diff, only private members were removed, and the
DI registrations are untouched.

| # | Severity | Finding | Resolution |
|---|---|---|---|
| Major-1 | Major | The evidence file at the reviewed head recorded no test run and no negative-control run, so criterion 6 and the HIGH Definition of Done were unproven | §6 (written while the review ran). Its reproduction requests are answered below |
| Minor-1 | Minor | Documents contradicted the merge state or each other: the standards said "resolved" without the PR; the plan's header still said P1-D.1 was not merged while the new inventory legend said merged | the standards cite PR #29; the plan's header and row 2b now state that PR #28 is merged and that P1-C is implemented in PR #29 |
| Nit-1 | Nit | the evidence said "no PR" | corrected |

Reproduction requests (vetted: read-only, or local without a database):

| # | Request | Result |
|---|---|---|
| 1 | Is the design note unchanged since approval? | `git diff d3a2953 7ff14a8 -- docs/evidence/P1-C.md`: 8 insertions, 2 deletions, all in the status line and the owner-decision record of §5. No design section changed |
| 2 | Were the tests written first? | `c0c5dd4` changes three test files and this file; `git diff e15d0dc c0c5dd4 -- src/` is empty |
| 3 | Local checks and four mutations | §6.3 and §6.4. The repository's test runner takes `--filter-class` and `--filter-method`, not the `FullyQualifiedName~` form the request used, so the equivalent runs are recorded. Its third mutation (the provider's static factory) was not among mine and was added: killed |
| 4 | CI on the PR head | run 47436159397 (§6.3). The CI log lists failing tests only, so a per-class pass list cannot be shown; the totals rose from 1678 to 1692 to 1693 as the tests were added, with 0 failed and 0 skipped |
| 5 | The mutation run | §6.4. Its six mutants are not identical to the six the request names (one remote run was authorized, and it had already been dispatched), but they cover the same tests: T-3 by a role and by a message mutant, T-3b in both directions, T-4, T-5 |

### 7.2 `security-reviewer`

**No behavioural defect, no Blocker.** It confirmed by reading that behaviour is preserved, that the builder holds no
shared state, that no other production assembly can reach the builder, that T-6 is not vacuous, that no existing test
was loosened, and that the diff holds no secret or personal data.

| # | Severity | Finding | Resolution |
|---|---|---|---|
| F-1 | Major | The fail-closed clauses of C-1 and C-5 had no test: accepting a NULL or missing answer, or swallowing a failing check, would have passed every test | T-7 and its in-suite negative control (§6.6) |
| F-2 | Minor | T-6 does not see connections opened from a raw connection string | the owner-approved exclusion of C-8 and §2.5; **listed for the owner**, not changed |
| F-3 | Minor | T-6 pinned owners, not call sites | fixed (§6.6); local mutant killed |
| F-4 | Minor | The mutation branch carries a deliberate defect switch, and main is not protected, so "never merged" is a convention | **listed for the owner:** delete the remote branch `mutation/p1-c-role-verification` now that its run is recorded, or keep it. It is not deleted here |
| Nit | Nit | X-7 in §2.4 is imprecise: `DispatchQueue.cs` already contains `OpenConnectionAsync`; the guardrails hold because that file names neither guarded type | recorded here; the approved design text is left as approved |

**Observations outside P1-C (behaviour that exists on main and is preserved; recorded, no task created):**
- none of the three check statements refuses a role with `REPLICATION`. The bootstrap asserts `NOREPLICATION`, and
  ADR-013's list omits it, so the code matches the ADR;
- a preset `app.user_id` on the runtime role reaches no policy today, because that role has no access to the
  `identity` schema (the PC-3 observation);
- what a `session_authorization` startup option does is not characterized by a test.

**Process note:** the branch head moved during this review, because the implementation evidence was committed while
it ran. The reviewer noticed and reviewed the diff file it was given. The unreviewed delta is listed in §7.3.

### 7.3 Confirmation round (head `8ff7d9a`; delta `7ff14a8..8ff7d9a`)

Both reviewers received the delta diff and the raw outputs of their reproduction requests. The delta changes three
documentation files and two test files; no file under `src/` changed after the reviewed head.

- **`code-reviewer`: no open Blocker or Major.** Major-1 and Minor-1 are resolved. It checked the raw outputs against
  §6 (the design note unchanged since approval, the tests written first, the CI totals 1678, 1692, 1693, 1695, the
  local runs, the 14 local mutants, the mutation run) and accepted the six remote mutants as covering the same checks
  as the six it had named. The delta adds no new Blocker or Major.
- **`security-reviewer`: no open Blocker or Major.** F-1 is resolved: T-7 drives the production builder on both paths,
  and by reading, both mutants it had named now fail T-7. The F-3 fix is correct. It rates the in-suite negative
  control as **partial** (the four limits in §6.6): a residual Minor for the owner, not fixed here, because tightening
  it would change tests again after the review.

### 7.4 Listed for the owner

| # | Item | Status |
|---|---|---|
| 1 | The in-suite negative control of T-7 is partial (§6.6). Its two production mutants were shown to fail T-7 by reading, not by a run | open; a test-only tightening, or one more mutation run, would close it |
| 2 | The branch `mutation/p1-c-role-verification` carries a deliberate defect switch; main is not protected, so "never merged" is a convention | owner decision: delete the remote branch now that its run is recorded, or keep it. Not deleted here |
| 3 | T-6 does not see connections opened from a raw connection string (the Migrator and design time) | the approved exclusion of C-8; unchanged |
| 4 | The runtime check does not refuse a preset `app.user_id` (PC-3) | preserved by owner decision; recorded, no task |
| 5 | No check statement refuses a role with `REPLICATION`; a `session_authorization` startup option is not characterized by a test | behaviour of main, preserved; recorded, no task |

## 8. Pilot metrics (DEV-OPT-01 §10)

| Metric | Value |
|---|---|
| Owner interactions | 2: the authorization, and the design approval with PC-1 to PC-3 |
| Owner rounds that found a Blocker or Major | 0 |
| Majors found before implementation | 2 (architect review of the design), resolved before approval |
| Majors found after implementation | 2: missing evidence (code review), an untested fail-closed clause (security review). Neither was a code defect; both are resolved |
| Blockers | 0 |
| Commits after the first complete code state (`dd76f05`) | 4: a comment fix, the evidence, the review fixes (tests only), the review record |
| PR CI runs before the final head | 3: one with a red gate (a comment named a repository path), two green. 16.25 job minutes |
| Mutation runs | 1, failed by design. 4.47 job minutes |
| Local negative controls | 14 of 14 killed |

Two process errors of mine, recorded so they are not repeated: the script unit tests were not run locally before the
first push, which cost one red CI run; and documentation was committed while the security review was reading the
branch, so its head moved under the reviewer.
