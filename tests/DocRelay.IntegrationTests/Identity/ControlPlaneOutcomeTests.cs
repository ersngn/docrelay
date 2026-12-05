using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// P1-D.2 (TB rows, control plane): how the control-plane executor classifies and logs the end of a transaction. Real
/// PostgreSQL, the real <c>docrelay_control</c> role, an isolated database, the production Identity composition (the
/// command guard included). Durable state is read by the owner connection after the tested session ended. A test-only
/// deferred constraint trigger runs inside COMMIT: it waits on an advisory lock for <c>commit-wait*</c> stamps and
/// raises, echoing the stamp, for <c>commit-fail*</c> stamps. Transport faults use an in-test TCP relay.
/// </summary>
public sealed class ControlPlaneOutcomeTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long CommitLock = 616161;
    private const string Sentinel = "sentinel-7f3a@example.test";
    private static readonly string Category = typeof(ControlPlaneTransaction).FullName!;

    private readonly EventCapture _logs = new();
    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;
    private Guid _account;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ControlPlaneOutcomeTests));
        _h = Harness(_logs);
        Assert.True((await _h.RegisterAsync("owner@example.test")).IsSuccess);
        _account = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
        await Admin.ExecAsync(db, """
            CREATE FUNCTION identity.test_outcome_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.concurrency_stamp LIKE 'commit-wait%' THEN
                PERFORM pg_advisory_lock(616161);
                PERFORM pg_advisory_unlock(616161);
              ELSIF NEW.concurrency_stamp LIKE 'commit-fail%' THEN
                RAISE EXCEPTION 'synthetic commit failure %', NEW.concurrency_stamp;
              END IF;
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER test_outcome_hook AFTER UPDATE ON identity.users
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION identity.test_outcome_hook();
            """);
        _logs.Events.Clear(); // only the events of the test itself count
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private IdentityHarness Harness(EventCapture logs, TcpRelay? relay = null, int? pool = null)
    {
        var settings = new Dictionary<string, string?>();
        if (relay is not null)
        {
            var routed = new NpgsqlConnectionStringBuilder(db.ControlConnectionString);
            relay.Route(routed);
            settings[$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = routed.ConnectionString;
        }

        return IdentityHarness.Create(db, settings: settings, configure: s =>
        {
            s.AddLogging(b => b.AddProvider(logs));
            if (pool is { } size)
            {
                s.Replace(ServiceDescriptor.Singleton(_ => ControlPlaneDataSource.Create(db.ControlConnectionString, DataSourceLimits.Pinned(size))));
            }
        });
    }

    private Task<string> StampAsync() => Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

    private sealed record Run(AsyncServiceScope Scope, IControlPlaneTransaction Transaction, IdentityModuleDbContext Context) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start(IdentityHarness? harness = null)
    {
        var scope = (harness ?? _h).Services.CreateAsyncScope();
        return new Run(scope, scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>(),
            scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>());
    }

    private async Task WriteStampAsync(IdentityModuleDbContext context, string stamp, CancellationToken ct) =>
        Assert.Equal(1, await context.Set<DocRelayUser>().Where(u => u.Id == _account)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, stamp), ct)); // the write really happened

    private static Task<int> CommitAsync(Run x, Func<CancellationToken, Task> work) =>
        x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await work(ct);
            return TransactionOutcome.Commit(1);
        }, Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct); // a hang fails this test by name instead of stalling the run

    /// <summary>The same scope runs a new transaction, and a new scope commits: the executor and the pool recovered.</summary>
    private async Task AssertRecoveredAsync(Run x, string stamp, IdentityHarness? harness = null)
    {
        Assert.Equal(3, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
        await using var next = Start(harness);
        Assert.Equal(1, await CommitAsync(next, ct => WriteStampAsync(next.Context, stamp, ct)));
        Assert.Equal(stamp, await StampAsync());
    }

    /// <summary>The provider's failure, also when EF's execution strategy wrapped a transient one.</summary>
    private static void AssertProviderFailure(Exception? error)
    {
        var current = error;
        while (current is not null and not NpgsqlException)
        {
            current = current.InnerException;
        }

        Assert.True(current is NpgsqlException, $"not a provider failure: {error?.GetType().Name}");
    }

    private static void AssertNoRollbackClaim(Exception? error)
    {
        Assert.NotNull(error);
        Assert.DoesNotContain("rolled", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("it cannot commit", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Holds the advisory lock, starts the operation, waits until its backend is inside COMMIT, runs
    /// <paramref name="atCommit"/>, then releases the lock.</summary>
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
        await using (var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({CommitLock})", admin))
        {
            await release.ExecuteNonQueryAsync(Ct);
        }

        return running;
    }

    private async Task WaitForStampAsync(string stamp)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await StampAsync() != stamp)
        {
            Assert.True(DateTime.UtcNow < deadline, "the server never applied the COMMIT");
            await Task.Delay(20, Ct);
        }
    }

    // ---- TB-12: positive control ---------------------------------------------------------------------------------------

    [Fact]
    public async Task A_confirmed_commit_and_a_rollback_outcome_log_no_outcome_event()
    {
        await using var x = Start();

        Assert.Equal(1, await CommitAsync(x, ct => WriteStampAsync(x.Context, "committed", ct)));
        Assert.Equal(5, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "rolled-back", ct);
            return TransactionOutcome.Rollback(5);
        }, Ct));

        Assert.Equal("committed", await StampAsync());
        Assert.Empty(_logs.Of(EventCapture.ControlOutcome));
        Assert.Empty(_logs.Of(EventCapture.ControlCleanup));
    }

    // ---- TB-03: a commit the server rejects ----------------------------------------------------------------------------

    [Fact]
    public async Task A_commit_the_server_rejects_is_logged_once_as_not_committed_without_a_cleanup_event()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, ct => WriteStampAsync(x.Context, "commit-fail", ct)));

        Assert.Equal("P0001", Assert.IsType<PostgresException>(error).SqlState); // the provider's exception, unchanged
        Assert.Equal(before, await StampAsync());
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "ServerRejectedCommit", LogLevel.Information);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("PostgresException", logged.Fields["ErrorType"]);
        Assert.Equal("P0001", logged.Fields["SqlState"]);
        Assert.Equal("ERROR", logged.Fields["Severity"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Equal("none", logged.Fields["Rollback"]);
        // No rollback is called after a failed commit step, so nothing fails in cleanup.
        Assert.Empty(_logs.Of(EventCapture.ControlCleanup));
        await AssertRecoveredAsync(x, "after-rejected");
    }

    /// <summary>
    /// The provider fact behind "no rollback call after a failed commit step" (TB-02, TB-03), as the real role: after a
    /// COMMIT the server rejected, the session is intact, and the provider refuses a rollback of that transaction on the
    /// client side. It refuses a transaction ended behind the executor the same way, so the call would prove nothing; if
    /// the executor still made it, a second outcome event would appear and the test above would fail.
    /// </summary>
    [Fact]
    public async Task After_a_commit_the_server_rejected_the_provider_refuses_a_rollback_on_an_open_connection()
    {
        await using var source = ControlPlaneDataSource.Create(db.ControlConnectionString);
        await using var connection = await source.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var write = new NpgsqlCommand("UPDATE identity.users SET concurrency_stamp = 'commit-fail-provider' WHERE id = $1", connection, transaction))
        {
            write.Parameters.Add(new NpgsqlParameter { Value = _account });
            Assert.Equal(1, await write.ExecuteNonQueryAsync(Ct));
        }

        await using var commit = new NpgsqlBatch(connection, transaction) { BatchCommands = { new NpgsqlBatchCommand("SELECT 1"), new NpgsqlBatchCommand("COMMIT") } };
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => commit.ExecuteNonQueryAsync(Ct));

        Assert.Equal("P0001", rejected.SqlState);
        Assert.Equal(System.Data.ConnectionState.Open, connection.FullState); // the session survived
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.RollbackAsync(Ct)); // refused before any I/O
        Assert.Equal(System.Data.ConnectionState.Open, connection.FullState);
    }

    // ---- TB-04: aborted transactions -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_swallowed_command_failure_is_refused_before_the_commit_and_logged_as_an_aborted_transaction()
    {
        await using var x = Start();
        var before = await StampAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-swallowed", ct);
            try
            {
                await x.Context.Database.ExecuteSqlAsync($"SELECT 1 / (length({Sentinel}) - length({Sentinel}))", ct);
            }
            catch (PostgresException)
            {
                // The wrong work under test.
            }
        }));

        Assert.Contains("it cannot commit", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, await StampAsync());
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "AbortedRefusal", LogLevel.Warning);
        Assert.Equal("before commit", logged.Fields["Phase"]);
        Assert.Equal("confirmed", logged.Fields["Rollback"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Empty(_logs.Of(EventCapture.ControlCleanup));
        await AssertRecoveredAsync(x, "after-swallowed");
    }

    [Fact]
    public async Task A_reader_failing_mid_stream_is_refused_by_the_probe_and_logged_as_an_aborted_transaction()
    {
        await using var x = Start();
        var before = await StampAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-mid-stream", ct);
            try
            {
                await x.Context.Database.SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct);
            }
            catch (Exception)
            {
                // The wrong work under test: no command-failed event, yet PostgreSQL aborted the transaction.
            }
        }));

        Assert.Contains("it cannot commit", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, await StampAsync());
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "AbortedRefusal", LogLevel.Warning);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("25P02", logged.Fields["SqlState"]);
        Assert.Equal("confirmed", logged.Fields["Rollback"]);
        Assert.Empty(_logs.Of(EventCapture.ControlCleanup));
        await AssertRecoveredAsync(x, "after-mid-stream");
    }

    // ---- a transaction ended behind the executor (the structural ownership signal) ------------------------------------

    /// <summary>
    /// The work ends the executor's transaction behind it with a raw statement on the shared connection and returns a
    /// commit outcome. The provider refuses to construct the commit batch while the connection is open: an ownership
    /// violation. The executor did not commit, claims no rollback, and reports the effects of the earlier work as
    /// unknown, which is the truth: after a raw ROLLBACK the write is gone, after a raw COMMIT it is durable.
    /// </summary>
    [Theory]
    [InlineData("ROLLBACK", false)]
    [InlineData("COMMIT", true)]
    public async Task A_transaction_ended_behind_the_executor_is_an_ownership_violation_with_unknown_effects(string statement, bool durable)
    {
        await using var x = Start();
        var before = await StampAsync();
        var stamp = durable ? "ended-behind-by-commit" : "ended-behind-by-rollback";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, stamp, ct);
            await using var raw = x.Context.Database.GetDbConnection().CreateCommand();
#pragma warning disable CA2100 // one of two constant test statements
            raw.CommandText = statement;
#pragma warning restore CA2100
            await raw.ExecuteNonQueryAsync(ct); // the wrong work under test
        }));

        Assert.Contains("the effects of the earlier work are unknown", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rolled", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("it cannot commit", error.Message, StringComparison.Ordinal);
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "OwnershipViolation", LogLevel.Critical);
        Assert.Equal("commit construction", logged.Fields["Phase"]);
        Assert.Equal("InvalidOperationException", logged.Fields["ErrorType"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Equal("none", logged.Fields["Rollback"]);
        Assert.Empty(_logs.Of(EventCapture.ControlCleanup));
        Assert.Equal(durable ? stamp : before, await StampAsync());
        await AssertRecoveredAsync(x, durable ? "after-ended-by-commit" : "after-ended-by-rollback");
    }

    // ---- TB-05: the session ends during a held COMMIT -------------------------------------------------------------------

    [Fact]
    public async Task A_session_terminated_during_the_commit_is_ambiguous_never_a_rollback_claim()
    {
        await using var x = Start();
        var before = await StampAsync();

        var running = await DuringCommitAsync(() => CommitAsync(x, ct => WriteStampAsync(x.Context, "commit-wait-terminate", ct)), async admin =>
        {
            await using var kill = new NpgsqlCommand("""
                SELECT count(pg_terminate_backend(a.pid)) FROM pg_stat_activity a
                WHERE a.datname = current_database() AND a.usename = 'docrelay_control' AND a.wait_event_type = 'Lock'
                """, admin);
            Assert.Equal(1L, (long)(await kill.ExecuteScalarAsync(Ct))!);
            await Task.Delay(300, Ct);
        });

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.IsAssignableFrom<NpgsqlException>(error);
        AssertNoRollbackClaim(error);
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("none", logged.Fields["Rollback"]);
        Assert.Empty(_logs.Of(EventCapture.ControlCleanup));
        Assert.Equal(before, await StampAsync()); // in this shape the server had not committed
        await AssertRecoveredAsync(x, "after-terminated");
    }

    // ---- TB-06: the answer to an applied COMMIT is lost -----------------------------------------------------------------

    [Fact]
    public async Task A_lost_answer_to_an_applied_commit_is_ambiguous_and_the_row_is_present()
    {
        await using var relay = new TcpRelay(db.ControlConnectionString);
        var logs = new EventCapture();
        await using var relayed = Harness(logs, relay);
        await using var x = Start(relayed);

        var running = await DuringCommitAsync(() => CommitAsync(x, ct => WriteStampAsync(x.Context, "commit-wait-ack-lost", ct)), _ =>
        {
            relay.WithholdServerToClient(); // the client never receives the COMMIT's answer
            return Task.CompletedTask;
        });
        await WaitForStampAsync("commit-wait-ack-lost"); // the server applied the COMMIT
        relay.ResetWithheldClients(); // the transport fails without any server message

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.IsAssignableFrom<NpgsqlException>(error);
        Assert.IsNotType<PostgresException>(error);
        AssertNoRollbackClaim(error);
        var logged = logs.SingleOutcome(EventCapture.ControlOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("lost", logged.Fields["Session"]);
        Assert.Equal("none", logged.Fields["SqlState"]);
        Assert.Empty(logs.Of(EventCapture.ControlCleanup));
        Assert.Equal("commit-wait-ack-lost", await StampAsync()); // committed, although the caller saw a failure
        await AssertRecoveredAsync(x, "after-ack-lost", relayed);
    }

    // ---- TB-13: the transport fails while the commit batch is written ---------------------------------------------------

    [Fact]
    public async Task A_transport_failure_while_the_commit_is_sent_is_ambiguous_not_a_loss_before_the_commit()
    {
        await using var relay = new TcpRelay(db.ControlConnectionString);
        var logs = new EventCapture();
        await using var relayed = Harness(logs, relay);
        await using var x = Start(relayed);
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-while-sent", ct);
            relay.ResetAll(); // the provider does not know yet: it finds out while it writes or reads the commit batch
        }));

        Assert.IsAssignableFrom<NpgsqlException>(error);
        AssertNoRollbackClaim(error);
        var logged = logs.SingleOutcome(EventCapture.ControlOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("lost", logged.Fields["Session"]);
        Assert.Equal(before, await StampAsync()); // read afterwards: the server never received this COMMIT
        await AssertRecoveredAsync(x, "after-lost-while-sent", relayed);
    }

    // ---- TB-09: the session ends during the work ------------------------------------------------------------------------

    [Fact]
    public async Task A_session_terminated_during_the_work_is_a_loss_before_the_commit()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-during-work", ct);
            var pid = (await x.Context.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").ToListAsync(ct)).Single();
            await Admin.ExecAsync(db, "SELECT pg_terminate_backend($1)", pid);
            await WriteStampAsync(x.Context, "never", ct); // the next command fails
        }));

        AssertProviderFailure(error); // the failure of that command
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "ConnectionLossBeforeCommit", LogLevel.Warning);
        Assert.Equal("before commit", logged.Fields["Phase"]);
        Assert.Equal("lost", logged.Fields["Session"]);
        Assert.Equal("unconfirmed", logged.Fields["Rollback"]);
        Assert.Empty(_logs.Of(EventCapture.ControlCleanup)); // the failed rollback is reported once, by the outcome event
        Assert.Equal(before, await StampAsync());
        await AssertRecoveredAsync(x, "after-lost-during-work");
    }

    [Fact]
    public async Task A_swallowed_failure_on_a_terminated_session_is_refused_and_logged_as_a_loss_before_the_commit()
    {
        await using var x = Start();
        var before = await StampAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-swallowed-work", ct);
            var pid = (await x.Context.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").ToListAsync(ct)).Single();
            await Admin.ExecAsync(db, "SELECT pg_terminate_backend($1)", pid);
            try
            {
                await x.Context.Database.ExecuteSqlAsync($"SELECT 1", ct);
            }
            catch (Exception)
            {
                // The wrong work under test.
            }
        }));

        Assert.Contains("it cannot commit", refused.Message, StringComparison.Ordinal);
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "ConnectionLossBeforeCommit", LogLevel.Warning);
        Assert.Equal("unconfirmed", logged.Fields["Rollback"]);
        Assert.Equal(before, await StampAsync());
        await AssertRecoveredAsync(x, "after-lost-swallowed-work");
    }

    // ---- TB-14: a command of the work is still open at the commit ----------------------------------------------------------

    /// <summary>
    /// The work leaves a command of its own unfinished on the shared connection (a reader it never consumed or closed, the
    /// deterministic form of a command it did not await). The provider refuses the commit batch while that command is in
    /// progress. No rule describes this state, so it is the unknown class: never a success, and no "not committed" claim
    /// in the log beyond what the caller sees.
    /// </summary>
    [Fact]
    public async Task A_command_still_open_at_the_commit_is_the_unknown_class_never_a_success()
    {
        await using var x = Start();
        var before = await StampAsync();
        NpgsqlDataReader? abandoned = null;

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteStampAsync(x.Context, "lost-in-progress", ct);
            var connection = (NpgsqlConnection)x.Context.Database.GetDbConnection();
            var command = new NpgsqlCommand("SELECT g FROM generate_series(1, 100000) g", connection, (NpgsqlTransaction)x.Context.Database.CurrentTransaction!.GetDbTransaction());
            abandoned = await command.ExecuteReaderAsync(ct); // the wrong work under test: never read, never closed
        }).WaitAsync(TimeSpan.FromSeconds(60), Ct));

        Assert.IsType<NpgsqlOperationInProgressException>(error); // the provider's refusal, unchanged
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "Unknown", LogLevel.Error);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("NpgsqlOperationInProgressException", logged.Fields["ErrorType"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Equal("none", logged.Fields["Rollback"]);
        Assert.NotNull(abandoned);
        Assert.Equal(before, await StampAsync());
        await using var next = Start();
        Assert.Equal(1, await CommitAsync(next, ct => WriteStampAsync(next.Context, "after-in-progress", ct)).WaitAsync(TimeSpan.FromSeconds(60), Ct));
        Assert.Equal("after-in-progress", await StampAsync());
    }

    /// <summary>
    /// After an unknown-class failure the connection goes back to the pool and is reused (a pool of one: the same
    /// backend). The next transaction, unscoped, sees no user setting of the failed user-scoped one, and its commit makes
    /// nothing of the failed transaction's work durable.
    /// </summary>
    [Fact]
    public async Task After_an_unknown_class_failure_the_reused_connection_carries_no_user_and_no_uncommitted_work()
    {
        var logs = new EventCapture();
        await using var single = Harness(logs, pool: 1);
        var before = await StampAsync();
        var first = 0;
        NpgsqlDataReader? abandoned = null;
        await using (var x = Start(single))
        {
            var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), async ct =>
            {
                first = (await x.Context.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").ToListAsync(ct)).Single();
                Assert.Equal(_account.ToString(), await SettingProbe.UserSettingAsync(x.Context, ct));
                await WriteStampAsync(x.Context, "unknown-then-reused", ct);
                var connection = (NpgsqlConnection)x.Context.Database.GetDbConnection();
                var command = new NpgsqlCommand("SELECT g FROM generate_series(1, 100000) g", connection, (NpgsqlTransaction)x.Context.Database.CurrentTransaction!.GetDbTransaction());
                abandoned = await command.ExecuteReaderAsync(ct); // the wrong work under test: never read, never closed
                return TransactionOutcome.Commit(1);
            }, Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct));
            Assert.IsType<NpgsqlOperationInProgressException>(error);
            logs.SingleOutcome(EventCapture.ControlOutcome, "Unknown", LogLevel.Error);
        }

        Assert.NotNull(abandoned);
        Assert.Equal(before, await StampAsync());
        await using var next = Start(single);
        var (pid, user) = await next.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct => TransactionOutcome.Commit((
            (await next.Context.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").ToListAsync(ct)).Single(),
            await SettingProbe.UserSettingAsync(next.Context, ct))), Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        Assert.Equal(first, pid); // the same backend, reused from the pool of one
        Assert.Equal("", user); // no user setting of the failed transaction
        Assert.Equal(before, await StampAsync()); // this commit made nothing of the failed transaction durable
    }

    // ---- TB-11: no sensitive text in the executor's events --------------------------------------------------------------

    [Fact]
    public async Task The_executors_events_never_contain_a_parameter_value_or_a_server_message()
    {
        await using var x = Start();

        // A server message that echoes a value (the trigger raises with the stamp), at COMMIT.
        var rejected = await Record.ExceptionAsync(() => CommitAsync(x, ct => WriteStampAsync(x.Context, $"commit-fail-{Sentinel}", ct)));
        Assert.Contains(Sentinel, Assert.IsType<PostgresException>(rejected).MessageText, StringComparison.Ordinal); // the sentinel really was in the error

        // A failing statement whose parameter carries the value and whose server message echoes it, swallowed by the work.
        await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            try
            {
                await x.Context.Database.ExecuteSqlAsync($"SELECT ({Sentinel})::int", ct);
            }
            catch (PostgresException echoed)
            {
                Assert.Contains(Sentinel, echoed.MessageText, StringComparison.Ordinal);
            }
        }));

        Assert.Equal(2, _logs.Of(EventCapture.ControlOutcome).Count());
        _logs.AssertNeverContains(Sentinel, Category);
        _logs.AssertNeverContains(_account.ToString(), Category);
    }
}
