using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Verification;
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

    [Fact]
    public async Task An_exception_after_an_immediate_write_rolls_it_back()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var before = await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

        await Assert.ThrowsAsync<TimeZoneNotFoundException>(() => transaction.ExecuteAsync<int>(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await context.Set<DocRelayUser>().Where(u => u.Id == _account).ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, "partial"), ct);
            throw new TimeZoneNotFoundException("synthetic");
        }, Ct));

        Assert.Equal(before, await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users"));
    }

    [Fact]
    public async Task Cancellation_after_immediate_writes_only_rolls_back_before_the_commit()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var before = await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await context.Set<DocRelayUser>().Where(u => u.Id == _account).ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, "cancelled"), ct);
            await cancellation.CancelAsync();
            return TransactionOutcome.Commit(0); // nothing staged: only the pre-commit check can stop it
        }, cancellation.Token));

        Assert.Equal(before, await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users"));
    }

    [Fact]
    public async Task Concurrent_use_of_one_executor_is_refused()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        var first = transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            entered.SetResult();
            await release.Task;
            // The refused call must not have touched this transaction: its context is still enlisted and usable.
            return TransactionOutcome.Rollback(await context.Set<DocRelayUser>().CountAsync(ct));
        }, Ct);
        await entered.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(2)), Ct));
        release.SetResult();

        Assert.Equal(1, await first);
        Assert.Equal(3, await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct));
    }

    [Fact]
    public async Task Changes_staged_outside_a_transaction_are_refused_not_flushed()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        scope.ServiceProvider.GetRequiredService<IVerificationEmailQueue>().Enqueue(Email());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), _ => Task.FromResult(TransactionOutcome.Commit(0)), Ct));
        Assert.Equal(0L, await QueuedAsync());
    }

    // ---- The token store's re-check under the locks (ADR-015 A3.2/A4): own locked prior state, own database clock ----

    private async Task<(bool Saved, string Before, string After)> SaveDirectlyAsync(
        Func<IServiceProvider, StoredVerificationToken, DateTimeOffset, VerificationTokenState> next, Guid? saveFor = null)
    {
        var before = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens WHERE user_id = $1", _account);
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var tokens = scope.ServiceProvider.GetRequiredService<IVerificationTokenStore>();
        var clock = scope.ServiceProvider.GetRequiredService<IVerificationClock>();
        var saved = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_account), async ct =>
        {
            var stored = await tokens.ReadForUpdateAsync(_account, ct);
            var now = await clock.UtcNowAsync(ct);
            return TransactionOutcome.Commit(await tokens.SaveAsync(saveFor ?? _account, stored, next(scope.ServiceProvider, stored, now), ct));
        }, Ct);
        return (saved, before, await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens WHERE user_id = $1", _account));
    }

    private VerificationTokenState IssueAt(IServiceProvider services, StoredVerificationToken stored, DateTimeOffset at) =>
        services.GetRequiredService<IVerificationTokenService>().Issue(_account,
            VerificationIssuancePolicy.Plan(stored, at, services.GetRequiredService<IssuanceSettings>())).State;

    [Fact]
    public async Task The_token_store_refuses_an_issuance_inside_the_cooldown_from_any_caller()
    {
        var (saved, before, after) = await SaveDirectlyAsync((services, stored, now) => IssueAt(services, stored, now));

        Assert.False(saved);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task The_token_store_refuses_an_issuance_dated_after_its_own_database_clock()
    {
        _h.Time.Advance(TimeSpan.FromMinutes(2)); // past the cooldown, so only the date decides
        var (saved, before, after) = await SaveDirectlyAsync((services, stored, now) => IssueAt(services, stored, now.AddHours(1)));

        Assert.False(saved);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task The_token_store_accepts_a_correct_issuance_after_the_cooldown()
    {
        _h.Time.Advance(TimeSpan.FromMinutes(2));
        var (saved, before, after) = await SaveDirectlyAsync((services, stored, now) => IssueAt(services, stored, now));

        Assert.True(saved);
        Assert.NotEqual(before, after);
    }

    /// <summary>
    /// Owner's final review §5B: the store's own clock reading must not be earlier than the issuance (a clock step back),
    /// and the issuance must not be older than <see cref="VerificationIssuancePolicy.IssuanceClockTolerance"/> (30 s).
    /// Exact millisecond boundaries are pinned in the unit tests; here real clock steps between the two readings.
    /// </summary>
    [Theory]
    [InlineData(-1_000, false)]  // the database clock stepped back 1 s: refused
    [InlineData(25_000, true)]   // a forward step inside the tolerance: accepted
    [InlineData(31_000, false)]  // a forward step beyond the tolerance: the issuance is stale, refused
    public async Task The_token_store_bounds_the_issuance_time_by_its_own_clock(int stepMilliseconds, bool accepted)
    {
        _h.Time.Advance(TimeSpan.FromMinutes(2)); // past the cooldown, so only the clock step decides
        var (saved, before, after) = await SaveDirectlyAsync((services, stored, now) =>
        {
            var issued = IssueAt(services, stored, now);
            _h.Time.Advance(TimeSpan.FromMilliseconds(stepMilliseconds)); // before the store's own reading
            return issued;
        });

        Assert.Equal(accepted, saved);
        Assert.Equal(accepted, before != after);
    }

    [Fact]
    public async Task The_token_store_refuses_a_consumption_expired_at_its_own_clock()
    {
        var (saved, before, after) = await SaveDirectlyAsync((_, stored, _) =>
        {
            _h.Time.Advance(TimeSpan.FromHours(25)); // the store's own reading comes after this
            return stored.State!.Consume();
        });

        Assert.False(saved);
        Assert.Equal(before, after);
    }

    /// <summary>
    /// Owner's final review §6: a missing tracked row is not proof of a locked missing row. Saving without a locked read
    /// of the account's token row in the same transaction (here: none at all, then one from an earlier transaction) is a
    /// caller error and writes nothing.
    /// </summary>
    [Fact]
    public async Task The_token_store_writes_only_after_its_own_locked_read_in_the_same_transaction()
    {
        Assert.True((await _h.RegisterAsync("unread@example.test")).IsSuccess);
        var unread = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users WHERE normalized_email = 'UNREAD@EXAMPLE.TEST'");
        await Admin.ExecAsync(db, "DELETE FROM identity.outbound_messages WHERE user_id = $1", unread);
        await Admin.ExecAsync(db, "DELETE FROM identity.user_tokens WHERE user_id = $1", unread); // a missing row
        _h.Time.Advance(TimeSpan.FromMinutes(2));
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var tokens = scope.ServiceProvider.GetRequiredService<IVerificationTokenStore>();
        var clock = scope.ServiceProvider.GetRequiredService<IVerificationClock>();

        // No locked read at all.
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(unread), async ct =>
        {
            var now = await clock.UtcNowAsync(ct);
            await tokens.SaveAsync(unread, StoredVerificationToken.Missing, IssueAt(scope.ServiceProvider, StoredVerificationToken.Missing, now), ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        // A locked read from an earlier transaction of the same scope proves nothing in the next one.
        var read = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(unread),
            async ct => TransactionOutcome.Rollback(await tokens.ReadForUpdateAsync(unread, ct)), Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(unread), async ct =>
        {
            var now = await clock.UtcNowAsync(ct);
            await tokens.SaveAsync(unread, read, IssueAt(scope.ServiceProvider, read, now), ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.user_tokens WHERE user_id = $1", unread));
    }

    [Fact]
    public async Task The_token_store_never_decides_with_another_accounts_state()
    {
        // The caller passes account A's locked state for account B (never read under lock): a caller error, nothing written.
        Assert.True((await _h.RegisterAsync("other@example.test")).IsSuccess);
        var other = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users WHERE normalized_email = 'OTHER@EXAMPLE.TEST'");
        var otherBefore = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens WHERE user_id = $1", other);
        _h.Time.Advance(TimeSpan.FromMinutes(2));

        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveDirectlyAsync((services, stored, now) => IssueAt(services, stored, now), saveFor: other));
        Assert.Equal(otherBefore, await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens WHERE user_id = $1", other));
    }
}
