using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I01-T03 log redaction (design §7, A10; matrix L1, L2): the production API pipeline with every log category captured —
/// at <c>Trace</c>, except <c>Microsoft.AspNetCore</c>, which is captured at the shipped minimum (Warning) — and synthetic
/// sentinels on the normal, validation, malformed, unknown-member, CSRF, per-replica 429, shared 429, store-fault and
/// not-found paths. No sentinel may appear in any message, structured field, exception text or scope.
/// </summary>
public sealed class RedactionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string TrustedProxy = "10.9.9.9";
    private const string Email = "sentinel.mail.4f1c@example.test";
    private const string Passphrase = "Sentinel-Passphrase-71ad";
    private const string DisplayName = "Sentinel Display 2b9e";
    private const string FakeToken = "SentinelTokenA1B2C3D4E5F6A7B8C9D0E1F2A3B4C5D6E7F8A9B0C1D2E3F4A5B6";
    private const string CsrfHeaderValue = "SentinelCsrf3d0a";
    private const string CookieValue = "SentinelCookie5e7b";
    private const string MemberName = "sentinelMember9a1f";
    private const string MemberValue = "SentinelValue0c3d";
    private const string MalformedValue = "SentinelMalformed6e2a";
    private const string QueryValue = "SentinelQuery8b4e";
    private const string PathValue = "SentinelPath1f6c";
    private const string ForwardedClient = "203.0.113.177";
    private const string PeerClient = "198.51.100.199";

    private IsolatedDatabase db = null!;
    private string _keyDirectory = "";
    private readonly string _tokenKey = IdentityHarness.NewKey();
    private readonly EventCapture _logs = new();
    private readonly ScopeCapture _scopes = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(RedactionTests));
        _keyDirectory = Directory.CreateTempSubdirectory("docrelay-dp-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await TestCleanup.DisposeAllAsync(db);
        Directory.Delete(_keyDirectory, recursive: true);
    }

    private Task<TestApiHost> StartAsync(int registerPermits, string environmentName = "Testing") => TestApiHost.StartAsync(environmentName: environmentName, settings: new Dictionary<string, string?>
    {
        [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = db.ControlConnectionString,
        ["Identity:RateLimits:Register:PermitLimit"] = registerPermits.ToString(CultureInfo.InvariantCulture),
        ["Identity:RateLimits:VerifyEmail:PermitLimit"] = "100",
        ["Identity:RateLimits:ResendVerification:PermitLimit"] = "100",
        ["Identity:RateLimits:GetBusinessCsrf:PermitLimit"] = "1000",
        [ApiPipeline.ForwardedHeadersSection + ":KnownProxies:0"] = TrustedProxy,
        [$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1",
        [$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = _tokenKey,
        [$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = _keyDirectory,
        [IdentityHarness.TermsVersionSetting] = IdentityHarness.TermsVersion,
        [IdentityHarness.MarketingVersionSetting] = IdentityHarness.MarketingVersion,
        // The shipped levels (src/Hosts/DocRelay.Api/appsettings.json, asserted by ShippedLogLevels_*) with the default lowered
        // to Trace: every category is captured as verbosely as possible, Microsoft.AspNetCore at its shipped minimum.
        ["Logging:LogLevel:Default"] = "Trace",
        ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
    }, configure: b =>
    {
        b.Logging.ClearProviders();
        b.Logging.AddProvider(_logs);
        b.Logging.AddProvider(_scopes);
    });

    private static async Task<HttpClient> BrowserAsync(TestApiHost host, string peer, string? forwardedFor = null)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestApiHost.PeerAddressHeader, peer);
        if (forwardedFor is not null)
        {
            client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        }

        using var response = await client.GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CsrfOptions.CookieName + "=", StringComparison.Ordinal));
        client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        client.DefaultRequestHeaders.Add(CsrfOptions.HeaderName, token);
        client.DefaultRequestHeaders.Add("Origin", TestApiHost.PortalOrigin);
        return client;
    }

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string path, string json) =>
        client.PostAsync(new Uri(path, UriKind.Relative), new StringContent(json, Encoding.UTF8, "application/json"), Ct);

    private static string Json(object body) => JsonSerializer.Serialize(body, JsonSerializerOptions.Web);

    /// <summary>The activation request body (camelCase on the wire).</summary>
    private sealed record ActivationBody(string Token, string DisplayName, string Password, bool AcceptTerms, string TermsVersion, string Locale);

    [Fact]
    public async Task L1_no_secret_or_personal_value_reaches_any_log_event_exception_or_scope()
    {
        await using var host = await StartAsync(registerPermits: 3);
        await using var replica = await StartAsync(registerPermits: 3);
        using var client = await BrowserAsync(host, TrustedProxy, ForwardedClient);
        using var direct = await BrowserAsync(host, PeerClient);

        // Normal paths: registration (new and existing), resend, activation with the real token.
        (await PostJsonAsync(client, "/api/v1/auth/register", Json(new { email = Email, locale = "en" }))).Dispose();
        (await PostJsonAsync(client, "/api/v1/auth/register?probe=" + QueryValue, Json(new { email = Email, locale = "tr" }))).Dispose();
        (await PostJsonAsync(direct, "/api/v1/auth/email/resend", Json(new { email = Email, locale = "en" }))).Dispose();
        string realToken;
        await using (var harness = IdentityHarness.Create(db, keyDirectory: _keyDirectory))
        {
            realToken = (await harness.QueuedTokensAsync(Email)).Last();
        }

        object Verify(string token) => new ActivationBody(token, DisplayName, Passphrase, AcceptTerms: true, IdentityHarness.TermsVersion, "en");
        (await PostJsonAsync(direct, "/api/v1/auth/email/verify", Json(Verify(FakeToken)))).Dispose(); // invalid link
        using (var activated = await PostJsonAsync(direct, "/api/v1/auth/email/verify", Json(Verify(realToken))))
        {
            Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode);
        }

        (await PostJsonAsync(direct, "/api/v1/auth/email/verify", Json(Verify(realToken)))).Dispose(); // replay

        // Validation, malformed JSON, an unknown member, a path that does not exist.
        (await PostJsonAsync(direct, "/api/v1/auth/email/verify", Json(new ActivationBody(FakeToken, DisplayName, "short", AcceptTerms: true, "x", "en")))).Dispose();
        (await PostJsonAsync(direct, "/api/v1/auth/email/resend", "{\"email\":\"" + MalformedValue)).Dispose();
        (await PostJsonAsync(direct, "/api/v1/auth/email/resend", "{\"email\":\"" + Email + "\",\"" + MemberName + "\":\"" + MemberValue + "\"}")).Dispose();
        (await PostJsonAsync(direct, "/api/v1/auth/register/" + PathValue, Json(new { email = Email, locale = "en" }))).Dispose();

        // CSRF failure with a forged header and cookie.
        using (var forged = host.CreateClient())
        {
            forged.DefaultRequestHeaders.Add(TestApiHost.PeerAddressHeader, PeerClient);
            forged.DefaultRequestHeaders.Add("Origin", TestApiHost.PortalOrigin);
            forged.DefaultRequestHeaders.Add(CsrfOptions.HeaderName, CsrfHeaderValue);
            forged.DefaultRequestHeaders.Add("Cookie", $"{CsrfOptions.CookieName}={CookieValue}");
            using var refused = await PostJsonAsync(forged, "/api/v1/auth/register", Json(new { email = Email, locale = "en" }));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        // A request from the proxy without a client address (event 42102).
        using (var unattributed = await BrowserAsync(host, TrustedProxy))
        {
            (await PostJsonAsync(unattributed, "/api/v1/auth/email/resend", Json(new { email = Email, locale = "en" }))).Dispose();
        }

        // Per-replica 429 (this host's limiter) and shared 429 (the other host: its own limiter has room).
        for (var i = 0; i < 2; i++)
        {
            (await PostJsonAsync(client, "/api/v1/auth/register", Json(new { email = Email, locale = "en" }))).Dispose();
        }

        using var other = await BrowserAsync(replica, TrustedProxy, ForwardedClient);
        using (var limited = await PostJsonAsync(other, "/api/v1/auth/register", Json(new { email = Email, locale = "en" })))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        }

        // Store fault: the exception handler logs the provider exception (Error, captured at the shipped minimum).
        await Admin.ExecAsync(db, "REVOKE INSERT ON identity.request_quotas FROM docrelay_control");
        using (var fault = await PostJsonAsync(direct, "/api/v1/auth/email/resend", Json(new { email = Email, locale = "en" })))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, fault.StatusCode);
        }

        var sentinels = new[]
        {
            Email, Passphrase, DisplayName, FakeToken, realToken, CsrfHeaderValue, CookieValue, MemberName, MemberValue, MalformedValue,
            QueryValue, PathValue, ForwardedClient, PeerClient, _tokenKey, ControlPassword(),
        };
        AssertNoSentinel(sentinels);

        // The request path is not a secret in this API (no route carries a token; the verification link's token is a
        // fragment, never sent). Hosting's own scope records it (RequestPath, without the query string), and the shipped
        // console logger does not print scopes; every message, field and exception is still checked for it above.
        Assert.Contains(_scopes.States, static s => s.Contains("RequestPath=/api/v1/auth/register/" + PathValue, StringComparison.Ordinal));

        // L2 capture self-check: the events that could carry a value were actually captured.
        var seen = string.Join(", ", _logs.Events.Select(static e => $"{e.Category}:{e.Level}").Distinct().Order(StringComparer.Ordinal));
        Assert.True(_logs.Events.Any(static e => e.Category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal)), seen);
        Assert.True(_logs.Events.Any(static e => e.Category.StartsWith("Microsoft.AspNetCore.Diagnostics", StringComparison.Ordinal)
            && e.Level == LogLevel.Error && e.Exception is not null), seen);
        Assert.True(_logs.Events.Any(static e => e.Category.StartsWith("DocRelay.", StringComparison.Ordinal)), seen);
        Assert.True(_logs.Events.Any(static e => e.Level is LogLevel.Trace or LogLevel.Debug), seen);
        Assert.False(_logs.Events.Any(static e => e.Category.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) && e.Level < LogLevel.Warning), seen);
        Assert.NotEmpty(_scopes.States);
    }

    /// <summary>
    /// Development turns minimal-API binding failures into exceptions, which the exception handler logs at Error with the
    /// JSON reader's message; for an unknown member that message names the member.
    /// </summary>
    [Fact]
    public async Task L1_development_binding_failures_log_no_request_content()
    {
        await using var host = await StartAsync(registerPermits: 3, environmentName: "Development");
        using var client = await BrowserAsync(host, PeerClient);

        using var response = await PostJsonAsync(client, "/api/v1/auth/email/resend",
            "{\"email\":\"" + Email + "\",\"" + MemberName + "\":\"" + MemberValue + "\"}");
        using var malformed = await PostJsonAsync(client, "/api/v1/auth/email/resend", "{\"email\":\"" + MalformedValue);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        AssertNoSentinel([Email, MemberName, MemberValue, MalformedValue]);
    }

    private void AssertNoSentinel(IEnumerable<string> sentinels)
    {
        var texts = _logs.Events
            .SelectMany(static e => new[] { e.Message, e.Exception?.ToString() ?? "" }.Concat(e.Fields.Values).Select(t => (Where: $"{e.Category} ({e.EventId})", Text: t)))
            .Concat(_scopes.States.Select(static s => (Where: "scope", Text: s.Replace("RequestPath=/api/v1/auth/register/" + PathValue, "RequestPath=…", StringComparison.Ordinal))))
            .ToList();
        // The sentinels are synthetic; the failure names the sentinel's position and where it appeared, never a real value.
        var leaks = sentinels.Select((sentinel, index) => (index, places: texts.Where(t => t.Text.Contains(sentinel, StringComparison.OrdinalIgnoreCase)).Select(static t => t.Where).Distinct().ToList()))
            .Where(static l => l.places.Count > 0)
            .Select(static l => $"sentinel #{l.index} in {string.Join(", ", l.places)}")
            .ToList();
        Assert.True(leaks.Count == 0, string.Join("; ", leaks));
    }

    private string ControlPassword() => new NpgsqlConnectionStringBuilder(db.ControlConnectionString).Password
        ?? throw new InvalidOperationException("The control connection string has no password.");

    /// <summary>Records every logging scope's state as text (EventCapture ignores scopes).</summary>
    private sealed class ScopeCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> States { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(States);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> states) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                states.Enqueue(state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? string.Join(";", pairs.Select(static p => $"{p.Key}={p.Value}"))
                    : state.ToString() ?? "");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => false;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
            }
        }
    }
}
