# P1 final operation: P1-B, P1-A, P1-H, P1-F, P1-G

- **Scope:** the remaining P1 Foundation Remediation packages after P1-D.2, delivered on one integration branch
  under the owner's directive of 2026-12-07 (consolidated delivery; one final acceptance). P1-D.2's own record is
  `docs/evidence/P1-D.2.md` (§10 and §11).
- **Branch and PR:** `task/P1-final-foundation-remediation`, PR #36, from PR #30's head `1222ada` (main `cec159e`).
- **Not backlog stories:** no progress entry is created for any of these packages.
- **Verification without local Docker:** local build, unit, architecture and script tests on every commit; PostgreSQL
  tests in PR CI; the bounded remote diagnostic runs the directive authorizes, on never-merged branches.

## 1. P1-B: independent catalog expectations

### 1.1 What changed

| Before | After |
|---|---|
| The tenant and registry policy expressions were read back from scratch tables built with `TenantSql` | test-owned constants in `TenantCatalogExpectation` |
| The dispatch queue's policies were read back from a scratch copy built with `MessagingSql`; its column grants came from `MessagingSql` | test-owned in `MessagingCatalogExpectation` |
| The probe schema of the tenant tests was built with `TenantSql` | written out as SQL in `ProbeSchema` |
| The negative controls built their "good" tables with `TenantSql` | test-owned DDL |
| Only Identity had a full structure expectation | `messaging` and `workspace` have one too: columns, constraints, indexes, policies, table and column privileges. Every application schema has its reviewed owner and access; the five product roles have their reviewed attributes |

No test expectation is read from, or rendered by, production SQL any more. After P1-A the integration tests do not
use `TenantSql` at all; its remaining unit test checks the identifier validation that production code still uses.

### 1.2 Where the expectations come from

- **Captured once** from PostgreSQL 17 after migrating the merged schemas: manual run
  [47779240166](https://github.com/ersngn/docrelay/actions/runs/47779240166) on the never-merged branch
  `mutation/p1-d2-ownership` (`1fc0732`), 259 catalog lines. No migration or SQL helper file differed from main
  `cec159e` on that commit.
- **Compared with the helpers' own output** in the same run: the deparse of `TenantSql` and `MessagingSql` on scratch
  tables is identical to the migrated policies.
- **Reviewed against the decisions:** tenant tables carry one `tenant_scope` policy for all commands (ADR-013); the
  registry policy is restricted to the runtime role, which may only read (ADR-015 §3); the dispatch queue has no
  tenant policy, the runtime role may only insert the five pointer columns, the scheduler reads nine columns and
  updates five (ADR-016 §6); no product role is a superuser, bypasses RLS, is a member of another role or has a
  role-level setting.

### 1.3 Tests

| Requirement | Test |
|---|---|
| The migrated database satisfies every expectation | `CatalogInvariantTests.Migrated_database_satisfies_all_tenant_invariants` |
| A fresh install and a roll-back-and-reapply satisfy them | `WorkspaceRegistryMigrationTests`, `IdentityMigrationRoundTripTests` (both call the same invariants on a database built from nothing) |
| Each rule detects a violation (negative controls, on PostgreSQL) | `CatalogInvariantTests.Each_invariant_detects_a_matching_violation`: the 19 earlier cases unchanged, plus a changed column default, a dropped constraint, an unreviewed index, a weakened policy expression, an unreviewed table privilege and column privilege, an unreviewed schema grant, and a role that gains an attribute |

**Controls added after the final review** (cases 27 to 30 of the same test): a module schema with another owner, a
schema privilege held by PUBLIC, a missing reviewed schema grant, and the remaining parts of a role (login,
inheritance, a role-level setting, a membership). Every part of every rule now has a control. They run inside one
transaction that is rolled back, so no other test sees the changed roles.

## 2. P1-A: frozen migration SQL (A.1 Messaging, A.2 Workspaces, A.3 the remaining modules)

### 2.1 What changed

| Group | Migrations | Statements frozen |
|---|---|---|
| A.1 | `MessagingSchema` | 17 (the schema, row-level security, grants and registry foreign key of the four tenant tables, the dispatch queue with its policies and grants, the schema's down statement) |
| A.2 | `Workspaces.InitialSchema`, `WorkspaceRegistry` | 4 |
| A.3 | `InitialSchema` of the other eleven modules | 22 |

- Each statement a merged migration rendered through a C# helper is now a versioned script next to the migration,
  embedded in the module's assembly and loaded with a pinned SHA-256 (`MigrationScripts`, as Identity's account
  migration already did). 43 scripts; the immutable manifest lists 49.
- **Retired, because nothing calls them any more:** `TenantMigrationBuilderExtensions`, `MessagingSql` and the
  DDL-rendering methods of `TenantSql` (with the unit tests of those methods). `TenantSql` keeps the fixed names and
  the identifier validation that production code uses.
- The helper baseline of the architecture test is empty: no merged migration calls a SQL helper, and a new one
  cannot.

### 2.2 Equivalence

| Path | Proof |
|---|---|
| **The SQL a migration runs** | `MigrationHistoryTests.Every_merged_migration_runs_exactly_the_operations_it_ran_when_it_was_merged`: a fingerprint per migration of every statement's text, byte for byte and in order, and of every value of every other operation. The fingerprints were committed **before** the change (`76df7fe`; no migration or helper file differed from main `cec159e`) and are unchanged after it (one line was pinned again when the description was completed; §2.4) |
| **The resulting schema, byte for byte** | `pg_dump --schema-only` of a freshly migrated database, before and after the change: identical (§2.4) |
| **Fresh install** | PostgreSQL, in PR CI: the test database is built from nothing by the frozen scripts, and `CatalogInvariantTests.Migrated_database_satisfies_all_tenant_invariants` compares it with the test-owned expectations of P1-B (captured before the change): structure, policies, grants, schema access, role attributes |
| **Roll back and reapply** | `WorkspaceRegistryMigrationTests` rolls the messaging and registry migrations back and reapplies them on a new database, then checks the same expectations; `IdentityMigrationRoundTripTests` does the same for Identity |
| **Upgrade from an earlier build** | a database migrated by main records each migration under its id, and no id changed (`Every_merged_migration_keeps_its_id`; no designer or snapshot file differs from main), so the new build runs nothing there. `MigrationTests.Migrations_are_idempotent_and_leave_nothing_pending` shows the second run is empty |

An upgrade of a database created by main's own binaries is not executed as such: both builds cannot run in one
test. It is covered by the facts above: a database migrated by main already records all 15 ids, the new build has
the same 15 ids and no other, so it runs nothing there, and what it would run on an empty database produces the same
schema byte for byte.

### 2.3 Negative controls

| Planted change | Caught by |
|---|---|
| One byte of a frozen script changed | the manifest test (unit) and the fingerprint test (the loader refuses the script) |
| Two statements of the messaging migration swapped | the fingerprint test |
| A migration calling a SQL helper | not plantable any more (the helpers are gone); the architecture test still scans every migration for calls into DocRelay code other than the script loader |
| A default value of a merged migration changed (`(short)1` to `(short)2`) | the fingerprint test, since §2.4 (it passed before: the security review's finding) |

### 2.4 Added after the final review

- **The plan's own criterion, executed:** `pg_dump --schema-only` of a database migrated from nothing, the test-owned
  probe schema left out and pg_dump's two random `\restrict` lines removed.

  | Run | Commit | Migrations | SHA-256 of the dump | Size |
  |---|---|---|---|---|
  | [47788389742](https://github.com/ersngn/docrelay/actions/runs/47788389742) | `5c6faea` (on `ef3ce9e`; every migration file equals main `cec159e`) | rendered by the helpers | `3590d75e0a4ee792405c9e8ddb0aab08f401277e73e6999bdac6de4878463556` | 51,432 bytes, 1,641 lines |
  | [47789618756](https://github.com/ersngn/docrelay/actions/runs/47789618756) | `2b4727c` (`8633dca` plus the report test) | frozen scripts | the same | the same |

  Both dumps were printed in full by the runs, the hashes were recomputed from the printed text, and the two texts
  are equal: 13 schemas, 22 tables, 12 policies, 96 `GRANT` and `REVOKE` statements. The runs are on the never-merged
  branch `diagnostic/p1-a-schema-dump`; each fails on purpose in the one report test (1,876 other tests passed).
- **The fingerprint describes every value.** Until the review it left out values of some simple types without a
  trace (a `smallint` default of the messaging migration). It now includes them and fails on a type it does not
  know. Only the messaging line changed. The completed function was run on `76df7fe` (before freezing) and on the
  head: all 15 values are equal, so the new line is pinned from the pre-freeze state as the others were.
- **Left as it was:** one statement of the messaging migration's down path was already an inline literal, not a
  helper call, so it was never mutable; it stays inline and is covered by the fingerprint. A later migration can
  still build SQL in a method of its own class; once merged, its fingerprint pins the result.

## 3. P1-H: shared transaction and generated-SQL test infrastructure

Test-only, plus one table in the standards. No production code changes.

| Duplicated before | One shared helper now (`tests/DocRelay.IntegrationTests/Database`) |
|---|---|
| `CommandCapture` and `SavepointCapture` lived with the Identity tests | `CommandCapture.cs`, for every module |
| Generated-SQL assertions (one statement by prefix, INSERT and SET column lists) were private to the Identity test | `GeneratedSql` |
| Three log captures (`CapturingLoggerProvider`, a private `EventLog`, `EventCapture`) | `EventCapture` (structured events, and `Lines` for whole-log text searches) |
| Three throwing loggers | `ThrowingLogs` (every event, or one event id) |
| Four copies of "hold a COMMIT inside the test trigger" | `CommitHold`; the four test classes keep a one-line wrapper with their lock and role |
| Two copies of "find the provider's failure in the exception chain" | `ExceptionChain.Find<T>` |

- **Files are named after their type:** the earlier mixed files were split (`CommitHold.cs`, `TestLimits.cs`,
  `ExceptionChain.cs`, `EventCapture.cs`, `ThrowingLogs.cs`).
- **The two executors are documented side by side** in the backend standards §10.
- **Not done, on purpose:** the plan's "one place that clears the change tracker and connection". The two executors'
  reset steps differ in what they restore and report, and merging them would be an executor refactoring; the owner's
  directive for this package excludes that.
- **Verification:** the refactored tests are the verification; they run unchanged in what they assert. PR CI is
  recorded in §7.
- **After the final review:** the shared log capture can no longer throw inside the code under test (a state that
  repeats a key keeps its last value; `EventCaptureTests`), and the shared throwing logger throws a type the
  executors never throw themselves, as the control-plane one did before.

## 4. P1-F: two raw statements became EF Core updates (RS-13, RS-15)

### 4.1 What changed

| Call site | Before | Now |
|---|---|---|
| `PostgresIdempotencyStore.CompleteAsync` (RS-13) | interpolated `UPDATE … SET resource_id, status_code WHERE id` | `IdempotencyRequests.Where(id).ExecuteUpdateAsync(…)` |
| `JobRows.SetAsync` (RS-15) | interpolated `UPDATE … SET status, attempt_fence = GREATEST(…), last_error_code, version = version + 1 WHERE id` | `Jobs.Where(id).ExecuteUpdateAsync(…)` with `Math.Max(job.AttemptFence, attemptFence)` and `job.Version + 1` |

The inventory rows RS-13 and RS-15 are removed (`RAW_SQL_INVENTORY.md`, "Removed by P1-F"); the IL-checked inventory
test passes with two fewer sites. No other raw SQL candidate was examined.

### 4.2 The generated SQL

Captured from EF Core 10 with the Npgsql provider:

```sql
UPDATE messaging.idempotency_requests AS i
SET resource_id = @p,
    status_code = @p2
WHERE i.workspace_id = @ef_filter__CurrentWorkspaceId AND i.id = @id

UPDATE messaging.jobs AS j
SET status = @p,
    attempt_fence = GREATEST(j.attempt_fence, @attempt),
    last_error_code = NULL,          -- a parameter when a code is given
    version = j.version + 1
WHERE j.workspace_id = @ef_filter__CurrentWorkspaceId AND j.id = @id
```

| Property | Preserved how |
|---|---|
| Fencing | the fence is still `GREATEST(row value, attempt)`, computed by the database under the row lock of `JobRows.LockAsync` (RS-14, unchanged) |
| Concurrency | the version still advances by one from the row's own value, never from a value read earlier |
| Idempotency | the receipt is written in the same unit of work as before; `updated != 1` still throws and rolls the effect back |
| Transaction boundaries | both calls run inside the same `ExecuteInTenantTransactionAsync` call or handler as before |
| Affected-row semantics | `ExecuteUpdateAsync` returns the affected-row count, as `ExecuteSqlAsync` did |
| Restricted role | the statements set exactly the granted columns (`status`, `attempt_fence`, `last_error_code`, `version`; `resource_id`, `status_code`) and return nothing |
| **One difference** | EF adds the context's tenant filter (`workspace_id = current workspace`) to the `WHERE` clause. Row-level security already limited the statement to that workspace, so the same rows match |

### 4.3 Tests

- **New, as `docrelay_app` on PostgreSQL** (`MessagingGeneratedSqlTests`, 3 tests): the statements of the real flows
  set exactly their columns, carry `GREATEST` and `version + 1`, and return nothing; the job statement never lowers
  the fence, advances the version by one per call, and reports 1 row for the workspace's own job and 0 for another
  workspace's job or an unknown id.
- **Unchanged and still required:** the F04 job tests (`JobRuntimeTests`: fence and version per claim, lost lease,
  dead letter with a redacted code) and the idempotency contract tests.

### 4.4 Negative controls

Executed locally, without a database: the statement assertions of the new test, applied to the SQL the production
`JobRows.SetAsync` generates (a throwaway test; not committed).

| Planted change | Result |
|---|---|
| none (baseline) | passes |
| The fence is set to the attempt (it can go back) | caught |
| The version is not advanced | caught |
| The error code is not written | caught |
| An ungranted column is written | caught |
| The tenant filter is ignored | caught |

The local controls cannot be repeated from the repository (the throwaway test is not committed). The same controls,
the receipt statement's and the behaviour assertions' were then executed on PostgreSQL: §7.3.

## 5. P1-G: analyzer and `.editorconfig` hardening

### 5.1 Evaluation (before any change)

One full rebuild of the solution (72 projects) with `AnalysisMode=Recommended` and with CA1502 and CA1506 enabled at
their default thresholds: **98 distinct warnings**.

| Scope | Recommended rule set | CA1502 (complexity above 25) | CA1506 (class coupling) |
|---|---|---|---|
| Production code (`src/`) | 24 | 0 | 1 (the API composition root: 41 types against a limit of 40) |
| Tests and spikes (`tests/`) | 35 (16 of them in the two spike projects) | 4 (3 of them in a spike project) | 34 (integration test classes) |

A trial of the .NET naming conventions as build rules (IDE1006) found **0** violations in production code.

### 5.2 Decision

- **Production code builds with the recommended rule set** (the repository default in `Directory.Build.props`; a new
  project gets it without asking), CA1502 and CA1506 at the
  default thresholds, and the naming conventions as build errors: interfaces start with `I`; types, members,
  constants and static read-only fields are PascalCase; `async` methods end with `Async`; private fields are
  `_camelCase`; parameters and locals are camelCase. No `CodeMetricsConfig.txt`: the default thresholds already hold.
- **Tests and spikes keep the default rule set** (`tests/Directory.Build.props`). Their findings are style-level (static-able members, concrete
  types, constant arrays, token forwarding in test helpers) and test classes are coupled to many types by nature;
  changing 73 test sites would be churn without a production benefit. Recorded, no task created.
- The rule set is the repository default and the test projects opt back, because an architecture test forbids build
  files nested under `src/` (`No_hidden_build_imports_can_inject_dependencies`); that test is unchanged.
- No package, no formatting run, no file renamed.

### 5.3 The 25 production findings (24 of the recommended set and the one CA1506)

| Rule | Sites | Disposition |
|---|---|---|
| CA1822 | 1 | **Fixed:** `TenantUnitOfWork.EnlistAsync` is static |
| CA1068 | 1 | **Fixed:** `DispatchQueueClient.AffectsOneAsync` takes the cancellation token last (private method) |
| CA1000 | 3 | **Suppressed at the member, with the reason:** the factories of `Result<T>` and `FluentRequestValidator<T>.MapCode` are public surface; moving them is an API change |
| CA1506 | 1 | **Suppressed at the member, with the reason:** `AddDocRelayApi` is the API's composition root |
| CA1711 | 4 | **Scoped option:** the suffixes `Delegate`, `EventHandler` and `Queue` are allowed (`RequestHandlerDelegate`, `IIntegrationEventHandler`, the verification e-mail queue); every other suffix is still checked |
| CA1716 | 3 | **Rule off for production code:** C# is the only consumer, so keywords of other .NET languages (`Error`, `next`) are not reserved |
| CA1720 | 7 | **Rule off for the two `Jobs` folders:** "pointer" is the dispatch queue's term (ADR-016), not a type name |
| CA1861 | 5 | **Rule off for migration files:** EF Core generates them and merged ones are frozen |

No public type, member, persisted identifier or database object was renamed.

Both reviews noted that three exceptions are wider than the sites that caused them (CA1716 for all production code,
CA1720 for the two `Jobs` folders, CA1861 for every migration file). They are kept, each for the reason given: the
first is a property of the code base (one language), the second of that area's vocabulary, the third of generated
code.

### 5.4 Verification

- Full Release rebuild with the new configuration: 0 warnings, 0 errors.
- **Negative control:** a planted file with one violation per naming rule and two recommended-set findings failed
  the normal build with 9 errors (IDE1006 ×6, CA1715, CA1822, CA1829); removed afterwards.
- The migration fingerprints are unchanged (no migration file was edited).
