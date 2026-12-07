# Raw SQL inventory

Status: **mandatory**, enforced by `tests/DocRelay.ArchitectureTests/BackendStandardsTests.cs`
(`Runtime_raw_sql_matches_the_reviewed_inventory_exactly`). Introduced by the I01-T01 remediation (owner decision Q7,
2026-12-03). The rules are in [BACKEND_ENGINEERING_STANDARDS.md](BACKEND_ENGINEERING_STANDARDS.md) §8.

## What is listed and how it is checked

- **Scope:** every **runtime** call site of a raw-SQL API in `src/`:
  - EF Core `ExecuteSql*`, `SqlQuery*` and `FromSql*`;
  - ADO.NET `new NpgsqlCommand`/`NpgsqlBatch`/`NpgsqlBatchCommand`;
  - `CreateCommand`/`CreateBatch`;
  - `DbCommand.CommandText`.
- **Not in scope:** migrations. They are governed by the frozen-script rule (standard §9) and by
  `Migrations_call_no_mutable_sql_helpers`.
- **How the check works:**
  - The test reads compiled IL (`IlCalls`), not source text.
  - Each call site is attributed to its source member, including async state machines and lambdas.
  - The test compares the multiset `(member, API) → sites` with the table below. An unlisted site fails the build, and so
    does a stale row.
  - No directory or file is exempt.
- **What the IL check cannot see:** what the SQL text *does*.
  - For the Identity module, `GeneratedSqlTests` closes that gap: it pins every statement the flows actually send while
    running as the real role (the "Generated SQL evidence" in `docs/evidence/I01-T01.md`).
  - For the merged rows, the statement text is reviewed by a person (P1).
- **Status values:**
  - **New**: added by I01-T01 (PR #23, merged).
  - **New (P1-D)**: added by the P1-D tenant executor (PR #26, merged).
  - **New (P1-D.1)**: added by the P1-D.1 control-plane verified commit (PR #28, merged).
  - **New (P1-C)**: added by the P1-C role-verification helper, which replaced three earlier rows (see "Removed by P1-C").
  - Rows removed by a P1 package are listed at the end ("Removed by P1-C", "Removed by P1-F"); their IDs are not reused.
  - **Baseline**: merged F01/F02/F04 code, recorded as it is. It is not changed here; see the P1 work package
    ([P1_FOUNDATION_REMEDIATION_PLAN.md](P1_FOUNDATION_REMEDIATION_PLAN.md)).
  - **Exit** in the Operation column names the planned replacement, if any.

## Inventory

| ID | Status | Owner | Member | API | Sites | Operation | Rationale | Privileges | Security constraints | Evidence |
|---|---|---|---|---|---|---|---|---|---|---|
| RS-01 | New | Identity | `DocRelay.Identity.Infrastructure.Accounts.AccountStore.ReadForUpdateAsync` | `SqlQuery` | 1 | `SELECT id, email, email_confirmed, locale, concurrency_stamp FROM identity.users WHERE id = @p FOR UPDATE` (account row lock) | EF Core has no row-lock operator; `FromSql` on the `DocRelayUser` entity would select every mapped column, including `password_hash`, which is not granted | `docrelay_control`: SELECT on the 5 projected columns; UPDATE on at least one column of `identity.users` (required by `FOR UPDATE`; granted) | Parameterized; never projects `password_hash`; always taken before the token row (lock order, Q6); runs only inside the control-plane transaction (`ControlPlaneCommandGuard`) | `GeneratedSqlTests` (statement allowlist); `EmailVerificationTests.Concurrent_consumption_lets_exactly_one_confirmation_succeed`; `VerificationIssuancePolicyTests` (48 concurrent requests) |
| RS-02 | New | Identity | `DocRelay.Identity.Infrastructure.Verification.VerificationTokenStore.ReadForUpdateAsync` | `FromSql` | 1 | `SELECT user_id, login_provider, name, value FROM identity.user_tokens WHERE … FOR UPDATE` (token row lock, materialized as a tracked entity) | No LINQ row-lock operator. Materializing the entity makes the following write ordinary EF change tracking (`UPDATE … SET value WHERE … AND value = @original`) | `docrelay_control`: SELECT on the 4 columns; UPDATE (`value`) | Parameterized; after the account lock; keeps Q6's token-row lock; the write that follows is conditional on the state read | `GeneratedSqlTests`; `VerificationIssuancePolicyTests`; `EmailVerificationTests` |
| RS-03 | New | Identity | `DocRelay.Identity.Infrastructure.Verification.DatabaseVerificationClock.UtcNowAsync` | `SqlQuery` | 1 | `SELECT clock_timestamp()` | The database is the time authority for persisted verification state (CR-I01-02). EF has no translation for `clock_timestamp()`, and `now()` would be stale after waiting for a lock | None (built-in function) | Read after the row locks; truncated to milliseconds | `VerificationTimeTests`; `GeneratedSqlTests` |
| RS-04 | New | BuildingBlocks / control plane | `DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction.BeginAsync` | `new Npgsql.NpgsqlCommand` | 1 | `SELECT set_config('app.user_id', $1, true), set_config('app.transaction_owner', $2, true)` for a user-scoped transaction; `SELECT set_config('app.transaction_owner', $1, true)` for an unscoped one that may commit; no statement for a rollback-only one | Transaction-local session variables: the user that the RLS policies read, and the ownership token the commit probe checks (P1-D.2); no EF equivalent | EXECUTE on `set_config` (PUBLIC) | The only writer of `app.user_id` (`PersistenceGuardrailTests`); bind parameter; transaction-local (`true`); only server-established ids (`ControlPlaneTransactionOptions.ForUser`) | `IdentityDatabaseSecurityTests.The_user_setting_is_transaction_local_and_never_reaches_the_next_pooled_use`; `ControlPlaneTransactionTests`; `ControlPlaneOwnershipTests` |
| RS-07 | Baseline (F02) | BuildingBlocks / persistence | `DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantScopeInterceptor.CreateScopeCommand` | `DbConnection.CreateCommand` | 1 | Builds the `set_config('app.workspace_id', $1, true)` command; the first one of an executor-owned transaction also stores the ownership token (`set_config('app.transaction_owner', $2, true)`, P1-D.2) | Transaction-local tenant scope and ownership token; no EF equivalent | EXECUTE on `set_config` (PUBLIC) | The only writer of `app.workspace_id` (guardrail test); bind parameter | `TenantIsolationTests`; `ConnectionPoolReuseTests`; `TenantOwnershipTests` |
| RS-08 | Baseline (F02) | BuildingBlocks / persistence | `DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantScopeInterceptor.CreateScopeCommand` | `CommandText` | 1 | Sets the constant text of RS-07 | Same command as RS-07 | As RS-07 | Constant SQL | As RS-07 |
| RS-10 | Baseline (F04) | BuildingBlocks / messaging | `DocRelay.BuildingBlocks.Infrastructure.Messaging.Outbox.EnqueuePointerAsync` | `ExecuteSql` | 1 | `INSERT INTO messaging.dispatch_queue (5 columns)` | The table is owned by the scheduler, not mapped, and has an insert-only runtime policy. Exit: P2 (insert-only mapped entity) | `docrelay_app`: INSERT on the 5 columns; the `dispatch_enqueue` policy | Parameterized; nothing is read back | Messaging integration tests (F04 evidence) |
| RS-11 | Baseline (F04) | BuildingBlocks / messaging | `DocRelay.BuildingBlocks.Infrastructure.Messaging.PostgresIdempotencyStore.ReserveAsync` | `ExecuteSql` | 2 | `SET LOCAL lock_timeout = n` / `= DEFAULT` | A transaction setting; no EF equivalent | None | Constant-format integer; transaction-local | F04 idempotency tests |
| RS-12 | Baseline (F04) | BuildingBlocks / messaging | `DocRelay.BuildingBlocks.Infrastructure.Messaging.PostgresIdempotencyStore.ReserveAsync` | `SqlQuery` | 1 | `INSERT … ON CONFLICT … DO UPDATE … WHERE … RETURNING id` (atomic reserve or replay) | Atomic upsert with a conditional takeover; EF has no equivalent | `docrelay_app`: SELECT and INSERT; UPDATE on the listed columns of `idempotency_requests` | Parameterized; tenant RLS | F04 idempotency tests |
| RS-14 | Baseline (F04) | BuildingBlocks / jobs | `DocRelay.BuildingBlocks.Infrastructure.Jobs.JobRows.LockAsync` | `SqlQuery` | 1 | `SELECT … FROM messaging.jobs WHERE id FOR UPDATE` | Row lock (no LINQ operator) | `docrelay_app`: SELECT; UPDATE on columns of `jobs` | Parameterized; tenant RLS | F04 job tests |
| RS-16 | Baseline (F04) | BuildingBlocks / jobs | `DocRelay.BuildingBlocks.Infrastructure.Jobs.EventDeliveryJob.ApplyAsync` | `ExecuteSql` | 1 | `INSERT INTO inbox_messages … ON CONFLICT DO NOTHING` (idempotent consumer) | A unique violation would abort the PostgreSQL transaction; EF has no `DO NOTHING` | `docrelay_app`: SELECT and INSERT on `inbox_messages` | Parameterized; tenant RLS | F04 inbox tests |
| RS-17 | Baseline (F04) | BuildingBlocks / jobs | `DocRelay.BuildingBlocks.Infrastructure.Jobs.DispatchQueueClient.ClaimAsync` | `new Npgsql.NpgsqlCommand` | 1 | `FOR UPDATE SKIP LOCKED` batch claim with a lease | Separate scheduler role and connection; `SKIP LOCKED` has no LINQ equivalent | `docrelay_scheduler`: SELECT and UPDATE on the listed `dispatch_queue` columns | Constant SQL; bind parameters; leases fenced | F04 dispatch-queue tests |
| RS-18 | Baseline (F04) | BuildingBlocks / jobs | `DocRelay.BuildingBlocks.Infrastructure.Jobs.DispatchQueueClient.AffectsOneAsync` | `new Npgsql.NpgsqlCommand` | 1 | Lease-fenced single-row updates (complete, release, extend) | As RS-17 | As RS-17 | Affected-row check (exactly 1) | F04 dispatch-queue tests |
| RS-19 | Baseline (F04) | BuildingBlocks / jobs | `DocRelay.BuildingBlocks.Infrastructure.Jobs.DispatchQueueClient.IsHeldAsync` | `new Npgsql.NpgsqlCommand` | 1 | Lease ownership check (`SELECT EXISTS …`) | As RS-17 | `docrelay_scheduler`: SELECT | Bind parameters | F04 dispatch-queue tests |
| RS-20 | Baseline (F01/F02) | Migrator host | `DocRelay.Migrator.MigrationRunner.VerifyMigratorRoleAsync` | `new Npgsql.NpgsqlCommand` | 1 | Safety check of the migrator role (catalog) | Refuses superuser, BYPASSRLS and runtime credentials before any DDL | SELECT on `pg_catalog` (PUBLIC) | Fail closed | `MigrationTests` |
| RS-21 | New (P1-D) | BuildingBlocks / persistence | `DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantUnitOfWork.VerifiedCommitAsync` | `new Npgsql.NpgsqlBatch` | 1 | The tenant commit: one pipelined batch of RS-22's two statements on the executor's own transaction | Npgsql's `NpgsqlTransaction.Commit` reports success when PostgreSQL silently rolls an aborted transaction back (answering COMMIT with ROLLBACK); EF command interception misses a reader failing mid-stream. A probe pipelined before COMMIT fails on an aborted transaction (25P02), so PostgreSQL skips the COMMIT, in the same round trip. No EF equivalent (transaction control) | None beyond the connection (the probe, `COMMIT`) | Constant SQL; the ownership token is the probe's only bind parameter (none when no context joined); runs only with the transaction of the live executor generation; executed with `CancellationToken.None` (the request token never cancels a started commit); bounded by the commit bound of the data source's limits (P1-D.2); a transaction ended behind the executor is refused by Npgsql when the batch is constructed, and one that was replaced (a raw ROLLBACK or COMMIT followed by BEGIN, a session reset) fails the ownership probe; both are reported as an ownership violation (P1-D.1 evidence §11 and §12, P1-D.2); a context that would join without the token is refused at the join, and that transaction never reaches the batch; no rollback call after a failed batch except the aborted-transaction refusal | `TenantAbortedTransactionTests`; `TenantCommitCancellationTests` (COMMIT boundary, failing and ambiguous commits); `TenantOutcomeTests`; `TenantTimeoutPolicyTests`; `TenantOwnershipTests` |
| RS-22 | New (P1-D) | BuildingBlocks / persistence | `DocRelay.BuildingBlocks.Infrastructure.Persistence.TenantUnitOfWork.VerifiedCommitAsync` | `new Npgsql.NpgsqlBatchCommand` | 2 | The probe, then `COMMIT`. The probe is `SELECT 1 / (current_setting('app.transaction_owner', true) IS NOT DISTINCT FROM $1)::int` when the transaction stored its ownership token (P1-D.2); `SELECT 1` only for a transaction no context joined | Statements of RS-21 | As RS-21 | Constant SQL | As RS-21 |
| RS-23 | New (P1-D.1) | BuildingBlocks / control plane | `DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction.VerifiedCommitAsync` | `new Npgsql.NpgsqlBatch` | 1 | The control-plane commit: one pipelined batch of RS-24's two statements on the executor's own transaction | Npgsql's commit reports success when PostgreSQL silently rolls an aborted transaction back; the command guard sees only EF commands, not a reader failing mid-stream or a raw command. A probe pipelined before COMMIT fails with 25P02 on an aborted transaction and PostgreSQL skips the COMMIT, in the same single round trip as before (ADR-015 A4.6) | None beyond the connection (the ownership probe, `COMMIT`) | Constant SQL; the ownership token is the probe's only bind parameter; a transaction without a token (rollback-only) never commits; only on the executor's active transaction; executed with `CancellationToken.None` (the request token never cancels a started commit); bounded by the commit bound of the data source's limits (P1-D.2); a transaction ended behind the executor is refused by Npgsql when the batch is constructed, and one that was replaced (a raw ROLLBACK or COMMIT followed by BEGIN, a session reset) fails the ownership probe; both are reported as an ownership violation (P1-D.1 evidence §11 and §12, P1-D.2); no rollback call after a failed batch except the aborted-transaction refusal; batch disposal protected | `ControlPlaneVerifiedCommitTests` (aborted transactions refused, COMMIT boundary: cancellation, server failure, connection loss); `ControlPlaneFaultTests`; `ControlPlaneOutcomeTests`; `ControlPlaneTimeoutPolicyTests`; `ControlPlaneOwnershipTests` |
| RS-24 | New (P1-D.1) | BuildingBlocks / control plane | `DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction.VerifiedCommitAsync` | `new Npgsql.NpgsqlBatchCommand` | 2 | The probe, then `COMMIT`. The probe is `SELECT 1 / (current_setting('app.transaction_owner', true) IS NOT DISTINCT FROM $1)::int` with the ownership token as its bind parameter (P1-D.2); every control-plane transaction that may commit stored one | Statements of RS-23 | As RS-23 | Constant SQL | As RS-23 |
| RS-25 | New (P1-C) | BuildingBlocks / persistence | `DocRelay.BuildingBlocks.Infrastructure.Persistence.RoleVerifyingDataSource.CreateCheck` | `new Npgsql.NpgsqlCommand` | 1 | Role verification when a physical connection is opened, for the runtime, control-plane and scheduler data sources (catalog query) | Fail-closed check of the role's identity and attributes; catalog SQL with no EF equivalent. One shared mechanism since P1-C (it replaces RS-05, RS-06 and RS-09) | SELECT on `pg_catalog` (PUBLIC) | Fail closed (ADR-013, ADR-015, ADR-016): refuses a foreign or switched role, superuser, BYPASSRLS, memberships, ownership and preset scope settings. The statement is one of the three reviewed `RoleCheckSql` constants, never composed; the role name is a bind parameter. Only the three role-specific factories reach it (`Only_the_role_verifying_builder_creates_data_sources_and_only_the_three_factories_use_it`). Since P1-D.2 it runs under the forced limits of its data source (command timeout, statement limit); a check that exceeds them fails and the connection is refused | `RoleVerificationTests`; `RoleVerifiedDataSourceTests`; `DatabaseRoleTests`; `RoleDriftTests`; `IdentityDatabaseSecurityTests`; `DispatchQueueSecurityTests`; `SessionLimitTests` |

## Removed by P1-C

The three copies of the connection role check became one (`RoleVerifyingDataSource`). Their rows are gone, and the
IDs are not reused. Earlier evidence that cites them refers to these call sites:

| Call site before P1-C | Removed row | Now |
|---|---|---|
| `ControlPlaneDataSource.Check` (control-plane role check) | RS-05 | RS-25 |
| `RuntimeDataSource.CreateCheck` (runtime role check) | RS-06 | RS-25 |
| `SchedulerDataSource.Check` (scheduler role check) | RS-09 | RS-25 |

The check statements themselves did not change: each role keeps its own `RoleCheckSql` constant
(`RoleVerifiedDataSourceTests` pins the texts).

## Removed by the I01-T01 remediation (for review)

These statements at PR head `c708891` are now EF Core, or no longer exist. Proof is in `GeneratedSqlTests`, which runs
as `docrelay_control`.

| Before (c708891) | After |
|---|---|
| `IdentityUserStore.CreateAsync`: raw INSERT into `identity.users` (13 columns) | EF `Add` + `SaveChanges`. The configuration excludes ungranted columns from INSERT and returns nothing; the same 13 columns |
| `IdentityUserStore.UpdateAsync`: activation UPDATE (`IS NOT DISTINCT FROM`) | `AccountStore.ActivateAsync`: EF `ExecuteUpdateAsync`, 5 columns. The null-safe predicate is generated per parameter value (`The_activation_predicate_is_null_safe_on_the_concurrency_stamp`) |
| `IdentityUserStore.UpdateAsync`: stamp-only UPDATE | Removed. There is no stamp-only write path; `UpdateAsync` throws `NotSupportedException` |
| `EmailVerificationTokens.ReadForUpdateAsync` / `ConsumeAsync`: two raw `SELECT value … FOR UPDATE` | One isolated lock query (RS-02) |
| `EmailVerificationTokens.IssueAsync`: `INSERT … ON CONFLICT DO UPDATE` | EF change tracking: INSERT of the 4 columns, or `UPDATE … SET value WHERE … AND value = @original`, under the account lock |
| `EmailVerificationTokens.ConsumeAsync`: compare-and-swap UPDATE | The same EF change-tracking UPDATE (single use: concurrency token on `value`) |
| `OutboundMessageWriter`: raw INSERT (12 columns, `clock_timestamp()` inline) | Mapped `OutboundMessage`, EF INSERT of the same 12 columns. `available_at` is the issuance's database-clock reading (the statement time before, under 1 ms apart, both after the locks) |
| `VerificationClock`: `SELECT clock_timestamp()` | Kept, as RS-03 |

## Removed by P1-F

Two convenience statements became EF Core `ExecuteUpdateAsync` calls (audit M12). Their rows are gone, and the IDs are
not reused. The SQL that EF generates is asserted as the real role (`MessagingGeneratedSqlTests`).

| Call site | Removed row | Now |
|---|---|---|
| `PostgresIdempotencyStore.CompleteAsync` (the idempotency receipt) | RS-13 | `ExecuteUpdateAsync`: sets `resource_id` and `status_code` of the reservation |
| `JobRows.SetAsync` (the job's state under its row lock) | RS-15 | `ExecuteUpdateAsync`: sets `status`, `attempt_fence = GREATEST(…)`, `last_error_code`, `version + 1` |
