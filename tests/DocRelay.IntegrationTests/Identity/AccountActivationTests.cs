using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// CR-I01-01: account pre-hijacking regression suite for the email-first lifecycle (ADR-015 Amendment A2), on real
/// PostgreSQL with the real control role. Before A2 (head 857d9fd), registration stored the requester's password hash
/// and confirmation kept it; these tests pin the corrected behaviour: no credential exists until the mailbox owner
/// activates the account with the token, and only that activation can set the initial password.
/// </summary>
public sealed class AccountActivationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string OwnerPassword = "owner chosen password";
    private const string AttackerPassword = "attacker chosen password";
    private static readonly FieldError InvalidToken = new("token", FieldErrorCodes.Invalid);

    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(AccountActivationTests));
        _h = IdentityHarness.Create(db, configure: IdentityHarness.UnboundedAdmission); // the N-way activation race
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private static string NewEmail() => $"victim-{Guid.NewGuid():N}@example.test";

    private async Task<(string Email, string Token)> PendingAsync()
    {
        var email = NewEmail();
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);
        return (email, Assert.Single(await _h.QueuedTokensAsync(email)));
    }

    private Task<string?> PasswordHashAsync() => Admin.ScalarAsync<string?>(db, "SELECT password_hash FROM identity.users");

    /// <summary>Authorized test inspection path: the administrator reads the hash and the framework hasher checks it.</summary>
    private async Task<bool> PasswordIsAsync(string password)
    {
        var hash = await PasswordHashAsync();
        return hash is not null
            && new PasswordHasher<DocRelayUser>().VerifyHashedPassword(new DocRelayUser(), hash, password) != PasswordVerificationResult.Failed;
    }

    private static void AssertInvalidToken(Result<DocRelay.Identity.Application.Accounts.Acknowledgement> result)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal([InvalidToken], result.Error.FieldErrors);
    }

    [Fact]
    public async Task A_registration_requester_cannot_give_the_pending_account_any_credential()
    {
        await PendingAsync();

        // 1/2: no password, no profile, unconfirmed; the command has no password field at all.
        Assert.Null(await PasswordHashAsync());
        Assert.Null(await Admin.ScalarAsync<string?>(db, "SELECT display_name FROM identity.users"));
        Assert.Null(typeof(DocRelay.Identity.Application.Accounts.Register.RegisterCommand).GetProperty("Password"));
        Assert.Equal(0, _h.Hasher.Hashes);
    }

    [Fact]
    public async Task The_mailbox_owner_sets_the_initial_password_and_profile_at_activation_and_no_other_password_works()
    {
        var (email, token) = await PendingAsync();

        Assert.True((await _h.VerifyAsync(token, "Real Owner", OwnerPassword)).IsSuccess);

        // 3/4/5: the verifier's password is the only active credential, checked with the framework hasher.
        Assert.True(await PasswordIsAsync(OwnerPassword));
        Assert.False(await PasswordIsAsync(AttackerPassword));
        Assert.Equal("Real Owner|true", await Admin.ScalarAsync<string>(db, "SELECT display_name || '|' || email_confirmed FROM identity.users"));
        Assert.Equal(1, _h.Hasher.Hashes);
        Assert.Equal(0L, await Admin.RowsOutsideIdentityAsync(db)); // 16: no session, workspace, membership or trial
        _ = email;
    }

    [Fact]
    public async Task Invalid_expired_replaced_and_replayed_tokens_cannot_establish_a_password()
    {
        var (email, first) = await PendingAsync();

        AssertInvalidToken(await _h.VerifyAsync(first[..63] + (first[^1] == 'A' ? 'B' : 'A'), "X", AttackerPassword)); // invalid
        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        AssertInvalidToken(await _h.VerifyAsync(first, "X", AttackerPassword)); // replaced
        var second = (await _h.QueuedTokensAsync(email)).Last();
        _h.Time.Advance(TimeSpan.FromHours(24));
        AssertInvalidToken(await _h.VerifyAsync(second, "X", AttackerPassword)); // expired
        Assert.Null(await PasswordHashAsync());

        _h.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        var third = (await _h.QueuedTokensAsync(email)).Last();
        Assert.True((await _h.VerifyAsync(third, "Real Owner", OwnerPassword)).IsSuccess);
        AssertInvalidToken(await _h.VerifyAsync(third, "X", AttackerPassword)); // replayed

        Assert.True(await PasswordIsAsync(OwnerPassword));
        Assert.False(await PasswordIsAsync(AttackerPassword));
    }

    [Fact]
    public async Task A_rejected_password_rolls_back_the_token_consumption_and_leaves_the_account_pending()
    {
        // 7: a framework password validator rejects the password inside the activation transaction, after the token
        // was consumed; everything rolls back and the same token still activates with an acceptable password.
        await using var strict = IdentityHarness.Create(db, keyDirectory: _h.KeyDirectory, configure: s =>
            s.AddScoped<IPasswordValidator<DocRelayUser>, RejectPasswordContaining>());
        var email = NewEmail();
        Assert.True((await strict.RegisterAsync(email)).IsSuccess);
        var token = Assert.Single(await strict.QueuedTokensAsync(email));
        var state = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens");

        var rejected = await strict.VerifyAsync(token, "Real Owner", "rejected by policy!");

        Assert.Equal([new FieldError("password", FieldErrorCodes.Invalid)], rejected.Error.FieldErrors);
        Assert.Equal(state, await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens"));
        Assert.Equal("false|true", await Admin.ScalarAsync<string>(db, "SELECT email_confirmed || '|' || (password_hash IS NULL) FROM identity.users"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.consent_records")); // T9: no acceptance without the activation
        Assert.True((await strict.VerifyAsync(token, "Real Owner", OwnerPassword)).IsSuccess);
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.consent_records"));
    }

    [Fact]
    public async Task A_database_failure_during_activation_restores_token_password_and_confirmation()
    {
        // 10: fault injected by a test trigger that fails the activation UPDATE after the token was consumed.
        var (_, token) = await PendingAsync();
        var state = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens");
        await Admin.ExecAsync(db, """
            CREATE FUNCTION identity.fail_update() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure'; END $$;
            CREATE TRIGGER fail_update BEFORE UPDATE ON identity.users FOR EACH ROW EXECUTE FUNCTION identity.fail_update();
            """);

        await SyntheticFailure.AssertCausedByAsync(() => _h.VerifyAsync(token));
        await Admin.ExecAsync(db, "DROP TRIGGER fail_update ON identity.users");

        Assert.Equal(state, await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens"));
        Assert.Null(await PasswordHashAsync());
        Assert.True((await _h.VerifyAsync(token)).IsSuccess);
    }

    [Fact]
    public async Task Concurrent_activations_with_different_passwords_commit_exactly_one()
    {
        // 8: exactly one activation; the stored password is that request's password.
        var (_, token) = await PendingAsync();
        var passwords = Enumerable.Range(0, 10).Select(i => $"candidate password {i:00}").ToArray();

        var results = await Task.WhenAll(passwords.Select(p => Task.Run(() => _h.VerifyAsync(token, "Owner", p))));

        var winner = Assert.Single(passwords.Where((_, i) => results[i].IsSuccess));
        Assert.All(results.Where(r => !r.IsSuccess), AssertInvalidToken);
        Assert.True(await PasswordIsAsync(winner));
        Assert.Single(passwords, p => PasswordIsAsync(p).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task Concurrent_resend_and_activation_keep_the_single_use_invariant()
    {
        // 9: whichever commits first, the outcome is consistent: either activated with the owner's password (the resend
        // then changes nothing) or still pending with a newer token (the old one stopped validating).
        var (email, token) = await PendingAsync();
        _h.Time.Advance(TimeSpan.FromSeconds(60));

        var verify = Task.Run(() => _h.VerifyAsync(token, "Owner", OwnerPassword));
        var resend = Task.Run(() => _h.ResendAsync(email));
        await Task.WhenAll(verify, resend);

        Assert.True(resend.Result.IsSuccess);
        if (verify.Result.IsSuccess)
        {
            Assert.True(await PasswordIsAsync(OwnerPassword));
            Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages"));
        }
        else
        {
            AssertInvalidToken(verify.Result);
            Assert.Null(await PasswordHashAsync());
            Assert.Equal(2L, await Admin.CountAsync(db, "identity.outbound_messages"));
            Assert.True((await _h.VerifyAsync((await _h.QueuedTokensAsync(email)).Last(), "Owner", OwnerPassword)).IsSuccess);
        }

        Assert.Equal(1L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.users WHERE email_confirmed"));
    }

    [Fact]
    public async Task A_confirmed_account_can_never_receive_another_initial_password()
    {
        // 11: through the application (replay, a new registration, resend, the framework API) and the store.
        var (email, token) = await PendingAsync();
        Assert.True((await _h.VerifyAsync(token, "Real Owner", OwnerPassword)).IsSuccess);
        _h.Time.Advance(TimeSpan.FromMinutes(5));

        AssertInvalidToken(await _h.VerifyAsync(token, "Attacker", AttackerPassword));
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);
        Assert.True((await _h.ResendAsync(email)).IsSuccess);
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.outbound_messages"));

        await _h.InRolledBackTransactionAsync(async services =>
        {
            // The framework path is closed: AddPasswordAsync ends in the store's UpdateAsync, which never reports success.
            var users = services.GetRequiredService<UserManager<DocRelayUser>>();
            var user = (await users.FindByEmailAsync(email))!;
            await Assert.ThrowsAsync<NotSupportedException>(() => users.AddPasswordAsync(user, AttackerPassword));
        });

        // The explicit activation path refuses a confirmed account (no row matches; the guard would reject it anyway).
        var id = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
        var stamp = await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");
        await _h.InRolledBackTransactionAsync(async services =>
        {
            var accounts = services.GetRequiredService<IAccountStore>();
            Assert.False(await accounts.ActivateAsync(
                new AccountActivation(id, new PasswordHash("AQAAAAIAAYagAAAAEsynthetic"), "Attacker", stamp), TestContext.Current.CancellationToken));
        });

        Assert.True(await PasswordIsAsync(OwnerPassword));
        Assert.False(await PasswordIsAsync(AttackerPassword));
    }

    /// <summary>
    /// ADR-015 A4.2: a password validator that rejects without any error keeps the pre-A4 answer (the safe token error)
    /// and rolls everything back.
    /// </summary>
    [Fact]
    public async Task A_password_rejection_without_a_reason_answers_with_the_token_error_and_rolls_back()
    {
        await using var strict = IdentityHarness.Create(db, keyDirectory: _h.KeyDirectory, configure: s =>
            s.AddScoped<IPasswordValidator<DocRelayUser>, RejectWithoutReason>());
        var email = NewEmail();
        Assert.True((await strict.RegisterAsync(email)).IsSuccess);
        var token = Assert.Single(await strict.QueuedTokensAsync(email));
        var state = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens");

        AssertInvalidToken(await strict.VerifyAsync(token, "Real Owner", OwnerPassword));
        Assert.Equal(state, await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens"));
        Assert.Equal("false|true", await Admin.ScalarAsync<string>(db, "SELECT email_confirmed || '|' || (password_hash IS NULL) FROM identity.users"));
    }

    private sealed class RejectWithoutReason : IPasswordValidator<DocRelayUser>
    {
        public Task<IdentityResult> ValidateAsync(UserManager<DocRelayUser> manager, DocRelayUser user, string? password) =>
            Task.FromResult(IdentityResult.Failed());
    }

    private sealed class RejectPasswordContaining : IPasswordValidator<DocRelayUser>
    {
        public Task<IdentityResult> ValidateAsync(UserManager<DocRelayUser> manager, DocRelayUser user, string? password) =>
            Task.FromResult(password?.Contains("rejected", StringComparison.Ordinal) == true
                ? IdentityResult.Failed(new IdentityError { Code = "PasswordRejectedByPolicy", Description = "synthetic" })
                : IdentityResult.Success);
    }
}
