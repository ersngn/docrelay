using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Api.BodyLimit;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02 on real Kestrel (design §20.11: the TestServer body-size shim is never transport evidence): the SEC-BOOTSTRAP-01 host
/// (production pipeline, shipped log levels, outermost byte recorder) with test-only admission settings and the T02 probe,
/// and signed-in sessions created through the real HTTP flows (register, verify, sign in, CSRF, workspace creation).
/// </summary>
internal sealed class TemplateKestrelKit : IAsyncDisposable
{
    private TemplateKestrelKit(BodyLimitKestrelHost host, Session owner, Guid workspaceId)
    {
        Host = host;
        Owner = owner;
        WorkspaceId = workspaceId;
    }

    public BodyLimitKestrelHost Host { get; }

    public Session Owner { get; }

    public Guid WorkspaceId { get; }

    public TemplateProbe Probe => Host.Services.GetRequiredService<TemplateProbe>();

    public ResourceAdmissionGate Gate => Host.Services.GetRequiredService<ResourceAdmissionGate>();

    public string Path => $"/api/v1/workspaces/{WorkspaceId:D}/templates";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<TemplateKestrelKit> CreateAsync(PostgresFixture fixture, string owner, IDictionary<string, string?>? overrides = null, bool http2Only = false,
        Action<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>? kestrel = null, Action<IServiceCollection>? afterComposition = null,
        Func<IsolatedDatabase, IDictionary<string, string?>>? databaseSettings = null)
    {
        var settings = TemplateTestKit.AdmissionSettings();
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var host = await BodyLimitKestrelHost.StartAsync(fixture, owner, extraSettings: settings, afterComposition: s =>
        {
            TemplateProbe.Install(s);
            afterComposition?.Invoke(s);
        }, http2Only: http2Only, kestrel: kestrel, databaseSettings: databaseSettings);
        try
        {
            var session = await SignedInAsync(host);
            using var created = await session.SendAsync(HttpMethod.Post, "/api/v1/workspaces", Json(Workspaces.WorkspaceTestKit.Body()),
                new Dictionary<string, string> { ["Idempotency-Key"] = Workspaces.WorkspaceTestKit.NewKey() });
            Assert.Equal(HttpStatusCode.Created, created.Response!.StatusCode);
            var id = (await created.Response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
            return new TemplateKestrelKit(host, session, id);
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>A new account, activated and signed in over HTTP, with a session-bound CSRF token.</summary>
    public static async Task<Session> SignedInAsync(BodyLimitKestrelHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var session = new Session(host);
        await session.RefreshCsrfAsync();
        var email = $"t02-{Guid.NewGuid():N}@example.test";
        using (var registered = await session.SendAsync(HttpMethod.Post, "/api/v1/auth/register", Json(new { email, locale = "en" })))
        {
            Assert.Equal(HttpStatusCode.OK, registered.Response!.StatusCode);
        }

        string token;
        await using (var harness = IdentityHarness.Create(host.Db, keyDirectory: host.OutboundDirectory))
        {
            token = (await harness.QueuedTokensAsync(email)).Last();
        }

        using (var verified = await session.SendAsync(HttpMethod.Post, "/api/v1/auth/email/verify", Json(new Dictionary<string, object?>
        {
            ["token"] = token, ["displayName"] = "Synthetic Owner", ["password"] = SessionTestKit.Passphrase, ["acceptTerms"] = true,
            ["termsVersion"] = IdentityHarness.TermsVersion, ["locale"] = "en",
        })))
        {
            Assert.Equal(HttpStatusCode.NoContent, verified.Response!.StatusCode);
        }

        using (var signedIn = await session.SendAsync(HttpMethod.Post, "/api/v1/auth/session", Json(SessionBrowser.Login(email, SessionTestKit.Passphrase))))
        {
            Assert.Equal(HttpStatusCode.OK, signedIn.Response!.StatusCode);
        }

        await session.RefreshCsrfAsync(); // the antiforgery token is bound to the session
        session.UserId = await Admin.ScalarAsync<Guid>(host.Db, "SELECT id FROM identity.users WHERE normalized_email = upper($1)", email);
        return session;
    }

    public static HttpContent Json(object body) => new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");

    public static HttpContent Bytes(byte[] body, string contentType = "application/json")
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        return content;
    }

    /// <summary>A valid <c>createTemplate</c> envelope padded with whitespace to exactly <paramref name="size"/> bytes.</summary>
    public static byte[] PaddedCreate(int size)
    {
        var core = System.Text.Encoding.UTF8.GetBytes("{\"name\":\"Padded\",\"fields\":[" + TemplateTestKit.Field("a", 0) + "]}");
        var body = new byte[size];
        Array.Fill(body, (byte)' ');
        core.AsSpan(0, core.Length - 1).CopyTo(body);
        body[^1] = (byte)'}';
        return body;
    }

    /// <summary>Warning+ events since <paramref name="start"/>, excluding the host's start-up key-ring notices.</summary>
    public IReadOnlyList<CapturedEvent> WarningsSince(int start) =>
        [.. Host.Logs.Events.Skip(start).Where(static e => e.Level >= LogLevel.Warning && !e.Category.StartsWith("Microsoft.AspNetCore.DataProtection", StringComparison.Ordinal))];

    /// <summary>Waits (observed, bounded) until the pool holds nothing; then asserts the maps are empty.</summary>
    public async Task QuiescentAsync()
    {
        for (var i = 0; i < 1000; i++)
        {
            if (Gate.Snapshot("templates") is { Bytes: 0, Slots: 0, ByteWaiters: 0, SlotWaiters: 0, PrincipalEntries: 0, WorkspaceEntries: 0 })
            {
                return;
            }

            await Task.Delay(20, Ct);
        }

        var s = Gate.Snapshot("templates");
        Assert.Fail($"not quiescent: bytes {s.Bytes}, slots {s.Slots}, waiters {s.ByteWaiters}/{s.SlotWaiters}");
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();

    /// <summary>One browser-shaped client behind the trusted proxy: its own connection pool, cookie jar and peer address.</summary>
    internal sealed class Session(BodyLimitKestrelHost host) : IDisposable
    {
        private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
        private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            BaseAddress = host.BaseAddress,
            Timeout = TimeSpan.FromMinutes(10),
        };

        private readonly string _peer = BodyLimitKit.NextPeer();
        private string? _csrf;

        public Guid UserId { get; set; }

        public async Task RefreshCsrfAsync()
        {
            using var exchange = await SendAsync(HttpMethod.Get, "/api/v1/auth/csrf", null, withCsrf: false);
            exchange.Response!.EnsureSuccessStatusCode();
            _csrf = (await exchange.Response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        }

        /// <summary>
        /// Sends one request with a probe id and returns the response (headers read; the caller reads or abandons the body), or
        /// the transport error, and the server-side record (status and application bytes read) once the request has ended.
        /// </summary>
        public async Task<Exchange> SendAsync(HttpMethod method, string path, HttpContent? content, IReadOnlyDictionary<string, string>? headers = null,
            bool withCsrf = true, bool withCookies = true, CancellationToken? abort = null, bool headersOnly = false)
        {
            var id = headers?.GetValueOrDefault(BodyLimitKit.ProbeHeader) ?? Guid.NewGuid().ToString("N");
            var request = new HttpRequestMessage(method, path) { Content = content, Version = host.RequestVersion, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            request.Headers.Add(BodyLimitKit.ProbeHeader, id);
            request.Headers.Add("X-Forwarded-For", _peer);
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("Origin", TestApiHost.PortalOrigin);
            if (withCookies && _cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(static c => $"{c.Key}={c.Value}")));
            }

            if (withCsrf && _csrf is not null)
            {
                request.Headers.Add(CsrfOptions.HeaderName, _csrf);
            }

            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                if (name != BodyLimitKit.ProbeHeader)
                {
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }

            try
            {
                var response = await _http.SendAsync(request, headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                    abort ?? Ct);
                if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
                {
                    foreach (var header in setCookies)
                    {
                        var pair = header.Split(';')[0];
                        var name = pair[..pair.IndexOf('=', StringComparison.Ordinal)];
                        var value = pair[(name.Length + 1)..];
                        if (header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase) || value.Length == 0)
                        {
                            _cookies.Remove(name);
                        }
                        else
                        {
                            _cookies[name] = value;
                        }
                    }
                }

                return new Exchange(request, response, null, host.Recorder.WaitAsync(id));
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
            {
                return new Exchange(request, null, e.GetType().Name + (e is HttpRequestException h ? "/" + h.HttpRequestError : ""), host.Recorder.WaitAsync(id));
            }
        }

        public void Dispose() => _http.Dispose();
    }

    /// <summary>A response (or transport error) and the server-side record of the same request.</summary>
    internal sealed class Exchange(HttpRequestMessage request, HttpResponseMessage? response, string? transportError, Task<BodyServerSide> server) : IDisposable
    {
        public HttpResponseMessage? Response => response;

        public string? TransportError => transportError;

        public Task<BodyServerSide> ServerAsync() => server;

        public void Dispose()
        {
            response?.Dispose();
            request.Dispose();
        }
    }
}
