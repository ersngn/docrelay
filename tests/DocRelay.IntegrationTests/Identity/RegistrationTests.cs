using System.Text;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Infrastructure.Tokens;
using DocRelay.IntegrationTests.Database;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I01-T01 Register on real PostgreSQL with the real <c>docrelay_control</c> credentials (per-test isolated database).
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
    public async Task A_new_account_is_created_unconfirmed_with_one_token_state_and_one_encrypted_queued_message()
    {
        var email = NewEmail();

        var result = await _h.RegisterAsync(email, password: "correct horse battery", displayName: "  Synthetic User  ".Trim(), locale: "tr");

        Assert.True(result.IsSuccess);
        var account = await Admin.ColumnAsync<string[]>(db, """
            SELECT ARRAY[email, normalized_email, user_name, display_name, locale, time_zone, email_confirmed::text,
                         (password_hash IS NOT NULL AND password_hash <> 'correct horse battery')::text,
                         (security_stamp IS NOT NULL)::text, lockout_enabled::text, access_failed_count::text,
                         (uuid_extract_version(id) = 7)::text]
            FROM identity.users
            """);
        Assert.Equal([email, email.ToUpperInvariant(), email, "Synthetic User", "tr", "UTC", "false", "true", "true", "true", "0", "true"],
            account.Single());

        var tokenState = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens WHERE login_provider = 'DocRelay' AND name = 'EmailVerification'");
        var message = await Admin.ColumnAsync<string[]>(db, """
            SELECT ARRAY[kind, status, attempt_count::text, max_attempts::text, key_version::text, recipient_email, locale,
                         (expires_at - created_at BETWEEN interval '23 hours 59 minutes' AND interval '24 hours 1 minute')::text,
                         (user_id = (SELECT id FROM identity.users))::text]
            FROM identity.outbound_messages
            """);
        Assert.Equal(["email_verification", "queued", "0", "8", "1", email, "tr", "true", "true"], message.Single());

        // The raw token exists only inside the encrypted payload: never in the token state, never in clear bytes.
        var token = Assert.Single(await _h.QueuedTokensAsync(email));
        Assert.Equal(EmailVerificationTokens.TokenLength, token.Length);
        Assert.StartsWith("v1.1.", tokenState, StringComparison.Ordinal);
        Assert.DoesNotContain(token, tokenState, StringComparison.Ordinal);
        var payload = await Admin.ScalarAsync<byte[]>(db, "SELECT payload FROM identity.outbound_messages");
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(payload), StringComparison.Ordinal);
        Assert.DoesNotContain(token, Encoding.Latin1.GetString(payload), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registering_an_existing_account_changes_nothing_queues_nothing_and_answers_the_same(bool verified)
    {
        var email = NewEmail();
        Assert.True((await _h.RegisterAsync(email, password: "original password!", displayName: "Original")).IsSuccess);
        if (verified)
        {
            Assert.True((await _h.VerifyAsync(Assert.Single(await _h.QueuedTokensAsync(email)))).IsSuccess);
        }

        var before = await SnapshotAsync();
        var hashesBefore = _h.Hasher.Hashes;

        var again = await _h.RegisterAsync(email.ToUpperInvariant(), password: "attacker password!", displayName: "Attacker", locale: "tr");

        Assert.True(again.IsSuccess);
        Assert.Same(Acknowledgement.Instance, again.Value);
        Assert.Equal(before, await SnapshotAsync());
        // Not an immediate short circuit: the duplicate path still runs the framework password hashing.
        Assert.Equal(hashesBefore + 1, _h.Hasher.Hashes);
    }

    [Fact]
    public async Task Normalized_email_uniqueness_is_enforced_by_the_database()
    {
        var email = NewEmail();
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);

        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Admin.ExecAsync(db, """
            INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, email_confirmed, phone_number_confirmed,
                                        two_factor_enabled, lockout_enabled, access_failed_count, display_name, locale, time_zone)
            VALUES (gen_random_uuid(), 'other@example.test', 'OTHER@EXAMPLE.TEST', $1, upper($1), false, false, false, true, 0, 'x', 'en', 'UTC')
            """, email));

        Assert.Equal("ux_users_normalized_email", error.ConstraintName);
    }

    [Fact]
    public async Task Concurrent_registrations_of_one_email_create_exactly_one_account_without_leaking_the_race()
    {
        var email = NewEmail();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            Task.Run(() => _h.RegisterAsync(i % 2 == 0 ? email : email.ToUpperInvariant(), password: $"password number {i:00}"))));

        Assert.All(results, r => Assert.Same(Acknowledgement.Instance, r.Value));
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.user_tokens"));
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages"));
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

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.RegisterAsync(NewEmail()));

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
    [InlineData(null, "correct horse battery", "Name", "en", "email", FieldErrorCodes.Required)]
    [InlineData("ab", "correct horse battery", "Name", "en", "email", FieldErrorCodes.TooShort)]
    [InlineData("not-an-email", "correct horse battery", "Name", "en", "email", FieldErrorCodes.InvalidFormat)]
    [InlineData("a b@example.test", "correct horse battery", "Name", "en", "email", FieldErrorCodes.InvalidFormat)]
    [InlineData("Name <a@example.test>", "correct horse battery", "Name", "en", "email", FieldErrorCodes.InvalidFormat)]
    [InlineData("a@example.test", "short pass1", "Name", "en", "password", FieldErrorCodes.TooShort)]
    [InlineData("a@example.test", "correct horse battery", "   ", "en", "displayName", FieldErrorCodes.Required)]
    [InlineData("a@example.test", "correct horse battery", "Name", "de", "locale", FieldErrorCodes.Invalid)]
    public async Task Invalid_requests_are_rejected_without_any_side_effect(string? email, string password, string displayName, string locale, string field, string code)
    {
        var result = await _h.SendAsync(new RegisterCommand(email, password, displayName, locale));

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Contains(new FieldError(field, code), result.Error.FieldErrors);
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(0, _h.Hasher.Hashes);
    }

    private Task<List<string>> SnapshotAsync() => Admin.ColumnAsync<string>(db, """
        SELECT 'u:' || id || ':' || coalesce(password_hash, '') || ':' || display_name || ':' || locale || ':' || email_confirmed || ':' || coalesce(security_stamp, '')
               || ':' || coalesce(concurrency_stamp, '') FROM identity.users
        UNION ALL SELECT 't:' || user_id || ':' || coalesce(value, '') FROM identity.user_tokens
        UNION ALL SELECT 'o:' || id FROM identity.outbound_messages
        ORDER BY 1
        """);
}
