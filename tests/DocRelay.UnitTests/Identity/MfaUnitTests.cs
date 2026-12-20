using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.Identity.Infrastructure.Mfa;
using DocRelay.Identity.Infrastructure.Validation;

namespace DocRelay.UnitTests.Identity;

/// <summary>
/// I04 units (design revision 3.1 §5.3, §5.5, §5.8, §5.10; ADR-015 A11): TOTP against RFC 6238 Appendix B (TO-1), the Key
/// URI, recovery codes (RC-1, RC-2, RC-4), the second-factor budget policy (RL-1, RL-3 at policy level), the closed step-up
/// table and resource rule (SU-7, SU-8 at validator and table level), and the request validators. Synthetic values only.
/// </summary>
public sealed class MfaUnitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] RfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");

    private static async Task<IReadOnlyList<FieldError>> ValidateAsync<T>(FluentValidation.IValidator<T> validator, T command) =>
        await new FluentRequestValidator<T>(validator).ValidateAsync(command, Ct);

    /// <summary>TO-1: RFC 6238 Appendix B, SHA-1 (8 digits as published; the 6-digit code is the last six).</summary>
    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void TO_1_the_rfc_6238_sha1_vectors_hold(long unixSeconds, string expected)
    {
        var step = Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));
        Assert.Equal(expected, Totp.Code(RfcSecret, step, digits: 8));
        Assert.Equal(expected[2..], Totp.Code(RfcSecret, step));
    }

    /// <summary>TO-1: the current step ±1 is accepted and returned; ±2 is refused; only 6 ASCII digits are a TOTP.</summary>
    [Fact]
    public void TO_1_tolerance_is_one_step_either_side()
    {
        const long now = 1_000_000L;
        foreach (var delta in new[] { -1, 0, 1 })
        {
            Assert.Equal(now + delta, Totp.Match(RfcSecret, Totp.Code(RfcSecret, now + delta), now));
        }

        foreach (var delta in new[] { -3, -2, 2, 3 })
        {
            var code = Totp.Code(RfcSecret, now + delta);
            if (code != Totp.Code(RfcSecret, now - 1) && code != Totp.Code(RfcSecret, now) && code != Totp.Code(RfcSecret, now + 1))
            {
                Assert.Null(Totp.Match(RfcSecret, code, now));
            }
        }

        foreach (var malformed in new[] { "", "12345", "1234567", "12a456", "１２３４５６", " 123456" })
        {
            Assert.Null(Totp.Match(RfcSecret, malformed, now));
        }
    }

    [Fact]
    public void The_key_uri_carries_the_base32_secret_and_encodes_the_label()
    {
        Assert.Equal("MZXW6YTBOI", Base32.Encode("foobar"u8));
        Assert.Equal("", Base32.Encode([]));
        var uri = Totp.KeyUri(RfcSecret, "owner+mfa@example.test");
        Assert.Equal(
            "otpauth://totp/DocRelay:owner%2Bmfa%40example.test?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=DocRelay&algorithm=SHA1&digits=6&period=30",
            uri);
        Assert.Equal(Totp.SecretBytes, Totp.NewSecret().Length);
    }

    /// <summary>RC-1: ten 72-bit codes, exactly 12 Base64URL characters (9 random bytes), distinct.</summary>
    [Fact]
    public void RC_1_recovery_codes_are_twelve_base64url_characters_of_nine_random_bytes()
    {
        var codes = Enumerable.Range(0, 1000).Select(static _ => SecondFactorShape.NewRecoveryCode()).ToList();
        Assert.All(codes, static c =>
        {
            Assert.Equal(12, c.Length);
            Assert.True(SecondFactorShape.IsRecoveryCode(c));
            Assert.Equal(9, Base64Url.DecodeFromChars(c).Length);
        });
        Assert.Equal(codes.Count, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(10, SecondFactorShape.RecoveryCodesPerEnrolment);
    }

    /// <summary>RC-4: the accepted shapes are exact: no case folding, padding, separators or other symbols.</summary>
    [Theory]
    [InlineData("123456", true, false)]
    [InlineData("Ab3-_xYz09Qk", false, true)]
    [InlineData("000000000000", false, true)]
    [InlineData("Ab3-_xYz09Q=", false, false)]
    [InlineData("Ab3-_xYz09Q", false, false)]
    [InlineData("Ab3-_xYz09Qkk", false, false)]
    [InlineData("Ab3 _xYz09Qk", false, false)]
    [InlineData("Ab3+/xYz09Qk", false, false)]
    [InlineData("12345", false, false)]
    [InlineData("", false, false)]
    public void RC_4_second_factor_shapes_are_exact(string code, bool totp, bool recovery)
    {
        Assert.Equal(totp, SecondFactorShape.IsTotp(code));
        Assert.Equal(recovery, SecondFactorShape.IsRecoveryCode(code));
    }

    /// <summary>
    /// RC-2: salted PBKDF2 over the user id and the code: the same code for two users gives different stored values, a hash
    /// never verifies for another user or a case variant, and the stored form is not a plain SHA-256 of the code.
    /// </summary>
    [Fact]
    public void RC_2_recovery_hashes_are_salted_bound_to_the_user_and_case_sensitive()
    {
        var hasher = new RecoveryCodeHasher();
        var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        const string code = "Ab3-_xYz09Qk";
        var forA = hasher.Hash(a, code);
        var forA2 = hasher.Hash(a, code);
        var forB = hasher.Hash(b, code);
        Assert.NotEqual(forA, forA2); // per-code salt
        Assert.NotEqual(forA, forB);
        Assert.True(hasher.Verify(a, forA, code));
        Assert.False(hasher.Verify(b, forA, code));
        Assert.False(hasher.Verify(a, forA, code.ToLowerInvariant()));
        Assert.DoesNotContain(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))), forA, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(code, forA, StringComparison.Ordinal);
    }

    /// <summary>RL-1 (policy level): the TOTP cooldown table, the limit of 10, the window of 24 hours, Retry-After values.</summary>
    [Fact]
    public void RL_1_the_totp_budget_follows_the_cooldown_table_and_ends_at_ten()
    {
        var now = DateTimeOffset.Parse("2026-12-20T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var expected = new TimeSpan?[]
        {
            null, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30),
            TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(4), null,
        };
        SecondFactorBudgetState? state = null;
        for (var failure = 1; failure <= 10; failure++)
        {
            Assert.Null(SecondFactorBudget.RetryAfter(SecondFactorKind.Totp, state, now));
            state = SecondFactorBudget.AfterFailure(SecondFactorKind.Totp, state, now);
            Assert.Equal(failure, state.Failures);
            Assert.Equal(expected[failure - 1], SecondFactorBudget.CooldownAfter(SecondFactorKind.Totp, failure));
            if (failure < 10 && expected[failure - 1] is { } cooldown)
            {
                Assert.Equal(cooldown, SecondFactorBudget.RetryAfter(SecondFactorKind.Totp, state, now));
                now += cooldown; // wait out the cooldown
            }
        }

        // The 10th failure ends the window's budget: Retry-After is the time to the window's end, then a new window.
        Assert.Equal(state!.WindowStartedAt + SecondFactorBudget.Window - now, SecondFactorBudget.RetryAfter(SecondFactorKind.Totp, state, now));
        Assert.Null(SecondFactorBudget.RetryAfter(SecondFactorKind.Totp, state, state.WindowStartedAt + SecondFactorBudget.Window));
        var fresh = SecondFactorBudget.AfterFailure(SecondFactorKind.Totp, state, state.WindowStartedAt + SecondFactorBudget.Window);
        Assert.Equal(1, fresh.Failures);
    }

    /// <summary>RL-1/RL-5 (policy level): the recovery budget is separate, 20 failures, cooldowns from the 5th.</summary>
    [Fact]
    public void RL_1_the_recovery_budget_is_twenty_with_its_own_cooldowns()
    {
        Assert.Equal(20, SecondFactorBudget.Limit(SecondFactorKind.Recovery));
        Assert.Equal(10, SecondFactorBudget.Limit(SecondFactorKind.Totp));
        Assert.Null(SecondFactorBudget.CooldownAfter(SecondFactorKind.Recovery, 4));
        Assert.Equal(TimeSpan.FromMinutes(1), SecondFactorBudget.CooldownAfter(SecondFactorKind.Recovery, 5));
        Assert.Equal(TimeSpan.FromMinutes(15), SecondFactorBudget.CooldownAfter(SecondFactorKind.Recovery, 10));
        Assert.Equal(TimeSpan.FromHours(1), SecondFactorBudget.CooldownAfter(SecondFactorKind.Recovery, 19));
        Assert.Null(SecondFactorBudget.CooldownAfter(SecondFactorKind.Recovery, 20));
    }

    /// <summary>RL-3 (policy level): only the window's end starts a new budget; a later failure inside the window continues it.</summary>
    [Fact]
    public void RL_3_nothing_but_the_end_of_the_window_resets_a_budget()
    {
        var start = DateTimeOffset.Parse("2026-12-20T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var state = new SecondFactorBudgetState(start, 9, null);
        var later = SecondFactorBudget.AfterFailure(SecondFactorKind.Totp, state, start + TimeSpan.FromHours(23));
        Assert.Equal((start, 10), (later.WindowStartedAt, later.Failures));
        Assert.NotNull(SecondFactorBudget.RetryAfter(SecondFactorKind.Totp, later, start + TimeSpan.FromHours(23.5)));
    }

    /// <summary>SU-7, SU-8 (table and validator level): the closed action table and the exact resource rule.</summary>
    [Fact]
    public void SU_8_resource_scoped_actions_require_their_resource_and_resource_free_actions_forbid_one()
    {
        var table = new StepUpActions(
        [
            new("test.scoped", FactorAtStepUp: true, StepUpResource.Required), // test-only; never in the production table
            new(StepUpActions.MfaSetup, FactorAtStepUp: true, StepUpResource.Forbidden),
        ]);
        var scoped = table.Find("test.scoped")!;
        Assert.False(StepUpActions.ResourceAllowed(scoped, null));
        Assert.False(StepUpActions.ResourceAllowed(scoped, Guid.Empty));
        Assert.True(StepUpActions.ResourceAllowed(scoped, Guid.CreateVersion7()));
        var free = table.Find(StepUpActions.MfaSetup)!;
        Assert.True(StepUpActions.ResourceAllowed(free, null));
        Assert.False(StepUpActions.ResourceAllowed(free, Guid.CreateVersion7()));
        Assert.Equal([StepUpActions.MfaDisable, StepUpActions.MfaSetup], StepUpActions.Default.Names.Order(StringComparer.Ordinal));
        Assert.Null(StepUpActions.Default.Find("test.scoped"));
        Assert.False(StepUpActions.Default.Find(StepUpActions.MfaDisable)!.FactorAtStepUp); // option A: the disable request carries the factor
    }

    [Fact]
    public async Task SU_7_the_step_up_validator_admits_only_known_actions_their_resource_rule_and_the_factor_shapes()
    {
        var validator = new StepUpCommandValidator();
        StepUpCommand Command(string? action = StepUpActions.MfaSetup, Guid? resource = null, string? password = "a password", string? code = null) =>
            new(Guid.CreateVersion7(), Guid.CreateVersion7(), action, resource, password, code, new SessionQuota(10, TimeSpan.FromMinutes(15)));

        Assert.Empty(await ValidateAsync(validator, Command()));
        Assert.Empty(await ValidateAsync(validator, Command(code: "123456")));
        Assert.Empty(await ValidateAsync(validator, Command(code: "Ab3-_xYz09Qk")));
        Assert.Contains(await ValidateAsync(validator, Command(action: "workspace.delete")), static e => e.Field == "action");
        Assert.Contains(await ValidateAsync(validator, Command(action: null)), static e => e.Field == "action");
        Assert.Contains(await ValidateAsync(validator, Command(resource: Guid.CreateVersion7())), static e => e.Field == "resourceId");
        Assert.Contains(await ValidateAsync(validator, Command(password: "")), static e => e.Field == "password");
        Assert.Contains(await ValidateAsync(validator, Command(code: "12345")), static e => e.Field == "mfaCode");
    }

    [Fact]
    public async Task The_code_validators_accept_exactly_the_two_shapes()
    {
        var verify = new VerifySignInMfaCommandValidator();
        Assert.Empty(await ValidateAsync(verify, new VerifySignInMfaCommand(Guid.CreateVersion7(), "123456", null, null)));
        Assert.Contains(await ValidateAsync(verify, new VerifySignInMfaCommand(Guid.CreateVersion7(), "ab3-_xyz09qk=", null, null)), static e => e.Field == "code");
        Assert.Contains(await ValidateAsync(verify, new VerifySignInMfaCommand(null, "123456", null, null)), static e => e.Field == "challengeId");

        var confirm = new ConfirmMfaCommandValidator();
        var quota = new SessionQuota(10, TimeSpan.FromMinutes(15));
        Assert.Empty(await ValidateAsync(confirm, new ConfirmMfaCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "123456", quota)));
        Assert.Contains(await ValidateAsync(confirm, new ConfirmMfaCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "Ab3-_xYz09Qk", quota)),
            static e => e.Field == "code"); // confirmation takes a code of the pending secret only

        var disable = new DisableMfaCommandValidator();
        Assert.Empty(await ValidateAsync(disable, new DisableMfaCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), "Ab3-_xYz09Qk")));
        Assert.Contains(await ValidateAsync(disable, new DisableMfaCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), null)), static e => e.Field == "code");
    }
}
