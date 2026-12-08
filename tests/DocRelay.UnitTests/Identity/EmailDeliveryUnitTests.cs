using System.Globalization;
using System.Net;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Outbound.Delivery;

namespace DocRelay.UnitTests.Identity;

/// <summary>
/// I01-T04 units (ADR-015 Amendment A7): the verification email content and link (C1), the SMTP and relay
/// configuration validators (A4, R18), the disabled sender (A15), the payload reader's header split and the relay-mode
/// key ring that never generates keys (D3).
/// </summary>
public sealed class EmailDeliveryUnitTests
{
    private const string Token = "Ab-_0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUV-_x";

    private static ClaimedOutboundMessage Claimed(string locale, string recipient = "person@example.test") => new(
        Guid.CreateVersion7(), OutboundMessageKinds.EmailVerification, recipient, locale, DateTimeOffset.UtcNow.AddHours(24), [1], 2,
        Guid.NewGuid(), 1, 8, DateTimeOffset.UtcNow);

    [Theory]
    [InlineData("en", "Confirm your email address for DocRelay", "https://portal.example.test/en/verify-email#token=")]
    [InlineData("tr", "DocRelay için e-posta adresinizi doğrulayın", "https://portal.example.test/tr/verify-email#token=")]
    public void C1_the_email_is_localized_with_the_configured_origin_and_the_token_in_the_fragment(string locale, string subject, string linkPrefix)
    {
        var message = Claimed(locale);

        var email = new VerificationEmailComposer(new Uri("https://portal.example.test")).Compose(message, Token, TimeSpan.FromHours(23.7));

        Assert.Equal(subject, email.Subject);
        Assert.Equal(message.RecipientEmail, email.To);
        Assert.Equal(message.Id, email.CorrelationId);
        var link = linkPrefix + Token;
        Assert.Contains(link, email.TextBody, StringComparison.Ordinal);
        Assert.Equal(2, CountOf(email.HtmlBody, $"href=\"{link}\""));
        Assert.Contains($"lang=\"{locale}\"", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("23", email.TextBody, StringComparison.Ordinal); // whole hours, rounded down
        Assert.Contains("#2459D9", email.HtmlBody, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "<img", "<script", "utm_", "?token", "track" })
        {
            Assert.DoesNotContain(forbidden, email.HtmlBody, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void C1_dynamic_values_are_encoded_and_only_the_origin_of_the_configured_portal_is_used()
    {
        var composer = new VerificationEmailComposer(new Uri("https://portal.example.test:8443/ignored/path?x=1"));
        var email = composer.Compose(Claimed("en"), "a\"b<c>&d", TimeSpan.FromMinutes(30));

        Assert.Contains("https://portal.example.test:8443/en/verify-email#token=a%22b%3Cc%3E%26d", email.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ignored", email.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("a\"b<c>", email.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("<c>", email.HtmlBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.5, "ValidityUnderHour")]
    [InlineData(1.5, "ValidityOneHour")]
    [InlineData(5.99, "ValidityHours")]
    public void C1_validity_is_stated_in_whole_hours_never_overstated(double hours, string kind)
    {
        foreach (var locale in new[] { "en", "tr" })
        {
            var email = new VerificationEmailComposer(new Uri("https://portal.example.test")).Compose(Claimed(locale), Token, TimeSpan.FromHours(hours));
            if (kind == "ValidityHours")
            {
                Assert.Contains("5", email.TextBody, StringComparison.Ordinal);
                Assert.DoesNotContain(" 6 ", email.TextBody, StringComparison.Ordinal);
            }

            Assert.False(string.IsNullOrWhiteSpace(email.TextBody));
        }
    }

    [Theory]
    [InlineData("https://portal.example.test", true)]
    [InlineData("https://portal.example.test:8443", true)]
    [InlineData("http://127.0.0.1:3000", true)]
    [InlineData("http://[::1]:3000", true)]
    [InlineData("http://portal.example.test", false)] // plain http only on a loopback address
    [InlineData("http://localhost:3000", false)]      // a host name, not an address
    [InlineData("https://portal.example.test/path", false)]
    [InlineData("https://portal.example.test/?q=1", false)]
    [InlineData("https://portal.example.test/#f", false)]
    [InlineData("https://user:pass@portal.example.test", false)]
    [InlineData("ftp://portal.example.test", false)]
    [InlineData("portal.example.test", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_portal_origin_is_an_origin_only(string? value, bool valid)
    {
        Assert.Equal(valid, IdentityEmailRelayOptions.ParsePortalOrigin(value, "Development") is not null);
    }

    /// <summary>Owner disposition (ADR-015 A7.5): http origins only for loopback in Development or Testing.</summary>
    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("QA", false)]   // an unknown name is not a development environment
    [InlineData("", false)]
    [InlineData("Development", true)]
    [InlineData("development", true)]
    [InlineData("Testing", true)]
    [InlineData("TESTING", true)]
    [InlineData("  ", false)]
    [InlineData(" Development", false)] // no trimming, prefix or substring matching
    [InlineData("Testing ", false)]
    [InlineData("Dev", false)]
    [InlineData("DevelopmentX", false)]
    public void An_http_loopback_origin_is_accepted_only_in_development_and_testing(string environment, bool allowed)
    {
        Assert.Equal(allowed, IdentityEmailRelayOptions.ParsePortalOrigin("http://127.0.0.1:3000", environment) is not null);
        Assert.Equal(!allowed, new IdentityEmailRelayOptions { PortalOrigin = "http://127.0.0.1:3000" }.Problems(environment).Contains("PortalOrigin"));
        Assert.NotNull(IdentityEmailRelayOptions.ParsePortalOrigin("https://portal.example.test", environment)); // https everywhere
        Assert.Null(IdentityEmailRelayOptions.ParsePortalOrigin("http://portal.example.test", environment));     // never http non-loopback
        Assert.Equal(allowed, IdentityEmailRelayOptions.ParsePortalOrigin("http://[::1]:3000", environment) is not null);
    }

    [Fact]
    public void The_approved_relay_defaults_are_valid_and_unsafe_values_are_named()
    {
        var defaults = new IdentityEmailRelayOptions { PortalOrigin = "https://portal.example.test" };
        Assert.Empty(defaults.Problems("Production"));
        Assert.Equal((TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(25), TimeSpan.FromMinutes(5)),
            (defaults.Lease, defaults.SubmissionBudget, defaults.MinimumRemainingValidity));
        Assert.Equal((TimeSpan.FromMinutes(1), TimeSpan.FromHours(2), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(15)),
            (defaults.RetryBase, defaults.RetryCap, defaults.UnavailablePause, defaults.UnavailablePauseCap));

        // The lease must cover the submission budget, two worst-case statements and a margin.
        Assert.Equal(["Lease"], new IdentityEmailRelayOptions { PortalOrigin = "https://p.example.test", Lease = TimeSpan.FromSeconds(138) }.Problems("Production"));
        Assert.Empty(new IdentityEmailRelayOptions { PortalOrigin = "https://p.example.test", Lease = TimeSpan.FromSeconds(139) }.Problems("Production"));
        Assert.Equal(["PortalOrigin", "RetryCap", "UnavailablePauseCap"], new IdentityEmailRelayOptions
        {
            RetryBase = TimeSpan.FromMinutes(5), RetryCap = TimeSpan.FromMinutes(1),
            UnavailablePause = TimeSpan.FromMinutes(1), UnavailablePauseCap = TimeSpan.FromSeconds(1),
        }.Problems("Production"));
    }

    private static SmtpOptions Valid() => new()
    {
        Host = "smtp.example.test",
        Port = 587,
        Security = SmtpSecurity.StartTls,
        FromAddress = "no-reply@docrelay.example.test",
        MessageIdDomain = "docrelay.example.test",
    };

    [Fact]
    public void A4_plaintext_only_on_a_loopback_address_with_the_explicit_switch_and_never_with_credentials()
    {
        Assert.Empty(Valid().Problems("Production"));

        var plain = Valid();
        plain.Security = SmtpSecurity.None;
        Assert.Contains("Security", plain.Problems("Production"));
        plain.Host = "127.0.0.1";
        Assert.Contains("Security", plain.Problems("Production")); // switch missing
        plain.AllowUnencryptedLoopback = true;
        Assert.Empty(plain.Problems("Testing"));
        plain.Host = "localhost"; // a name that could be remapped
        Assert.Contains("Security", plain.Problems("Testing"));
        plain.Host = "::1";
        Assert.Empty(plain.Problems("Development"));

        plain.UserName = "relay";
        plain.Password = "synthetic-not-a-secret";
        Assert.Contains("UserName", plain.Problems("Testing"));
        var mismatched = Valid();
        mismatched.UserName = "relay"; // a user without a password
        Assert.Contains("UserName", mismatched.Problems("Production"));
    }

    /// <summary>
    /// Owner disposition (ADR-015 A7.5): even the approved loopback plaintext setup is refused outside Development and
    /// Testing; every other environment, unknown and empty names included, needs implicit TLS or STARTTLS.
    /// </summary>
    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("QA", false)]
    [InlineData("", false)]
    [InlineData("Development", true)]
    [InlineData("development", true)]
    [InlineData("Testing", true)]
    [InlineData("testing", true)]
    [InlineData("  ", false)]
    [InlineData(" Development", false)] // no trimming, prefix or substring matching
    [InlineData("Testing ", false)]
    [InlineData("Dev", false)]
    [InlineData("DevelopmentX", false)]
    public void A4_plaintext_smtp_is_accepted_only_in_development_and_testing(string environment, bool allowed)
    {
        Assert.False(SmtpOptions.IsLocalEnvironment(null));
        var plain = Valid();
        plain.Host = "127.0.0.1";
        plain.Security = SmtpSecurity.None;
        plain.AllowUnencryptedLoopback = true;

        Assert.Equal(!allowed, plain.Problems(environment).Contains("Security"));
        Assert.Equal(allowed, SmtpOptions.IsLocalEnvironment(environment));
        plain.Host = "::1";
        Assert.Equal(!allowed, plain.Problems(environment).Contains("Security"));

        foreach (var tls in new[] { SmtpSecurity.StartTls, SmtpSecurity.SslOnConnect })
        {
            plain.Security = tls; // TLS is accepted everywhere
            Assert.DoesNotContain("Security", plain.Problems(environment));
        }
    }

    [Fact]
    public void A4_development_needs_an_explicit_switch_for_an_external_host_and_the_trust_anchor_is_dev_and_test_only()
    {
        Assert.Equal(["AllowExternalHost"], Valid().Problems("Development"));
        var external = Valid();
        external.AllowExternalHost = true;
        Assert.Empty(external.Problems("Development"));

        var anchored = Valid();
        anchored.TrustedCertificateAuthorityPath = Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N") + ".pem");
        Assert.Contains("TrustedCertificateAuthorityPath", anchored.Problems("Testing"));
        anchored.TrustedCertificateAuthorityPath = "relative.pem";
        Assert.Contains("TrustedCertificateAuthorityPath", anchored.Problems("Testing"));
        var notACertificate = Path.GetTempFileName();
        try
        {
            File.WriteAllText(notACertificate, "not a certificate");
            anchored.TrustedCertificateAuthorityPath = notACertificate;
            Assert.Contains("TrustedCertificateAuthorityPath", anchored.Problems("Testing"));
        }
        finally
        {
            File.Delete(notACertificate);
        }
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("", false)]
    [InlineData("Development", true)]
    [InlineData("development", true)] // as IHostEnvironment.IsDevelopment compares
    [InlineData("Testing", true)]
    public void A4_a_readable_trust_anchor_is_accepted_only_in_development_and_testing(string environment, bool allowed)
    {
        using var key = System.Security.Cryptography.ECDsa.Create();
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=DocRelay unit test root", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        using var root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var path = Path.Combine(Directory.CreateTempSubdirectory("docrelay-unit-anchor-").FullName, "root.pem");
        try
        {
            File.WriteAllText(path, root.ExportCertificatePem());
            var options = Valid();
            options.AllowExternalHost = true;
            options.TrustedCertificateAuthorityPath = path;

            Assert.Equal(!allowed, options.Problems(environment).Contains("TrustedCertificateAuthorityPath"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void A4_the_external_host_switch_is_required_whatever_the_case_of_the_development_name()
    {
        Assert.Contains("AllowExternalHost", Valid().Problems("development"));
        Assert.Contains("AllowExternalHost", Valid().Problems("DEVELOPMENT"));
    }

    [Theory]
    [InlineData(0, "Port")]
    [InlineData(70000, "Port")]
    public void A4_invalid_values_are_named_never_printed(int port, string setting)
    {
        var options = Valid();
        options.Port = port;
        options.Password = "sentinel-value-should-not-print";
        options.UserName = "u";

        var problems = options.Problems("Production");

        Assert.Contains(setting, problems);
        Assert.All(problems, p => Assert.DoesNotContain("sentinel", p, StringComparison.Ordinal));
        Assert.Equal("SmtpOptions { redacted }", options.ToString());
    }

    [Theory]
    [InlineData("Name <a@example.test>")]
    [InlineData("not-an-address")]
    [InlineData(null)]
    public void A4_the_sender_address_is_a_plain_address(string? from)
    {
        var options = Valid();
        options.FromAddress = from;
        Assert.Contains("FromAddress", options.Problems("Production"));
    }

    [Fact]
    public async Task A15_the_disabled_sender_is_never_accepted_and_never_configured()
    {
        var sender = new DisabledEmailSender("not_configured");

        var outcome = await sender.SendAsync(new EmailMessage("a@example.test", "s", "t", "h", Guid.NewGuid()), CancellationToken.None);

        Assert.False(sender.IsConfigured);
        Assert.NotEqual(EmailSendStatus.Accepted, outcome.Status);
        Assert.True(outcome.ServerUnavailable);
    }

    [Fact]
    public void A15_a_missing_host_registers_the_disabled_sender_and_an_invalid_configuration_names_the_settings()
    {
        Assert.Equal("not_configured", Registered(new SmtpOptions()).Reason);
        var invalid = Valid();
        invalid.Port = 0;
        Assert.Equal("invalid_configuration: Port", Registered(invalid).Reason);
        Assert.IsType<SmtpEmailSender>(Resolve(Valid(), "Production"));

        static DisabledEmailSender Registered(SmtpOptions options) => Assert.IsType<DisabledEmailSender>(Resolve(options, "Production"));
    }

    private static IEmailSender Resolve(SmtpOptions options, string environment)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
        services.AddEmailSender(options, environment);
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        return Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IEmailSender>(provider);
    }

    [Fact]
    public void The_payload_reader_reads_the_key_id_only_from_a_data_protection_header()
    {
        var keyId = Guid.NewGuid();
        byte[] header = [0x09, 0xF0, 0xC9, 0xF0, .. keyId.ToByteArray(), 7, 7];

        Assert.Equal(keyId, OutboundPayloadReader.KeyId(header));
        Assert.Null(OutboundPayloadReader.KeyId([0x09, 0xF0, 0xC9, 0xF1, .. keyId.ToByteArray()]));
        Assert.Null(OutboundPayloadReader.KeyId([0x09, 0xF0, 0xC9, 0xF0, 1, 2]));
        Assert.Null(OutboundPayloadReader.KeyId([]));
    }

    [Fact]
    public void D3_the_relay_ring_never_creates_a_key_and_reads_the_api_ring_once_it_exists()
    {
        var directory = Directory.CreateTempSubdirectory("docrelay-unit-ring-").FullName;
        try
        {
            var relay = OutboundMessageProtector.ForRelay(new OutboundProtectionOptions { KeyDirectory = directory }, TimeSpan.FromMilliseconds(1));
            Assert.False(relay.IsReady);
            Assert.False(relay.CheckReadyNow());
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));

            var api = new OutboundMessageProtector(Microsoft.Extensions.Options.Options.Create(new OutboundProtectionOptions { KeyDirectory = directory }));
            var binding = new OutboundBinding(Guid.CreateVersion7(), OutboundMessageKinds.EmailVerification, "a@example.test", "en",
                DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds()));
            var payload = api.Protect(binding, new OutboundPayload(Token, Guid.NewGuid()));

            Assert.True(relay.CheckReadyNow());
            Assert.Equal(Token, relay.Unprotect(binding, payload).Token);
            Assert.True(relay.HasKey(OutboundPayloadReader.KeyId(payload)!.Value));
            Assert.False(relay.HasKey(Guid.NewGuid()));
            Assert.Single(Directory.EnumerateFiles(directory)); // still only the API's key

            relay.Dispose(); // the host disposes it at shutdown: no ring afterwards
            Assert.False(relay.IsReady);
            Assert.False(relay.CheckReadyNow());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// D3 isolated: the ring's only key is active but expires within Data Protection's propagation window, where an
    /// unrestricted provider creates a new default key on the next Protect. The relay's readiness round trip must still
    /// write nothing into the API's directory (only the API creates keys).
    /// </summary>
    [Fact]
    public void D3_a_key_close_to_expiry_does_not_make_the_relay_generate_a_new_key()
    {
        var directory = Directory.CreateTempSubdirectory("docrelay-unit-expiring-").FullName;
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Microsoft.AspNetCore.DataProtection.DataProtectionBuilderExtensions.SetApplicationName(
                Microsoft.AspNetCore.DataProtection.DataProtectionBuilderExtensions.PersistKeysToFileSystem(
                    Microsoft.Extensions.DependencyInjection.DataProtectionServiceCollectionExtensions.AddDataProtection(services), new DirectoryInfo(directory)),
                OutboundMessageProtector.ApplicationName);
            using (var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services))
            {
                var keys = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                    .GetRequiredService<Microsoft.AspNetCore.DataProtection.KeyManagement.IKeyManager>(provider);
                keys.CreateNewKey(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(12));
            }

            Assert.Single(Directory.EnumerateFiles(directory));
            var relay = OutboundMessageProtector.ForRelay(new OutboundProtectionOptions { KeyDirectory = directory }, TimeSpan.FromMilliseconds(1));

            Assert.True(relay.CheckReadyNow());
            Assert.Single(Directory.EnumerateFiles(directory)); // no second key written by the relay
            relay.Dispose();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
