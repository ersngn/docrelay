using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// CR-I01-02: one time authority for persisted verification state (the database clock, read after the row locks), and
/// the queued message's expiry equal to the token's expiry. Real PostgreSQL, real control role.
/// </summary>
public sealed class VerificationTimeTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly FieldError InvalidToken = new("token", FieldErrorCodes.Invalid);

    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(VerificationTimeTests));
        _h = IdentityHarness.Create(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.test";

    private async Task<string> PendingTokenAsync(string email)
    {
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);
        return (await _h.QueuedTokensAsync(email)).Last();
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public async Task The_token_is_valid_until_exactly_its_expiry(int millisecondsFromExpiry, bool valid)
    {
        var issuedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _h.Time.Pin(issuedAt);
        var token = await PendingTokenAsync(NewEmail());

        _h.Time.Pin(issuedAt + TimeSpan.FromHours(24) + TimeSpan.FromMilliseconds(millisecondsFromExpiry));
        var result = await _h.VerifyAsync(token);

        Assert.Equal(valid, result.IsSuccess);
        if (!valid)
        {
            Assert.Equal([InvalidToken], result.Error.FieldErrors);
        }
    }

    [Theory]
    [InlineData(59_999, 1)]
    [InlineData(60_000, 2)]
    public async Task The_resend_cooldown_ends_exactly_after_sixty_seconds(int millisecondsAfterIssue, long expectedMessages)
    {
        var issuedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _h.Time.Pin(issuedAt);
        var email = NewEmail();
        await PendingTokenAsync(email);

        _h.Time.Pin(issuedAt + TimeSpan.FromMilliseconds(millisecondsAfterIssue));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);

        Assert.Equal(expectedMessages, await Admin.CountAsync(db, "identity.outbound_messages"));
    }

    [Theory]
    [InlineData(48)]
    [InlineData(-48)]
    public async Task Application_clock_skew_does_not_change_issue_expiry_cooldown_or_consumption(int skewHours)
    {
        _h.Clock.Advance(TimeSpan.FromHours(skewHours)); // the application TimeProvider is not the authority
        var email = NewEmail();
        var token = await PendingTokenAsync(email);

        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages")); // still inside the database-time cooldown
        Assert.True((await _h.VerifyAsync(token)).IsSuccess);
        var lifetime = await Admin.ScalarAsync<double>(db, "SELECT extract(epoch FROM expires_at - created_at) FROM identity.outbound_messages");
        Assert.InRange(lifetime, 86_399.0, 86_400.5); // 24 h from the database clock, not from a skewed application clock
    }

    [Fact]
    public async Task Expiry_is_evaluated_after_the_row_lock_not_at_transaction_start()
    {
        var token = await PendingTokenAsync(NewEmail());

        // Another transaction holds the account row; verification waits for it. Meanwhile time passes beyond the expiry.
        await using var blocker = new NpgsqlConnection(db.AdminConnectionString);
        await blocker.OpenAsync(Ct);
        await using var hold = await blocker.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand("SELECT id FROM identity.users FOR UPDATE", blocker, hold))
        {
            await lockRow.ExecuteNonQueryAsync(Ct);
        }

        var verify = Task.Run(() => _h.VerifyAsync(token));
        await WaitUntilBlockedAsync();
        _h.Time.Advance(TimeSpan.FromHours(24));
        await hold.RollbackAsync(Ct);

        var result = await verify;
        Assert.Equal([InvalidToken], result.Error.FieldErrors);
        Assert.False(await Admin.ScalarAsync<bool>(db, "SELECT email_confirmed FROM identity.users"));
    }

    /// <summary>
    /// Real time spent waiting for the row lock crosses the expiry: the token must be judged with the current database
    /// time after the lock (clock_timestamp()), not the transaction's start time (now()), which would still accept it.
    /// </summary>
    [Fact]
    public async Task Time_spent_waiting_for_the_lock_counts_toward_expiry()
    {
        var token = await PendingTokenAsync(NewEmail());
        _h.Time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(2)); // 2 s of validity left

        await using var blocker = new NpgsqlConnection(db.AdminConnectionString);
        await blocker.OpenAsync(Ct);
        await using var hold = await blocker.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand("SELECT id FROM identity.users FOR UPDATE", blocker, hold))
        {
            await lockRow.ExecuteNonQueryAsync(Ct);
        }

        var verify = Task.Run(() => _h.VerifyAsync(token));
        await WaitUntilBlockedAsync();
        await Task.Delay(TimeSpan.FromSeconds(3), Ct); // the scenario itself: the lock wait outlasts the remaining validity
        await hold.RollbackAsync(Ct);

        Assert.Equal([InvalidToken], (await verify).Error.FieldErrors);
    }

    [Fact]
    public async Task The_queued_message_expires_exactly_with_its_token_and_the_payload_is_bound_to_that_expiry()
    {
        var email = NewEmail();
        await PendingTokenAsync(email);
        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);

        var tokenExpiryMs = long.Parse((await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens")).Split('.')[3],
            System.Globalization.CultureInfo.InvariantCulture);
        var messages = await _h.QueuedMessagesAsync(email);
        var latest = messages.Last();

        Assert.Equal(tokenExpiryMs, latest.Binding.ExpiresAt.ToUnixTimeMilliseconds());
        Assert.Equal(latest.Binding.MessageId, (await Admin.ColumnAsync<Guid>(db, "SELECT id FROM identity.outbound_messages ORDER BY created_at DESC, id DESC")).First());
        Assert.NotNull(_h.Protector.Unprotect(latest.Binding, latest.Payload)); // decrypts only with this exact expiry
        Assert.True(messages[0].Binding.ExpiresAt < latest.Binding.ExpiresAt); // a real new issuance, never an extension
        Assert.Equal(64, _h.Protector.Unprotect(latest.Binding, latest.Payload).Token.Length);
    }

    [Fact]
    public async Task A_sub_millisecond_lifetime_never_makes_the_message_and_token_expiries_diverge()
    {
        await using var odd = IdentityHarness.Create(db, settings: new Dictionary<string, string?>
        {
            ["Identity:EmailVerification:TokenLifetime"] = "1.00:00:00.0005",
        });
        var email = NewEmail();
        Assert.True((await odd.RegisterAsync(email)).IsSuccess);

        var tokenExpiryMs = long.Parse((await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens")).Split('.')[3],
            System.Globalization.CultureInfo.InvariantCulture);
        var message = Assert.Single(await odd.QueuedMessagesAsync(email));

        Assert.Equal(tokenExpiryMs, message.Binding.ExpiresAt.ToUnixTimeMilliseconds());
        Assert.Equal(message.Binding.ExpiresAt, DateTimeOffset.FromUnixTimeMilliseconds(tokenExpiryMs)); // no sub-ms remainder in expires_at
        Assert.NotNull(odd.Protector.Unprotect(message.Binding, message.Payload));
    }

    private async Task WaitUntilBlockedAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            var waiting = await Admin.ScalarAsync<long>(db, """
                SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND usename = 'docrelay_control'
                """);
            if (waiting > 0)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException("Verification never waited for the row lock.");
    }

    /// <summary>
    /// ADR-015 A4.7 (owner's final review §5A): <c>available_at</c> is the issuance's database-clock reading (taken after
    /// the locks, before the writes) instead of <c>clock_timestamp()</c> evaluated in the INSERT. It equals the token's
    /// issue time, is never later than the commit, and lies strictly before <c>expires_at</c>, which is unchanged (the
    /// token's expiry). The row is invisible to the relay until the commit, so it cannot become eligible early.
    /// </summary>
    [Fact]
    public async Task The_outbound_row_is_available_from_the_issuance_time_and_expires_with_the_token()
    {
        var before = await Admin.ScalarAsync<DateTimeOffset>(db, "SELECT date_trunc('milliseconds', clock_timestamp())");
        Assert.True((await _h.RegisterAsync("available@example.test")).IsSuccess);
        var after = await Admin.ScalarAsync<DateTimeOffset>(db, "SELECT clock_timestamp()");

        var state = VerificationTokenStateCodec.Parse(await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens")).State!;
        var availableAt = await Admin.ScalarAsync<DateTimeOffset>(db, "SELECT available_at FROM identity.outbound_messages");
        var expiresAt = await Admin.ScalarAsync<DateTimeOffset>(db, "SELECT expires_at FROM identity.outbound_messages");

        Assert.Equal(state.IssuedAt, availableAt);
        Assert.Equal(state.ExpiresAt, expiresAt);
        Assert.InRange(availableAt, before, after);
        Assert.True(availableAt < expiresAt);
    }

    /// <summary>
    /// ADR-015 A4.3 (owner's final review §5B): when the database clock steps back between the issuance decision and the
    /// store's re-check, nothing is issued and the request still gets the generic acknowledgement (round-3 N2 behaviour).
    /// Registration of a new email then creates nothing at all; the mailbox owner can simply register again.
    /// </summary>
    [Fact]
    public async Task A_clock_step_back_between_the_two_readings_issues_nothing_and_still_acknowledges()
    {
        await using var stepping = IdentityHarness.Create(db, keyDirectory: _h.KeyDirectory, configure: services =>
            services.Replace(ServiceDescriptor.Scoped<IVerificationClock, SteppingBackClock>()));

        var result = await stepping.RegisterAsync("stepping@example.test");

        Assert.True(result.IsSuccess);
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.user_tokens"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.outbound_messages"));
    }

    /// <summary>The database clock, stepping back by 5 s after its first reading in a scope.</summary>
    private sealed class SteppingBackClock(DatabaseVerificationClock database) : IVerificationClock
    {
        private int _readings;

        public async Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken)
        {
            var now = await database.UtcNowAsync(cancellationToken);
            return Interlocked.Increment(ref _readings) == 1 ? now : now.AddSeconds(-5);
        }
    }
}
