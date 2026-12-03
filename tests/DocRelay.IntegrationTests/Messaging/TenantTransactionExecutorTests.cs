using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D: the single tenant transaction executor (<see cref="TenantUnitOfWork"/>) on real PostgreSQL with the real
/// runtime role: explicit outcomes, joined work, ownership and nesting, concurrency, enlistment safety, the savepoint
/// policy, and isolation of pooled connections after every kind of failure.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantTransactionExecutorTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly Guid _wb = Guid.CreateVersion7();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantTransactionExecutorTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
        await _h.SeedWorkspaceAsync(_wb);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    private static AsyncServiceScope Scope(MessagingHarness h, Guid workspace)
    {
        var scope = h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace);
        return scope;
    }

    private static Task WriteAsync(ProbeDbContext probe, Guid workspace, string name, CancellationToken ct) =>
        probe.ExecuteInTenantTransactionAsync(async c =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = workspace, Name = name });
            await probe.SaveChangesAsync(c);
        }, ct);

    private static Task<string> BackendAsync(TenantDbContext context, CancellationToken ct) =>
        context.ExecuteInTenantTransactionAsync(c => context.Database
            .SqlQuery<string>($"SELECT pg_backend_pid()::text || ':' || txid_current()::text || ':' || current_setting('app.workspace_id', true) AS \"Value\"")
            .SingleAsync(c), ct);

    // ---------- explicit outcomes and joined work ----------

    [Fact]
    public async Task A_commit_outcome_commits_joined_writes_and_returns_the_value()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var value = await uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, _wa, "outcome-commit", ct);
            return TransactionOutcome.Commit(7);
        }, Ct);

        Assert.Equal(7, value);
        Assert.Equal(1L, await Parents("outcome-commit"));
        Assert.False(uow.IsActive);
    }

    [Fact]
    public async Task An_explicit_rollback_outcome_returns_its_value_and_persists_nothing()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var value = await uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, _wa, "outcome-rollback", ct);
            return TransactionOutcome.Rollback("declined");
        }, Ct);

        Assert.Equal("declined", value);
        Assert.Equal(0L, await Parents("outcome-rollback"));
    }

    [Fact]
    public async Task Joined_work_never_commits_on_its_own_and_an_exception_rolls_everything_back()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => uow.ExecuteAsync<int>(async ct =>
        {
            await WriteAsync(probe, _wa, "joined-1", ct);
            await WriteAsync(probe, _wa, "joined-2", ct); // second join of the same context
            await messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
            Assert.Equal(0L, await Parents("joined-1")); // nothing is visible outside before the owner commits
            throw new TimeZoneNotFoundException("original");
        }, Ct));

        Assert.Equal(0L, await Parents("joined-1"));
        Assert.Equal(0L, await Parents("joined-2"));
    }

    [Fact]
    public async Task Repeated_enlistment_is_idempotent_and_every_context_shares_one_scoped_transaction()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        var (first, again, other) = await uow.ExecuteAsync(async ct => TransactionOutcome.Rollback(
            (await BackendAsync(probe, ct), await BackendAsync(probe, ct), await BackendAsync(messaging, ct))), Ct);

        Assert.Equal(first, again);
        Assert.Equal(first, other);
        Assert.EndsWith(":" + _wa, first, StringComparison.Ordinal);
    }

    /// <summary>The standalone extension's contract is unchanged: it commits whenever its work returns, whatever value it
    /// returns (it has no outcome), and an exception rolls back and is rethrown.</summary>
    [Fact]
    public async Task The_standalone_extension_keeps_its_return_value_semantics()
    {
        await using (var scope = Scope(_h, _wa))
        {
            var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
            var returned = await probe.ExecuteInTenantTransactionAsync<Result<int>>(ct =>
            {
                probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "standalone-failed-result" });
                return Task.FromResult<Result<int>>(new Error(ErrorCodes.StateConflict)); // the extension flushes, then commits
            }, Ct);

            Assert.False(returned.IsSuccess);
        }

        Assert.Equal(1L, await Parents("standalone-failed-result"));

        await using (var scope = Scope(_h, _wa))
        {
            var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
            await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => probe.ExecuteInTenantTransactionAsync<int>(async ct =>
            {
                probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "standalone-throws" });
                await probe.SaveChangesAsync(ct);
                throw new TimeZoneNotFoundException("original");
            }, Ct));
        }

        Assert.Equal(0L, await Parents("standalone-throws"));
    }

    /// <summary>
    /// P1-D review §4: after every completed executor transaction (commit, rollback outcome, exception, refused commit)
    /// the enlisted contexts track nothing. Returned objects keep their values; a later transaction on the same context
    /// starts from the database, not from stale tracked state.
    /// </summary>
    [Fact]
    public async Task Change_trackers_are_cleared_after_every_completed_transaction_and_returned_objects_are_kept()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var committed = await uow.ExecuteAsync(async ct =>
        {
            var parent = new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "tracked-commit" };
            await probe.ExecuteInTenantTransactionAsync(c =>
            {
                probe.Parents.Add(parent);
                return Task.CompletedTask;
            }, ct);
            return TransactionOutcome.Commit(parent);
        }, Ct);
        Assert.Empty(probe.ChangeTracker.Entries());
        Assert.Equal(EntityState.Detached, probe.Entry(committed).State);
        Assert.Equal("tracked-commit", committed.Name); // the returned object is intact

        // Changed behind the context's back (immediate SQL, like ExecuteUpdate or a trigger): a later transaction sees the
        // database value, not the stale tracked one.
        await _h.AdminScalarAsync("WITH u AS (UPDATE tenancy_probe.parents SET name = 'renamed' WHERE id = $1 RETURNING 1) SELECT count(*) FROM u", committed.Id);
        var reread = await uow.ExecuteAsync(async ct => TransactionOutcome.Rollback(
            await probe.ExecuteInTenantTransactionAsync(c => probe.Parents.SingleAsync(p => p.Id == committed.Id, c), ct)), Ct);
        Assert.Equal("renamed", reread.Name);
        Assert.Empty(probe.ChangeTracker.Entries());

        await uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, _wa, "tracked-rollback", ct);
            return TransactionOutcome.Rollback(0);
        }, Ct);
        Assert.Empty(probe.ChangeTracker.Entries());

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => uow.ExecuteAsync<int>(async ct =>
        {
            await WriteAsync(probe, _wa, "tracked-exception", ct);
            throw new TimeZoneNotFoundException();
        }, Ct));
        Assert.Empty(probe.ChangeTracker.Entries());
    }

    /// <summary>Joined work never ends the executor's transaction through EF (P1-D review): commit and rollback via the
    /// context are refused, and the transaction cannot commit afterwards.</summary>
    [Fact]
    public async Task Joined_work_cannot_commit_or_roll_back_the_executors_transaction_through_ef()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        foreach (var end in new Func<CancellationToken, Task>[] { probe.Database.CommitTransactionAsync, probe.Database.RollbackTransactionAsync })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
            {
                await WriteAsync(probe, _wa, "ef-ended", ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => end(ct));
                return TransactionOutcome.Commit(0);
            }, Ct));
        }

        Assert.Equal(0L, await Parents("ef-ended"));
    }

    /// <summary>
    /// P1-D review: the scope marker lives as long as Npgsql's reused provider transaction object (the physical
    /// connection), so it must not keep a request's contexts alive. After the scope is disposed, the context is collected
    /// although the pooled connection (and its transaction object) lives on.
    /// </summary>
    [Fact]
    public async Task A_finished_request_leaves_no_context_reachable_from_the_pooled_connection()
    {
        await using var single = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1);
        var context = await RunAndForgetAsync(single);

        for (var i = 0; i < 5 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(50, Ct);
        }

        Assert.False(context.IsAlive);
        await using var again = Scope(single, _wa); // the pooled connection is still in use afterwards
        Assert.Equal(0, await again.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
            TransactionOutcome.Rollback(await again.ServiceProvider.GetRequiredService<ProbeDbContext>().ExecuteInTenantTransactionAsync(_ => Task.FromResult(0), ct)), Ct));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task<WeakReference> RunAndForgetAsync(MessagingHarness single)
    {
        await using var scope = Scope(single, _wa);
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        await scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
        {
            await probe.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
            return TransactionOutcome.Rollback(0);
        }, Ct);
        return new WeakReference(probe);
    }

    // ---------- ownership, nesting, concurrency ----------

    [Fact]
    public async Task Independent_nesting_is_rejected()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        await uow.ExecuteAsync(async ct =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(_ => Task.FromResult(TransactionOutcome.Commit(0)), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => probe.Database.BeginTransactionAsync(ct));
            return TransactionOutcome.Rollback(0);
        }, Ct);

        // A standalone transaction is exclusive: a nested standalone call (any context) is rejected (F02).
        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            var nested = await Assert.ThrowsAsync<InvalidOperationException>(() => messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct));
            Assert.Contains("must not be nested", nested.Message, StringComparison.Ordinal);
            throw new InvalidOperationException("stop");
        }, Ct));
    }

    /// <summary>A nested tenant transaction inside a standalone one is rejected; if the work swallows that and returns, the
    /// work it meant to do silently did not happen, so nothing commits (P1-D targeted review, minor 2).</summary>
    [Fact]
    public async Task A_swallowed_nested_call_inside_a_standalone_transaction_disqualifies_it()
    {
        await using var scope = Scope(_h, _wa);
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "standalone-outer" });
            await probe.SaveChangesAsync(ct);
            Assert.IsType<InvalidOperationException>(await Record.ExceptionAsync(() => messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct)));
        }, Ct));

        Assert.Equal(0L, await Parents("standalone-outer"));
    }

    [Fact]
    public async Task Concurrent_ownership_and_joins_from_another_flow_are_rejected()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A flow that existed before the transaction began does not carry its ownership.
        var foreign = Task.Run(async () =>
        {
            await started.Task;
            return await Record.ExceptionAsync(() => WriteAsync(probe, _wa, "foreign-flow", Ct));
        }, Ct);

        var owner = uow.ExecuteAsync(async ct =>
        {
            started.SetResult();
            await release.Task;
            return TransactionOutcome.Commit(1);
        }, Ct);

        var foreignError = await foreign;
        var second = await Record.ExceptionAsync(() => uow.ExecuteAsync(_ => Task.FromResult(TransactionOutcome.Commit(2)), Ct));
        release.SetResult();
        Assert.Equal(1, await owner);

        Assert.IsType<InvalidOperationException>(foreignError);
        Assert.IsType<InvalidOperationException>(second);
        Assert.Equal(0L, await Parents("foreign-flow"));
    }

    [Fact]
    public async Task No_transaction_opens_without_a_verified_scope()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var called = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(_ =>
        {
            called = true;
            return Task.FromResult(TransactionOutcome.Commit(0));
        }, Ct));

        Assert.Contains("verified workspace scope", error.Message, StringComparison.Ordinal);
        Assert.False(called);
        Assert.False(uow.IsActive);
    }

    // ---------- savepoint policy ----------

    [Fact]
    public async Task Enlisted_contexts_run_without_automatic_savepoints_and_get_their_setting_back()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        Assert.True(probe.Database.AutoSavepointsEnabled);

        var during = await uow.ExecuteAsync(async ct =>
        {
            await probe.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
            return TransactionOutcome.Rollback(probe.Database.AutoSavepointsEnabled);
        }, Ct);

        Assert.False(during);
        Assert.True(probe.Database.AutoSavepointsEnabled); // not changed globally or permanently
    }

    /// <summary>Real PostgreSQL behaviour of the selected policy: a failed SaveChanges aborts the whole transaction (no
    /// savepoint recovery), and the executor then refuses to commit.</summary>
    [Fact]
    public async Task A_failed_SaveChanges_aborts_the_whole_transaction_instead_of_recovering_to_a_savepoint()
    {
        await using var scope = Scope(_h, _wa);
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var id = Guid.CreateVersion7();
        PostgresException? next = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(new ProbeParent { Id = id, WorkspaceId = _wa, Name = "savepoint-first" });
            await probe.SaveChangesAsync(ct);
            probe.ChangeTracker.Clear();
            probe.Parents.Add(new ProbeParent { Id = id, WorkspaceId = _wa, Name = "savepoint-duplicate" });
            await Assert.ThrowsAsync<DbUpdateException>(() => probe.SaveChangesAsync(ct));
            probe.ChangeTracker.Clear();
            next = await Assert.ThrowsAsync<PostgresException>(() => probe.Database.ExecuteSqlAsync($"SELECT 1", ct));
        }, Ct));

        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, next!.SqlState);
        Assert.Equal(0L, await Parents("savepoint-first"));
    }

    // ---------- enlistment ----------

    [Fact]
    public async Task A_context_with_its_own_transaction_cannot_join_and_the_transaction_cannot_commit()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        await using var own = await probe.Database.BeginTransactionAsync(Ct); // started before the executor

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WriteAsync(probe, _wa, "own-transaction", ct));
            return TransactionOutcome.Commit(0); // a failed enlistment disqualifies the transaction
        }, Ct));

        Assert.Same(own, probe.Database.CurrentTransaction); // the context's own transaction was left alone
        await own.RollbackAsync(Ct);
        Assert.Equal(0L, await Parents("own-transaction"));
    }

    [Fact]
    public async Task Cancellation_during_enlistment_fails_the_transaction()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, _wa, "enlist-cancelled", ct);
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, cancelled.Token));
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(0L, await Parents("enlist-cancelled"));
    }

    [Fact]
    public async Task A_scope_initialization_failure_while_a_context_joins_fails_the_transaction()
    {
        await using var scope = Scope(_h, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        await Assert.ThrowsAnyAsync<Exception>(() => uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, _wa, "scope-init-failed", ct);
            var pid = await probe.ExecuteInTenantTransactionAsync(c => probe.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(c), ct);
            await _h.AdminScalarAsync("SELECT count(*) FROM (SELECT pg_terminate_backend($1)) t", pid);
            await Assert.ThrowsAnyAsync<Exception>(() => messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct)); // set_config fails
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(0L, await Parents("scope-init-failed"));
        Assert.False(uow.IsActive);
    }

    // ---------- isolation of pooled connections ----------

    /// <summary>
    /// With one physical connection, after every kind of ended tenant transaction (rollback outcome, exception,
    /// cancellation before the commit, refused commit, failed enlistment) the next user of the pooled connection finds no
    /// tenant setting, and the next tenant sees only its own rows. Npgsql's pool reset is part of this path; that the
    /// setting is transaction-local without any reset is proven separately
    /// (<c>ConnectionPoolReuseTests.Interceptor_setting_is_transaction_local_on_a_connection_held_open</c>).
    /// </summary>
    [Fact]
    public async Task The_pooled_connection_carries_nothing_to_the_next_tenant_after_any_failure()
    {
        await using var single = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1);
        await using (var seed = Scope(single, _wa))
        {
            await seed.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
            {
                await WriteAsync(seed.ServiceProvider.GetRequiredService<ProbeDbContext>(), _wa, "visible-to-a-only", ct);
                return TransactionOutcome.Commit(0);
            }, Ct);
        }

        var scenarios = new Func<ITenantUnitOfWork, ProbeDbContext, MessagingDbContext, Task>[]
        {
            (uow, probe, _) => uow.ExecuteAsync(async ct => { await WriteAsync(probe, _wa, "pool-x", ct); return TransactionOutcome.Rollback(0); }, Ct),
            (uow, probe, _) => Record.ExceptionAsync(() => uow.ExecuteAsync<int>(async ct => { await WriteAsync(probe, _wa, "pool-x", ct); throw new TimeZoneNotFoundException(); }, Ct)).AsTask(),
            async (uow, probe, _) =>
            {
                using var cancel = new CancellationTokenSource();
                await Record.ExceptionAsync(() => uow.ExecuteAsync(async ct => { await WriteAsync(probe, _wa, "pool-x", ct); await cancel.CancelAsync(); return TransactionOutcome.Commit(0); }, cancel.Token));
            },
            (uow, probe, _) => Record.ExceptionAsync(() => uow.ExecuteAsync(async ct =>
            {
                await probe.ExecuteInTenantTransactionAsync(async c => { try { await probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", c); } catch (PostgresException) { } }, ct);
                return TransactionOutcome.Commit(0);
            }, Ct)).AsTask(),
            (uow, probe, messaging) => Record.ExceptionAsync(() => uow.ExecuteAsync(async ct =>
            {
                await WriteAsync(probe, _wa, "pool-x", ct);
                using var cancelled = new CancellationTokenSource();
                await cancelled.CancelAsync();
                await Record.ExceptionAsync(() => messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, cancelled.Token));
                return TransactionOutcome.Commit(0);
            }, Ct)).AsTask(),
        };

        foreach (var scenario in scenarios)
        {
            await using (var a = Scope(single, _wa))
            {
                await scenario(a.ServiceProvider.GetRequiredService<ITenantUnitOfWork>(), a.ServiceProvider.GetRequiredService<ProbeDbContext>(),
                    a.ServiceProvider.GetRequiredService<MessagingDbContext>());
            }

            var raw = single.Api.GetRequiredService<RuntimeDataSource>().DataSource;
            await using (var reused = await raw.OpenConnectionAsync(Ct)) // the single physical connection, before any scope
            await using (var read = new NpgsqlCommand("SELECT coalesce(current_setting('app.workspace_id', true), '')", reused))
            {
                Assert.Equal("", (string)(await read.ExecuteScalarAsync(Ct))!);
            }

            await using var b = Scope(single, _wb);
            var probeB = b.ServiceProvider.GetRequiredService<ProbeDbContext>();
            var (setting, visible) = await b.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
                TransactionOutcome.Rollback(await probeB.ExecuteInTenantTransactionAsync(async c => (
                    (await probeB.Database.SqlQuery<string>($"SELECT current_setting('app.workspace_id', true) AS \"Value\"").ToListAsync(c)).Single(),
                    await probeB.Parents.CountAsync(c)), ct)), Ct);

            Assert.Equal(_wb.ToString(), setting);
            Assert.Equal(0, visible); // A's rows stay invisible under B (RLS + filter)
        }

        Assert.Equal(0L, await Parents("pool-x"));
    }

    /// <summary>
    /// Npgsql reuses one transaction object per physical connection, so an object alone never identifies a transaction:
    /// a later transaction on the same connection gets the same object. The executor binds scope and failure state to its
    /// own generation instead, so nothing from the first transaction authorizes or poisons the second.
    /// </summary>
    [Fact]
    public async Task A_reused_provider_transaction_object_never_carries_scope_or_failure_into_the_next_transaction()
    {
        await using var single = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1);
        await using var scope = Scope(single, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        System.Data.Common.DbTransaction? first = null;
        await Record.ExceptionAsync(() => uow.ExecuteAsync(async ct =>
        {
            await messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
            first = messaging.Database.CurrentTransaction!.GetDbTransaction();
            await probe.ExecuteInTenantTransactionAsync(async c => { try { await probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", c); } catch (PostgresException) { } }, ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        // messaging was reset after the first transaction: outside any transaction its commands fail closed (the stale
        // marker itself is covered by An_ended_generations_scope_marker_never_authorizes_…).
        await Assert.ThrowsAsync<InvalidOperationException>(() => messaging.Jobs.CountAsync(Ct));

        var second = await uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, _wa, "after-reuse", ct);
            return TransactionOutcome.Commit(probe.Database.CurrentTransaction!.GetDbTransaction());
        }, Ct);

        Assert.Same(first, second); // the provider object was reused …
        Assert.Equal(1L, await Parents("after-reuse")); // … but the earlier failure did not leak into this transaction
    }

    /// <summary>
    /// An old scope marker never authorizes a new transaction. With one physical connection the second transaction gets
    /// the same provider object; a context enlisted only in the first one still holds that object's marker in its own
    /// interceptor. A command bound to the object is refused, because the marker's generation has ended.
    /// </summary>
    [Fact]
    public async Task An_ended_generations_scope_marker_never_authorizes_the_next_transaction_on_a_reused_object()
    {
        await using var single = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1);
        await using var scope = Scope(single, _wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var probeInterceptor = probe.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>()
            .FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()!.Interceptors!
            .OfType<TenantScopeInterceptor>().Single();

        var first = await uow.ExecuteAsync(async ct =>
        {
            await probe.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct); // marks the object for probe's interceptor
            return TransactionOutcome.Rollback(probe.Database.CurrentTransaction!.GetDbTransaction());
        }, Ct);

        await uow.ExecuteAsync(async ct =>
        {
            await messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct); // probe does not join
            var reused = messaging.Database.CurrentTransaction!.GetDbTransaction();
            Assert.Same(first, reused);
            using var command = new NpgsqlCommand("SELECT 1") { Transaction = (NpgsqlTransaction)reused };
            Assert.Throws<InvalidOperationException>(() => probeInterceptor.ReaderExecuting(command, null!, default));
            return TransactionOutcome.Rollback(0);
        }, Ct);
    }
}
