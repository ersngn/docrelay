using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Application.Accounts.Register;
using DocRelay.Identity.Application.Accounts.ResendVerification;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.IntegrationTests.Database;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// CR-I01-06: verification reissue abuse resistance (ADR-015 Amendment A3). Registration never replaces a valid token;
/// every issuance (registration and explicit resend together) counts toward a persistent per-account cap of 3 within a
/// rolling 15-minute window, judged with the database clock after the account and token row locks. Real PostgreSQL,
/// real control role; responses stay the generic acknowledgement in every state.
/// </summary>
public sealed class VerificationIssuancePolicyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly FieldError InvalidToken = new("token", FieldErrorCodes.Invalid);

    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(VerificationIssuancePolicyTests));
        _h = IdentityHarness.Create(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.test";

    private Task<long> MessagesAsync(string email) =>
        Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.outbound_messages WHERE recipient_email = $1", email);

    private Task<string> TokenStateAsync(string email) => Admin.ScalarAsync<string>(db, """
        SELECT t.value FROM identity.user_tokens t JOIN identity.users u ON u.id = t.user_id WHERE u.email = $1
        """, email);

    private async Task<string> RegisterAsync(string email)
    {
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);
        return (await _h.QueuedTokensAsync(email)).Last();
    }

    /// <summary>Registration plus two resends one cooldown apart: the default cap of three issuances is reached.</summary>
    private async Task<string> ExhaustAsync(string email)
    {
        await RegisterAsync(email);
        for (var i = 0; i < 2; i++)
        {
            _h.Time.Advance(TimeSpan.FromSeconds(60));
            Assert.True((await _h.ResendAsync(email)).IsSuccess);
        }

        Assert.Equal(3L, await MessagesAsync(email));
        return (await _h.QueuedTokensAsync(email)).Last();
    }

    [Fact]
    public async Task Repeated_registration_neither_replaces_a_valid_token_nor_queues_another_message()
    {
        var email = NewEmail();
        var token = await RegisterAsync(email);
        var state = await TokenStateAsync(email);

        for (var i = 0; i < 4; i++)
        {
            _h.Time.Advance(TimeSpan.FromMinutes(5)); // well outside the cooldown, still inside the 24 h lifetime
            Assert.Same(Acknowledgement.Instance, (await _h.RegisterAsync(email, i % 2 == 0 ? "tr" : "en")).Value);
        }

        Assert.Equal(1L, await MessagesAsync(email));
        Assert.Equal(state, await TokenStateAsync(email));
        Assert.True((await _h.VerifyAsync(token)).IsSuccess); // the owner's link still works
    }

    [Fact]
    public async Task Registration_after_the_token_expired_recovers_with_a_new_token()
    {
        var email = NewEmail();
        var expired = await RegisterAsync(email);
        _h.Time.Advance(TimeSpan.FromHours(24));

        Assert.True((await _h.RegisterAsync(email)).IsSuccess);

        Assert.Equal(2L, await MessagesAsync(email));
        var fresh = (await _h.QueuedTokensAsync(email)).Last();
        Assert.Equal([InvalidToken], (await _h.VerifyAsync(expired)).Error.FieldErrors);
        Assert.True((await _h.VerifyAsync(fresh)).IsSuccess);
    }

    [Fact]
    public async Task Explicit_resend_respects_the_cooldown_and_the_cap_which_counts_the_initial_registration()
    {
        var email = NewEmail();
        await RegisterAsync(email); // issuance 1

        _h.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.True((await _h.ResendAsync(email)).IsSuccess); // cooldown: nothing
        Assert.Equal(1L, await MessagesAsync(email));

        _h.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await _h.ResendAsync(email)).IsSuccess); // issuance 2
        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await _h.ResendAsync(email)).IsSuccess); // issuance 3
        var third = await TokenStateAsync(email);

        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.Same(Acknowledgement.Instance, (await _h.ResendAsync(email)).Value); // capped: same answer, nothing done

        Assert.Equal(3L, await MessagesAsync(email));
        Assert.Equal(third, await TokenStateAsync(email));
    }

    [Theory]
    [InlineData(-1, 3L)]
    [InlineData(0, 4L)]
    public async Task The_issuance_window_rolls_exactly_fifteen_minutes_after_the_oldest_issuance(int millisecondsFromRecovery, long expected)
    {
        var t0 = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var email = NewEmail();
        _h.Time.Pin(t0);
        await RegisterAsync(email);
        _h.Time.Pin(t0.AddSeconds(60));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        _h.Time.Pin(t0.AddSeconds(120));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);

        _h.Time.Pin(t0 + TimeSpan.FromMinutes(15) + TimeSpan.FromMilliseconds(millisecondsFromRecovery));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);

        Assert.Equal(expected, await MessagesAsync(email));
    }

    [Fact]
    public async Task A_denied_issuance_preserves_the_previous_valid_token()
    {
        var email = NewEmail();
        var latest = await ExhaustAsync(email);

        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);

        Assert.Equal(3L, await MessagesAsync(email));
        Assert.True((await _h.VerifyAsync(latest)).IsSuccess);
    }

    [Fact]
    public async Task Accounts_are_limited_independently()
    {
        var capped = NewEmail();
        await ExhaustAsync(capped);
        var other = NewEmail();

        await RegisterAsync(other);
        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await _h.ResendAsync(other)).IsSuccess);
        Assert.True((await _h.ResendAsync(capped)).IsSuccess);

        Assert.Equal(2L, await MessagesAsync(other));
        Assert.Equal(3L, await MessagesAsync(capped));
    }

    [Fact]
    public async Task A_failed_issuance_transaction_does_not_consume_capacity()
    {
        var email = NewEmail();
        await RegisterAsync(email);
        var state = await TokenStateAsync(email);
        await Admin.ExecAsync(db, """
            CREATE FUNCTION identity.fail_insert() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure'; END $$;
            CREATE TRIGGER fail_insert BEFORE INSERT ON identity.outbound_messages FOR EACH ROW EXECUTE FUNCTION identity.fail_insert();
            """);
        for (var i = 0; i < 3; i++)
        {
            _h.Time.Advance(TimeSpan.FromSeconds(60));
            await SyntheticFailure.AssertCausedByAsync(() => _h.ResendAsync(email));
        }

        await Admin.ExecAsync(db, "DROP TRIGGER fail_insert ON identity.outbound_messages");
        Assert.Equal(state, await TokenStateAsync(email)); // rolled back: neither the token nor the issuance count changed

        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        Assert.Equal(3L, await MessagesAsync(email));
    }

    [Fact]
    public async Task Concurrent_registrations_and_resends_on_two_application_instances_cannot_exceed_the_cap()
    {
        // A short cooldown so that only the cap bounds the total; two service providers stand for two API instances.
        var settings = new Dictionary<string, string?> { ["Identity:EmailVerification:ResendCooldown"] = "00:00:01" };
        await using var first = IdentityHarness.Create(db, keyDirectory: _h.KeyDirectory, settings: settings);
        await using var second = IdentityHarness.Create(db, keyDirectory: _h.KeyDirectory, settings: settings);
        var email = NewEmail();
        Assert.True((await first.RegisterAsync(email)).IsSuccess);

        for (var round = 0; round < 6; round++)
        {
            first.Time.Advance(TimeSpan.FromSeconds(2));
            second.Time.Advance(TimeSpan.FromSeconds(2));
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => (i % 4) switch
            {
                0 => first.ResendAsync(email),
                1 => second.ResendAsync(email),
                2 => first.RegisterAsync(email),
                _ => second.RegisterAsync(email),
            })));
            Assert.All(results, r => Assert.Same(Acknowledgement.Instance, r.Value));
        }

        Assert.Equal(3L, await MessagesAsync(email));
    }

    [Fact]
    public async Task An_unreadable_token_state_allows_no_issuance_rather_than_resetting_the_history()
    {
        // Fail closed: a value that does not parse (here a pre-v2 format) is never treated as "no token, no history".
        var email = NewEmail();
        await RegisterAsync(email);
        await Admin.ExecAsync(db, "UPDATE identity.user_tokens SET value = 'v1.1.1.99999999999999.a.legacy'");

        _h.Time.Advance(TimeSpan.FromHours(25));
        Assert.Same(Acknowledgement.Instance, (await _h.RegisterAsync(email)).Value);
        Assert.Same(Acknowledgement.Instance, (await _h.ResendAsync(email)).Value);

        Assert.Equal(1L, await MessagesAsync(email));
        Assert.Equal("v1.1.1.99999999999999.a.legacy", await TokenStateAsync(email));
    }

    [Fact]
    public async Task Every_account_state_gets_the_same_generic_acknowledgement()
    {
        var pending = NewEmail();
        await RegisterAsync(pending);
        var capped = NewEmail();
        await ExhaustAsync(capped);
        var confirmed = NewEmail();
        Assert.True((await _h.VerifyAsync(await RegisterAsync(confirmed))).IsSuccess);
        var before = await Admin.ScalarAsync<string>(db, "SELECT u.id || u.security_stamp || u.concurrency_stamp || t.value FROM identity.users u JOIN identity.user_tokens t ON t.user_id = u.id WHERE u.email = $1", confirmed);

        foreach (var email in new[] { NewEmail(), pending, capped, confirmed })
        {
            Assert.Same(Acknowledgement.Instance, (await _h.ResendAsync(email)).Value);
            Assert.Same(Acknowledgement.Instance, (await _h.RegisterAsync(email)).Value);
        }

        Assert.Equal(before, await Admin.ScalarAsync<string>(db, "SELECT u.id || u.security_stamp || u.concurrency_stamp || t.value FROM identity.users u JOIN identity.user_tokens t ON t.user_id = u.id WHERE u.email = $1", confirmed));
    }
}
