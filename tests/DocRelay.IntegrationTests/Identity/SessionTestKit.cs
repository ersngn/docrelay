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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// Real business-session test hosts (I02): the production API pipeline with the production business scheme and the
/// production API key ring (no test authentication handler, no ephemeral ring) on an isolated PostgreSQL database with the
/// real control role. Hosts started from one kit share the database, the verification-token key, the outbound key ring
/// and the API key directory — like replicas of one deployment.
/// </summary>
internal sealed class SessionTestKit : IAsyncDisposable
{
    public const string Passphrase = "a long synthetic passphrase";

    private readonly string _tokenKey = IdentityHarness.NewKey();

    private SessionTestKit(IsolatedDatabase db)
    {
        Db = db;
        OutboundKeys = Directory.CreateTempSubdirectory("docrelay-i02-outbound-").FullName;
        ApiKeys = Directory.CreateTempSubdirectory("docrelay-i02-api-").FullName;
    }

    public IsolatedDatabase Db { get; }

    public string OutboundKeys { get; }

    public string ApiKeys { get; }

    public EventCapture Logs { get; } = new();

    public static async Task<SessionTestKit> CreateAsync(PostgresFixture fixture, string owner) =>
        new(await IsolatedDatabase.CreateAsync(fixture, owner));

    /// <summary>An override value that removes the kit's own setting for that key instead of replacing it.</summary>
    public static readonly string Unset = new('\0', 1);

    public Dictionary<string, string?> Settings(IDictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = Db.ControlConnectionString,
            [$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1",
            [$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = _tokenKey,
            [$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = OutboundKeys,
            [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = ApiKeys,
            // The designated key-generating instance (explicit opt-in; replicas use StartReplicaAsync).
            [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "true",
            [IdentityHarness.TermsVersionSetting] = IdentityHarness.TermsVersion,
            [IdentityHarness.MarketingVersionSetting] = IdentityHarness.MarketingVersion,
            ["Identity:RateLimits:Register:PermitLimit"] = "1000",
            ["Identity:RateLimits:VerifyEmail:PermitLimit"] = "1000",
            ["Identity:RateLimits:ResendVerification:PermitLimit"] = "1000",
            ["Identity:RateLimits:GetBusinessCsrf:PermitLimit"] = "1000",
            ["Identity:RateLimits:SignIn:PermitLimit"] = "1000",
            ["Identity:RateLimits:SignInAccount:PermitLimit"] = "1000",
            ["Identity:RateLimits:SignInAccountClient:PermitLimit"] = "1000",
            ["Identity:RateLimits:GetSignInState:PermitLimit"] = "1000",
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            if (ReferenceEquals(value, Unset))
            {
                settings.Remove(key); // absent, so the option keeps its code default (a null value would bind as false)
            }
            else
            {
                settings[key] = value;
            }
        }

        return settings;
    }

    public Task<TestApiHost> StartAsync(IDictionary<string, string?>? overrides = null, Action<IServiceCollection>? afterComposition = null) =>
        TestApiHost.StartAsync(settings: Settings(overrides), configure: b => b.Logging.AddProvider(Logs), realAuthentication: true,
            afterComposition: afterComposition);

    /// <summary>
    /// A host with real tenant persistence on the isolated database (W01: workspaces, memberships, settings and the outbox
    /// through the PostgreSQL tenant unit of work as <c>docrelay_app</c>), on the shared key ring.
    /// </summary>
    public Task<TestApiHost> StartWorkspacesAsync(IDictionary<string, string?>? overrides = null, Action<IServiceCollection>? afterComposition = null,
        bool generateKeys = true, bool durableIdempotency = false)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{BuildingBlocks.Infrastructure.Persistence.PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = Db.RuntimeConnectionString,
            [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = generateKeys ? "true" : "false",
            ["Workspaces:RateLimits:ListWorkspaces:PermitLimit"] = "100000",
            ["Workspaces:RateLimits:CreateWorkspace:PermitLimit"] = "100000",
            ["Workspaces:RateLimits:GetWorkspace:PermitLimit"] = "100000",
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        // C01: idempotent commands run on the production durable store (messaging.idempotency_requests), never the double.
        return TestApiHost.StartAsync(withIdempotencyDouble: !durableIdempotency, settings: Settings(settings), configure: b => b.Logging.AddProvider(Logs),
            realAuthentication: true, afterComposition: afterComposition, realTenantPersistence: true);
    }

    /// <summary>A replica on the same key ring that never generates keys (the production multi-instance shape).</summary>
    public Task<TestApiHost> StartReplicaAsync(IDictionary<string, string?>? overrides = null, Action<IServiceCollection>? afterComposition = null)
    {
        var replica = new Dictionary<string, string?>(overrides ?? new Dictionary<string, string?>())
        {
            [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "false",
        };
        return StartAsync(replica, afterComposition);
    }

    /// <summary>Registers and activates an account through the HTTP API (the token is read from the queued email).</summary>
    public async Task<string> ActivatedAccountAsync(TestApiHost host, string? email = null, string passphrase = Passphrase)
    {
        email ??= NewEmail();
        var browser = await PendingAccountAsync(host, email);
        string token;
        await using (var harness = IdentityHarness.Create(Db, keyDirectory: OutboundKeys))
        {
            token = (await harness.QueuedTokensAsync(email)).Last();
        }

        using var verified = await browser.SendAsync(HttpMethod.Post, "/auth/email/verify", new Dictionary<string, object?>
        {
            ["token"] = token, ["displayName"] = "Synthetic Owner", ["password"] = passphrase, ["acceptTerms"] = true,
            ["termsVersion"] = IdentityHarness.TermsVersion, ["locale"] = "en",
        });
        Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        return email;
    }

    /// <summary>A registered, not yet activated account (it has no password).</summary>
    public async Task<SessionBrowser> PendingAccountAsync(TestApiHost host, string email)
    {
        var browser = await SessionBrowser.OpenAsync(host);
        using var registered = await browser.SendAsync(HttpMethod.Post, "/auth/register", new { email, locale = "en" });
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        return browser;
    }

    public static string NewEmail() => $"i02-{Guid.NewGuid():N}@example.test";

    public async ValueTask DisposeAsync()
    {
        await TestCleanup.DisposeAllAsync(Db);
        foreach (var directory in new[] { OutboundKeys, ApiKeys })
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}

/// <summary>
/// A browser against a test host: it keeps the cookies it is given (and drops deleted ones), sends the CSRF token it last
/// fetched, the portal origin and a fixed peer address (its rate-limit partition).
/// </summary>
internal sealed class SessionBrowser
{
    private readonly TestApiHost _host;
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);

    private SessionBrowser(TestApiHost host, string peer)
    {
        _host = host;
        Peer = peer;
    }

    public string Peer { get; }

    public string? CsrfToken { get; set; }

    public IReadOnlyDictionary<string, string> Cookies => _cookies;

    public string? SessionCookie => _cookies.GetValueOrDefault(SessionCookieName);

    public const string SessionCookieName = "__Host-dr-business";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<SessionBrowser> OpenAsync(TestApiHost host, string? peer = null)
    {
        var browser = new SessionBrowser(host, peer ?? $"203.0.113.{Random.Shared.Next(1, 250)}");
        await browser.RefreshCsrfAsync();
        return browser;
    }

    /// <summary>A browser without a CSRF bootstrap (for a host whose key ring is not usable, so /auth/csrf answers 503).</summary>
    public static Task<SessionBrowser> OpenUnreadyAsync(TestApiHost host, string? peer = null) =>
        Task.FromResult(new SessionBrowser(host, peer ?? $"203.0.113.{Random.Shared.Next(1, 250)}"));

    /// <summary>The same cookies and token, sent to another host (another replica).</summary>
    public SessionBrowser On(TestApiHost host)
    {
        var copy = new SessionBrowser(host, Peer) { CsrfToken = CsrfToken };
        foreach (var (name, value) in _cookies)
        {
            copy._cookies[name] = value;
        }

        return copy;
    }

    public void SetCookie(string name, string? value)
    {
        if (value is null)
        {
            _cookies.Remove(name);
        }
        else
        {
            _cookies[name] = value;
        }
    }

    public async Task RefreshCsrfAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, "/auth/csrf", null, withCsrf: false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        CsrfToken = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
    }

    public Task<HttpResponseMessage> SignInAsync(string email, string passphrase = SessionTestKit.Passphrase, bool rememberMe = false) =>
        SendAsync(HttpMethod.Post, "/auth/session", Login(email, passphrase, rememberMe));

    /// <summary>A LoginRequest body.</summary>
    public static Dictionary<string, object?> Login(string email, string passphrase, bool rememberMe = false) =>
        new() { ["email"] = email, ["password"] = passphrase, ["rememberMe"] = rememberMe };

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? json, bool withCsrf = true, string? origin = TestApiHost.PortalOrigin,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken? cancellation = null)
    {
        using var request = new HttpRequestMessage(method, new Uri("https://localhost/api/v1" + path));
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (_cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(static c => $"{c.Key}={c.Value}")));
        }

        if (withCsrf && CsrfToken is not null)
        {
            request.Headers.Add(CsrfOptions.HeaderName, CsrfToken);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        request.Headers.Add(TestApiHost.PeerAddressHeader, Peer);
        if (json is RawBytes bytes)
        {
            request.Content = new ByteArrayContent(bytes.Body);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(bytes.ContentType);
        }
        else if (json is RawContent content)
        {
            request.Content = content.Content; // T01-T03: streamed bodies without Content-Length (chunked)
        }
        else if (json is RawJson raw)
        {
            request.Content = new StringContent(raw.Text, Encoding.UTF8, raw.ContentType); // exact bytes (C01 body-shape tests)
        }
        else if (json is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
        }

        var response = await _host.CreateClient().SendAsync(request, cancellation ?? Ct); // a test may abort its own request
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var header in setCookies)
            {
                var pair = header.Split(';')[0];
                var name = pair[..pair.IndexOf('=', StringComparison.Ordinal)];
                var value = pair[(name.Length + 1)..];
                var expired = header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
                SetCookie(name, expired || value.Length == 0 ? null : value);
            }
        }

        return response;
    }
}

/// <summary>A request body sent exactly as written (duplicate members, explicit nulls, other content types).</summary>
internal sealed record RawJson(string Text, string ContentType = "application/json");

/// <summary>A request body sent as exact bytes (for example invalid UTF-8).</summary>
internal sealed record RawBytes(byte[] Body, string ContentType = "application/json");

/// <summary>A request body given as an HttpContent (for example a stream of unknown length, sent chunked).</summary>
internal sealed record RawContent(HttpContent Content);
