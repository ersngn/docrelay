using System.Collections.Concurrent;
using System.Data.Common;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D §10/§14.B–C: real fault injection into the tenant executor's enlistment and cleanup, on real PostgreSQL with the
/// real runtime role, through the production <see cref="ITenantUnitOfWork.ExecuteAsync{T}"/> only (no test seam in the
/// executor). Faults come from a test tenant context whose change tracker or database facade throws once armed, from an
/// EF transaction interceptor that fails the adoption, from a terminated backend, and from a throwing logger. Cleanup
/// never changes the outcome, never masks the original exception, never skips the remaining steps, logs only the step
/// and the exception type, and a context that could not be reset stays unusable. With one physical connection, a later
/// transaction proves that the transaction and the connection were still disposed.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantTransactionFaultTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int CleanupEventId = 41002;
    private const string Detail = "synthetic cleanup failure with sensitive-looking detail user@example.test";

    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly EventLog _logs = new();
    private readonly Faults _faults = new();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantTransactionFaultTests));
        _h = Harness(_logs);
        await _h.SeedWorkspaceAsync(_wa);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    /// <summary>One physical connection, so a later transaction proves the previous one returned it to the pool.</summary>
    private MessagingHarness Harness(ILoggerProvider logs) => MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1, configureApi: s =>
    {
        s.AddLogging(b => b.AddProvider(logs));
        s.AddSingleton(_faults);
        s.AddTenantDbContext<FaultyContext>(ProbeDbContext.SchemaName);
        s.ConfigureDbContext<FaultyContext>(o => o.AddInterceptors(new AdoptionFault(_faults)));
    });

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    /// <summary>What the faulty context and the adoption interceptor do.</summary>
    internal sealed class Faults
    {
        public bool Tracker { get; set; }

        public bool Database { get; set; }

        public bool Adoption { get; set; }

        /// <summary>When the adoption fails, the database facade fails from then on as well (no reset possible).</summary>
        public bool AdoptionThenDatabase { get; set; }

        public void Disarm() => Tracker = Database = Adoption = AdoptionThenDatabase = false;

        /// <summary>When set, the next access to the faulty context's database facade signals <see cref="AtDatabase"/> and
        /// waits for the gate (once): it holds a join between its admission and its enlistment record.</summary>
        public ManualResetEventSlim? DatabaseGate;

        public TaskCompletionSource AtDatabase { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A tenant context (no entities of its own) whose change tracker or database facade throws once armed.</summary>
    internal sealed class FaultyContext(DbContextOptions<FaultyContext> options, IWorkspaceScope workspaceScope, Faults faults)
        : TenantDbContext(options, workspaceScope)
    {
        public override string Schema => ProbeDbContext.SchemaName;

        public override DatabaseFacade Database
        {
            get
            {
                if (Interlocked.Exchange(ref faults.DatabaseGate, null) is { } gate)
                {
                    faults.AtDatabase.TrySetResult();
                    gate.Wait(TimeSpan.FromSeconds(30));
                }

                return faults.Database ? throw new NotSupportedException(Detail) : base.Database;
            }
        }

        public override ChangeTracker ChangeTracker => faults.Tracker ? throw new NotSupportedException(Detail) : base.ChangeTracker;
    }

    /// <summary>Fails the adoption of the shared transaction (after the scope interceptor applied the scope).</summary>
    private sealed class AdoptionFault(Faults faults) : DbTransactionInterceptor
    {
        public override ValueTask<DbTransaction> TransactionUsedAsync(
            DbConnection connection, TransactionEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            if (faults.Adoption)
            {
                faults.Database |= faults.AdoptionThenDatabase;
                throw new NotSupportedException(Detail);
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed record Run(AsyncServiceScope Scope, ITenantUnitOfWork Executor, ProbeDbContext Probe, MessagingDbContext Messaging, FaultyContext Faulty)
        : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start(MessagingHarness? harness = null)
    {
        var scope = (harness ?? _h).Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var p = scope.ServiceProvider;
        return new Run(scope, p.GetRequiredService<ITenantUnitOfWork>(), p.GetRequiredService<ProbeDbContext>(),
            p.GetRequiredService<MessagingDbContext>(), p.GetRequiredService<FaultyContext>());
    }

    private Task WriteAsync(ProbeDbContext probe, string name, CancellationToken ct) =>
        probe.ExecuteInTenantTransactionAsync(async c =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = name });
            await probe.SaveChangesAsync(c);
        }, ct);

    /// <summary>Writes through the probe, enlists the faulty context, arms <paramref name="arm"/> after the joins, commits.</summary>
    private Task<int> CommitThenArmAsync(Run x, string name, Action arm) => x.Executor.ExecuteAsync(async ct =>
    {
        await WriteAsync(x.Probe, name, ct);
        await x.Faulty.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
        arm(); // the work is done: only the cleanup meets the fault
        return TransactionOutcome.Commit(42);
    }, Ct);

    private List<string> CleanupLogs(params string[] steps)
    {
        var lines = _logs.Lines.Where(l => l.EventId == CleanupEventId).ToList();
        Assert.All(lines, l =>
        {
            Assert.DoesNotContain("user@example.test", l.Message, StringComparison.Ordinal); // no exception detail
            Assert.Null(l.Exception); // the exception object (message, stack) is never logged
            Assert.Contains("the outcome stands", l.Message, StringComparison.Ordinal);
        });
        foreach (var step in steps)
        {
            Assert.Contains(lines, l => l.Message.Contains($"({step}, NotSupportedException)", StringComparison.Ordinal));
        }

        return lines.Select(static l => l.Message).ToList();
    }

    /// <summary>Rejected for being unusable (not merely for running outside a transaction): directly, and when it tries to
    /// join a new transaction, which that rejection then disqualifies.</summary>
    private async Task AssertUnusableAsync(Run x)
    {
        _faults.Disarm();
        var direct = await Assert.ThrowsAsync<InvalidOperationException>(() => x.Faulty.Database.SqlQuery<int>($"SELECT 1 AS \"Value\"").ToListAsync(Ct));
        Assert.Equal(TenantDbContext.UnusableMessage, direct.Message);
        InvalidOperationException? joined = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => x.Executor.ExecuteAsync(async ct =>
        {
            joined = await Assert.ThrowsAsync<InvalidOperationException>(() => x.Faulty.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct));
            return TransactionOutcome.Commit(0);
        }, Ct));
        Assert.Equal(TenantDbContext.UnusableMessage, joined!.Message);
    }

    /// <summary>The other contexts were reset, and the transaction and the single physical connection were disposed: a
    /// new transaction (needing that connection) joins and commits.</summary>
    private async Task AssertExecutorAndOtherContextsRecoveredAsync(Run x, string name)
    {
        _faults.Disarm();
        Assert.False(x.Executor.IsActive);
        Assert.Equal(7, await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, name, ct);
            await x.Messaging.ExecuteInTenantTransactionAsync(c => x.Messaging.Jobs.CountAsync(c), ct);
            return TransactionOutcome.Commit(7);
        }, Ct));
        Assert.Equal(1L, await Parents(name));
    }

    // ---------- cleanup after a commit ----------

    [Fact]
    public async Task A_change_tracker_failure_after_a_commit_keeps_the_commit_and_runs_every_remaining_step()
    {
        await using var x = Start();

        Assert.Equal(42, await CommitThenArmAsync(x, "commit-then-tracker-fails", () => _faults.Tracker = true));

        Assert.Equal(1L, await Parents("commit-then-tracker-fails"));
        Assert.Single(CleanupLogs(TenantUnitOfWork.Points.ClearTracker));
        await AssertUnusableAsync(x); // only the context that could not be reset fails closed …
        await AssertExecutorAndOtherContextsRecoveredAsync(x, "after-tracker-failure"); // … everything else was cleaned up
    }

    [Fact]
    public async Task A_context_reset_failure_after_a_commit_keeps_the_commit_and_runs_every_remaining_step()
    {
        await using var x = Start();

        Assert.Equal(42, await CommitThenArmAsync(x, "commit-then-reset-fails", () => _faults.Database = true));

        Assert.Equal(1L, await Parents("commit-then-reset-fails"));
        // Every database-facade step of that context failed and was attempted anyway.
        CleanupLogs(TenantUnitOfWork.Points.Detach, TenantUnitOfWork.Points.Savepoints, TenantUnitOfWork.Points.ConnectionReset);
        await AssertUnusableAsync(x);
        await AssertExecutorAndOtherContextsRecoveredAsync(x, "after-reset-failure");
    }

    /// <summary>A logger that fails while reporting a cleanup failure cannot turn the confirmed commit into an error.</summary>
    [Fact]
    public async Task A_failing_logger_during_cleanup_never_changes_a_confirmed_commit()
    {
        await using var throwing = Harness(new ThrowingLogs());
        await using var x = Start(throwing);

        Assert.Equal(42, await CommitThenArmAsync(x, "commit-logger-fails", () => _faults.Database = true));

        Assert.Equal(1L, await Parents("commit-logger-fails"));
        _faults.Disarm();
        Assert.False(x.Executor.IsActive);
    }

    // ---------- cleanup after a failure ----------

    [Fact]
    public async Task A_cleanup_failure_after_an_error_keeps_the_original_exception_and_rolls_back()
    {
        await using var x = Start();

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => x.Executor.ExecuteAsync<int>(async ct =>
        {
            await WriteAsync(x.Probe, "error-then-cleanup-fails", ct);
            await x.Faulty.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
            _faults.Database = true;
            throw new TimeZoneNotFoundException("original");
        }, Ct));

        Assert.Equal(0L, await Parents("error-then-cleanup-fails"));
        CleanupLogs(TenantUnitOfWork.Points.Detach);
        await AssertExecutorAndOtherContextsRecoveredAsync(x, "after-error-cleanup-failure");
    }

    [Fact]
    public async Task A_cleanup_failure_after_a_rollback_outcome_keeps_the_value_and_commits_nothing()
    {
        await using var x = Start();

        Assert.Equal(5, await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "rollback-then-cleanup-fails", ct);
            await x.Faulty.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct);
            _faults.Tracker = true;
            return TransactionOutcome.Rollback(5);
        }, Ct));

        Assert.Equal(0L, await Parents("rollback-then-cleanup-fails"));
        CleanupLogs(TenantUnitOfWork.Points.ClearTracker);
        await AssertUnusableAsync(x);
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
        await AssertExecutorAndOtherContextsRecoveredAsync(x, "after-connection-lost");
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

    // ---------- enlistment ----------

    [Fact]
    public async Task A_partially_enlisted_context_fails_the_transaction_and_is_reset_for_the_next_one()
    {
        await using var x = Start();

        await Assert.ThrowsAsync<InvalidOperationException>(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "partial-enlist", ct);
            _faults.Adoption = true; // the connection is switched and the scope applied, then the adoption fails
            await Assert.ThrowsAsync<NotSupportedException>(() => x.Faulty.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct));
            return TransactionOutcome.Commit(0); // refused: the failed enlistment disqualifies the transaction
        }, Ct));

        Assert.Equal(0L, await Parents("partial-enlist"));
        Assert.DoesNotContain(_logs.Lines, l => l.EventId == CleanupEventId); // it was reset without a failure …
        _faults.Disarm();
        Assert.Equal(1, await x.Executor.ExecuteAsync(async ct => // … and joins the next transaction normally
            TransactionOutcome.Commit(await x.Faulty.ExecuteInTenantTransactionAsync(c => x.Faulty.Database.SqlQuery<int>($"SELECT 1 AS \"Value\"").SingleAsync(c), ct)), Ct));
    }

    [Fact]
    public async Task A_partially_enlisted_context_that_cannot_be_reset_stays_unusable()
    {
        await using var x = Start();

        await Assert.ThrowsAsync<InvalidOperationException>(() => x.Executor.ExecuteAsync(async ct =>
        {
            _faults.Adoption = _faults.AdoptionThenDatabase = true;
            await Assert.ThrowsAsync<NotSupportedException>(() => x.Faulty.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct));
            return TransactionOutcome.Commit(0);
        }, Ct));

        CleanupLogs(TenantUnitOfWork.Points.Detach);
        await AssertUnusableAsync(x);
        await AssertExecutorAndOtherContextsRecoveredAsync(x, "after-partial-enlist");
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

    /// <summary>A logger that throws while logging the executor's cleanup event.</summary>
    private sealed class ThrowingLogs : ILoggerProvider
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
                if (eventId.Id == CleanupEventId)
                {
                    throw new InvalidOperationException("synthetic logger failure");
                }
            }
        }
    }

    // ---- P1-D final review §4: an operation still using the connection when the outcome is decided -------------------

    private async Task WaitForActiveAsync(string marker)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await _h.AdminScalarAsync(
            "SELECT count(*) FROM pg_stat_activity WHERE state = 'active' AND pid <> pg_backend_pid() AND position($1 in query) > 0", marker) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the child's command never reached the server");
            await Task.Delay(20, Ct);
        }
    }

    private static Task<int> BackendPidAsync(ProbeDbContext probe, CancellationToken ct) =>
        probe.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(ct);

    /// <summary>The single physical connection was not handed to the next transaction while (or because) it was used
    /// concurrently: the next transaction runs on a fresh backend and commits.</summary>
    private async Task AssertNextTransactionUsesAFreshConnectionAsync(int usedConcurrently, string name)
    {
        await using var next = Start();
        var pid = await next.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(next.Probe, name, ct);
            return TransactionOutcome.Commit(await BackendPidAsync(next.Probe, ct));
        }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.NotEqual(usedConcurrently, pid);
        Assert.Equal(1L, await Parents(name));
    }

    /// <summary>
    /// An unawaited child of the owner's flow still executes a command when the work returns Commit. The transaction is
    /// disqualified (never committed, partially or otherwise), the executor neither waits for the child nor touches the
    /// connection it is using (no blocking disposal, no corrupted protocol state), the context it shares is unusable,
    /// and the physical connection is never reused: the next transaction gets a fresh one.
    /// </summary>
    [Fact]
    public async Task A_command_still_running_when_the_work_returns_disqualifies_the_transaction_and_its_connection_is_never_reused()
    {
        await using var x = Start();
        var used = 0;
        Task<int>? child = null;
        var outcome = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "owner-before-child", ct);
            used = await BackendPidAsync(x.Probe, ct);
            child = Task.Run(() => x.Probe.Database.ExecuteSqlAsync(
                $"INSERT INTO tenancy_probe.parents (id, workspace_id, name) SELECT {Guid.CreateVersion7()}, {_wa}, 'child-in-flight' FROM pg_sleep(2)",
                CancellationToken.None));
            await WaitForActiveAsync("child-in-flight");
            return TransactionOutcome.Commit(1);
        }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.False(child!.IsCompleted); // decided without waiting for the child …
        Assert.Contains("rolled back, not committed", Assert.IsType<InvalidOperationException>(outcome).Message, StringComparison.Ordinal);
        Assert.Null(await Record.ExceptionAsync(() => child.WaitAsync(TimeSpan.FromSeconds(30), Ct))); // … and without disturbing it

        Assert.Equal(0L, await Parents("owner-before-child"));
        Assert.Equal(0L, await Parents("child-in-flight"));
        var direct = await Assert.ThrowsAsync<InvalidOperationException>(() => BackendPidAsync(x.Probe, Ct));
        Assert.Equal(TenantDbContext.UnusableMessage, direct.Message);
        await AssertNextTransactionUsesAFreshConnectionAsync(used, "after-command-in-flight");
    }

    /// <summary>The same for a reader the child keeps open (the connection is fetching): it is released only when the
    /// child disposes the reader.</summary>
    [Fact]
    public async Task A_reader_still_open_when_the_work_returns_disqualifies_the_transaction_and_its_connection_is_never_reused()
    {
        await using var x = Start();
        var used = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? child = null;
        var outcome = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "owner-before-reader", ct);
            used = await BackendPidAsync(x.Probe, ct);
            child = Task.Run(async () =>
            {
                await foreach (var _ in x.Probe.Database.SqlQuery<int>($"SELECT g AS \"Value\" FROM generate_series(1, 100000) g").AsAsyncEnumerable())
                {
                    reading.TrySetResult();
                    await release.Task;
                    break;
                }
            });
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            return TransactionOutcome.Commit(1);
        }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.False(child!.IsCompleted);
        Assert.Contains("rolled back, not committed", Assert.IsType<InvalidOperationException>(outcome).Message, StringComparison.Ordinal);
        release.SetResult();
        Assert.Null(await Record.ExceptionAsync(() => child.WaitAsync(TimeSpan.FromSeconds(30), Ct)));

        Assert.Equal(0L, await Parents("owner-before-reader"));
        await AssertNextTransactionUsesAFreshConnectionAsync(used, "after-reader-in-flight");
    }

    /// <summary>
    /// A join admitted before the outcome was decided but whose enlistment comes after the cleanup took the records (held
    /// here between its admission and its record): its record is refused, so the context is never changed after the
    /// final reset (no ended connection, savepoints still on) and stays usable.
    /// </summary>
    [Fact]
    public async Task A_join_that_records_its_enlistment_after_the_cleanup_is_refused_and_leaves_its_context_untouched()
    {
        await using var x = Start();
        using var gate = new ManualResetEventSlim();
        Task? late = null;
        var outcome = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct =>
        {
            _faults.DatabaseGate = gate;
            late = Task.Run(() => x.Faulty.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, CancellationToken.None));
            await _faults.AtDatabase.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); // admitted, holding the lease, not recorded
            return TransactionOutcome.Commit(1);
        }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.IsType<InvalidOperationException>(outcome); // a running operation disqualified it
        gate.Set();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => late!.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Contains("has ended; no context can enlist", refused.Message, StringComparison.Ordinal);
        Assert.True(x.Faulty.Database.AutoSavepointsEnabled);
        Assert.Null(x.Faulty.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, x.Faulty.Database.GetDbConnection().State);
        await AssertExecutorAndOtherContextsRecoveredAsync(x, "after-late-record");
    }
}
