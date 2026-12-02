using System.Buffers.Text;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Configuration;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Tokens;
using DocRelay.IntegrationTests.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>I01-T01 VerifyEmail and ResendVerification on real PostgreSQL (per-test isolated database, real control role).</summary>
public sealed class EmailVerificationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly FieldError InvalidToken = new("token", FieldErrorCodes.Invalid);

    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(EmailVerificationTests));
        _h = IdentityHarness.Create(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.test";

    private async Task<(string Email, string Token)> RegisteredAsync()
    {
        var email = NewEmail();
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);
        return (email, Assert.Single(await _h.QueuedTokensAsync(email)));
    }

    private Task<bool> ConfirmedAsync(string email) =>
        Admin.ScalarAsync<bool>(db, "SELECT email_confirmed FROM identity.users WHERE normalized_email = upper($1)", email);

    private static void AssertInvalidToken(Result<DocRelay.Identity.Application.Accounts.Acknowledgement> result)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Equal([InvalidToken], result.Error.FieldErrors);
    }

    [Fact]
    public async Task A_valid_token_confirms_once_consumes_its_state_and_rotates_the_security_stamp()
    {
        var (email, token) = await RegisteredAsync();
        var stamp = await Admin.ScalarAsync<string>(db, "SELECT security_stamp FROM identity.users");

        Assert.True((await _h.VerifyAsync(token)).IsSuccess);

        Assert.True(await ConfirmedAsync(email));
        Assert.NotEqual(stamp, await Admin.ScalarAsync<string>(db, "SELECT security_stamp FROM identity.users"));
        Assert.Contains(".c.", await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens"), StringComparison.Ordinal);
        Assert.Equal(0L, await Admin.RowsOutsideIdentityAsync(db)); // no session, workspace or trial
    }

    [Fact]
    public async Task A_replayed_token_fails_with_the_same_safe_error()
    {
        var (_, token) = await RegisteredAsync();
        Assert.True((await _h.VerifyAsync(token)).IsSuccess);

        AssertInvalidToken(await _h.VerifyAsync(token));
    }

    [Fact]
    public async Task An_expired_token_fails_and_leaves_the_account_unconfirmed()
    {
        var (email, token) = await RegisteredAsync();

        _h.Time.Advance(TimeSpan.FromHours(24));

        AssertInvalidToken(await _h.VerifyAsync(token));
        Assert.False(await ConfirmedAsync(email));
    }

    [Fact]
    public async Task Malformed_foreign_unknown_and_tampered_tokens_all_fail_the_same_way()
    {
        var (email, token) = await RegisteredAsync();
        var raw = Base64Url.DecodeFromChars(token);
        var wrongSecret = (byte[])raw.Clone();
        wrongSecret[^1] ^= 0x01;
        var unknownUser = (byte[])raw.Clone();
        Guid.CreateVersion7().TryWriteBytes(unknownUser.AsSpan(0, 16), bigEndian: true, out _);

        AssertInvalidToken(await _h.VerifyAsync(Base64Url.EncodeToString(wrongSecret)));
        AssertInvalidToken(await _h.VerifyAsync(Base64Url.EncodeToString(unknownUser)));
        AssertInvalidToken(await _h.VerifyAsync(new string('!', 64)));
        AssertInvalidToken(await _h.VerifyAsync(token[..40]));

        // Tampering with the persisted expiry breaks the digest, so a far-future expiry cannot be forged.
        await Admin.ExecAsync(db, "UPDATE identity.user_tokens SET value = regexp_replace(value, '^(v2\\.[0-9]+\\.[0-9]+\\.)[0-9]+', '\\1' || '99999999999999')");
        AssertInvalidToken(await _h.VerifyAsync(token));
        Assert.False(await ConfirmedAsync(email));
    }

    [Fact]
    public async Task A_token_is_bound_to_its_purpose()
    {
        var (email, token) = await RegisteredAsync();
        await using (var scope = _h.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DocRelayUser>>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<ControlPlaneUnitOfWork>();
            await unitOfWork.BeginAsync(TestContext.Current.CancellationToken);
            await unitOfWork.EnlistAsync(scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>(), TestContext.Current.CancellationToken);
            var user = (await users.FindByEmailAsync(email))!;

            Assert.False(await users.VerifyUserTokenAsync(user, EmailVerificationTokenProvider.ProviderName, UserManager<DocRelayUser>.ResetPasswordTokenPurpose, token));
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                users.GenerateUserTokenAsync(user, EmailVerificationTokenProvider.ProviderName, UserManager<DocRelayUser>.ResetPasswordTokenPurpose));
            await unitOfWork.RollbackAsync();
        }

        Assert.True((await _h.VerifyAsync(token)).IsSuccess); // the wrong-purpose attempt consumed nothing
    }

    /// <summary>
    /// Independent security review S3: the store persists only the confirmation state and stamps, so any other change
    /// (lockout, failed-access count, email) must fail closed instead of being reported as saved.
    /// </summary>
    [Fact]
    public async Task Unsupported_account_changes_fail_closed_instead_of_being_silently_dropped()
    {
        var (email, _) = await RegisteredAsync();
        var before = await Admin.ScalarAsync<string>(db, "SELECT email || ':' || access_failed_count || ':' || coalesce(concurrency_stamp, '') FROM identity.users");
        await using (var scope = _h.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DocRelayUser>>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<ControlPlaneUnitOfWork>();
            await unitOfWork.BeginAsync(TestContext.Current.CancellationToken);
            await unitOfWork.EnlistAsync(scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>(), TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<NotSupportedException>(async () => await users.AccessFailedAsync((await users.FindByEmailAsync(email))!));
            await Assert.ThrowsAsync<NotSupportedException>(async () => await users.SetEmailAsync((await users.FindByEmailAsync(email))!, "other@example.test"));
            await unitOfWork.RollbackAsync();
        }

        Assert.Equal(before, await Admin.ScalarAsync<string>(db, "SELECT email || ':' || access_failed_count || ':' || coalesce(concurrency_stamp, '') FROM identity.users"));
    }

    [Fact]
    public async Task Concurrent_consumption_lets_exactly_one_confirmation_succeed()
    {
        var (email, token) = await RegisteredAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => _h.VerifyAsync(token))));

        Assert.Equal(1, results.Count(r => r.IsSuccess));
        Assert.All(results.Where(r => !r.IsSuccess), AssertInvalidToken);
        Assert.True(await ConfirmedAsync(email));
    }

    [Fact]
    public async Task Key_rotation_keeps_unexpired_tokens_valid_while_a_removed_key_invalidates_them()
    {
        var (_, token) = await RegisteredAsync();
        var v1 = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens");
        Assert.StartsWith("v2.1.", v1, StringComparison.Ordinal); // state format v2, key version 1

        // A harness whose key ring lacks version 1 (as after removing a retired key): the token no longer validates.
        await using (var withoutOldKey = IdentityHarness.Create(db, withTokenKeys: false, keyDirectory: _h.KeyDirectory, settings: new Dictionary<string, string?>
                     {
                         [$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "2",
                         [$"{VerificationTokenKeyOptions.SectionName}:Keys:2"] = IdentityHarness.NewKey(),
                     }))
        {
            AssertInvalidToken(await withoutOldKey.VerifyAsync(token));
        }

        Assert.True((await _h.VerifyAsync(token)).IsSuccess);
    }

    [Fact]
    public async Task Resend_replaces_the_token_so_only_the_newest_one_confirms()
    {
        var (email, first) = await RegisteredAsync();
        _h.Time.Advance(TimeSpan.FromSeconds(61));

        Assert.True((await _h.ResendAsync(email, "tr")).IsSuccess);

        var tokens = await _h.QueuedTokensAsync(email);
        Assert.Equal(2, tokens.Count);
        Assert.Equal(first, tokens[0]);
        Assert.Equal(["en", "tr"], await Admin.ColumnAsync<string>(db, "SELECT locale FROM identity.outbound_messages ORDER BY created_at, id"));
        AssertInvalidToken(await _h.VerifyAsync(first));
        Assert.True((await _h.VerifyAsync(tokens[1])).IsSuccess);
    }

    [Fact]
    public async Task Resend_without_a_locale_uses_the_account_locale()
    {
        var email = NewEmail();
        Assert.True((await _h.RegisterAsync(email, locale: "tr")).IsSuccess);
        _h.Time.Advance(TimeSpan.FromSeconds(61));

        Assert.True((await _h.ResendAsync(email)).IsSuccess);

        Assert.Equal(["tr", "tr"], await Admin.ColumnAsync<string>(db, "SELECT locale FROM identity.outbound_messages ORDER BY created_at, id"));
    }

    [Fact]
    public async Task The_persistent_cooldown_suppresses_resends_without_a_different_answer()
    {
        var (email, _) = await RegisteredAsync();

        var early = await _h.ResendAsync(email);
        _h.Time.Advance(TimeSpan.FromSeconds(59));
        var stillEarly = await _h.ResendAsync(email);

        Assert.Same(early.Value, stillEarly.Value);
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages"));

        _h.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        Assert.Equal(2L, await Admin.CountAsync(db, "identity.outbound_messages"));
    }

    [Fact]
    public async Task Concurrent_resends_cannot_bypass_the_cooldown_or_create_competing_tokens()
    {
        var (email, _) = await RegisteredAsync();
        _h.Time.Advance(TimeSpan.FromSeconds(61));

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => _h.ResendAsync(email))));

        Assert.All(results, r => Assert.True(r.IsSuccess));
        var tokens = await _h.QueuedTokensAsync(email);
        Assert.Equal(2, tokens.Count);
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.user_tokens"));
        Assert.True((await _h.VerifyAsync(tokens[1])).IsSuccess);
    }

    [Fact]
    public async Task Unknown_and_verified_emails_get_the_same_answer_and_nothing_is_queued()
    {
        var (verified, token) = await RegisteredAsync();
        Assert.True((await _h.VerifyAsync(token)).IsSuccess);
        _h.Time.Advance(TimeSpan.FromSeconds(61));

        var unknown = await _h.ResendAsync(NewEmail());
        var confirmed = await _h.ResendAsync(verified);

        Assert.Same(unknown.Value, confirmed.Value);
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages"));
    }

    [Fact]
    public async Task A_failed_resend_keeps_the_previous_token_valid()
    {
        var (email, first) = await RegisteredAsync();
        _h.Time.Advance(TimeSpan.FromSeconds(61));
        await Admin.ExecAsync(db, """
            CREATE FUNCTION identity.fail_insert() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure'; END $$;
            CREATE TRIGGER fail_insert BEFORE INSERT ON identity.outbound_messages FOR EACH ROW EXECUTE FUNCTION identity.fail_insert();
            """);

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ResendAsync(email));
        await Admin.ExecAsync(db, "DROP TRIGGER fail_insert ON identity.outbound_messages");

        Assert.Equal([first], await _h.QueuedTokensAsync(email));
        Assert.True((await _h.VerifyAsync(first)).IsSuccess);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Missing_cryptographic_configuration_fails_closed_before_any_account_lookup(bool withTokenKeys, bool withKeyDirectory)
    {
        var (existing, token) = await RegisteredAsync();
        await using var unconfigured = IdentityHarness.Create(db, withTokenKeys, withKeyDirectory);
        var before = await Admin.CountAsync(db, "identity.users");

        // New and existing accounts get the same 503: no 200-versus-503 enumeration.
        var results = new[]
        {
            await unconfigured.RegisterAsync(NewEmail()),
            await unconfigured.RegisterAsync(existing),
            await unconfigured.ResendAsync(existing),
            await unconfigured.ResendAsync(NewEmail()),
        };

        Assert.All(results, r => Assert.Equal(ErrorCodes.ServiceUnavailable, r.Error.Code));
        Assert.Equal(before, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages"));
        // VerifyEmail needs only the digest keys: unavailable without them; with (different, synthetic) keys it is an
        // ordinary invalid token.
        var verify = await unconfigured.VerifyAsync(token);
        Assert.Equal(withTokenKeys ? ErrorCodes.ValidationFailed : ErrorCodes.ServiceUnavailable, verify.Error.Code);
    }
}
