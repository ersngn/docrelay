using System.Data.Common;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// P1-D.1: the control-plane executor's verified commit (formerly the <c>KnownRisk-ControlPlaneMidStream</c>
/// characterization, P1-D evidence §16.6). Real PostgreSQL, the real <c>docrelay_control</c> role, an isolated database.
/// A transaction PostgreSQL aborted, even through a failure EF command interception never saw (a reader failing while
/// its rows are consumed, a raw ADO command), is refused instead of being reported as committed. The commit step itself
/// keeps its outcome semantics: the request token never cancels a started COMMIT (T8; the provider's command timeout
/// still applies, P1-D.1 evidence §11), a COMMIT failing at the server or losing its
/// connection is reported as that provider failure, never as success and never as the refusal. A test-only deferred
/// constraint trigger, installed in this test's isolated database (no product schema change), runs <b>inside COMMIT</b>:
/// for <c>commit-wait*</c> stamps it waits on an advisory lock the test holds, for <c>commit-fail*</c> stamps it raises.
/// </summary>
public sealed class ControlPlaneVerifiedCommitTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long CommitLock = 515151;
    private const string Refusal = "it cannot commit";

    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;
    private Guid _account;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ControlPlaneVerifiedCommitTests));
        _h = IdentityHarness.Create(db);
        Assert.True((await _h.RegisterAsync("owner@example.test")).IsSuccess);
        _account = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
        await Admin.ExecAsync(db, """
            CREATE FUNCTION identity.test_commit_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.concurrency_stamp LIKE 'commit-wait%' THEN
                PERFORM pg_advisory_lock(515151);
                PERFORM pg_advisory_unlock(515151);
              ELSIF NEW.concurrency_stamp LIKE 'commit-fail%' THEN
                RAISE EXCEPTION 'synthetic commit failure';
              END IF;
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER test_commit_hook AFTER UPDATE ON identity.users
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION identity.test_commit_hook();
            """);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<string> StampAsync() => Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

    private sealed record Run(AsyncServiceScope Scope, IControlPlaneTransaction Transaction, IdentityModuleDbContext Context, IVerificationEmailQueue Emails) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start()
    {
        var scope = _h.Services.CreateAsyncScope();
        return new Run(scope, scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>(),
            scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>(), scope.ServiceProvider.GetRequiredService<IVerificationEmailQueue>());
    }

    private async Task WriteStampAsync(IdentityModuleDbContext context, string stamp, CancellationToken ct) =>
        Assert.Equal(1, await context.Set<DocRelayUser>().Where(u => u.Id == _account)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, stamp), ct)); // the write really happened

    /// <summary>Fails at row 1500 while the rows are read: no command-failed event, yet PostgreSQL aborts the transaction.</summary>
    private static async Task SwallowMidStreamFailureAsync(IdentityModuleDbContext context, CancellationToken ct)
    {
        try
        {
            await context.Database.SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct);
        }
        catch (Exception)
        {
            // The wrong work under test.
        }
    }

    private static void AssertRefusedAsAborted(Exception? error)
    {
        var refused = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(Refusal, refused.Message, StringComparison.Ordinal);
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(refused.InnerException).SqlState);
    }

    /// <summary>A provider failure of the commit step: never success, never the aborted-transaction refusal.</summary>
    private static void AssertProviderFailure(Exception? error)
    {
        Assert.NotNull(error);
        Assert.False(error is InvalidOperationException && error.Message.Contains(Refusal, StringComparison.Ordinal));
        Assert.False(error.InnerException is PostgresException { SqlState: PostgresErrorCodes.InFailedSqlTransaction });
    }

    // ---- aborted transactions are refused (I1, I2) -------------------------------------------------------------------

    /// <summary>T1: the former characterization. A swallowed mid-stream failure is refused, nothing commits, and the
    /// scope is usable again.</summary>
    [Fact]
    public async Task A_swallowed_mid_stream_reader_failure_is_refused_and_nothing_commits()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "lost", ct);
            await SwallowMidStreamFailureAsync(x.Context, ct);
            return TransactionOutcome.Commit("committed");
        }, Ct));

        AssertRefusedAsAborted(error);
        Assert.Equal(before, await StampAsync());
        Assert.Equal(1, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped,
            async ct => TransactionOutcome.Rollback(await x.Context.Set<DocRelayUser>().CountAsync(ct)), Ct));
    }

    /// <summary>T1s: the same for a user-scoped transaction (the production registration and verification paths).</summary>
    [Fact]
    public async Task A_swallowed_mid_stream_reader_failure_is_refused_in_a_user_scoped_transaction()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), async ct =>
        {
            await WriteStampAsync(x.Context, "lost-scoped", ct);
            await SwallowMidStreamFailureAsync(x.Context, ct);
            return TransactionOutcome.Commit("committed");
        }, Ct));

        AssertRefusedAsAborted(error);
        Assert.Equal(before, await StampAsync());
    }

    /// <summary>T2: positive control. The same work without the failing reader commits, so the refused write above is
    /// lost because of the abort, not because the update did nothing.</summary>
    [Fact]
    public async Task Control_the_same_work_without_the_failing_reader_commits()
    {
        await using var x = Start();

        var read = await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "kept", ct);
            var rows = await x.Context.Database.SqlQuery<int>($"SELECT 1 / (3001 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct);
            return TransactionOutcome.Commit(rows.Count);
        }, Ct);

        Assert.Equal(3000, read);
        Assert.Equal("kept", await StampAsync());
    }

    /// <summary>T3: a raw ADO command on the shared connection (not seen by the command guard) fails and is swallowed.</summary>
    [Fact]
    public async Task A_swallowed_raw_command_failure_the_guard_never_saw_is_refused()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-raw", ct);
            await using DbCommand raw = x.Context.Database.GetDbConnection().CreateCommand();
            raw.Transaction = x.Context.Database.CurrentTransaction!.GetDbTransaction();
            raw.CommandText = "SELECT 1 / 0";
            await Assert.ThrowsAsync<PostgresException>(() => raw.ExecuteNonQueryAsync(ct));
            return TransactionOutcome.Commit(1);
        }, Ct));

        AssertRefusedAsAborted(error);
        Assert.Equal(before, await StampAsync());
    }

    /// <summary>T6: staged EF changes (the production verification e-mail, staged like the issuing paths do) plus a
    /// swallowed mid-stream failure. The flush itself meets the aborted transaction: never success, nothing committed,
    /// the tracker cleared.</summary>
    [Fact]
    public async Task Staged_changes_after_a_swallowed_failure_fail_at_the_flush_and_nothing_commits()
    {
        await using var x = Start();
        var before = await StampAsync();
        var queued = await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.outbound_messages");

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), async ct =>
        {
            await WriteStampAsync(x.Context, "lost-staged", ct);
            var now = DateTimeOffset.UtcNow;
            x.Emails.Enqueue(new VerificationEmail(_account, "owner@example.test", "en", "synthetic-token", now.AddHours(1), now)); // staged
            await SwallowMidStreamFailureAsync(x.Context, ct);
            return TransactionOutcome.Commit(1);
        }, Ct));

        // The flush failed (F1b), before the verified commit: not the probe's refusal.
        var flush = Assert.IsAssignableFrom<DbUpdateException>(error);
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(flush.InnerException).SqlState);
        Assert.Equal(before, await StampAsync());
        Assert.Equal(queued, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.outbound_messages"));
        Assert.Empty(x.Context.ChangeTracker.Entries());
    }

    /// <summary>T15: a rollback outcome after a swallowed failure returns its value; the commit step never runs.</summary>
    [Fact]
    public async Task A_rollback_outcome_after_a_swallowed_failure_returns_its_value_and_commits_nothing()
    {
        await using var x = Start();
        var before = await StampAsync();

        Assert.Equal(5, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "never", ct);
            await SwallowMidStreamFailureAsync(x.Context, ct);
            return TransactionOutcome.Rollback(5);
        }, Ct));

        Assert.Equal(before, await StampAsync());
    }

    /// <summary>T16: after a refusal, the next transaction of the same scope commits normally.</summary>
    [Fact]
    public async Task After_a_refusal_the_next_transaction_of_the_scope_commits()
    {
        await using var x = Start();
        AssertRefusedAsAborted(await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-first", ct);
            await SwallowMidStreamFailureAsync(x.Context, ct);
            return TransactionOutcome.Commit(1);
        }, Ct)));

        Assert.Equal(2, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "second", ct);
            return TransactionOutcome.Commit(2);
        }, Ct));
        Assert.Equal("second", await StampAsync());
    }

    /// <summary>T18: the transaction was ended behind the executor (a raw ROLLBACK on the shared connection). The commit
    /// step fails, not as the refusal, and nothing is committed. No known production path does this; it is excluded only
    /// by development-time controls (the IL-checked raw-SQL inventory pins raw-SQL call sites, the lifecycle-owner test
    /// pins transaction API calls), not at runtime.</summary>
    [Fact]
    public async Task A_transaction_ended_behind_the_executor_is_never_reported_as_committed()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-behind", ct);
            await using DbCommand raw = x.Context.Database.GetDbConnection().CreateCommand();
            raw.CommandText = "ROLLBACK";
            await raw.ExecuteNonQueryAsync(ct);
            return TransactionOutcome.Commit(1);
        }, Ct));

        AssertProviderFailure(error);
        Assert.Equal(before, await StampAsync());
    }

    /// <summary>
    /// T18b, a <b>characterization of a pre-existing latent risk</b> (not a desired behaviour; security review Nit-2,
    /// P1-D.1 evidence §7): work that ends the executor's transaction behind it and begins a new one on the shared
    /// connection (raw ROLLBACK, then raw BEGIN) makes the executor commit that new, empty transaction and report success,
    /// while the work's writes were rolled back. Identical on the baseline executor before P1-D.1 (measured). No known
    /// production path does this; it is excluded only by development-time controls (the IL-checked raw-SQL inventory pins
    /// raw-SQL call sites, not their SQL text; the lifecycle-owner test pins transaction API calls), not at runtime. A
    /// correction (runtime transaction ownership) is the proposed P1-D.2, for a separate owner decision.
    /// </summary>
    [Fact]
    [Trait("Category", "KnownRisk-ControlPlaneReplacedTransaction")]
    public async Task Known_risk_a_transaction_replaced_behind_the_executor_is_reported_as_committed()
    {
        await using var x = Start();
        var before = await StampAsync();

        var reported = await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-replaced", ct);
            var connection = x.Context.Database.GetDbConnection();
            foreach (var sql in new[] { "ROLLBACK", "BEGIN" })
            {
                await using DbCommand raw = connection.CreateCommand();
                raw.CommandText = sql;
                await raw.ExecuteNonQueryAsync(ct);
            }

            return TransactionOutcome.Commit(1);
        }, Ct);

        Assert.Equal(1, reported); // reported as committed (the value returned) …
        Assert.Equal(before, await StampAsync()); // … but the work's write was rolled back behind the executor
    }

    // ---- the commit step itself (I3, I5) -----------------------------------------------------------------------------

    /// <summary>Holds the advisory lock, starts the operation, waits until its backend (docrelay_control) is inside COMMIT,
    /// runs <paramref name="atCommit"/>, then releases the lock.</summary>
    private async Task<Task<T>> DuringCommitAsync<T>(Func<Task<T>> operation, Func<NpgsqlConnection, Task> atCommit)
    {
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_lock({CommitLock})", admin))
        {
            await take.ExecuteNonQueryAsync(Ct);
        }

        var running = Task.Run(operation, CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await using var q = new NpgsqlCommand("""
                SELECT count(*) > 0 FROM pg_stat_activity a JOIN pg_locks l ON l.pid = a.pid
                WHERE l.locktype = 'advisory' AND NOT l.granted AND a.datname = current_database()
                  AND a.usename = 'docrelay_control' AND a.query ILIKE '%COMMIT%'
                """, admin);
            if ((bool)(await q.ExecuteScalarAsync(Ct))!)
            {
                break;
            }

            Assert.True(DateTime.UtcNow < deadline, "the control-plane backend never waited inside COMMIT");
            Assert.False(running.IsCompleted, "the operation ended before reaching COMMIT");
            await Task.Delay(20, Ct);
        }

        await atCommit(admin);
        await Task.Delay(300, Ct);
        await using (var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({CommitLock})", admin))
        {
            await release.ExecuteNonQueryAsync(Ct);
        }

        return running;
    }

    /// <summary>T8: cancelling the request token while COMMIT runs never abandons the started commit.</summary>
    [Fact]
    public async Task Cancellation_during_the_commit_never_abandons_it()
    {
        await using var x = Start();
        using var request = new CancellationTokenSource();

        var running = await DuringCommitAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "commit-wait-cancel", ct);
            return TransactionOutcome.Commit("value");
        }, request.Token), _ =>
        {
            request.Cancel();
            return Task.CompletedTask;
        });

        Assert.Equal("value", await running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal("commit-wait-cancel", await StampAsync());
    }

    /// <summary>T9: a COMMIT failing at the server is reported as that provider failure, nothing is committed, and the
    /// executor is usable again.</summary>
    [Fact]
    public async Task A_commit_failing_at_the_server_is_reported_as_a_provider_failure()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "commit-fail", ct);
            return TransactionOutcome.Commit(1);
        }, Ct));

        AssertProviderFailure(error);
        Assert.Equal("P0001", Assert.IsType<PostgresException>(error).SqlState);
        Assert.Equal(before, await StampAsync());
        Assert.Equal(3, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
    }

    /// <summary>T10: the connection lost while COMMIT runs (an ambiguous outcome) is reported as a provider failure, never
    /// as success or the refusal; here the server did not commit, and the executor is usable again.</summary>
    [Fact]
    public async Task A_connection_lost_during_the_commit_is_never_reported_as_success()
    {
        await using var x = Start();
        var before = await StampAsync();

        var running = await DuringCommitAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "commit-wait-terminate", ct);
            return TransactionOutcome.Commit("value");
        }, Ct), async admin =>
        {
            await using var kill = new NpgsqlCommand("""
                SELECT count(pg_terminate_backend(a.pid)) FROM pg_stat_activity a
                WHERE a.datname = current_database() AND a.usename = 'docrelay_control' AND a.wait_event_type = 'Lock'
                """, admin);
            Assert.Equal(1L, (long)(await kill.ExecuteScalarAsync(Ct))!);
        });

        var lost = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        AssertProviderFailure(lost);
        // The provider's failure: when the server's termination message arrives before the socket closes (as measured in
        // design reproduction R1 and the PR CI), it is the admin shutdown (57P01); otherwise a transport NpgsqlException.
        var provider = Assert.IsAssignableFrom<NpgsqlException>(lost);
        if (provider is PostgresException server)
        {
            Assert.Equal(PostgresErrorCodes.AdminShutdown, server.SqlState);
        }
        Assert.Equal(before, await StampAsync());
        Assert.Equal(3, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
    }
}
