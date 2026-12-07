using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D.2 (TB rows, tenant): how the tenant executor classifies and logs the end of a transaction. Real PostgreSQL, the
/// real <c>docrelay_app</c> role, an isolated database, one pooled connection (so a later transaction proves the
/// previous one returned it). Durable state is read by the owner connection after the tested session ended. A test-only
/// deferred constraint trigger runs inside COMMIT: it waits on an advisory lock for <c>commit-wait*</c> rows and raises,
/// echoing the name, for <c>commit-fail*</c> rows. Transport faults use an in-test TCP relay.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantOutcomeTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long CommitLock = 626262;
    private const string Sentinel = "sentinel-91c2@example.test";
    private static readonly string Category = typeof(TenantUnitOfWork).FullName!;

    private readonly EventCapture _logs = new();
    private readonly Guid _wa = Guid.CreateVersion7();
    private IsolatedDatabase db = null!;
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantOutcomeTests));
        _h = Harness(_logs);
        await _h.SeedWorkspaceAsync(_wa);
        await _h.AdminExecAsync("""
            CREATE FUNCTION tenancy_probe.outcome_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.name LIKE 'commit-wait%' THEN
                PERFORM pg_advisory_lock(626262);
                PERFORM pg_advisory_unlock(626262);
              ELSIF NEW.name LIKE 'commit-fail%' THEN
                RAISE EXCEPTION 'synthetic commit failure %', NEW.name;
              END IF;
              RETURN NULL;
            END $$;
            """);
        await _h.AdminExecAsync("""
            CREATE CONSTRAINT TRIGGER outcome_hook AFTER INSERT ON tenancy_probe.parents
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tenancy_probe.outcome_hook();
            """);
        _logs.Events.Clear(); // only the events of the test itself count
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private MessagingHarness Harness(EventCapture logs, TcpRelay? relay = null) => MessagingHarness.Create(db, runtime: csb =>
    {
        csb.MaxPoolSize = 1;
        relay?.Route(csb);
    }, configureApi: s => s.AddLogging(b => b.AddProvider(logs)));

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    private sealed record Run(AsyncServiceScope Scope, ITenantUnitOfWork Executor, ProbeDbContext Probe) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start(MessagingHarness? harness = null)
    {
        var scope = (harness ?? _h).Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        return new Run(scope, scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>(), scope.ServiceProvider.GetRequiredService<ProbeDbContext>());
    }

    private Task WriteAsync(ProbeDbContext probe, string name, CancellationToken ct) =>
        probe.ExecuteInTenantTransactionAsync(async c =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = name });
            await probe.SaveChangesAsync(c);
        }, ct);

    private static Task<int> CommitAsync(Run x, Func<CancellationToken, Task> work) => x.Executor.ExecuteAsync(async ct =>
    {
        await work(ct);
        return TransactionOutcome.Commit(1);
    }, Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct); // a hang fails this test by name instead of stalling the run

    /// <summary>The same scope runs a new transaction, and a new scope commits on the single pooled connection.</summary>
    private async Task AssertRecoveredAsync(Run x, string name, MessagingHarness? harness = null)
    {
        Assert.False(x.Executor.IsActive);
        Assert.Equal(3, await x.Executor.ExecuteAsync(_ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
        await using var next = Start(harness);
        Assert.Equal(1, await CommitAsync(next, ct => WriteAsync(next.Probe, name, ct)));
        Assert.Equal(1L, await Parents(name));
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
        Assert.DoesNotContain("did not commit", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Holds the advisory lock, starts the operation, waits until its backend executes COMMIT (blocked in the
    /// deferred trigger), runs <paramref name="atCommit"/>, then releases the lock.</summary>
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
                WHERE l.locktype = 'advisory' AND NOT l.granted AND a.query = 'COMMIT' AND a.datname = current_database()
                """, admin);
            if ((bool)(await q.ExecuteScalarAsync(Ct))!)
            {
                break;
            }

            Assert.True(DateTime.UtcNow < deadline, "the tenant backend never waited inside COMMIT");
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

    private async Task WaitForParentAsync(string name)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await Parents(name) != 1L)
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

        Assert.Equal(1, await CommitAsync(x, ct => WriteAsync(x.Probe, "committed", ct)));
        Assert.Equal(5, await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "rolled-back", ct);
            return TransactionOutcome.Rollback(5);
        }, Ct));

        Assert.Equal(1L, await Parents("committed"));
        Assert.Equal(0L, await Parents("rolled-back"));
        Assert.Empty(_logs.Of(EventCapture.TenantOutcome));
        Assert.Empty(_logs.Of(EventCapture.TenantCleanup));
    }

    // ---- TB-02: a commit the server rejects ----------------------------------------------------------------------------

    [Fact]
    public async Task A_commit_the_server_rejects_is_logged_once_as_not_committed_without_a_cleanup_event()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, ct => WriteAsync(x.Probe, "commit-fail", ct)));

        Assert.Equal("P0001", Assert.IsType<PostgresException>(error).SqlState); // the provider's exception, unchanged
        Assert.Equal(0L, await Parents("commit-fail"));
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "ServerRejectedCommit", LogLevel.Information);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("PostgresException", logged.Fields["ErrorType"]);
        Assert.Equal("P0001", logged.Fields["SqlState"]);
        Assert.Equal("ERROR", logged.Fields["Severity"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Equal("none", logged.Fields["Rollback"]);
        // No rollback is called after a failed commit step, so nothing fails in cleanup.
        Assert.Empty(_logs.Of(EventCapture.TenantCleanup));
        await AssertRecoveredAsync(x, "after-rejected");
    }

    /// <summary>A logger that throws while the outcome event is logged.</summary>
    private sealed class ThrowingOutcomeLogs : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger();

        public void Dispose()
        {
        }

        private sealed class Logger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id == EventCapture.TenantOutcome)
                {
                    throw new InvalidProgramException("synthetic logger failure");
                }
            }
        }
    }

    /// <summary>A logger that fails on the outcome event never changes the outcome: the caller still gets the provider's
    /// failure of the rejected commit, nothing is committed, and the executor recovers.</summary>
    [Fact]
    public async Task A_throwing_logger_never_replaces_the_failure_of_a_rejected_commit()
    {
        await using var throwing = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1,
            configureApi: s => s.AddLogging(b => b.AddProvider(new ThrowingOutcomeLogs())));
        await using var x = Start(throwing);

        var error = await Record.ExceptionAsync(() => CommitAsync(x, ct => WriteAsync(x.Probe, "commit-fail-throwing-logger", ct)));

        Assert.Equal("P0001", Assert.IsType<PostgresException>(error).SqlState); // not the logger's exception
        Assert.Equal(0L, await Parents("commit-fail-throwing-logger"));
        await AssertRecoveredAsync(x, "after-throwing-logger", throwing);
    }

    // ---- TB-04: aborted transactions -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_swallowed_command_failure_is_refused_before_the_commit_and_logged_as_an_aborted_transaction()
    {
        await using var x = Start();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "lost-swallowed", ct);
            try
            {
                await x.Probe.ExecuteInTenantTransactionAsync(
                    c => x.Probe.Database.ExecuteSqlAsync($"SELECT 1 / (length({Sentinel}) - length({Sentinel}))", c), ct);
            }
            catch (PostgresException)
            {
                // The wrong work under test.
            }
        }));

        Assert.Contains("rolled this transaction back and did not commit it", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("lost-swallowed"));
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "AbortedRefusal", LogLevel.Warning);
        Assert.Equal("before commit", logged.Fields["Phase"]);
        Assert.Equal("confirmed", logged.Fields["Rollback"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Empty(_logs.Of(EventCapture.TenantCleanup));
        await AssertRecoveredAsync(x, "after-swallowed");
    }

    [Fact]
    public async Task A_reader_failing_mid_stream_is_refused_by_the_probe_and_logged_as_an_aborted_transaction()
    {
        await using var x = Start();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "lost-mid-stream", ct);
            try
            {
                await x.Probe.ExecuteInTenantTransactionAsync(
                    c => x.Probe.Database.SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(c), ct);
            }
            catch (Exception)
            {
                // The wrong work under test: no command-failed event, yet PostgreSQL aborted the transaction.
            }
        }));

        Assert.Contains("rolled this transaction back and did not commit it", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("lost-mid-stream"));
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "AbortedRefusal", LogLevel.Warning);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("25P02", logged.Fields["SqlState"]);
        Assert.Equal("confirmed", logged.Fields["Rollback"]);
        Assert.Empty(_logs.Of(EventCapture.TenantCleanup));
        await AssertRecoveredAsync(x, "after-mid-stream");
    }

    // ---- a transaction ended behind the executor (the structural ownership signal) ------------------------------------

    /// <summary>
    /// The work ends the executor's transaction behind it with a raw statement on the shared connection and returns a
    /// commit outcome. The provider refuses to construct the commit batch while the connection is open: an ownership
    /// violation. The executor did not commit, claims no rollback, and reports the effects of the earlier work as
    /// unknown, which is the truth: after a raw ROLLBACK the row is gone, after a raw COMMIT it is durable.
    /// </summary>
    [Theory]
    [InlineData("ROLLBACK", 0L)]
    [InlineData("COMMIT", 1L)]
    public async Task A_transaction_ended_behind_the_executor_is_an_ownership_violation_with_unknown_effects(string statement, long durable)
    {
        await using var x = Start();
        var name = durable == 1L ? "ended-behind-by-commit" : "ended-behind-by-rollback";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, name, ct);
#pragma warning disable EF1002 // one of two constant test statements
            await x.Probe.ExecuteInTenantTransactionAsync(c => x.Probe.Database.ExecuteSqlRawAsync(statement, c), ct); // the wrong work under test
#pragma warning restore EF1002
        }));

        Assert.Contains("the effects of the earlier work are unknown", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rolled", error.Message, StringComparison.OrdinalIgnoreCase);
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "OwnershipViolation", LogLevel.Critical);
        Assert.Equal("commit construction", logged.Fields["Phase"]);
        Assert.Equal("InvalidOperationException", logged.Fields["ErrorType"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Equal("none", logged.Fields["Rollback"]);
        Assert.Empty(_logs.Of(EventCapture.TenantCleanup));
        Assert.Equal(durable, await Parents(name));
        await AssertRecoveredAsync(x, durable == 1L ? "after-ended-by-commit" : "after-ended-by-rollback");
    }

    // ---- TB-05: the session ends during a held COMMIT -------------------------------------------------------------------

    [Fact]
    public async Task A_session_terminated_during_the_commit_is_ambiguous_never_a_rollback_claim()
    {
        await using var x = Start();

        var running = await DuringCommitAsync(() => CommitAsync(x, ct => WriteAsync(x.Probe, "commit-wait-terminate", ct)), async admin =>
        {
            await using var kill = new NpgsqlCommand("""
                SELECT count(pg_terminate_backend(a.pid)) FROM pg_stat_activity a
                WHERE a.query = 'COMMIT' AND a.wait_event_type = 'Lock' AND a.datname = current_database()
                """, admin);
            Assert.Equal(1L, (long)(await kill.ExecuteScalarAsync(Ct))!);
            await Task.Delay(300, Ct);
        });

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.IsAssignableFrom<NpgsqlException>(error);
        AssertNoRollbackClaim(error);
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("none", logged.Fields["Rollback"]);
        Assert.Empty(_logs.Of(EventCapture.TenantCleanup));
        Assert.Equal(0L, await Parents("commit-wait-terminate")); // in this shape the server had not committed
        await AssertRecoveredAsync(x, "after-terminated");
    }

    // ---- TB-06: the answer to an applied COMMIT is lost -----------------------------------------------------------------

    [Fact]
    public async Task A_lost_answer_to_an_applied_commit_is_ambiguous_and_the_row_is_present()
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        var logs = new EventCapture();
        await using var relayed = Harness(logs, relay);
        await using var x = Start(relayed);

        var running = await DuringCommitAsync(() => CommitAsync(x, ct => WriteAsync(x.Probe, "commit-wait-ack-lost", ct)), _ =>
        {
            relay.WithholdServerToClient(); // the client never receives the COMMIT's answer
            return Task.CompletedTask;
        });
        await WaitForParentAsync("commit-wait-ack-lost"); // the server applied the COMMIT
        relay.ResetWithheldClients(); // the transport fails without any server message

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.IsAssignableFrom<NpgsqlException>(error);
        Assert.IsNotType<PostgresException>(error);
        AssertNoRollbackClaim(error);
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("lost", logged.Fields["Session"]);
        Assert.Equal("none", logged.Fields["SqlState"]);
        Assert.Empty(logs.Of(EventCapture.TenantCleanup));
        Assert.Equal(1L, await Parents("commit-wait-ack-lost")); // committed, although the caller saw a failure
        await AssertRecoveredAsync(x, "after-ack-lost", relayed);
    }

    // ---- TD-01, TD-02, TD-03: repeating an operation after an ambiguous outcome ----------------------------------------

    private Task<long> CompletedReceipts() =>
        _h.AdminScalarAsync("SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1 AND status_code IS NOT NULL", _wa);

    /// <summary>
    /// TD-01 and TD-02: the answer to an applied COMMIT is lost, so the caller of an idempotent command sees a failure.
    /// Repeating it with the same key and payload replays the committed result (the receipt was committed in the same
    /// transaction as the effect); the same key with another payload is a conflict. One effect, one receipt.
    /// </summary>
    [Fact]
    public async Task After_a_lost_answer_the_same_key_replays_the_committed_result_and_another_payload_conflicts()
    {
        const string name = "commit-wait-repeat-safe";
        const string key = "k-p1d2-td01-0000001";
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        var logs = new EventCapture();
        await using var relayed = Harness(logs, relay);

        var running = await DuringCommitAsync(() => relayed.CreateParentAsync(_wa, name, key), _ =>
        {
            relay.WithholdServerToClient(); // the client never receives the COMMIT's answer
            return Task.CompletedTask;
        });
        await WaitForParentAsync(name); // the server applied the COMMIT
        relay.ResetWithheldClients();

        var first = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.NotNull(first); // a failure for work that was applied
        logs.SingleOutcome(EventCapture.TenantOutcome, "AmbiguousCommit", LogLevel.Error);
        var committed = await _h.AdminGuidAsync("SELECT id FROM tenancy_probe.parents WHERE name = $1", name);

        var replayed = await _h.CreateParentAsync(_wa, name, key);
        Assert.True(replayed.IsSuccess);
        Assert.Equal(committed, replayed.Value); // the committed resource, not a second one

        var conflicting = await _h.CreateParentAsync(_wa, "another-payload", key);
        Assert.False(conflicting.IsSuccess);
        Assert.Equal(BuildingBlocks.Application.Results.ErrorCodes.IdempotencyConflict, conflicting.Error.Code);

        Assert.Equal(1L, await Parents(name));
        Assert.Equal(0L, await Parents("another-payload"));
        Assert.Equal(1L, await CompletedReceipts());
    }

    /// <summary>
    /// TD-03, the in-flight variant: a duplicate that arrives while the first commit is still in flight is answered with
    /// "operation in progress" (its reservation waits on the first, then gives up); it never runs the effect a second
    /// time. The first then commits.
    /// </summary>
    [Fact]
    public async Task A_duplicate_arriving_while_the_first_commit_is_in_flight_never_runs_the_effect_twice()
    {
        const string name = "commit-wait-duplicate";
        const string key = "k-p1d2-td03-0000001";
        await using var other = MessagingHarness.Create(db);
        BuildingBlocks.Application.Results.Result<Guid>? duplicate = null;

        var running = await DuringCommitAsync(() => _h.CreateParentAsync(_wa, name, key), async _ =>
        {
            duplicate = await other.CreateParentAsync(_wa, name, key).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        });

        var first = await running.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(first.IsSuccess);
        Assert.NotNull(duplicate);
        Assert.False(duplicate.Value.IsSuccess);
        Assert.Equal(BuildingBlocks.Application.Results.ErrorCodes.OperationInProgress, duplicate.Value.Error.Code);
        Assert.Equal(1L, await Parents(name));
        Assert.Equal(1L, await CompletedReceipts());
    }

    // ---- TB-13: the transport fails while the commit batch is written ---------------------------------------------------

    [Fact]
    public async Task A_transport_failure_while_the_commit_is_sent_is_ambiguous_not_a_loss_before_the_commit()
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        var logs = new EventCapture();
        await using var relayed = Harness(logs, relay);
        await using var x = Start(relayed);

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "lost-while-sent", ct);
            relay.ResetAll(); // the provider does not know yet: it finds out while it writes or reads the commit batch
        }));

        Assert.IsAssignableFrom<NpgsqlException>(error);
        AssertNoRollbackClaim(error);
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "AmbiguousCommit", LogLevel.Error);
        Assert.Equal("commit execution", logged.Fields["Phase"]);
        Assert.Equal("lost", logged.Fields["Session"]);
        Assert.Equal(0L, await Parents("lost-while-sent")); // read afterwards: the server never received this COMMIT
        await AssertRecoveredAsync(x, "after-lost-while-sent", relayed);
    }

    // ---- TB-09: the session ends during the work ------------------------------------------------------------------------

    [Fact]
    public async Task A_session_terminated_during_the_work_is_a_loss_before_the_commit()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "lost-during-work", ct);
            var pid = await x.Probe.ExecuteInTenantTransactionAsync(
                c => x.Probe.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(c), ct);
            await _h.AdminScalarAsync("SELECT count(*) FROM (SELECT pg_terminate_backend($1)) t", pid);
            await WriteAsync(x.Probe, "never", ct); // the next command fails
        }));

        AssertProviderFailure(error); // the failure of that command
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "ConnectionLossBeforeCommit", LogLevel.Warning);
        Assert.Equal("before commit", logged.Fields["Phase"]);
        Assert.Equal("lost", logged.Fields["Session"]);
        Assert.Equal("unconfirmed", logged.Fields["Rollback"]);
        Assert.Empty(_logs.Of(EventCapture.TenantCleanup)); // the failed rollback is reported once, by the outcome event
        Assert.Equal(0L, await Parents("lost-during-work"));
        await AssertRecoveredAsync(x, "after-lost-during-work");
    }

    [Fact]
    public async Task A_swallowed_failure_on_a_terminated_session_is_refused_and_logged_as_a_loss_before_the_commit()
    {
        await using var x = Start();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "lost-swallowed-work", ct);
            var pid = await x.Probe.ExecuteInTenantTransactionAsync(
                c => x.Probe.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(c), ct);
            await _h.AdminScalarAsync("SELECT count(*) FROM (SELECT pg_terminate_backend($1)) t", pid);
            try
            {
                await x.Probe.ExecuteInTenantTransactionAsync(c => x.Probe.Database.ExecuteSqlAsync($"SELECT 1", c), ct);
            }
            catch (Exception)
            {
                // The wrong work under test.
            }
        }));

        // The executor did not commit, and it does not claim a rollback it could not confirm.
        Assert.Contains("Its rollback could not be confirmed", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rolled this transaction back", refused.Message, StringComparison.Ordinal);
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "ConnectionLossBeforeCommit", LogLevel.Warning);
        Assert.Equal("unconfirmed", logged.Fields["Rollback"]);
        Assert.Equal(0L, await Parents("lost-swallowed-work"));
        await AssertRecoveredAsync(x, "after-lost-swallowed-work");
    }

    // ---- TB-11: no sensitive text in the executor's events --------------------------------------------------------------

    [Fact]
    public async Task The_executors_events_never_contain_a_parameter_value_or_a_server_message()
    {
        await using var x = Start();

        // A server message that echoes a value (the trigger raises with the name), at COMMIT.
        var rejected = await Record.ExceptionAsync(() => CommitAsync(x, ct => WriteAsync(x.Probe, $"commit-fail-{Sentinel}", ct)));
        Assert.Contains(Sentinel, Assert.IsType<PostgresException>(rejected).MessageText, StringComparison.Ordinal); // the sentinel really was in the error

        // A failing statement whose parameter carries the value and whose server message echoes it, swallowed by the work.
        await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, async ct =>
        {
            try
            {
                await x.Probe.ExecuteInTenantTransactionAsync(c => x.Probe.Database.ExecuteSqlAsync($"SELECT ({Sentinel})::int", c), ct);
            }
            catch (PostgresException echoed)
            {
                Assert.Contains(Sentinel, echoed.MessageText, StringComparison.Ordinal);
            }
        }));

        Assert.Equal(2, _logs.Of(EventCapture.TenantOutcome).Count());
        _logs.AssertNeverContains(Sentinel, Category);
        _logs.AssertNeverContains(_wa.ToString(), Category);
    }
}
