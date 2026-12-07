using System.Diagnostics;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// P1-D.2 (TC rows and the timeout rows of TB, control plane): the forced time limits as the control-plane executor
/// meets them. Real PostgreSQL, the real <c>docrelay_control</c> role, an isolated database, the production Identity
/// composition, a pool of one. Each test builds its control data source with short limits through the internal factory
/// overload; nothing is configured. A held COMMIT uses a test-only deferred trigger that waits on an advisory lock.
/// </summary>
public sealed class ControlPlaneTimeoutPolicyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long CommitLock = 646464;
    private const string Role = "docrelay_control";

    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;
    private Guid _account;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ControlPlaneTimeoutPolicyTests));
        _h = IdentityHarness.Create(db);
        Assert.True((await _h.RegisterAsync("owner@example.test")).IsSuccess);
        _account = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
        await Admin.ExecAsync(db, """
            CREATE FUNCTION identity.test_timeout_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.concurrency_stamp LIKE 'commit-wait%' THEN
                PERFORM pg_advisory_lock(646464);
                PERFORM pg_advisory_unlock(646464);
              END IF;
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER test_timeout_hook AFTER UPDATE ON identity.users
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION identity.test_timeout_hook();
            """);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private IdentityHarness Harness(EventCapture logs, DataSourceLimits limits, TcpRelay? relay = null)
    {
        var target = new NpgsqlConnectionStringBuilder(db.ControlConnectionString);
        relay?.Route(target);
        return IdentityHarness.Create(db, configure: s =>
        {
            s.AddLogging(b => b.AddProvider(logs));
            s.Replace(ServiceDescriptor.Singleton(_ => ControlPlaneDataSource.Create(target.ConnectionString, limits)));
        });
    }

    private Task<string> StampAsync() => Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

    private sealed record Run(AsyncServiceScope Scope, IControlPlaneTransaction Transaction, IdentityModuleDbContext Context) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private static Run Start(IdentityHarness harness)
    {
        var scope = harness.Services.CreateAsyncScope();
        return new Run(scope, scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>(),
            scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>());
    }

    private async Task WriteStampAsync(IdentityModuleDbContext context, string stamp, CancellationToken ct) =>
        Assert.Equal(1, await context.Set<DocRelayUser>().Where(u => u.Id == _account)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, stamp), ct));

    private static async Task<int> ReadIntAsync(IdentityModuleDbContext context, FormattableString sql, CancellationToken ct) =>
        (await context.Database.SqlQuery<int>(sql).ToListAsync(ct)).Single();

    private static Task<int> CommitAsync(Run x, Func<CancellationToken, Task> work) =>
        x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await work(ct);
            return TransactionOutcome.Commit(1);
        }, Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct); // a hang fails this test by name instead of stalling the run

    private async Task AssertNextScopeCommitsAsync(IdentityHarness harness, string stamp)
    {
        await using var next = Start(harness);
        Assert.Equal(1, await CommitAsync(next, ct => WriteStampAsync(next.Context, stamp, ct)).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(stamp, await StampAsync());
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
        var before = await StampAsync();
        await using var holder = new NpgsqlConnection(db.AdminConnectionString);
        await holder.OpenAsync(Ct);
        await using var held = await holder.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM identity.users WHERE id = $1 FOR UPDATE", holder, held))
        {
            lockRow.Parameters.Add(new NpgsqlParameter { Value = _account });
            await lockRow.ExecuteNonQueryAsync(Ct);
        }

        Exception? blocked = null;
        var watch = Stopwatch.StartNew();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            blocked = await Record.ExceptionAsync(() => WriteStampAsync(x.Context, "blocked", ct)); // swallowed by the work
        }));

        Assert.Equal(PostgresErrorCodes.QueryCanceled, ExceptionChain.Find<PostgresException>(blocked)?.SqlState); // the server ended it
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"the statement limit did not end the wait: {watch.Elapsed}");
        Assert.Contains("it cannot commit", refused.Message, StringComparison.Ordinal);
        var logged = logs.SingleOutcome(EventCapture.ControlOutcome, "AbortedRefusal", LogLevel.Warning);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Equal("confirmed", logged.Fields["Rollback"]);
        Assert.Equal(3, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
        await held.RollbackAsync(Ct);
        Assert.Equal(before, await StampAsync());
        await AssertNextScopeCommitsAsync(h, "after-statement-limit");
    }

    // ---- TC-04 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_statement_limit_does_not_act_on_the_commit_step()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(statement: 1));
        await using var x = Start(h);
        var watch = Stopwatch.StartNew();

        var running = await HoldCommitAsync(() => CommitAsync(x, ct => WriteStampAsync(x.Context, "commit-wait-beyond-limit", ct)), async (operation, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), Ct); // three times the statement limit, inside COMMIT
            Assert.False(operation.IsCompleted, "the commit ended while it was held: the statement limit acted on it");
        });

        Assert.Equal(1, await running.WaitAsync(TimeSpan.FromSeconds(30), Ct)); // committed when released
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(3));
        Assert.Equal("commit-wait-beyond-limit", await StampAsync());
        Assert.Empty(logs.Of(EventCapture.ControlOutcome));
    }

    // ---- TC-05 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_transaction_parked_by_the_work_is_ended_by_the_idle_limit_and_releases_its_row_lock()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(idle: 1));
        await using var x = Start(h);
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "parked", ct); // holds the row lock
            await Task.Delay(TimeSpan.FromSeconds(3), ct); // the work parks inside the transaction
            // The server ended the session: another session takes the row lock without waiting.
            await Admin.ExecAsync(db, "SELECT 1 FROM identity.users WHERE id = $1 FOR UPDATE NOWAIT", _account);
            await WriteStampAsync(x.Context, "never", ct); // the next command fails
        }));

        Assert.NotNull(ExceptionChain.Find<NpgsqlException>(error));
        var logged = logs.SingleOutcome(EventCapture.ControlOutcome, "ConnectionLossBeforeCommit", LogLevel.Warning);
        Assert.Equal("lost", logged.Fields["Session"]);
        Assert.Equal(before, await StampAsync());
        await AssertNextScopeCommitsAsync(h, "after-idle-limit");
    }

    // ---- TC-06 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_transaction_that_exceeds_the_transaction_limit_during_the_work_is_ended_before_the_commit()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(transaction: 2));
        await using var x = Start(h);
        var before = await StampAsync();
        var watch = Stopwatch.StartNew();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "too-long", ct);
            await x.Context.Database.ExecuteSqlAsync($"SELECT pg_sleep(10)", ct);
        }));

        Assert.NotNull(ExceptionChain.Find<NpgsqlException>(error));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(9), $"the transaction limit did not end the transaction: {watch.Elapsed}");
        var logged = logs.SingleOutcome(EventCapture.ControlOutcome, "ConnectionLossBeforeCommit", LogLevel.Warning);
        Assert.Equal("before commit", logged.Fields["Phase"]);
        Assert.Equal(before, await StampAsync());
        await AssertNextScopeCommitsAsync(h, "after-transaction-limit");
    }

    // ---- TB-07 and TC-09 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_commit_held_beyond_the_commit_bound_is_cancelled_by_the_provider_and_reported_as_not_committed()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(commit: 1)); // the command timeout stays at 20 s: only the commit bound is short
        await using var x = Start(h);
        var before = await StampAsync();
        var watch = Stopwatch.StartNew();

        var running = await HoldCommitAsync(() => CommitAsync(x, ct => WriteStampAsync(x.Context, "commit-wait-bound", ct)),
            (operation, _) => CommitHold.UntilEndedAsync(operation, TimeSpan.FromSeconds(15), Ct)); // it ends while still held

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.IsType<TimeoutException>(Assert.IsType<NpgsqlException>(error).InnerException); // the provider's timeout failure
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"the commit batch did not use the commit bound: {watch.Elapsed}");
        var logged = logs.SingleOutcome(EventCapture.ControlOutcome, "ServerRejectedCommit", LogLevel.Information);
        Assert.Equal("NpgsqlException", logged.Fields["ErrorType"]);
        Assert.Equal("open", logged.Fields["Session"]); // the server answered the provider's cancel
        Assert.Empty(logs.Of(EventCapture.ControlCleanup));
        Assert.Equal(before, await StampAsync());
        Assert.Equal(3, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
        await AssertNextScopeCommitsAsync(h, "after-commit-bound");
    }

    // ---- TB-08 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_answer_withheld_beyond_the_commit_bound_after_an_applied_commit_is_ambiguous()
    {
        await using var relay = new TcpRelay(db.ControlConnectionString);
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(commit: 1, cancellation: 1), relay);
        await using var x = Start(h);

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "answer-withheld", ct);
            relay.WithholdServerToClient(); // the COMMIT reaches the server; its answer never reaches the client
        }).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.IsType<TimeoutException>(Assert.IsType<NpgsqlException>(error).InnerException); // the same exception as a cancelled commit
        var logged = logs.SingleOutcome(EventCapture.ControlOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("lost", logged.Fields["Session"]); // only the session state tells the two apart
        Assert.Equal("answer-withheld", await StampAsync()); // committed, although the caller saw a timeout
        await AssertNextScopeCommitsAsync(h, "after-withheld-answer");
    }

    // ---- TB-16 ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_transaction_limit_firing_during_the_commit_is_ambiguous()
    {
        var logs = new EventCapture();
        await using var h = Harness(logs, TestLimits.With(transaction: 2));
        await using var x = Start(h);
        var before = await StampAsync();

        var running = await HoldCommitAsync(() => CommitAsync(x, ct => WriteStampAsync(x.Context, "commit-wait-transaction-limit", ct)),
            (operation, _) => CommitHold.UntilEndedAsync(operation, TimeSpan.FromSeconds(15), Ct));

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.IsAssignableFrom<NpgsqlException>(error);
        var logged = logs.SingleOutcome(EventCapture.ControlOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal(before, await StampAsync()); // read afterwards: in this shape nothing was committed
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
            await WriteStampAsync(first.Context, "holds-the-only-connection", ct);
            parked.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        });
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var watch = Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => CommitAsync(second, ct => WriteStampAsync(second.Context, "never-began", ct)));

        Assert.NotNull(ExceptionChain.Find<NpgsqlException>(error));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"the pool wait was not bounded: {watch.Elapsed}");
        Assert.Empty(logs.Of(EventCapture.ControlOutcome)); // nothing began, so there is no transaction outcome
        release.SetResult();
        Assert.Equal(1, await holder.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(1, await CommitAsync(second, ct => WriteStampAsync(second.Context, "after-the-slot-freed", ct))); // the slot is free again
        Assert.Equal("after-the-slot-freed", await StampAsync());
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
                first = await ReadIntAsync(x.Context, $"SELECT pg_backend_pid() AS \"Value\"", ct);
#pragma warning disable EF1002 // constant test statement
                await x.Context.Database.ExecuteSqlRawAsync("SET statement_timeout = 0", ct);
#pragma warning restore EF1002
                Assert.Equal(0, await ReadIntAsync(x.Context, $"SELECT setting::int AS \"Value\" FROM pg_settings WHERE name = 'statement_timeout'", ct));
                await WriteStampAsync(x.Context, "changed-the-limit", ct);
            }));
        }

        Assert.Equal("changed-the-limit", await StampAsync());
        Assert.Empty(logs.Of(EventCapture.ControlOutcome));
        await using var next = Start(h);
        var (pid, limit) = await next.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct => TransactionOutcome.Rollback((
            await ReadIntAsync(next.Context, $"SELECT pg_backend_pid() AS \"Value\"", ct),
            await ReadIntAsync(next.Context, $"SELECT setting::int AS \"Value\" FROM pg_settings WHERE name = 'statement_timeout'", ct))), Ct);
        Assert.Equal(first, pid); // the same backend, reused from the pool of one
        Assert.Equal(7000, limit); // the forced session default is back
    }
}
