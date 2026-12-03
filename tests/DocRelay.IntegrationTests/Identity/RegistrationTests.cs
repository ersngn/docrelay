using System.Text;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Application.Accounts.Register;
using DocRelay.Identity.Application.Accounts.ResendVerification;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Database;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I01-T01 Register, email-first (ADR-015 Amendment A2), on real PostgreSQL with the real <c>docrelay_control</c>
/// credentials (per-test isolated database). Registration accepts only an email and the resolved locale: it creates a
/// pending account without any credential or profile.
/// </summary>
public sealed class RegistrationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(RegistrationTests));
        _h = IdentityHarness.Create(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.test";

    [Fact]
    public async Task A_new_account_is_pending_without_password_or_profile_with_one_token_and_one_bound_encrypted_message()
    {
        var email = NewEmail();

        var result = await _h.RegisterAsync(email, locale: "tr");

        Assert.True(result.IsSuccess);
        var account = await Admin.ColumnAsync<string[]>(db, """
            SELECT ARRAY[email, normalized_email, user_name, coalesce(display_name, '<null>'), locale, time_zone, email_confirmed::text,
                         (password_hash IS NULL)::text, (security_stamp IS NOT NULL)::text, lockout_enabled::text, access_failed_count::text,
                         (uuid_extract_version(id) = 7)::text]
            FROM identity.users
            """);
        Assert.Equal([email, email.ToUpperInvariant(), email, "<null>", "tr", "UTC", "false", "true", "true", "true", "0", "true"], account.Single());
        Assert.Equal(0, _h.Hasher.Hashes); // registration never hashes or stores a password

        var tokenState = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens WHERE login_provider = 'DocRelay' AND name = 'EmailVerification'");
        var message = await Admin.ColumnAsync<string[]>(db, """
            SELECT ARRAY[kind, status, attempt_count::text, max_attempts::text, key_version::text, recipient_email, locale,
                         (user_id = (SELECT id FROM identity.users))::text]
            FROM identity.outbound_messages
            """);
        Assert.Equal(["email_verification", "queued", "0", "8", "2", email, "tr", "true"], message.Single());

        // The raw token exists only inside the bound, encrypted payload: never in the token state, never in clear bytes.
        var (binding, payload, userId) = Assert.Single(await _h.QueuedMessagesAsync(email));
        var decrypted = _h.Protector.Unprotect(binding, payload);
        Assert.Equal(userId, decrypted.UserId);
        Assert.Equal(64, decrypted.Token.Length); // the committed wire format, not the production constant
        Assert.StartsWith("v2.1.", tokenState, StringComparison.Ordinal);
        Assert.DoesNotContain(decrypted.Token, tokenState, StringComparison.Ordinal);
        Assert.DoesNotContain(decrypted.Token, Encoding.UTF8.GetString(payload), StringComparison.Ordinal);
        Assert.DoesNotContain(decrypted.Token, Encoding.Latin1.GetString(payload), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Registering_a_confirmed_account_changes_nothing_queues_nothing_and_answers_the_same()
    {
        var email = NewEmail();
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);
        Assert.True((await _h.VerifyAsync(Assert.Single(await _h.QueuedTokensAsync(email)))).IsSuccess);
        _h.Time.Advance(TimeSpan.FromMinutes(5)); // well outside any cooldown
        var before = await SnapshotAsync();

        var again = await _h.RegisterAsync(email.ToUpperInvariant(), locale: "tr");

        Assert.Same(Acknowledgement.Instance, again.Value);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Registering_a_pending_account_never_changes_it_and_reissues_only_after_its_token_expired()
    {
        var email = NewEmail();
        Assert.True((await _h.RegisterAsync(email, locale: "en")).IsSuccess);
        var account = await AccountAsync();

        // CR-I01-06: while the token is valid, registration replaces nothing and queues nothing (A2 reissued here).
        var early = await _h.RegisterAsync(email, locale: "tr");
        Assert.Same(Acknowledgement.Instance, early.Value);
        _h.Time.Advance(TimeSpan.FromHours(1));
        Assert.Same(Acknowledgement.Instance, (await _h.RegisterAsync(email, locale: "tr")).Value);
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages"));

        _h.Time.Advance(TimeSpan.FromHours(23));
        Assert.True((await _h.RegisterAsync(email.ToUpperInvariant(), locale: "tr")).IsSuccess);

        // A mailbox owner can recover with a fresh token after expiry even if someone else started the registration;
        // the account itself (identity, locale, pending state) is unchanged and still has no password.
        Assert.Equal(account, await AccountAsync());
        Assert.Equal(["en", "tr"], await Admin.ColumnAsync<string>(db, "SELECT locale FROM identity.outbound_messages ORDER BY created_at, id"));
        Assert.Equal(0, _h.Hasher.Hashes);
    }

    [Fact]
    public async Task Normalized_email_uniqueness_is_enforced_by_the_database()
    {
        var email = NewEmail();
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);

        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Admin.ExecAsync(db, """
            INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, phone_number_confirmed,
                                        two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone)
            VALUES (gen_random_uuid(), 'other@example.test', 'OTHER@EXAMPLE.TEST', $1, upper($1), false, false, true, 0, 'en', 'UTC')
            """, email));

        Assert.Equal("ux_users_normalized_email", error.ConstraintName);
    }

    [Fact]
    public async Task Concurrent_registrations_of_one_email_create_exactly_one_pending_account_without_leaking_the_race()
    {
        var email = NewEmail();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            Task.Run(() => _h.RegisterAsync(i % 2 == 0 ? email : email.ToUpperInvariant()))));

        Assert.All(results, r => Assert.Same(Acknowledgement.Instance, r.Value));
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.user_tokens"));
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages"));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.users WHERE password_hash IS NOT NULL OR display_name IS NOT NULL"));
    }

    [Theory]
    [InlineData("identity.outbound_messages")]
    [InlineData("identity.user_tokens")]
    public async Task A_failure_of_any_write_rolls_back_the_whole_registration(string failingTable)
    {
        await Admin.ExecAsync(db, $"""
            CREATE FUNCTION identity.fail_insert() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure'; END $$;
            CREATE TRIGGER fail_insert BEFORE INSERT ON {failingTable} FOR EACH ROW EXECUTE FUNCTION identity.fail_insert();
            """);

        await SyntheticFailure.AssertCausedByAsync(() => _h.RegisterAsync(NewEmail()));

        Assert.Equal(0L, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.user_tokens"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.outbound_messages"));
    }

    [Fact]
    public async Task Registration_creates_no_session_workspace_membership_or_trial()
    {
        Assert.True((await _h.RegisterAsync(NewEmail())).IsSuccess);

        Assert.Equal(0L, await Admin.RowsOutsideIdentityAsync(db));
    }

    [Theory]
    [InlineData(null, "en", "email", FieldErrorCodes.Required)]
    [InlineData("ab", "en", "email", FieldErrorCodes.TooShort)]
    [InlineData("not-an-email", "en", "email", FieldErrorCodes.InvalidFormat)]
    [InlineData("a b@example.test", "en", "email", FieldErrorCodes.InvalidFormat)]
    [InlineData("Name <a@example.test>", "en", "email", FieldErrorCodes.InvalidFormat)]
    [InlineData("a@example.test", "de", "locale", FieldErrorCodes.Invalid)]
    [InlineData("a@example.test", null, "locale", FieldErrorCodes.Required)]
    public async Task Invalid_requests_are_rejected_without_any_side_effect(string? email, string? locale, string field, string code)
    {
        var result = await _h.SendAsync(new RegisterCommand(email, locale));

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Contains(new FieldError(field, code), result.Error.FieldErrors);
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.users"));
    }

    private Task<List<string>> AccountAsync() => Admin.ColumnAsync<string>(db, """
        SELECT id || ':' || email || ':' || locale || ':' || email_confirmed || ':' || coalesce(password_hash, '<null>') || ':'
               || coalesce(display_name, '<null>') FROM identity.users
        """);

    private Task<List<string>> SnapshotAsync() => Admin.ColumnAsync<string>(db, """
        SELECT 'u:' || id || ':' || coalesce(password_hash, '') || ':' || coalesce(display_name, '') || ':' || locale || ':' || email_confirmed
               || ':' || coalesce(security_stamp, '') || ':' || coalesce(concurrency_stamp, '') FROM identity.users
        UNION ALL SELECT 't:' || user_id || ':' || coalesce(value, '') FROM identity.user_tokens
        UNION ALL SELECT 'o:' || id FROM identity.outbound_messages
        ORDER BY 1
        """);
}
