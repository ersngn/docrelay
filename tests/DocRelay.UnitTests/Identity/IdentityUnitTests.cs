using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Endpoints;
using DocRelay.Identity.Infrastructure.Configuration;
using DocRelay.Identity.Infrastructure.Tokens;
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

    [Theory]
    [InlineData("a@b", "x234567890ab", "N", "en", null, null)]
    [InlineData("a@b", "x234567890a", "N", "en", "password", FieldErrorCodes.TooShort)]
    [InlineData("a@b", null, "N", "en", "password", FieldErrorCodes.Required)]
    [InlineData("a@", "x234567890ab", "N", "en", "email", FieldErrorCodes.TooShort)]
    [InlineData("a@@b.c", "x234567890ab", "N", "en", "email", FieldErrorCodes.InvalidFormat)]
    [InlineData("a@b", "x234567890ab", "", "tr", "displayName", FieldErrorCodes.Required)]
    [InlineData("a@b", "x234567890ab", "N", "EN", "locale", FieldErrorCodes.Invalid)]
    [InlineData("a@b", "x234567890ab", "N", null, "locale", FieldErrorCodes.Required)]
    public async Task Register_request_boundaries_follow_the_contract(string? email, string? password, string? displayName, string? locale, string? field, string? code)
    {
        var errors = await ValidateAsync(new RegisterCommandValidator(), new RegisterCommand(email, password, displayName, locale));

        Assert.Equal(field is null ? [] : [new FieldError(field, code!)], errors);
    }

    [Fact]
    public async Task Upper_bounds_are_inclusive_and_one_more_is_too_long()
    {
        var local = new string('a', 254 - "@b.example".Length);
        var ok = new RegisterCommand(local + "@b.example", new string('p', 128), new string('n', 120), "en");
        var tooLong = new RegisterCommand(local + "x@b.example", new string('p', 129), new string('n', 121), "en");

        Assert.Empty(await ValidateAsync(new RegisterCommandValidator(), ok));
        Assert.Equal(
            [new FieldError("email", FieldErrorCodes.TooLong), new FieldError("password", FieldErrorCodes.TooLong), new FieldError("displayName", FieldErrorCodes.TooLong)],
            await ValidateAsync(new RegisterCommandValidator(), tooLong));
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
            await ValidateAsync(new RegisterCommandValidator(), new RegisterCommand(email, "correct horse battery", "N", "en")));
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
        var errors = await ValidateAsync(new VerifyEmailCommandValidator(), new VerifyEmailCommand(new string('t', length)));

        Assert.Equal(code is null ? [] : [new FieldError("token", code)], errors);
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

    [Fact]
    public void Tokens_are_64_base64url_characters_that_name_their_user()
    {
        var user = Guid.CreateVersion7();
        var raw = new byte[48];
        user.TryWriteBytes(raw.AsSpan(0, 16), bigEndian: true, out _);
        RandomNumberGenerator.Fill(raw.AsSpan(16));
        var token = Base64Url.EncodeToString(raw);

        Assert.Equal(EmailVerificationTokens.TokenLength, token.Length);
        Assert.True(EmailVerificationTokens.TryReadUserId(token, out var read));
        Assert.Equal(user, read);
        Assert.False(EmailVerificationTokens.TryReadUserId(token[..63], out _));
        Assert.False(EmailVerificationTokens.TryReadUserId(token[..63] + "=", out _));
        Assert.False(EmailVerificationTokens.TryReadUserId(new string('A', 64), out _)); // empty user id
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

    [Fact]
    public void Payloads_round_trip_across_instances_and_restarts_on_the_shared_key_ring()
    {
        var directory = Directory.CreateTempSubdirectory("docrelay-dp-unit-").FullName;
        try
        {
            var options = Options.Create(new OutboundProtectionOptions { KeyDirectory = directory });
            var producer = new OutboundMessageProtector(options);
            var protectedPayload = producer.Protect(new OutboundPayload("synthetic-token"));

            // A second instance (another process or a restart) with the same directory and application name reads it.
            Assert.Equal("synthetic-token", new OutboundMessageProtector(options).Unprotect(protectedPayload).Token);
            Assert.DoesNotContain("synthetic-token", System.Text.Encoding.UTF8.GetString(protectedPayload), StringComparison.Ordinal);

            // Wrong purpose and tampering fail.
            var otherPurpose = DataProtectionProvider.Create(new DirectoryInfo(directory), b => b.SetApplicationName(OutboundMessageProtector.ApplicationName))
                .CreateProtector("DocRelay.Identity.SomethingElse.v1");
            Assert.ThrowsAny<CryptographicException>(() => otherPurpose.Unprotect(protectedPayload));
            protectedPayload[^1] ^= 0x01;
            Assert.ThrowsAny<CryptographicException>(() => producer.Unprotect(protectedPayload));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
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
        Assert.Throws<InvalidOperationException>(() => protector.Protect(new OutboundPayload("synthetic-token")));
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
            new RegisterCommand("canary@example.test", "canary-password", "Canary", "en"),
            new VerifyEmailCommand("canary-token-canary-token"),
            new ResendVerificationCommand("canary@example.test", "en"),
            new RegisterRequest("canary@example.test", "canary-password", "Canary", "en"),
            new TokenRequest("canary-token-canary-token"),
            new OutboundPayload("canary-token-canary-token"));

        Assert.DoesNotContain("canary", printed, StringComparison.OrdinalIgnoreCase);
    }
}
