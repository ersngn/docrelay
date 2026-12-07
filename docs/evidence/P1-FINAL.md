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

No test expectation is read from, or rendered by, the production SQL helpers any more. The three remaining uses of
`TenantSql` in the integration tests are tests of that helper's own argument checks.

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
| **The SQL a migration runs** | `MigrationHistoryTests.Every_merged_migration_runs_exactly_the_operations_it_ran_when_it_was_merged`: a fingerprint per migration of every statement's text, byte for byte and in order, and of the shape of every other operation. The fingerprints were committed **before** the change (`76df7fe`; no migration or helper file differed from main `cec159e`) and are unchanged after it |
| **Fresh install** | PostgreSQL, in PR CI: the test database is built from nothing by the frozen scripts, and `CatalogInvariantTests.Migrated_database_satisfies_all_tenant_invariants` compares it with the test-owned expectations of P1-B (captured before the change): structure, policies, grants, schema access, role attributes |
| **Roll back and reapply** | `WorkspaceRegistryMigrationTests` rolls the messaging and registry migrations back and reapplies them on a new database, then checks the same expectations; `IdentityMigrationRoundTripTests` does the same for Identity |
| **Upgrade from an earlier build** | a database migrated by main records each migration under its id, and no id changed (`Every_merged_migration_keeps_its_id`; no designer or snapshot file differs from main), so the new build runs nothing there. `MigrationTests.Migrations_are_idempotent_and_leave_nothing_pending` shows the second run is empty |

An upgrade of a database created by main's own binaries is not executed as such: both builds cannot run in one
test. It is covered by the two facts above (the same ids; byte-identical SQL).

### 2.3 Negative controls

| Planted change | Caught by |
|---|---|
| One byte of a frozen script changed | the manifest test (unit) and the fingerprint test (the loader refuses the script) |
| Two statements of the messaging migration swapped | the fingerprint test |
| A migration calling a SQL helper | not plantable any more (the helpers are gone); the architecture test still scans every migration for calls into DocRelay code other than the script loader |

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
