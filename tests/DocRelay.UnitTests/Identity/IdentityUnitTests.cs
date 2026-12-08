using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Application.Accounts.Consent;
using DocRelay.Identity.Application.Accounts.Register;
using DocRelay.Identity.Application.Accounts.ResendVerification;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Endpoints;
using DocRelay.Identity.Infrastructure.Consent;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Validation;
using DocRelay.BuildingBlocks.Endpoints;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace DocRelay.UnitTests.Identity;

/// <summary>I01-T01 rules that need no database: request shape, token format, options, keys, payload protection, resources.</summary>
public sealed class IdentityUnitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IReadOnlyList<FieldError>> ValidateAsync<T>(FluentValidation.IValidator<T> validator, T command) =>
        await new FluentRequestValidator<T>(validator).ValidateAsync(command, Ct);

    /// <summary>A valid activation command; a test changes only the part it is about.</summary>
    private static VerifyEmailCommand Activation(
        string? token = null, string? displayName = "Owner", string? password = "owner chosen password",
        bool? acceptTerms = true, string? termsVersion = "synthetic-terms-1", string? locale = "en",
        bool? marketingConsent = null, string? marketingConsentVersion = null) =>
        new(token ?? new string('t', 64), displayName, password, acceptTerms, termsVersion, locale, marketingConsent, marketingConsentVersion);

    [Theory]
    [InlineData("a@b", "en", null, null)]
    [InlineData("a@", "en", "email", FieldErrorCodes.TooShort)]
    [InlineData("a@@b.c", "en", "email", FieldErrorCodes.InvalidFormat)]
    [InlineData(null, "tr", "email", FieldErrorCodes.Required)]
    [InlineData("a@b", "EN", "locale", FieldErrorCodes.Invalid)]
    [InlineData("a@b", null, "locale", FieldErrorCodes.Required)]
    public async Task Register_request_boundaries_follow_the_email_first_contract(string? email, string? locale, string? field, string? code)
    {
        var errors = await ValidateAsync(new RegisterCommandValidator(), new RegisterCommand(email, locale));

        Assert.Equal(field is null ? [] : [new FieldError(field, code!)], errors);
    }

    [Theory]
    [InlineData("x234567890ab", "N", null, null)]
    [InlineData("x234567890a", "N", "password", FieldErrorCodes.TooShort)]
    [InlineData(null, "N", "password", FieldErrorCodes.Required)]
    [InlineData("x234567890ab", "", "displayName", FieldErrorCodes.Required)]
    [InlineData("x234567890ab", "   ", "displayName", FieldErrorCodes.Required)]
    public async Task Activation_request_boundaries_follow_the_contract(string? password, string? displayName, string? field, string? code)
    {
        var errors = await ValidateAsync(new VerifyEmailCommandValidator(), Activation(password: password, displayName: displayName));

        Assert.Equal(field is null ? [] : [new FieldError(field, code!)], errors);
    }

    [Fact]
    public async Task Upper_bounds_are_inclusive_and_one_more_is_too_long()
    {
        var local = new string('a', 254 - "@b.example".Length);
        Assert.Empty(await ValidateAsync(new RegisterCommandValidator(), new RegisterCommand(local + "@b.example", "en")));
        Assert.Equal([new FieldError("email", FieldErrorCodes.TooLong)],
            await ValidateAsync(new RegisterCommandValidator(), new RegisterCommand(local + "x@b.example", "en")));

        Assert.Empty(await ValidateAsync(new VerifyEmailCommandValidator(), Activation(password: new string('p', 128), displayName: new string('n', 120))));
        Assert.Equal([new FieldError("displayName", FieldErrorCodes.TooLong), new FieldError("password", FieldErrorCodes.TooLong)],
            await ValidateAsync(new VerifyEmailCommandValidator(), Activation(password: new string('p', 129), displayName: new string('n', 121))));
    }

    /// <summary>
    /// Independent security review B1: non-ASCII letters that Identity's upper-invariant normalization folds onto ASCII
    /// (dotless i, long s, Kelvin sign) would let one address occupy another's normalized email. ASCII only.
    /// </summary>
    /// <summary>
    /// Why non-ASCII is rejected: Identity's normalizer (NFC, then upper-invariant) folds some non-ASCII letters onto ASCII
    /// ones, so such an address would occupy another address's normalized email. Observed on .NET 10: the long s and
    /// the Kelvin sign fold; the dotless i does not (invariant casing keeps it), but it is rejected with all non-ASCII.
    /// </summary>
    [Fact]
    public void Identitys_normalizer_folds_some_non_ascii_letters_onto_ascii_which_is_why_they_are_rejected()
    {
        var normalizer = new Microsoft.AspNetCore.Identity.UpperInvariantLookupNormalizer();

        Assert.Equal("SAM@EXAMPLE.TEST", normalizer.NormalizeEmail("\u017Fam@example.test"));
        Assert.Equal("KELVIN@EXAMPLE.TEST", normalizer.NormalizeEmail("\u212Aelvin@example.test"));
        Assert.Equal("ADM\u0131N@EXAMPLE.TEST", normalizer.NormalizeEmail("adm\u0131n@example.test"));
    }

    [Theory]
    [InlineData("adm\u0131n@example.test")]
    [InlineData("\u017Fam@example.test")]
    [InlineData("\u212Aelvin@example.test")]
    [InlineData("user@b\u0131gbank.test")]
    [InlineData("caf\u00E9@example.test")]
    public async Task Non_ascii_addresses_are_rejected_so_no_address_can_fold_onto_another(string email)
    {
        Assert.Equal([new FieldError("email", FieldErrorCodes.InvalidFormat)],
            await ValidateAsync(new RegisterCommandValidator(), new RegisterCommand(email, "en")));
        Assert.Equal([new FieldError("email", FieldErrorCodes.InvalidFormat)],
            await ValidateAsync(new ResendVerificationCommandValidator(), new ResendVerificationCommand(email, null)));
    }

    [Theory]
    [InlineData(15, FieldErrorCodes.TooShort)]
    [InlineData(16, null)]
    [InlineData(512, null)]
    [InlineData(513, FieldErrorCodes.TooLong)]
    public async Task Token_request_length_follows_the_committed_16_to_512_bound(int length, string? code)
    {
        var errors = await ValidateAsync(new VerifyEmailCommandValidator(), Activation(token: new string('t', length)));

        Assert.Equal(code is null ? [] : [new FieldError("token", code)], errors);
    }

    // ---- Consent at activation (ADR-015 Amendment A5): request shape ----------------------------------------------------

    /// <summary>T3: acceptance is an explicit true; absent and false are the same missing acceptance.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Terms_acceptance_must_be_an_explicit_true(bool? acceptTerms) =>
        Assert.Equal([new FieldError("acceptTerms", FieldErrorCodes.Required)],
            await ValidateAsync(new VerifyEmailCommandValidator(), Activation(acceptTerms: acceptTerms)));

    [Theory]
    [InlineData(null, FieldErrorCodes.Required)]
    [InlineData("", FieldErrorCodes.Required)]
    [InlineData("2026.12-a_b", null)]
    [InlineData("v 1", FieldErrorCodes.InvalidFormat)]
    [InlineData("sürüm-1", FieldErrorCodes.InvalidFormat)]
    [InlineData("v1;drop", FieldErrorCodes.InvalidFormat)]
    public async Task A_terms_version_has_the_committed_shape(string? version, string? code) =>
        Assert.Equal(code is null ? [] : [new FieldError("termsVersion", code)],
            await ValidateAsync(new VerifyEmailCommandValidator(), Activation(termsVersion: version)));

    [Fact]
    public async Task A_version_is_at_most_40_characters()
    {
        Assert.Empty(await ValidateAsync(new VerifyEmailCommandValidator(), Activation(termsVersion: new string('v', 40))));
        Assert.Equal([new FieldError("termsVersion", FieldErrorCodes.TooLong)],
            await ValidateAsync(new VerifyEmailCommandValidator(), Activation(termsVersion: new string('v', 41))));
    }

    /// <summary>T21: the language of the record is a required request value and is never defaulted.</summary>
    [Theory]
    [InlineData(null, FieldErrorCodes.Required)]
    [InlineData("", FieldErrorCodes.Required)]
    [InlineData("de", FieldErrorCodes.Invalid)]
    [InlineData("EN", FieldErrorCodes.Invalid)]
    [InlineData("tr", null)]
    public async Task The_activation_locale_is_required_and_one_of_the_supported_ones(string? locale, string? code) =>
        Assert.Equal(code is null ? [] : [new FieldError("locale", code)],
            await ValidateAsync(new VerifyEmailCommandValidator(), Activation(locale: locale)));

    [Fact]
    public async Task A_marketing_version_is_required_only_when_marketing_consent_is_granted()
    {
        var validator = new VerifyEmailCommandValidator();
        Assert.Empty(await ValidateAsync(validator, Activation(marketingConsent: null)));
        Assert.Empty(await ValidateAsync(validator, Activation(marketingConsent: false, marketingConsentVersion: "not a version")));
        Assert.Empty(await ValidateAsync(validator, Activation(marketingConsent: true, marketingConsentVersion: "synthetic-marketing-1")));
        Assert.Equal([new FieldError("marketingConsentVersion", FieldErrorCodes.Required)],
            await ValidateAsync(validator, Activation(marketingConsent: true)));
        Assert.Equal([new FieldError("marketingConsentVersion", FieldErrorCodes.InvalidFormat)],
            await ValidateAsync(validator, Activation(marketingConsent: true, marketingConsentVersion: "not a version")));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("2026-12-07.v1_draft", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("has space", false)]
    [InlineData("ü", false)]
    public void A_document_version_is_an_opaque_ascii_label(string? value, bool expected) => Assert.Equal(expected, ConsentRules.IsVersion(value));

    /// <summary>T6: a configured version with a wrong shape stops the host; an absent one is valid and means closed.</summary>
    [Fact]
    public void Consent_configuration_accepts_absent_versions_and_rejects_malformed_ones()
    {
        var validator = new ConsentOptionsValidator();
        Assert.True(validator.Validate(null, new ConsentOptions()).Succeeded);
        Assert.True(validator.Validate(null, new ConsentOptions { TermsVersion = "synthetic-terms-1", MarketingVersion = "synthetic-marketing-1" }).Succeeded);
        Assert.True(validator.Validate(null, new ConsentOptions { TermsVersion = new string('v', 41) }).Failed);
        Assert.True(validator.Validate(null, new ConsentOptions { TermsVersion = "" }).Failed);
        Assert.True(validator.Validate(null, new ConsentOptions { TermsVersion = "ok", MarketingVersion = "not ok" }).Failed);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("tr", true)]
    [InlineData("fr", false)]
    public async Task Resend_locale_is_optional_but_must_be_supported(string? locale, bool valid)
    {
        var errors = await ValidateAsync(new ResendVerificationCommandValidator(), new ResendVerificationCommand("a@example.test", locale));

        Assert.Equal(valid, errors.Count == 0);
    }

    private static readonly VerificationTokenService TokenFormat =
        new(new VerificationTokenKeys(Options.Create(new VerificationTokenKeyOptions())));

    [Fact]
    public void Tokens_are_64_base64url_characters_that_name_their_user()
    {
        var user = Guid.CreateVersion7();
        var raw = new byte[48];
        user.TryWriteBytes(raw.AsSpan(0, 16), bigEndian: true, out _);
        RandomNumberGenerator.Fill(raw.AsSpan(16));
        var token = Base64Url.EncodeToString(raw);

        Assert.Equal(VerificationTokenService.TokenLength, token.Length);
        Assert.True(TokenFormat.TryReadAccountId(token, out var read));
        Assert.Equal(user, read);
        Assert.False(TokenFormat.TryReadAccountId(token[..63], out _));
        Assert.False(TokenFormat.TryReadAccountId(token[..63] + "=", out _));
        Assert.False(TokenFormat.TryReadAccountId(new string('A', 64), out _)); // empty user id
    }

    [Fact]
    public void Verification_defaults_are_the_owner_approved_values_and_bounds_are_enforced()
    {
        var defaults = new EmailVerificationOptions();
        Assert.Equal((TimeSpan.FromHours(24), TimeSpan.FromSeconds(60)), (defaults.TokenLifetime, defaults.ResendCooldown));
        var validator = new EmailVerificationOptionsValidator();

        Assert.True(validator.Validate(null, defaults).Succeeded);
        Assert.True(validator.Validate(null, new EmailVerificationOptions { TokenLifetime = TimeSpan.FromDays(8) }).Failed);
        Assert.True(validator.Validate(null, new EmailVerificationOptions { ResendCooldown = TimeSpan.Zero }).Failed);
        Assert.True(validator.Validate(null, new EmailVerificationOptions { MaxDeliveryAttempts = 0 }).Failed);
    }

    [Theory]
    [InlineData(3, 15, true)]    // CR-I01-06 initial default: 3 issuances per rolling 15 minutes
    [InlineData(1, 1, true)]
    [InlineData(10, 1440, true)]
    [InlineData(0, 15, false)]
    [InlineData(11, 15, false)]  // bounded: the issuance history lives in one token-state row
    [InlineData(3, 0, false)]
    [InlineData(3, 1441, false)]
    public void The_issuance_cap_is_configurable_within_bounds(int limit, int windowMinutes, bool valid)
    {
        var defaults = new EmailVerificationOptions();
        Assert.Equal((3, TimeSpan.FromMinutes(15)), (defaults.IssuanceLimit, defaults.IssuanceWindow));

        var result = new EmailVerificationOptionsValidator().Validate(null,
            new EmailVerificationOptions { IssuanceLimit = limit, IssuanceWindow = TimeSpan.FromMinutes(windowMinutes) });

        Assert.Equal(valid, result.Succeeded);
    }

    [Theory]
    [InlineData(1, "1", 32, true)]
    [InlineData(2, "1", 32, false)]   // active version missing
    [InlineData(1, "1", 31, false)]   // too short
    [InlineData(1, "x", 32, false)]   // invalid version
    [InlineData(0, "0", 32, false)]   // no active version
    public void Token_keys_are_ready_only_when_valid(int active, string version, int bytes, bool ready)
    {
        var options = new VerificationTokenKeyOptions { ActiveKeyVersion = active };
        options.Keys[version] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes));

        Assert.Equal(ready, new VerificationTokenKeys(Options.Create(options)).IsReady);
    }

    /// <summary>I01-T03 (found by E3): an entry without material is malformed, so the ring is not ready (503), never a crash.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_key_entry_without_material_makes_the_ring_not_ready(string? material)
    {
        var options = new VerificationTokenKeyOptions { ActiveKeyVersion = 1 };
        options.Keys["1"] = material!;

        Assert.False(new VerificationTokenKeys(Options.Create(options)).IsReady);
    }

    private static readonly OutboundBinding Bound = new(Guid.CreateVersion7(), "email_verification", "owner@example.test", "tr",
        DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_123));

    [Fact]
    public void Payloads_round_trip_across_instances_and_restarts_on_the_shared_key_ring()
    {
        var directory = Directory.CreateTempSubdirectory("docrelay-dp-unit-").FullName;
        try
        {
            var options = Options.Create(new OutboundProtectionOptions { KeyDirectory = directory });
            var userId = Guid.CreateVersion7();
            var protectedPayload = new OutboundMessageProtector(options).Protect(Bound, new OutboundPayload("synthetic-token", userId));

            // A second instance (another process or a restart) with the same directory and application name reads it.
            Assert.Equal(new OutboundPayload("synthetic-token", userId), new OutboundMessageProtector(options).Unprotect(Bound, protectedPayload));
            Assert.DoesNotContain("synthetic-token", System.Text.Encoding.UTF8.GetString(protectedPayload), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// CR-I01-03: the payload decrypts only for the row it was written for. Every value is one the relay can read with
    /// its existing grants (id, kind, recipient, locale, expiry); no new grant is needed to verify the binding.
    /// </summary>
    [Theory]
    [InlineData("copied-to-another-message")]
    [InlineData("recipient")]
    [InlineData("kind")]
    [InlineData("locale")]
    [InlineData("expiry")]
    [InlineData("tampered")]
    [InlineData("wrong-purpose")]
    [InlineData("wrong-key-ring")]
    public void A_payload_does_not_decrypt_outside_its_binding(string mismatch)
    {
        var directory = Directory.CreateTempSubdirectory("docrelay-dp-unit-").FullName;
        var otherRing = Directory.CreateTempSubdirectory("docrelay-dp-unit-").FullName;
        try
        {
            var protector = new OutboundMessageProtector(Options.Create(new OutboundProtectionOptions { KeyDirectory = directory }));
            var payload = protector.Protect(Bound, new OutboundPayload("synthetic-token", Guid.CreateVersion7()));

            Action attempt = mismatch switch
            {
                "copied-to-another-message" => () => protector.Unprotect(Bound with { MessageId = Guid.CreateVersion7() }, payload),
                "recipient" => () => protector.Unprotect(Bound with { RecipientEmail = "attacker@example.test" }, payload),
                "kind" => () => protector.Unprotect(Bound with { Kind = "password_reset" }, payload),
                "locale" => () => protector.Unprotect(Bound with { Locale = "en" }, payload),
                "expiry" => () => protector.Unprotect(Bound with { ExpiresAt = Bound.ExpiresAt.AddMilliseconds(1) }, payload),
                "tampered" => () => protector.Unprotect(Bound, [.. payload[..^1], (byte)(payload[^1] ^ 0x01)]),
                "wrong-purpose" => () => DataProtectionProvider.Create(new DirectoryInfo(directory), b => b.SetApplicationName(OutboundMessageProtector.ApplicationName))
                    .CreateProtector("DocRelay.Identity.SomethingElse.v1").Unprotect(payload),
                _ => () => new OutboundMessageProtector(Options.Create(new OutboundProtectionOptions { KeyDirectory = otherRing })).Unprotect(Bound, payload),
            };

            Assert.ThrowsAny<CryptographicException>(attempt);
            Assert.Equal("synthetic-token", protector.Unprotect(Bound, payload).Token); // the right binding still works
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
            Directory.Delete(otherRing, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/keys")]
    public void Without_a_usable_key_ring_there_is_no_plaintext_fallback(string? directory)
    {
        var protector = new OutboundMessageProtector(Options.Create(new OutboundProtectionOptions { KeyDirectory = directory }));

        Assert.False(protector.IsReady);
        Assert.Throws<InvalidOperationException>(() => protector.Protect(Bound, new OutboundPayload("synthetic-token", Guid.Empty)));
    }

    [Fact]
    public void A_key_directory_that_does_not_exist_is_not_ready_and_is_never_created()
    {
        var missing = Path.Combine(Path.GetTempPath(), "docrelay-dp-missing-" + Guid.NewGuid().ToString("N"));

        var protector = new OutboundMessageProtector(Options.Create(new OutboundProtectionOptions { KeyDirectory = missing }));

        Assert.False(protector.IsReady);
        Assert.False(Directory.Exists(missing));
    }

    [Theory]
    [InlineData(null, "198.51.100.7", "127.0.0.1")]          // no trusted proxy: a loopback peer's header is ignored
    [InlineData("10.0.0.5", "198.51.100.7", "127.0.0.1")]    // a different trusted proxy: still ignored
    [InlineData("127.0.0.1", "198.51.100.7", "198.51.100.7")] // the configured proxy: honoured
    public async Task Forwarded_headers_are_honoured_only_from_configured_proxies(string? knownProxy, string forwardedFor, string expected)
    {
        var settings = new Dictionary<string, string?>();
        if (knownProxy is not null)
        {
            settings[ApiPipeline.ForwardedHeadersSection + ":KnownProxies:0"] = knownProxy;
        }

        var services = new ServiceCollection().AddLogging();
        services.AddDocRelayApi(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        await using var provider = services.BuildServiceProvider();
        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance,
            provider.GetRequiredService<IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>>());
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Forwarded-For"] = forwardedFor;

        await middleware.Invoke(context);

        Assert.Equal(expected, context.Connection.RemoteIpAddress!.ToString());
    }

    [Fact]
    public void The_acknowledgement_exists_in_both_languages_within_the_contract_length()
    {
        var english = IdentityEndpoints.Message("VerificationAcknowledged", ApiLanguage.English);
        var turkish = IdentityEndpoints.Message("VerificationAcknowledged", ApiLanguage.Turkish);

        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.False(string.IsNullOrWhiteSpace(turkish));
        Assert.NotEqual(english, turkish);
        Assert.All(new[] { english!, turkish! }, m => Assert.InRange(m.Length, 1, 200));
    }

    [Theory]
    [InlineData("203.0.113.9", "203.0.113.9")]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    public void Rate_limit_partitions_group_ipv6_by_prefix(string address, string key)
    {
        Assert.Equal(key, ApiRateLimiting.ClientKey(IPAddress.Parse(address)));
    }

    [Fact]
    public void Rate_limits_default_to_the_reviewed_values_and_reject_nonsense()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Equal(new ClientRateLimit(5, TimeSpan.FromMinutes(15)), ClientRateLimit.From(empty, "Identity:RateLimits:Register", 5, TimeSpan.FromMinutes(15)));

        var zero = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["X:PermitLimit"] = "0" }).Build();
        Assert.Throws<InvalidOperationException>(() => ClientRateLimit.From(zero, "X", 5, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Commands_and_requests_never_print_their_values()
    {
        var printed = string.Join(' ',
            new RegisterCommand("canary@example.test", "en"),
            new VerifyEmailCommand("canary-token-canary-token", "Canary", "canary-password", true, "canary-version", "en", true, "canary-version"),
            new ResendVerificationCommand("canary@example.test", "en"),
            new RegisterRequest("canary@example.test", "en"),
            new VerifyEmailRequest("canary-token-canary-token", "Canary", "canary-password", true, "canary-version", "en", true, "canary-version"),
            new VerifyEmailRequest("canary-token-canary-token", " Canary ", "canary-password", true, "canary-version", "en", null, null).ToCommand(),
            new ActivationConsent(Guid.Empty, "en", "canary-version", "canary-version"),
            new OutboundPayload("canary-token-canary-token", Guid.Empty),
            Bound with { RecipientEmail = "canary@example.test" });

        Assert.DoesNotContain("canary", printed, StringComparison.OrdinalIgnoreCase);
    }
}
