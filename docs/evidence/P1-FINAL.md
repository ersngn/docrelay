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
