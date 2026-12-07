using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I01-T01 HTTP contract through the production API pipeline (routing, JSON rules, CSRF middleware, rate limiter,
/// Problem Details) on a real per-test database with the real control role. Not a mocked handler.
/// </summary>
public sealed class IdentityHttpTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private string _keyDirectory = "";
    private readonly EventCapture _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(IdentityHttpTests));
        _keyDirectory = Directory.CreateTempSubdirectory("docrelay-dp-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await TestCleanup.DisposeAllAsync(db);
        Directory.Delete(_keyDirectory, recursive: true);
    }

    private Task<TestApiHost> StartAsync(bool configured = true, int registerPermits = 100, string? termsVersion = IdentityHarness.TermsVersion)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = db.ControlConnectionString,
            ["Identity:RateLimits:Register:PermitLimit"] = registerPermits.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Identity:RateLimits:VerifyEmail:PermitLimit"] = "100",
            ["Identity:RateLimits:ResendVerification:PermitLimit"] = "100",
            ["Identity:RateLimits:GetBusinessCsrf:PermitLimit"] = "100",
            [IdentityHarness.TermsVersionSetting] = termsVersion,
            [IdentityHarness.MarketingVersionSetting] = IdentityHarness.MarketingVersion,
        };
        if (configured)
        {
            settings[$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1";
            settings[$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = IdentityHarness.NewKey();
            settings[$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = _keyDirectory;
        }

        return TestApiHost.StartAsync(settings: settings, configure: b => b.Logging.AddProvider(_logs));
    }

    /// <summary>A browser-like anonymous client: CSRF bootstrap from GET /auth/csrf, then cookie + header + Origin.</summary>
    private static async Task<HttpClient> BrowserAsync(TestApiHost host, string? acceptLanguage = null)
    {
        var client = host.CreateClient();
        using var response = await client.GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CsrfOptions.CookieName + "=", StringComparison.Ordinal));
        client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        client.DefaultRequestHeaders.Add(CsrfOptions.HeaderName, token);
        client.DefaultRequestHeaders.Add("Origin", TestApiHost.PortalOrigin);
        if (acceptLanguage is not null)
        {
            client.DefaultRequestHeaders.Add("Accept-Language", acceptLanguage);
        }

        return client;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string json) =>
        client.PostAsync(new Uri("/api/v1" + path, UriKind.Relative), new StringContent(json, Encoding.UTF8, "application/json"), Ct);

    /// <summary>Email-first RegisterRequest (ADR-015 A2): the email and the client's resolved locale only.</summary>
    private static string Register(string email, string locale = "en") => JsonSerializer.Serialize(new { email, locale });

    /// <summary>VerifyEmailRequest: the token, the mailbox owner's initial display name and password, and the terms acceptance.</summary>
    private static string Verify(string token, string password = "owner chosen password", string displayName = "Real Owner") =>
        JsonSerializer.Serialize(new { token, displayName, password, acceptTerms = true, termsVersion = IdentityHarness.TermsVersion, locale = "en" });

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.test";

    private async Task<string> OnlyTokenAsync(string email)
    {
        await using var harness = IdentityHarness.Create(db, keyDirectory: _keyDirectory);
        return (await harness.QueuedTokensAsync(email)).Last();
    }

    [Fact]
    public async Task Csrf_bootstrap_is_no_store_cookie_bound_and_returns_only_the_token()
    {
        await using var host = await StartAsync();
        using var response = await host.CreateClient().GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(CsrfOptions.CookieName + "=", StringComparison.Ordinal)
            && c.Contains("httponly", StringComparison.OrdinalIgnoreCase) && c.Contains("secure", StringComparison.OrdinalIgnoreCase));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(["token"], body.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Register_answers_new_and_existing_accounts_identically_in_the_negotiated_language()
    {
        await using var host = await StartAsync();
        var email = NewEmail();
        using var english = await BrowserAsync(host);
        using var turkish = await BrowserAsync(host, "tr");

        using var created = await PostAsync(english, "/auth/register", Register(email));
        using var duplicate = await PostAsync(english, "/auth/register", Register(email.ToUpperInvariant(), "tr"));
        using var duplicateTr = await PostAsync(turkish, "/auth/register", Register(email));

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        var first = await created.Content.ReadAsStringAsync(Ct);
        Assert.Equal(first, await duplicate.Content.ReadAsStringAsync(Ct));
        Assert.Equal(["message"], (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateObject().Select(p => p.Name));
        Assert.Contains("verification email", first, StringComparison.Ordinal);
        Assert.Contains("doğrulama e-postası", await duplicateTr.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.DoesNotContain(email, first, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(created.Headers, h => h.Key == "Set-Cookie"); // no session cookie
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.users"));
    }

    [Theory]
    [InlineData("missing-token", "/auth/register")]
    [InlineData("foreign-origin", "/auth/register")]
    [InlineData("missing-token", "/auth/email/verify")]
    [InlineData("foreign-origin", "/auth/email/verify")]
    [InlineData("missing-token", "/auth/email/resend")]
    [InlineData("foreign-origin", "/auth/email/resend")]
    public async Task Mutations_without_valid_csrf_are_rejected_before_any_change(string variant, string path)
    {
        await using var host = await StartAsync();
        using var client = variant == "missing-token" ? host.CreateClient() : await BrowserAsync(host);
        if (variant == "missing-token")
        {
            client.DefaultRequestHeaders.Add("Origin", TestApiHost.PortalOrigin);
        }
        else
        {
            client.DefaultRequestHeaders.Remove("Origin");
            client.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        }

        var body = path switch
        {
            "/auth/register" => Register(NewEmail()),
            "/auth/email/verify" => Verify(new string('A', 64)),
            _ => JsonSerializer.Serialize(new { email = NewEmail() }),
        };

        using var response = await PostAsync(client, path, body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("CSRF_INVALID", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.outbound_messages"));
    }

    [Theory]
    // Email-first contract (ADR-015 A2): a requester-chosen password or display name is an unknown member and rejected.
    [InlineData("""{"email":"a@example.test","locale":"en","password":"Qx7-canary-password"}""", null)]
    [InlineData("""{"email":"a@example.test","locale":"en","displayName":"Qx7-canary"}""", null)]
    [InlineData("""{"email":"a@example.test","locale":"en","role":"admin"}""", null)]
    [InlineData("""{"email":"a@example.test"}""", "locale")]
    [InlineData("""{"email":"Qx7-canary","locale":"en"}""", "email")]
    public async Task Invalid_registration_bodies_are_validation_problems_without_side_effects(string json, string? field)
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host);

        using var response = await PostAsync(client, "/auth/register", json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("VALIDATION_FAILED", problem.GetProperty("code").GetString());
        if (field is not null)
        {
            Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == field);
        }

        Assert.DoesNotContain("Qx7-canary", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.outbound_messages"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.users"));
    }

    [Fact]
    public async Task Verification_is_204_once_then_a_400_token_error_and_get_has_no_side_effect()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host);
        var email = NewEmail();
        (await PostAsync(client, "/auth/register", Register(email))).Dispose();
        var token = await OnlyTokenAsync(email);

        using var get = await client.GetAsync(new Uri("/api/v1/auth/email/verify?token=" + token, UriKind.Relative), Ct);
        Assert.False(get.IsSuccessStatusCode);
        Assert.False(await Admin.ScalarAsync<bool>(db, "SELECT email_confirmed FROM identity.users"));

        using var verified = await PostAsync(client, "/auth/email/verify", Verify(token));
        Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        Assert.Empty(await verified.Content.ReadAsByteArrayAsync(Ct));
        Assert.DoesNotContain(verified.Headers, h => h.Key == "Set-Cookie"); // no sign-in
        Assert.True(await Admin.ScalarAsync<bool>(db, "SELECT email_confirmed FROM identity.users"));

        using var replay = await PostAsync(client, "/auth/email/verify", Verify(token));
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        var problem = await replay.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("VALIDATION_FAILED", problem.GetProperty("code").GetString());
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal(("token", "INVALID"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));
        Assert.DoesNotContain(token, await replay.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("displayName")]
    public async Task Activation_requires_the_owner_password_and_display_name_and_a_rejected_request_consumes_nothing(string missing)
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host);
        var email = NewEmail();
        (await PostAsync(client, "/auth/register", Register(email))).Dispose();
        var token = await OnlyTokenAsync(email);
        var body = missing == "password"
            ? JsonSerializer.Serialize(new { token, displayName = "Real Owner" })
            : JsonSerializer.Serialize(new { token, password = "owner chosen password" });

        using var rejected = await PostAsync(client, "/auth/email/verify", body);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains((await rejected.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateArray(),
            e => e.GetProperty("field").GetString() == missing);
        Assert.Equal("false|true", await Admin.ScalarAsync<string>(db, "SELECT email_confirmed || '|' || (password_hash IS NULL) FROM identity.users"));

        using var activated = await PostAsync(client, "/auth/email/verify", Verify(token));
        Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode);
    }

    [Fact]
    public async Task Resend_answers_unknown_unverified_and_verified_emails_identically()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host);
        var unverified = NewEmail();
        var verified = NewEmail();
        (await PostAsync(client, "/auth/register", Register(unverified))).Dispose();
        (await PostAsync(client, "/auth/register", Register(verified))).Dispose();
        (await PostAsync(client, "/auth/email/verify", Verify(await OnlyTokenAsync(verified)))).Dispose();

        var bodies = new List<string>();
        foreach (var email in new[] { NewEmail(), unverified, verified })
        {
            using var response = await PostAsync(client, "/auth/email/resend", JsonSerializer.Serialize(new { email }));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            bodies.Add(await response.Content.ReadAsStringAsync(Ct));
        }

        Assert.Single(bodies.Distinct());
    }

    [Fact]
    public async Task Exceeding_the_registration_limit_is_429_with_retry_after_and_no_side_effect()
    {
        await using var host = await StartAsync(registerPermits: 2);
        using var client = await BrowserAsync(host);
        (await PostAsync(client, "/auth/register", Register(NewEmail()))).Dispose();
        (await PostAsync(client, "/auth/register", Register(NewEmail()))).Dispose();

        using var limited = await PostAsync(client, "/auth/register", Register(NewEmail()));

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("RATE_LIMITED", (await limited.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.True(int.Parse(limited.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.Equal(2L, await Admin.CountAsync(db, "identity.users"));
    }

    [Fact]
    public async Task Missing_cryptographic_configuration_is_503_for_every_account_state()
    {
        await using (var configured = await StartAsync())
        {
            using var client = await BrowserAsync(configured);
            (await PostAsync(client, "/auth/register", Register("existing@example.test"))).Dispose();
        }

        await using var host = await StartAsync(configured: false);
        using var browser = await BrowserAsync(host);
        using var existing = await PostAsync(browser, "/auth/register", Register("existing@example.test"));
        using var fresh = await PostAsync(browser, "/auth/register", Register(NewEmail()));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, existing.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, fresh.StatusCode);
        Assert.Equal(await existing.Content.ReadAsStringAsync(Ct) is var a ? JsonDocument.Parse(a).RootElement.GetProperty("code").GetString() : null,
            JsonDocument.Parse(await fresh.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("code").GetString());
        Assert.Equal(1L, await Admin.CountAsync(db, "identity.users"));
    }

    [Fact]
    public async Task T6_A_malformed_published_version_stops_the_host_at_startup()
    {
        // ADR-015 Amendment A5.4: the configuration is validated when the host starts, not at the first activation.
        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => StartAsync(termsVersion: "synthetic terms 1"));
        Assert.Contains("Identity:Consent:TermsVersion", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_password_email_token_or_payload_reaches_the_logs()
    {
        const string password = "log-canary password 7Q";
        var email = $"canary-{Guid.NewGuid():N}@example.test";
        string token;
        await using (var host = await StartAsync())
        {
            using var client = await BrowserAsync(host);
            (await PostAsync(client, "/auth/register", Register(email))).Dispose();
            token = await OnlyTokenAsync(email);
            (await PostAsync(client, "/auth/email/verify", Verify(token, password))).Dispose();
            (await PostAsync(client, "/auth/email/verify", Verify(token, password))).Dispose();
            (await PostAsync(client, "/auth/email/resend", JsonSerializer.Serialize(new { email }))).Dispose();
        }

        var tokenState = await Admin.ScalarAsync<string>(db, "SELECT value FROM identity.user_tokens");
        Assert.NotEmpty(_logs.Lines);
        foreach (var secret in new[] { password, email, email.ToUpperInvariant(), token, tokenState.Split('.')[^2] }) // [^2] is the digest ([^1] is the issuance history)
        {
            Assert.DoesNotContain(_logs.Lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }
}
