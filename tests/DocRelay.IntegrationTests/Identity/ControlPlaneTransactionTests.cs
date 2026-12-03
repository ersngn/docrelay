using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// The control-plane transaction executor (ADR-015 Amendment A4, owner decision Q7 of the remediation) on real PostgreSQL
/// with the real <c>docrelay_control</c> role: explicit commit and rollback outcomes, flushing of staged changes only on
/// commit, rollback on exceptions and cancellation, no nesting, fail-closed use outside a transaction, and clean
/// sequential reuse (change tracker, connection, user setting) within one DI scope.
/// </summary>
public sealed class ControlPlaneTransactionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;
    private Guid _account;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ControlPlaneTransactionTests));
        _h = IdentityHarness.Create(db);
        Assert.True((await _h.RegisterAsync("owner@example.test")).IsSuccess);
        _account = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
        await Admin.ExecAsync(db, "DELETE FROM identity.outbound_messages");
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private VerificationEmail Email() =>
        new(_account, "owner@example.test", "en", "synthetic-token", DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow);

    private Task<long> QueuedAsync() => Admin.CountAsync(db, "identity.outbound_messages");

    [Fact]
    public async Task A_commit_outcome_flushes_staged_changes_and_commits()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var queue = scope.ServiceProvider.GetRequiredService<IVerificationEmailQueue>();

        var value = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), _ =>
        {
            queue.Enqueue(Email());
            return Task.FromResult(TransactionOutcome.Commit(42));
        }, Ct);

        Assert.Equal(42, value);
        Assert.Equal(1L, await QueuedAsync());
        Assert.Empty(scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>().ChangeTracker.Entries());
    }

    [Fact]
    public async Task A_rollback_outcome_never_flushes_and_discards_staged_changes()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var queue = scope.ServiceProvider.GetRequiredService<IVerificationEmailQueue>();

        await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), _ =>
        {
            queue.Enqueue(Email());
            return Task.FromResult(TransactionOutcome.Rollback(0));
        }, Ct);

        Assert.Equal(0L, await QueuedAsync());
        Assert.Empty(scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>().ChangeTracker.Entries());

        // A later transaction of the same scope commits only its own work (nothing stale is flushed with it).
        await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), _ => Task.FromResult(TransactionOutcome.Commit(0)), Ct);
        Assert.Equal(0L, await QueuedAsync());
    }

    [Fact]
    public async Task Immediate_writes_of_a_rolled_back_transaction_are_undone()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var before = await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

        await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            Assert.Equal(1, await context.Set<DocRelayUser>().Where(u => u.Id == _account)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, "rolled-back"), ct));
            return TransactionOutcome.Rollback(0);
        }, Ct);

        Assert.Equal(before, await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users"));
    }

    [Fact]
    public async Task An_exception_rolls_back_rethrows_and_leaves_the_scope_reusable()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var queue = scope.ServiceProvider.GetRequiredService<IVerificationEmailQueue>();

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => transaction.ExecuteAsync<int>(ControlPlaneTransactionOptions.ForUser(_account), _ =>
        {
            queue.Enqueue(Email());
            throw new TimeZoneNotFoundException("synthetic");
        }, Ct));
        Assert.Equal(0L, await QueuedAsync());

        await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), _ =>
        {
            queue.Enqueue(Email());
            return Task.FromResult(TransactionOutcome.Commit(0));
        }, Ct);
        Assert.Equal(1L, await QueuedAsync());
    }

    [Fact]
    public async Task A_failing_flush_at_commit_rolls_back_everything_and_clears_the_tracker()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var queue = scope.ServiceProvider.GetRequiredService<IVerificationEmailQueue>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var before = await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

        // Unscoped: outbound_self_insert's WITH CHECK needs app.user_id = user_id, so the flush fails at commit time,
        // after an immediate write that must be undone with it.
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await context.Set<DocRelayUser>().Where(u => u.Id == _account).ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, "partial"), ct);
            queue.Enqueue(Email());
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(0L, await QueuedAsync());
        Assert.Equal(before, await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users"));
        Assert.Empty(context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Cancellation_before_commit_rolls_back()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var queue = scope.ServiceProvider.GetRequiredService<IVerificationEmailQueue>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), _ =>
        {
            queue.Enqueue(Email());
            cancellation.Cancel();
            return Task.FromResult(TransactionOutcome.Commit(0));
        }, cancellation.Token));
        Assert.Equal(0L, await QueuedAsync());

        // Cancelled before it starts: no transaction, nothing leaked, the scope still works.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Commit(0)), cancellation.Token));
        Assert.Equal(7, await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(7)), Ct));
    }

    [Fact]
    public async Task Transactions_do_not_nest()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            TransactionOutcome.Commit(await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped,
                _ => Task.FromResult(TransactionOutcome.Commit(0)), ct)), Ct));
    }

    [Fact]
    public async Task Contexts_fail_closed_outside_a_control_plane_transaction()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Set<DocRelayUser>().Select(u => u.Id).ToListAsync(Ct));
        Assert.Single(await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped,
            async ct => TransactionOutcome.Rollback(await context.Set<DocRelayUser>().Select(u => u.Id).ToListAsync(ct)), Ct));
        // After the transaction ended the context holds no live connection or transaction: still refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Set<DocRelayUser>().Select(u => u.Id).ToListAsync(Ct));
    }

    [Fact]
    public void A_user_scope_needs_a_server_established_id() =>
        Assert.Throws<ArgumentException>(() => ControlPlaneTransactionOptions.ForUser(Guid.Empty));

    /// <summary>
    /// Defense in depth (ADR-015 A3.2/A4): a token write that bypasses the issuer is re-checked by the store under the
    /// locks. Here a second issuance inside the cooldown is refused and nothing changes.
    /// </summary>
    [Fact]
    public async Task The_token_store_refuses_a_policy_violating_write_from_any_caller()
    {
        var before = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens");
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var tokens = scope.ServiceProvider.GetRequiredService<IVerificationTokenStore>();
        var service = scope.ServiceProvider.GetRequiredService<IVerificationTokenService>();
        var clock = scope.ServiceProvider.GetRequiredService<IVerificationClock>();
        var settings = scope.ServiceProvider.GetRequiredService<DocRelay.Identity.Domain.Verification.IssuanceSettings>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), async ct =>
        {
            var stored = await tokens.ReadForUpdateAsync(_account, ct);
            var now = await clock.UtcNowAsync(ct);
            var issued = service.Issue(_account, DocRelay.Identity.Domain.Verification.VerificationIssuancePolicy.Plan(stored, now, settings));
            await tokens.SaveAsync(_account, stored, issued.State, ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(before, await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens"));
    }
}
