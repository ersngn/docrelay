using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocRelay.Api;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Api.BodyLimit;

/// <summary>
/// The production API pipeline and modules on real Kestrel (loopback, port chosen by the OS) with a healthy disposable
/// PostgreSQL database and the real control role. TLS terminates at a trusted proxy in this shape: the test client is
/// that proxy (<c>KnownProxies</c> = loopback) and sends <c>X-Forwarded-Proto: https</c> and the client address in
/// <c>X-Forwarded-For</c>. Log levels are the shipped API ones (<c>src/Hosts/DocRelay.Api/appsettings.json</c>) unless
/// <c>debugLogs</c>. Test-only additions: the outermost recorder, the pre-routing seams, the counting dispatcher and,
/// when given, extra test modules.
/// </summary>
internal sealed class BodyLimitKestrelHost : IAsyncDisposable
{
    public const int PermitLimit = 3;

    private readonly WebApplication _app;
    private readonly string[] _directories;

    private BodyLimitKestrelHost(WebApplication app, IsolatedDatabase db, string tokenKey, EventCapture logs, Uri baseAddress, string[] directories)
    {
        _app = app;
        Db = db;
        TokenKey = tokenKey;
        Logs = logs;
        BaseAddress = baseAddress;
        _directories = directories;
    }

    public IsolatedDatabase Db { get; }

    public string TokenKey { get; }

    public EventCapture Logs { get; }

    public Uri BaseAddress { get; }

    public IServiceProvider Services => _app.Services;

    /// <summary>The HTTP version clients of this host use (exact): 2.0 for the h2c host, 1.1 otherwise.</summary>
    public Version RequestVersion { get; private init; } = HttpVersion.Version11;

    /// <summary>The outbound protection key directory (the identity harness reads queued verification mail with it).</summary>
    public string OutboundDirectory => _directories[1];

    public BodyRecorder Recorder => _app.Services.GetRequiredService<BodyRecorder>();

    public int Dispatched => _app.Services.GetRequiredService<DispatchCounter>().Count;

    /// <param name="extraSettings">T02-T01: additional configuration applied last (for example test-only admission pools).</param>
    /// <param name="afterComposition">T02-T01: test seams installed after the production composition (for example the T02 probe).</param>
    public static async Task<BodyLimitKestrelHost> StartAsync(PostgresFixture fixture, string owner, bool debugLogs = false,
        IEnumerable<IEndpointModule>? extraModules = null, IDictionary<string, string?>? extraSettings = null,
        Action<IServiceCollection>? afterComposition = null, bool http2Only = false, Action<KestrelServerOptions>? kestrel = null,
        Func<IsolatedDatabase, IDictionary<string, string?>>? databaseSettings = null)
    {
        var db = await IsolatedDatabase.CreateAsync(fixture, owner);
        var keys = Directory.CreateTempSubdirectory("docrelay-secboot-keys-").FullName;
        var outbound = Directory.CreateTempSubdirectory("docrelay-secboot-dp-").FullName;
        var tokenKey = IdentityHarness.NewKey();
        var logs = new EventCapture();
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing",
                ApplicationName = typeof(ApiEntryPoint).Assembly.GetName().Name,
            });
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            if (kestrel is not null)
            {
                builder.WebHost.ConfigureKestrel(kestrel); // T02-T01: server limits a deployment may change (for example H2-2)
            }

            // The shipped API log levels (and allowed hosts), then this host's settings.
            builder.Configuration.AddJsonFile(Path.Combine(PostgresFixture.RepositoryRoot(), "src", "Hosts", "DocRelay.Api", "appsettings.json"), optional: false);
            var settings = new Dictionary<string, string?>
            {
                [$"{CsrfOptions.SectionName}:AllowedOrigins:0"] = TestApiHost.PortalOrigin,
                [$"ConnectionStrings:{BuildingBlocks.Infrastructure.Persistence.PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = db.RuntimeConnectionString,
                [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = db.ControlConnectionString,
                [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = keys,
                [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "true",
                [$"{ApiPipeline.ForwardedHeadersSection}:KnownProxies:0"] = "127.0.0.1",
                ["Identity:RateLimits:GetBusinessCsrf:PermitLimit"] = "1000",
                [IdentityHarness.TermsVersionSetting] = IdentityHarness.TermsVersion,
                [IdentityHarness.MarketingVersionSetting] = IdentityHarness.MarketingVersion,
                [$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1",
                [$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = tokenKey,
                [$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = outbound,
            };
            foreach (var operation in new[] { "Register", "VerifyEmail", "ResendVerification", "SignIn" })
            {
                settings[$"Identity:RateLimits:{operation}:PermitLimit"] = PermitLimit.ToString(CultureInfo.InvariantCulture);
            }

            if (debugLogs)
            {
                settings["Logging:LogLevel:Default"] = "Debug";
                settings["Logging:LogLevel:Microsoft.AspNetCore"] = "Debug";
                settings["Logging:LogLevel:Microsoft"] = "Debug";
            }

            foreach (var (key, value) in extraSettings ?? new Dictionary<string, string?>())
            {
                settings[key] = value;
            }

            // T02-T01 CO-4b: settings that need the isolated database (for example a control-plane connection through a proxy).
            foreach (var (key, value) in databaseSettings?.Invoke(db) ?? new Dictionary<string, string?>())
            {
                settings[key] = value;
            }

            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.AddProvider(logs);
            ApiHost.ConfigureServices(builder);
            Identity.PasswordHashStatementGuard.Install(builder.Services);
            afterComposition?.Invoke(builder.Services);
            DispatchCounter.Install(builder.Services);
            var recorder = new BodyRecorder();
            builder.Services.AddSingleton(recorder);
            // Test-only connection recorder (T-B23): each connection's close, and whether the server initiated it (its HTTP
            // processing ended before it observed any end from the client). The production host configures no Kestrel
            // endpoint defaults, so this replaces none. Kestrel keeps only the last ConfigureEndpointDefaults action, so every
            // endpoint default of this host is set here, in the one action: T02-T01's cleartext HTTP/2 with prior knowledge
            // (h2c) for the HTTP/2 transport rows, then the recorder.
            builder.WebHost.ConfigureKestrel(options => options.ConfigureEndpointDefaults(listen =>
            {
                if (http2Only)
                {
                    listen.Protocols = HttpProtocols.Http2;
                }

                listen.Use(next => async connection =>
                {
                    var connectionId = connection.ConnectionId;
                    var input = new ClientEndObservingReader(connection.Transport.Input);
                    connection.Transport = new DuplexPipe(input, connection.Transport.Output);
                    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    connection.ConnectionClosed.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), closed);
                    try
                    {
                        await next(connection);
                    }
                    finally
                    {
                        var serverInitiated = !input.ClientEndObserved;
                        _ = closed.Task.ContinueWith(_ => recorder.RecordClosed(connectionId, serverInitiated), CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                });
            }));
            builder.Services.AddSingleton<BodyLimitProbe>();
            builder.Services.AddSingleton<IStartupFilter, BodyRecorderStartupFilter>();
            builder.Services.AddSingleton<IStartupFilter, BodySeamStartupFilter>();
            var app = ApiHost.Build(builder, [.. ApiModuleCatalog.Endpoints, .. extraModules ?? []]);
            await app.StartAsync(BodyLimitKit.Ct);
            var server = app.Services.GetRequiredService<IServer>();
            // NC-TestServer discriminator (§17.6): this fixture's server is Kestrel, never a TestServer.
            Assert.StartsWith("Microsoft.AspNetCore.Server.Kestrel.", server.GetType().FullName, StringComparison.Ordinal);
            var address = new Uri(server.Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single());
            return new BodyLimitKestrelHost(app, db, tokenKey, logs, address, [keys, outbound]) { RequestVersion = http2Only ? HttpVersion.Version20 : HttpVersion.Version11 };
        }
        catch
        {
            await TestCleanup.DisposeAllAsync(db);
            foreach (var directory in new[] { keys, outbound })
            {
                Directory.Delete(directory, recursive: true);
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await TestCleanup.DisposeAllAsync(Db);
        foreach (var directory in _directories.Where(Directory.Exists))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public Task<SideEffects> SideEffectsAsync() => SideEffects.ReadAsync(Db);

    // ---------- clients and requests ----------

    /// <summary>A browser-shaped client behind the trusted proxy: its own connection pool, one CSRF pair.</summary>
    public async Task<Client> ClientAsync()
    {
        var handler = new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        var http = new HttpClient(handler) { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(90) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/csrf");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-For", BodyLimitKit.NextPeer());
        using var response = await http.SendAsync(request, BodyLimitKit.Ct);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>(BodyLimitKit.Ct)).GetProperty("token").GetString()!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CsrfOptions.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];
        return new Client(this, http, cookie, token);
    }

    internal sealed class Client(BodyLimitKestrelHost host, HttpClient http, string cookie, string token) : IDisposable
    {
        public string Token => token;

        public string Cookie => cookie;

        public async Task<Exchange> SendAsync(string path, HttpContent content, string? peer = null, bool withToken = true, string? origin = TestApiHost.PortalOrigin,
            bool https = true, string? seam = null, string? acceptLanguage = null, IReadOnlyDictionary<string, string>? headers = null,
            CancellationTokenSource? abort = null, bool expectContinue = false)
        {
            var id = Guid.NewGuid().ToString("N");
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
            request.Headers.Add(BodyLimitKit.ProbeHeader, id);
            request.Headers.Add("X-Forwarded-For", peer ?? BodyLimitKit.NextPeer());
            if (https)
            {
                request.Headers.Add("X-Forwarded-Proto", "https");
            }

            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }

            if (withToken)
            {
                request.Headers.Add("Cookie", cookie);
                request.Headers.Add(CsrfOptions.HeaderName, token);
            }

            if (seam is not null)
            {
                request.Headers.Add(BodyLimitKit.SeamHeader, seam);
            }

            if (acceptLanguage is not null)
            {
                request.Headers.Add("Accept-Language", acceptLanguage);
            }

            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            if (expectContinue)
            {
                request.Headers.ExpectContinue = true;
            }

            BodyLimitKit.ProblemView? client = null;
            string? transportError = null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(BodyLimitKit.Ct, abort?.Token ?? CancellationToken.None);
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token);
                client = await BodyLimitKit.ReadAsync(response);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
            {
                // The server answered and closed the connection while the client was still sending, or the client cancelled.
                transportError = e.GetType().Name + (e is HttpRequestException h ? "/" + h.HttpRequestError : "");
            }

            var server = await host.Recorder.WaitAsync(id);
            return new Exchange(server, client, transportError);
        }

        public void Dispose() => http.Dispose();
    }

    /// <summary>The server's outcome (the criterion) and what the client received, recorded separately (OD-B-9).</summary>
    internal sealed record Exchange(BodyServerSide Server, BodyLimitKit.ProblemView? Client, string? TransportError)
    {
        public string ClientDescription => Client is { } c ? $"{(int)c.Status} {c.Code}" : $"transport error {TransportError}";

        public override string ToString() =>
            $"server {Server.Status} (app read {Server.AppRead} bytes, effective limit {Server.EffectiveLimit?.ToString(CultureInfo.InvariantCulture) ?? "none"}, " +
            $"feature {(Server.FeaturePresent ? "present" : "absent")}); client {ClientDescription}";
    }
}
