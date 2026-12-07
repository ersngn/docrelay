using System.Diagnostics;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D.2 (TC rows and the timeout rows of TB, tenant): the forced time limits as the tenant executor meets them. Real
/// PostgreSQL, the real <c>docrelay_app</c> role, an isolated database, a pool of one. Each test builds its runtime data
/// source with short limits through the internal factory overload; nothing is configured. A held COMMIT uses a test-only
/// deferred trigger that waits on an advisory lock. Durable state is read by the owner connection afterwards.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantTimeoutPolicyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long CommitLock = 636363;
    private const string Role = "docrelay_app";

    private readonly Guid _wa = Guid.CreateVersion7();
    private IsolatedDatabase db = null!;
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantTimeoutPolicyTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
        await _h.AdminExecAsync("""
            CREATE FUNCTION tenancy_probe.timeout_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.name LIKE 'commit-wait%' THEN
                PERFORM pg_advisory_lock(636363);
                PERFORM pg_advisory_unlock(636363);
              END IF;
              RETURN NULL;
            END $$;
            """);
        await _h.AdminExecAsync("""
            CREATE CONSTRAINT TRIGGER timeout_hook AFTER INSERT ON tenancy_probe.parents
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tenancy_probe.timeout_hook();
            """);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private MessagingHarness Harness(EventCapture logs, DataSourceLimits limits, TcpRelay? relay = null)
    {
        var target = new NpgsqlConnectionStringBuilder(db.RuntimeConnectionString);
        relay?.Route(target);
        return MessagingHarness.Create(db, configureApi: s =>
        {
            s.AddLogging(b => b.AddProvider(logs));
            s.Replace(ServiceDescriptor.Singleton(_ => RuntimeDataSource.Create(target.ConnectionString, limits)));
        });
    }

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    private sealed record Run(AsyncServiceScope Scope, ITenantUnitOfWork Executor, ProbeDbContext Probe) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start(MessagingHarness harness)
    {
        var scope = harness.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        return new Run(scope, scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>(), scope.ServiceProvider.GetRequiredService<ProbeDbContext>());
    }

    private Task WriteAsync(ProbeDbContext probe, string name, CancellationToken ct, Guid? id = null) =>
        probe.ExecuteInTenantTransactionAsync(async c =>
        {
            probe.Parents.Add(new ProbeParent { Id = id ?? Guid.CreateVersion7(), WorkspaceId = _wa, Name = name });
            await probe.SaveChangesAsync(c);
        }, ct);

    private static Task<int> ReadIntAsync(ProbeDbContext probe, FormattableString sql, CancellationToken ct) =>
        probe.ExecuteInTenantTransactionAsync(c => probe.Database.SqlQuery<int>(sql).SingleAsync(c), ct);

    private static Task<int> CommitAsync(Run x, Func<CancellationToken, Task> work) => x.Executor.ExecuteAsync(async ct =>
    {
        await work(ct);
        return TransactionOutcome.Commit(1);
    }, Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct); // a hang fails this test by name instead of stalling the run

    private async Task AssertNextScopeCommitsAsync(MessagingHarness harness, string name)
    {
        await using var next = Start(harness);
        Assert.Equal(1, await CommitAsync(next, ct => WriteAsync(next.Probe, name, ct)).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(1L, await Parents(name));
    }

    /// <summary>An uncommitted row of another session with this id: an insert of the same id waits for it (a row lock wait).</summary>
    private async Task<NpgsqlConnection> HoldRowAsync(Guid id)
    {
        var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var begin = new NpgsqlCommand("BEGIN", admin);
        await begin.ExecuteNonQueryAsync(Ct);
        await using var insert = new NpgsqlCommand("INSERT INTO tenancy_probe.parents (id, workspace_id, name) VALUES ($1, $2, 'held-by-another-session')", admin);
        insert.Parameters.Add(new NpgsqlParameter { Value = id });
        insert.Parameters.Add(new NpgsqlParameter { Value = _wa });
        await insert.ExecuteNonQueryAsync(Ct);
        return admin; // disposing it rolls the row back
    }

    private Task<Task<int>> HoldCommitAsync(Func<Task<int>> operation, Func<Task<int>, NpgsqlConnection, Task> whileHeld) =>
        CommitHold.RunAsync(db.AdminConnectionString, CommitLock, Role, operation, whileHeld, Ct);

    // ---- TC-03 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_statement_waiting_on_a_row_lock_is_ended_by_the_statement_limit_and_the_session_survives()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(statement: 1));
        await using var x = Start(h);
        var id = Guid.CreateVersion7();
        await using var held = await HoldRowAsync(id);
        Exception? blocked = null;
        var watch = Stopwatch.StartNew();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "before-blocked", ct);
            blocked = await Record.ExceptionAsync(() => WriteAsync(x.Probe, "blocked", ct, id)); // swallowed by the work
        }));

        Assert.Equal(PostgresErrorCodes.QueryCanceled, ExceptionChain.Find<PostgresException>(blocked)?.SqlState); // the server ended it
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"the statement limit did not end the wait: {watch.Elapsed}");
        Assert.Contains("rolled this transaction back", refused.Message, StringComparison.Ordinal);
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "AbortedRefusal", LogLevel.Warning);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Equal("confirmed", logged.Fields["Rollback"]);
        Assert.Equal(0L, await Parents("before-blocked"));
        Assert.Equal(3, await x.Executor.ExecuteAsync(_ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct)); // the same scope
        await AssertNextScopeCommitsAsync(h, "after-statement-limit"); // the same pooled connection, while the row is still held
    }

    // ---- TC-04 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_statement_limit_does_not_act_on_the_commit_step()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(statement: 1));
        await using var x = Start(h);
        var watch = Stopwatch.StartNew();

        var running = await HoldCommitAsync(() => CommitAsync(x, ct => WriteAsync(x.Probe, "commit-wait-beyond-statement-limit", ct)), async (operation, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), Ct); // three times the statement limit, inside COMMIT
            Assert.False(operation.IsCompleted, "the commit ended while it was held: the statement limit acted on it");
        });

        Assert.Equal(1, await running.WaitAsync(TimeSpan.FromSeconds(30), Ct)); // committed when released
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(3));
        Assert.Equal(1L, await Parents("commit-wait-beyond-statement-limit"));
        Assert.Empty(logs.Of(EventCapture.TenantOutcome));
    }

    // ---- TC-05 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_transaction_parked_by_the_work_is_ended_by_the_idle_limit()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(idle: 1));
        await using var x = Start(h);

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "parked", ct);
            var pid = await ReadIntAsync(x.Probe, $"SELECT pg_backend_pid() AS \"Value\"", ct);
            await Task.Delay(TimeSpan.FromSeconds(3), ct); // the work parks inside the transaction
            // The server ended the session: its locks and snapshot are released for other sessions.
            Assert.Equal(0L, await _h.AdminScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE pid = $1", pid));
            await WriteAsync(x.Probe, "never", ct); // the next command fails
        }));

        Assert.NotNull(ExceptionChain.Find<NpgsqlException>(error));
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "ConnectionLossBeforeCommit", LogLevel.Warning);
        Assert.Equal("lost", logged.Fields["Session"]);
        Assert.Equal(0L, await Parents("parked"));
        await AssertNextScopeCommitsAsync(h, "after-idle-limit");
    }

    // ---- TC-06 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_transaction_that_exceeds_the_transaction_limit_during_the_work_is_ended_before_the_commit()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(transaction: 2));
        await using var x = Start(h);
        var watch = Stopwatch.StartNew();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "too-long", ct);
            await x.Probe.ExecuteInTenantTransactionAsync(c => x.Probe.Database.ExecuteSqlAsync($"SELECT pg_sleep(10)", c), ct);
        }));

        Assert.NotNull(ExceptionChain.Find<NpgsqlException>(error));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(9), $"the transaction limit did not end the transaction: {watch.Elapsed}");
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "ConnectionLossBeforeCommit", LogLevel.Warning);
        Assert.Equal("before commit", logged.Fields["Phase"]);
        Assert.Equal(0L, await Parents("too-long"));
        await AssertNextScopeCommitsAsync(h, "after-transaction-limit");
    }

    // ---- TB-07 and TC-09 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_commit_held_beyond_the_commit_bound_is_cancelled_by_the_provider_and_reported_as_not_committed()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(commit: 1)); // the command timeout stays at 20 s: only the commit bound is short
        await using var x = Start(h);
        var watch = Stopwatch.StartNew();

        var running = await HoldCommitAsync(() => CommitAsync(x, ct => WriteAsync(x.Probe, "commit-wait-bound", ct)),
            (operation, _) => CommitHold.UntilEndedAsync(operation, TimeSpan.FromSeconds(15), Ct)); // it ends while still held

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.IsType<TimeoutException>(Assert.IsType<NpgsqlException>(error).InnerException); // the provider's timeout failure
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"the commit batch did not use the commit bound: {watch.Elapsed}");
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "ServerRejectedCommit", LogLevel.Information);
        Assert.Equal("NpgsqlException", logged.Fields["ErrorType"]);
        Assert.Equal("open", logged.Fields["Session"]); // the server answered the provider's cancel
        Assert.Empty(logs.Of(EventCapture.TenantCleanup));
        Assert.Equal(0L, await Parents("commit-wait-bound"));
        Assert.Equal(3, await x.Executor.ExecuteAsync(_ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
        await AssertNextScopeCommitsAsync(h, "after-commit-bound");
    }

    // ---- TB-08 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_answer_withheld_beyond_the_commit_bound_after_an_applied_commit_is_ambiguous()
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(commit: 1, cancellation: 1), relay);
        await using var x = Start(h);

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "applied-answer-withheld", ct);
            relay.WithholdServerToClient(); // the COMMIT reaches the server; its answer never reaches the client
        }).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.IsType<TimeoutException>(Assert.IsType<NpgsqlException>(error).InnerException); // the same exception as a cancelled commit
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("lost", logged.Fields["Session"]); // only the session state tells the two apart
        Assert.Equal(1L, await Parents("applied-answer-withheld")); // committed, although the caller saw a timeout
        await AssertNextScopeCommitsAsync(h, "after-withheld-answer");
    }

    // ---- TB-16 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_transaction_limit_firing_during_the_commit_is_ambiguous()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(transaction: 2));
        await using var x = Start(h);

        var running = await HoldCommitAsync(() => CommitAsync(x, ct => WriteAsync(x.Probe, "commit-wait-transaction-limit", ct)),
            (operation, _) => CommitHold.UntilEndedAsync(operation, TimeSpan.FromSeconds(15), Ct));

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.IsAssignableFrom<NpgsqlException>(error);
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal(0L, await Parents("commit-wait-transaction-limit")); // read afterwards: in this shape nothing was committed
        await AssertNextScopeCommitsAsync(h, "after-transaction-limit-at-commit");
    }

    // ---- TC-10 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_saturated_pool_fails_the_next_transaction_after_the_pool_wait_before_anything_begins()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(connect: 1));
        await using var first = Start(h);
        await using var second = Start(h);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = CommitAsync(first, async ct =>
        {
            await WriteAsync(first.Probe, "holds-the-only-connection", ct);
            parked.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        });
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var watch = Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => CommitAsync(second, ct => WriteAsync(second.Probe, "never-began", ct)));

        Assert.NotNull(ExceptionChain.Find<NpgsqlException>(error));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"the pool wait was not bounded: {watch.Elapsed}");
        Assert.Empty(logs.Of(EventCapture.TenantOutcome)); // nothing began, so there is no transaction outcome
        release.SetResult();
        Assert.Equal(1, await holder.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(0L, await Parents("never-began"));
        Assert.Equal(1, await CommitAsync(second, ct => WriteAsync(second.Probe, "after-the-slot-freed", ct))); // the slot is free again
        Assert.Equal(1L, await Parents("after-the-slot-freed"));
    }

    // ---- TC-07 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_abandoned_command_blocked_on_a_lock_is_ended_by_the_statement_limit_and_its_pool_slot_returns()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(statement: 5)); // long enough to decide the outcome while it still waits
        await using var x = Start(h);
        var id = Guid.CreateVersion7();
        await using var held = await HoldRowAsync(id); // held until the end of the test
        Task<int>? child = null;

        var refused = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "owner-before-blocked-child", ct);
            child = Task.Run(() => x.Probe.Database.ExecuteSqlAsync(
                $"INSERT INTO tenancy_probe.parents (id, workspace_id, name) VALUES ({id}, {_wa}, 'child-blocked')", CancellationToken.None));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (await _h.AdminScalarAsync(
                "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND pid <> pg_backend_pid() AND position('child-blocked' in query) > 0") == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "the child's command never waited on the lock");
                await Task.Delay(20, ct);
            }

            return TransactionOutcome.Commit(1);
        }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.Contains("rollback is pending", Assert.IsType<InvalidOperationException>(refused).Message, StringComparison.Ordinal);
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "AbortedRefusal", LogLevel.Warning);
        Assert.Equal("pending", logged.Fields["Rollback"]);
        Assert.Single(logs.Of(EventCapture.TenantAbandoned));
        // The statement limit ends the blocked command, although the row is still held; its connection is then released.
        var ended = await Record.ExceptionAsync(() => child!.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.Equal(PostgresErrorCodes.QueryCanceled, ExceptionChain.Find<PostgresException>(ended)?.SqlState);
        await AssertNextScopeCommitsAsync(h, "after-abandoned-blocked-command"); // the pool of one serves the next scope
        Assert.Equal(0L, await Parents("owner-before-blocked-child"));
        Assert.Equal(0L, await Parents("child-blocked"));
    }

    // ---- TC-14 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_session_level_change_of_a_limit_by_the_work_does_not_reach_the_next_user_of_the_connection()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(statement: 7));
        var first = 0;
        await using (var x = Start(h))
        {
            Assert.Equal(1, await CommitAsync(x, async ct =>
            {
                first = await ReadIntAsync(x.Probe, $"SELECT pg_backend_pid() AS \"Value\"", ct);
#pragma warning disable EF1002 // constant test statement
                await x.Probe.ExecuteInTenantTransactionAsync(c => x.Probe.Database.ExecuteSqlRawAsync("SET statement_timeout = 0", c), ct);
#pragma warning restore EF1002
                Assert.Equal(0, await ReadIntAsync(x.Probe, $"SELECT setting::int AS \"Value\" FROM pg_settings WHERE name = 'statement_timeout'", ct));
                await WriteAsync(x.Probe, "changed-the-limit", ct);
            }));
        }

        Assert.Equal(1L, await Parents("changed-the-limit"));
        Assert.Empty(logs.Of(EventCapture.TenantOutcome));
        await using var next = Start(h);
        var (pid, limit) = await next.Executor.ExecuteAsync(async ct => TransactionOutcome.Rollback((
            await ReadIntAsync(next.Probe, $"SELECT pg_backend_pid() AS \"Value\"", ct),
            await ReadIntAsync(next.Probe, $"SELECT setting::int AS \"Value\" FROM pg_settings WHERE name = 'statement_timeout'", ct))), Ct);
        Assert.Equal(first, pid); // the same backend, reused from the pool of one
        Assert.Equal(7000, limit); // the forced session default is back
    }
}
