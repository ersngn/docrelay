using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// Fault injection for the control-plane executor (owner's final review §2/§3), on real PostgreSQL with the real
/// <c>docrelay_control</c> role: cleanup failures never change an operation's outcome; an aborted transaction is never
/// reported as committed; a failing commit is reported as a failure.
/// </summary>
public sealed class ControlPlaneFaultTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;
    private Guid _account;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ControlPlaneFaultTests));
        _h = IdentityHarness.Create(db);
        Assert.True((await _h.RegisterAsync("owner@example.test")).IsSuccess);
        _account = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<string> StampAsync() => Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

    /// <summary>A control-plane context whose reset fails once armed (its database facade throws).</summary>
    private sealed class FaultyContext(DbContextOptions<FaultyContext> options) : DbContext(options)
    {
        public bool Armed { get; set; }

        public override DatabaseFacade Database => Armed ? throw new NotSupportedException("synthetic cleanup failure") : base.Database;

        public static FaultyContext Create() => new(new DbContextOptionsBuilder<FaultyContext>().UseNpgsql("Host=enlisted-only").Options);
    }

    private sealed record Harness(ControlPlaneTransaction Transaction, IdentityModuleDbContext Identity, FaultyContext Faulty, CapturingLoggerProvider Logs);

    /// <summary>A logger provider whose loggers throw: cleanup logging must never change an outcome.</summary>
    private sealed class ThrowingLoggerProvider : ILoggerProvider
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

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                throw new InvalidProgramException("synthetic logger failure");
        }
    }

    private (ControlPlaneDataSource Source, Harness Executor, ILoggerFactory Factory) Create(bool throwingLogs = false)
    {
        var source = ControlPlaneDataSource.Create(db.ControlConnectionString);
        var logs = new CapturingLoggerProvider();
        var factory = throwingLogs
            ? LoggerFactory.Create(b => b.AddProvider(new ThrowingLoggerProvider()))
            : LoggerFactory.Create(b => b.AddProvider(logs));
        var identity = SettingProbe.CreateContext();
        var faulty = FaultyContext.Create();
        var transaction = new ControlPlaneTransaction(source, [new SettingProbe(identity), new SettingProbe(faulty)], factory.CreateLogger<ControlPlaneTransaction>());
        return (source, new Harness(transaction, identity, faulty, logs), factory);
    }

    private Task WriteStampAsync(DbContext identity, string stamp, CancellationToken ct) =>
        identity.Set<DocRelayUser>().Where(u => u.Id == _account).ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, stamp), ct);

    [Fact]
    public async Task A_cleanup_failure_after_a_commit_never_reports_the_commit_as_failed()
    {
        var (source, x, factory) = Create();
        await using var _ = source;
        using var __ = factory;

        var value = await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Identity, "committed", ct);
            x.Faulty.Armed = true; // the commit succeeds; resetting this context then throws
            return TransactionOutcome.Commit(42);
        }, Ct);

        Assert.Equal(42, value);
        Assert.Equal("committed", await StampAsync());
        var logged = Assert.Single(x.Logs.Lines, l => l.Contains("cleanup failed", StringComparison.Ordinal));
        Assert.Contains("(context reset, NotSupportedException)", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic cleanup failure", logged, StringComparison.Ordinal); // no exception detail

        // The context that could not be reset fails closed; the executor itself was released.
        x.Faulty.Armed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(0)), Ct));
    }

    [Fact]
    public async Task A_cleanup_failure_after_an_error_keeps_the_original_exception_and_rolls_back()
    {
        var (source, x, factory) = Create();
        await using var _ = source;
        using var __ = factory;
        var before = await StampAsync();

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => x.Transaction.ExecuteAsync<int>(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Identity, "never", ct);
            x.Faulty.Armed = true;
            throw new TimeZoneNotFoundException("original");
        }, Ct));

        Assert.Equal(before, await StampAsync());
    }

    [Fact]
    public async Task A_cleanup_failure_after_a_rollback_outcome_keeps_the_value_and_commits_nothing()
    {
        var (source, x, factory) = Create();
        await using var _ = source;
        using var __ = factory;
        var before = await StampAsync();

        Assert.Equal(5, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Identity, "never", ct);
            x.Faulty.Armed = true;
            return TransactionOutcome.Rollback(5);
        }, Ct));

        Assert.Equal(before, await StampAsync());
    }

    /// <summary>
    /// Demonstrated before the fix (owner's final review §3): work that caught a database error and returned Commit was
    /// reported as committed while PostgreSQL had silently rolled the aborted transaction back.
    /// </summary>
    [Fact]
    public async Task A_commit_after_a_caught_database_error_is_refused_and_nothing_is_committed()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var before = await StampAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(context, "lost", ct);
            // A pending account with a display name violates ck_users_activation_state: PostgreSQL aborts the transaction.
            await Assert.ThrowsAnyAsync<Exception>(() =>
                context.Set<DocRelayUser>().Where(u => u.Id == _account).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, "x"), ct));
            return TransactionOutcome.Commit(1);
        }, Ct));

        // P1-D.1 (I7): refused by the command guard's record, before the verified commit runs (which would add a 25P02 inner).
        Assert.Null(refused.InnerException);
        Assert.Equal(before, await StampAsync());
        // The next transaction of the same scope starts clean.
        Assert.Equal(1, await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped,
            async ct => TransactionOutcome.Rollback(await context.Set<DocRelayUser>().CountAsync(ct)), Ct));
    }

    [Fact]
    public async Task A_failing_commit_is_reported_as_a_failure_never_as_success()
    {
        var (source, x, factory) = Create();
        await using var _ = source;
        using var __ = factory;
        var before = await StampAsync();

        // The connection dies after the work and before COMMIT: the caller must see an error, and it is the provider's
        // failure, not the aborted-transaction refusal (P1-D.1, I5).
        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Identity, "uncommitted", ct);
            var pid = (await x.Identity.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").ToListAsync(ct)).Single();
            await Admin.ExecAsync(db, "SELECT pg_terminate_backend($1)", pid);
            return TransactionOutcome.Commit(1);
        }, Ct));
        Assert.NotNull(error);
        Assert.False(error is InvalidOperationException && error.Message.Contains("cannot commit", StringComparison.Ordinal));
        Assert.False(error.InnerException is PostgresException { SqlState: PostgresErrorCodes.InFailedSqlTransaction });

        Assert.Equal(before, await StampAsync());
        // Cleanup of the broken connection did not throw over the failure, and the executor is usable again.
        Assert.Equal(3, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
    }

    // ---- P1-D.1 -------------------------------------------------------------------------------------------------------

    /// <summary>T5 (I7): a cancelled command the work swallows is recorded by the guard's CommandCanceled hook; the commit
    /// is refused before the verified commit runs (no 25P02 inner), and nothing commits.</summary>
    [Fact]
    public async Task A_swallowed_cancelled_command_is_refused_by_the_guard_before_the_verified_commit()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var before = await StampAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(context, "lost-cancelled", ct);
            using var local = new CancellationTokenSource();
            var sleeping = context.Database.SqlQuery<int>($"SELECT 1 AS \"Value\" FROM pg_sleep(30)").ToListAsync(local.Token);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (await Admin.ScalarAsync<long>(db,
                "SELECT count(*) FROM pg_stat_activity WHERE state = 'active' AND usename = 'docrelay_control' AND datname = current_database() AND query LIKE '%pg_sleep(30)%'") == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "the sleeping command never reached the server");
                await Task.Delay(20, ct);
            }

            local.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sleeping);
            return TransactionOutcome.Commit(1);
        }, Ct));

        Assert.Contains("cannot commit", refused.Message, StringComparison.Ordinal);
        Assert.Null(refused.InnerException);
        Assert.Equal(before, await StampAsync());
    }

    /// <summary>T13 (I4): a cleanup failure never replaces the verified commit's refusal.</summary>
    [Fact]
    public async Task A_cleanup_failure_after_a_refused_commit_keeps_the_refusal()
    {
        var (source, x, factory) = Create();
        await using var _ = source;
        using var __ = factory;
        var before = await StampAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Identity, "lost-cleanup", ct);
            try
            {
                await x.Identity.Database.SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct);
            }
            catch (Exception)
            {
                // Swallowed mid-stream failure.
            }

            x.Faulty.Armed = true;
            return TransactionOutcome.Commit(1);
        }, Ct));

        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(refused.InnerException).SqlState);
        Assert.Equal(before, await StampAsync());
        Assert.Contains(x.Logs.Lines, l => l.Contains("(context reset, NotSupportedException)", StringComparison.Ordinal));
    }

    /// <summary>I4 (owner requirement: cleanup logging never replaces an outcome): with a logger that throws, a cleanup
    /// failure after a confirmed commit still returns the value, and after a refusal the refusal still stands.</summary>
    [Fact]
    public async Task A_throwing_logger_during_cleanup_never_changes_the_outcome()
    {
        var (source, x, factory) = Create(throwingLogs: true);
        await using var _ = source;
        using var __ = factory;

        Assert.Equal(42, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Identity, "committed-throwing-logger", ct);
            x.Faulty.Armed = true; // the reset fails after the commit, and logging that failure throws
            return TransactionOutcome.Commit(42);
        }, Ct));
        Assert.Equal("committed-throwing-logger", await StampAsync());

        x.Faulty.Armed = false;
        var (source2, y, factory2) = Create(throwingLogs: true);
        await using var ___ = source2;
        using var ____ = factory2;
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => y.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(y.Identity, "lost-throwing-logger", ct);
            try
            {
                await y.Identity.Database.SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct);
            }
            catch (Exception)
            {
                // Swallowed mid-stream failure.
            }

            y.Faulty.Armed = true;
            return TransactionOutcome.Commit(1);
        }, Ct));
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(refused.InnerException).SqlState);
        Assert.Equal("committed-throwing-logger", await StampAsync());
    }
}
