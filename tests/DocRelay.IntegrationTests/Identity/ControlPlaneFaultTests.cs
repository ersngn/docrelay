using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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

    private (ControlPlaneDataSource Source, Harness Executor, ILoggerFactory Factory) Create()
    {
        var source = ControlPlaneDataSource.Create(db.ControlConnectionString);
        var logs = new CapturingLoggerProvider();
        var factory = LoggerFactory.Create(b => b.AddProvider(logs));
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

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(context, "lost", ct);
            // A pending account with a display name violates ck_users_activation_state: PostgreSQL aborts the transaction.
            await Assert.ThrowsAnyAsync<Exception>(() =>
                context.Set<DocRelayUser>().Where(u => u.Id == _account).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, "x"), ct));
            return TransactionOutcome.Commit(1);
        }, Ct));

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

        // The connection dies after the work and before COMMIT: the caller must see an error.
        await Assert.ThrowsAnyAsync<Exception>(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Identity, "uncommitted", ct);
            var pid = (await x.Identity.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").ToListAsync(ct)).Single();
            await Admin.ExecAsync(db, "SELECT pg_terminate_backend($1)", pid);
            return TransactionOutcome.Commit(1);
        }, Ct));

        Assert.Equal(before, await StampAsync());
        // Cleanup of the broken connection did not throw over the failure, and the executor is usable again.
        Assert.Equal(3, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
    }
}
