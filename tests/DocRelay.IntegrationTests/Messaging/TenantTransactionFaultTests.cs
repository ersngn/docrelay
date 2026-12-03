using System.Collections.Concurrent;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D §10/§14.B–C: fault injection into the tenant executor's enlistment and cleanup, on real PostgreSQL with the real
/// runtime role. Each cleanup step is injected independently through the executor's test-only fault hook
/// (<c>TenantUnitOfWork.FaultPoint</c>, internal, null in production): cleanup never changes the outcome, never masks the
/// original exception, never skips the remaining steps, logs only the step and the exception type, and a context that
/// could not be reset stays unusable.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantTransactionFaultTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int CleanupEventId = 41002;
    private const string Detail = "synthetic cleanup failure with sensitive-looking detail user@example.test";

    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly EventLog _logs = new();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantTransactionFaultTests));
        _h = MessagingHarness.Create(db, configureApi: s => s.AddLogging(b => b.AddProvider(_logs)));
        await _h.SeedWorkspaceAsync(_wa);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    /// <summary>Records every fault point the executor reaches and throws at the armed ones.</summary>
    private sealed class Faults
    {
        private readonly HashSet<(string Point, Type? Context)> _armed = [];

        public List<(string Point, Type? Context)> Reached { get; } = [];

        public void Arm(string point, Type? context = null) => _armed.Add((point, context));

        public void Disarm() => _armed.Clear();

        public void Hook(string point, DbContext? context)
        {
            Reached.Add((point, context?.GetType()));
            if (_armed.Contains((point, context?.GetType())) || _armed.Contains((point, null)))
            {
                throw new NotSupportedException(Detail);
            }
        }

        public bool ReachedAfter(string failed, Type? failedContext, string later, Type? laterContext)
        {
            var at = Reached.IndexOf((failed, failedContext));
            return at >= 0 && Reached.Skip(at + 1).Contains((later, laterContext));
        }
    }

    private sealed class Run(AsyncServiceScope scope, Faults faults) : IAsyncDisposable
    {
        public TenantUnitOfWork Executor { get; } = scope.ServiceProvider.GetRequiredService<TenantUnitOfWork>();

        public ProbeDbContext Probe { get; } = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        public MessagingDbContext Messaging { get; } = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        public Faults Faults { get; } = faults;

        public ValueTask DisposeAsync() => scope.DisposeAsync();
    }

    private Run Start()
    {
        var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var faults = new Faults();
        var run = new Run(scope, faults);
        run.Executor.FaultPoint = faults.Hook;
        return run;
    }

    private Task WriteAsync(ProbeDbContext probe, string name, CancellationToken ct) =>
        probe.ExecuteInTenantTransactionAsync(async c =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = name });
            await probe.SaveChangesAsync(c);
        }, ct);

    private Task<int> CommitBothAsync(Run x, string name) => x.Executor.ExecuteAsync(async ct =>
    {
        await WriteAsync(x.Probe, name, ct);
        await x.Messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
        return TransactionOutcome.Commit(42);
    }, Ct);

    private string SingleCleanupLog(string step)
    {
        var line = Assert.Single(_logs.Lines, l => l.EventId == CleanupEventId && l.Message.Contains($"({step}, NotSupportedException)", StringComparison.Ordinal));
        Assert.DoesNotContain("user@example.test", line.Message, StringComparison.Ordinal); // no exception detail
        Assert.Null(line.Exception); // the exception object (message, stack) is never logged
        return line.Message;
    }

    /// <summary>Rejected for being unusable (not merely for running outside a transaction): directly, and when it tries to
    /// join a new transaction.</summary>
    private static async Task AssertUnusableAsync(Run x)
    {
        x.Faults.Disarm();
        var direct = await Assert.ThrowsAsync<InvalidOperationException>(() => x.Probe.Parents.CountAsync(Ct));
        Assert.Equal(TenantDbContext.UnusableMessage, direct.Message);
        InvalidOperationException? joined = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => x.Executor.ExecuteAsync(async ct =>
        {
            joined = await Assert.ThrowsAsync<InvalidOperationException>(() => x.Probe.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct));
            return TransactionOutcome.Commit(0); // refused: the failed enlistment disqualifies the transaction
        }, Ct));
        Assert.Equal(TenantDbContext.UnusableMessage, joined!.Message);
    }

    // ---------- cleanup after a commit ----------

    [Fact]
    public async Task A_context_reset_failure_after_a_commit_keeps_the_commit_and_runs_every_remaining_step()
    {
        await using var x = Start();
        x.Faults.Arm(TenantUnitOfWork.Points.Detach, typeof(ProbeDbContext));

        Assert.Equal(42, await CommitBothAsync(x, "commit-then-detach-fails"));

        Assert.Equal(1L, await Parents("commit-then-detach-fails"));
        Assert.Contains("the outcome stands", SingleCleanupLog(TenantUnitOfWork.Points.Detach), StringComparison.Ordinal);
        foreach (var later in new (string, Type?)[]
                 {
                     (TenantUnitOfWork.Points.ConnectionReset, typeof(ProbeDbContext)),
                     (TenantUnitOfWork.Points.Detach, typeof(MessagingDbContext)),
                     (TenantUnitOfWork.Points.ConnectionReset, typeof(MessagingDbContext)),
                     (TenantUnitOfWork.Points.TransactionDispose, null),
                     (TenantUnitOfWork.Points.ConnectionDispose, null),
                 })
        {
            Assert.True(x.Faults.ReachedAfter(TenantUnitOfWork.Points.Detach, typeof(ProbeDbContext), later.Item1, later.Item2), $"{later} was skipped");
        }

        Assert.False(x.Executor.IsActive);
        await AssertUnusableAsync(x); // only the context that could not be reset fails closed …
        Assert.Equal(7, await x.Executor.ExecuteAsync(async ct => // … the other context and the executor work again
        {
            await x.Messaging.ExecuteInTenantTransactionAsync(c => x.Messaging.Jobs.CountAsync(c), ct);
            return TransactionOutcome.Commit(7);
        }, Ct));
    }

    [Theory]
    [InlineData(TenantUnitOfWork.Points.TransactionDispose, false)]
    [InlineData(TenantUnitOfWork.Points.ConnectionDispose, false)]
    [InlineData(TenantUnitOfWork.Points.Savepoints, true)]
    [InlineData(TenantUnitOfWork.Points.ConnectionReset, true)]
    public async Task Any_single_cleanup_step_failure_after_a_commit_keeps_the_commit(string step, bool perContext)
    {
        await using var x = Start();
        x.Faults.Arm(step, perContext ? typeof(ProbeDbContext) : null);

        Assert.Equal(42, await CommitBothAsync(x, "commit-then-" + step));

        Assert.Equal(1L, await Parents("commit-then-" + step));
        SingleCleanupLog(step);
        if (step == TenantUnitOfWork.Points.TransactionDispose)
        {
            Assert.True(x.Faults.ReachedAfter(step, null, TenantUnitOfWork.Points.ConnectionDispose, null));
        }

        if (perContext)
        {
            await AssertUnusableAsync(x); // a context that could not be fully reset fails closed
        }

        x.Faults.Disarm();
        Assert.Equal(1, await x.Executor.ExecuteAsync(async ct => // the executor was released and works again
        {
            await x.Messaging.ExecuteInTenantTransactionAsync(c => x.Messaging.Jobs.CountAsync(c), ct);
            return TransactionOutcome.Commit(1);
        }, Ct));
    }

    // ---------- cleanup after a failure ----------

    [Fact]
    public async Task A_cleanup_failure_after_an_error_keeps_the_original_exception_and_rolls_back()
    {
        await using var x = Start();
        x.Faults.Arm(TenantUnitOfWork.Points.Detach, typeof(ProbeDbContext));

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => x.Executor.ExecuteAsync<int>(async ct =>
        {
            await WriteAsync(x.Probe, "error-then-cleanup-fails", ct);
            throw new TimeZoneNotFoundException("original");
        }, Ct));

        Assert.Equal(0L, await Parents("error-then-cleanup-fails"));
        SingleCleanupLog(TenantUnitOfWork.Points.Detach);
    }

    [Fact]
    public async Task A_rollback_failure_keeps_the_original_exception_and_still_disposes_everything()
    {
        await using var x = Start();
        x.Faults.Arm(TenantUnitOfWork.Points.Rollback);

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => x.Executor.ExecuteAsync<int>(async ct =>
        {
            await WriteAsync(x.Probe, "rollback-fails", ct);
            throw new TimeZoneNotFoundException("original");
        }, Ct));

        Assert.Equal(0L, await Parents("rollback-fails")); // the disposed connection discards the open transaction
        SingleCleanupLog(TenantUnitOfWork.Points.Rollback);
        Assert.True(x.Faults.ReachedAfter(TenantUnitOfWork.Points.Rollback, null, TenantUnitOfWork.Points.ConnectionDispose, null));
    }

    /// <summary>A real broken connection during the work: the rollback cannot reach the server, the original exception
    /// still wins and the next transaction gets a healthy connection.</summary>
    [Fact]
    public async Task A_connection_lost_during_the_work_keeps_the_original_exception_and_the_executor_recovers()
    {
        await using var x = Start();

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => x.Executor.ExecuteAsync<int>(async ct =>
        {
            await WriteAsync(x.Probe, "connection-lost", ct);
            var pid = await x.Probe.ExecuteInTenantTransactionAsync(c => x.Probe.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(c), ct);
            await _h.AdminScalarAsync("SELECT count(*) FROM (SELECT pg_terminate_backend($1)) t", pid);
            throw new TimeZoneNotFoundException("original");
        }, Ct));

        Assert.Equal(0L, await Parents("connection-lost"));
        Assert.Equal(3, await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "after-connection-lost", ct);
            return TransactionOutcome.Commit(3);
        }, Ct));
        Assert.Equal(1L, await Parents("after-connection-lost"));
    }

    [Fact]
    public async Task A_change_tracker_reset_failure_after_a_rollback_leaves_that_context_unusable()
    {
        await using var x = Start();
        x.Faults.Arm(TenantUnitOfWork.Points.ClearTracker, typeof(ProbeDbContext));

        Assert.Equal(5, await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "rollback-then-clear-fails", ct);
            return TransactionOutcome.Rollback(5);
        }, Ct));

        Assert.Equal(0L, await Parents("rollback-then-clear-fails"));
        SingleCleanupLog(TenantUnitOfWork.Points.ClearTracker);
        await AssertUnusableAsync(x);
    }

    // ---------- enlistment ----------

    [Fact]
    public async Task A_partially_enlisted_context_fails_the_transaction_and_is_reset_for_the_next_one()
    {
        await using var x = Start();
        x.Faults.Arm(TenantUnitOfWork.Points.Enlist, typeof(MessagingDbContext)); // after the connection switch, before adoption

        await Assert.ThrowsAsync<InvalidOperationException>(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "partial-enlist", ct);
            await Assert.ThrowsAsync<NotSupportedException>(() => x.Messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct));
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(0L, await Parents("partial-enlist"));
        Assert.Contains((TenantUnitOfWork.Points.Detach, typeof(MessagingDbContext)), x.Faults.Reached); // it was cleaned up
        x.Faults.Disarm();
        Assert.Equal(0, await x.Executor.ExecuteAsync(async ct => // and joins the next transaction normally
            TransactionOutcome.Commit(await x.Messaging.ExecuteInTenantTransactionAsync(c => x.Messaging.Jobs.CountAsync(c), ct)), Ct));
    }

    [Fact]
    public async Task A_partially_enlisted_context_that_cannot_be_reset_stays_unusable()
    {
        await using var x = Start();
        x.Faults.Arm(TenantUnitOfWork.Points.Enlist, typeof(ProbeDbContext));
        x.Faults.Arm(TenantUnitOfWork.Points.Detach, typeof(ProbeDbContext));

        await Assert.ThrowsAsync<InvalidOperationException>(() => x.Executor.ExecuteAsync(async ct =>
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => WriteAsync(x.Probe, "never", ct));
            return TransactionOutcome.Commit(0);
        }, Ct));

        await AssertUnusableAsync(x);
    }

    /// <summary>
    /// A context joining an aborted transaction cannot apply its scope (25P02). The interceptor reports that to the
    /// executor and never ends the executor's transaction behind it, so the executor's own rollback succeeds (no cleanup
    /// failure) and nothing commits.
    /// </summary>
    [Fact]
    public async Task A_scope_failure_while_joining_never_ends_the_executors_transaction_behind_it()
    {
        await using var x = Start();

        await Assert.ThrowsAsync<InvalidOperationException>(() => x.Executor.ExecuteAsync(async ct =>
        {
            await x.Probe.ExecuteInTenantTransactionAsync(async c =>
            {
                x.Probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "join-after-abort" });
                await x.Probe.SaveChangesAsync(c);
                try
                {
                    await x.Probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", c);
                }
                catch (Npgsql.PostgresException)
                {
                }
            }, ct);
            var join = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => x.Messaging.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct));
            Assert.Equal(Npgsql.PostgresErrorCodes.InFailedSqlTransaction, join.SqlState);
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(0L, await Parents("join-after-abort"));
        Assert.DoesNotContain(_logs.Lines, l => l.EventId == CleanupEventId);
    }

    /// <summary>Captures structured log events (id, rendered message, exception object).</summary>
    private sealed class EventLog : ILoggerProvider
    {
        public ConcurrentQueue<(int EventId, string Message, Exception? Exception)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(Lines);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<(int, string, Exception?)> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue((eventId.Id, formatter(state, exception), exception));
        }
    }
}
