using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Endpoints;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Api.BodyLimit.BodyLimitKit;

namespace DocRelay.IntegrationTests.Api.BodyLimit;

/// <summary>
/// SEC-BOOTSTRAP-01 on TestServer and at the production entry point: the reviewed route → limit table (T-B16), legitimate
/// requests through the test feature shim (T-B1, TestServer part), routes that keep larger limits (T-B15), the shim's own
/// self-test (§17.6) and the production composition's server (T-B25). TestServer results here are functional evidence
/// only; no transport claim rests on them.
/// </summary>
public sealed class BodyLimitContractTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase _db = null!;
    private string _outbound = "";

    public async ValueTask InitializeAsync()
    {
        _db = await IsolatedDatabase.CreateAsync(fixture, nameof(BodyLimitContractTests));
        _outbound = Directory.CreateTempSubdirectory("docrelay-secboot-dp-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await TestCleanup.DisposeAllAsync(_db);
        Directory.Delete(_outbound, recursive: true);
    }

    public static TheoryData<string> Names() => RouteNames();

    private Task<TestApiHost> StartAsync() => TestApiHost.StartAsync(
        settings: new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = _db.ControlConnectionString,
            ["Identity:RateLimits:GetBusinessCsrf:PermitLimit"] = "1000",
            [IdentityHarness.TermsVersionSetting] = IdentityHarness.TermsVersion,
            [IdentityHarness.MarketingVersionSetting] = IdentityHarness.MarketingVersion,
            [$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1",
            [$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = IdentityHarness.NewKey(),
            [$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = _outbound,
        },
        afterComposition: static services =>
        {
            services.AddSingleton<BodyRecorder>();
            services.AddSingleton<IStartupFilter, BodyRecorderStartupFilter>(); // before the shim: it counts what the shim pulls
        });

    private static async Task<(HttpStatusCode Status, string? Code, BodyServerSide Server)> PostAsync(TestApiHost host, string path, HttpContent content)
    {
        var (cookie, token) = await Csrf.FormBodyCsrfKit.AnonymousTokensAsync(host);
        using var client = host.CreateClient();
        var id = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Add(ProbeHeader, id);
        request.Headers.Add(TestApiHost.PeerAddressHeader, NextPeer());
        request.Headers.Add("Origin", TestApiHost.PortalOrigin);
        request.Headers.Add("Cookie", $"{CsrfOptions.CookieName}={cookie}");
        request.Headers.Add(CsrfOptions.HeaderName, token);
        using var response = await client.SendAsync(request, Ct);
        var problem = await ReadAsync(response);
        return (response.StatusCode, problem.Code, await host.Services.GetRequiredService<BodyRecorder>().WaitAsync(id));
    }

    // ---------- T-B16: route metadata completeness (independent of the guard) ----------

    /// <summary>The reviewed route → expected limit table (design §9 I7). A new anonymous body route adds its own row.</summary>
    private static readonly IReadOnlyDictionary<string, long> ReviewedLimits = new Dictionary<string, long>(StringComparer.Ordinal)
    {
        ["POST /api/v1/auth/email/resend"] = 8_192,
        ["POST /api/v1/auth/email/verify"] = 8_192,
        ["POST /api/v1/auth/mfa/verify"] = 8_192, // I04: the anonymous second sign-in step
        ["POST /api/v1/auth/register"] = 8_192,
        ["POST /api/v1/auth/session"] = 8_192,
    };

    private static string RouteOf(RouteEndpoint e) =>
        $"{string.Join(",", e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])} {e.RoutePattern.RawText}";

    [Fact]
    public async Task T_B16_every_anonymous_body_endpoint_carries_exactly_its_reviewed_limit()
    {
        await using var host = await TestApiHost.StartAsync();
        var endpoints = Csrf.FormBodyCsrfKit.ProductionEndpoints(host.Services.GetRequiredService<EndpointDataSource>().Endpoints)
            .OfType<RouteEndpoint>().ToList();

        // "Anonymous" = IAllowAnonymous or no IAuthorizeData; "accepts a body" = IAcceptsMetadata (design §9 I7).
        var anonymousBody = endpoints
            .Where(static e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null || e.Metadata.GetMetadata<IAuthorizeData>() is null)
            .Where(static e => e.Metadata.GetMetadata<IAcceptsMetadata>() is not null)
            .ToList();
        Assert.Equal(ReviewedLimits.Keys.Order(StringComparer.Ordinal), anonymousBody.Select(RouteOf).Order(StringComparer.Ordinal));

        foreach (var endpoint in anonymousBody)
        {
            var route = RouteOf(endpoint);
            // The guard's marker type (not just any size metadata), exactly once, with the row's value.
            var marker = Assert.Single(endpoint.Metadata.GetOrderedMetadata<RequestBodyLimit>());
            Assert.Equal(ReviewedLimits[route], marker.Bytes);
            // Routing applies the last size metadata: it must be the marker itself, so the guard's bound is what routing sets.
            Assert.Same(marker, endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>());
        }

        // A guarded endpoint never short-circuits routing (that would skip the rate limiter, CSRF, authorization and G1).
        Assert.All(endpoints.Where(static e => e.Metadata.GetMetadata<RequestBodyLimit>() is not null),
            static e => Assert.DoesNotContain(e.Metadata, static m => m.GetType().FullName == "Microsoft.AspNetCore.Routing.ShortCircuit.ShortCircuitMetadata")); // internal type

        // The marker is on no other production endpoint, and the shared constant is the approved value (OD-B-1).
        Assert.Equal(ReviewedLimits.Keys.Order(StringComparer.Ordinal),
            endpoints.Where(static e => e.Metadata.GetMetadata<RequestBodyLimit>() is not null).Select(RouteOf).Order(StringComparer.Ordinal));
        Assert.Equal(Limit, IdentityEndpoints.PublicBootstrapBodyLimit);
    }

    // ---------- T-B1 (TestServer part), T-B15 (TestServer part) ----------

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B1_legitimate_requests_keep_their_outcome_through_the_shim(string name)
    {
        var route = ByName(name);
        await using var host = await StartAsync();
        var before = await SideEffects.ReadAsync(_db);

        var (status, _, server) = await PostAsync(host, route.Path, PiecesBody.Of(Legit(route)));

        Report($"T-B1 TestServer {name}: {(int)status}, effective limit {server.EffectiveLimit}");
        Assert.Equal(route.LegitStatus, status);
        Assert.Equal(Limit, server.EffectiveLimit); // routing applied the marker to the shim's feature
        Assert.Equal(before.PermitsOf(route.Operation) + 1, (await SideEffects.ReadAsync(_db)).PermitsOf(route.Operation));
    }

    [Fact]
    public async Task T_B15_an_authenticated_route_accepts_bodies_above_8_KiB_as_before()
    {
        await using var host = await StartAsync();
        using var client = await host.CreateBrowserClientAsync(); // member of ProbeData.WorkspaceA
        var id = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/probe/workspaces/{ProbeData.WorkspaceA}/items")
        {
            Content = PiecesBody.Of(PadTo("""{"name":"padded","status":"active"}""", 20_000)),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.Add(ProbeHeader, id);

        using var response = await client.SendAsync(request, Ct);

        var server = await host.Services.GetRequiredService<BodyRecorder>().WaitAsync(id);
        Report($"T-B15 TestServer authenticated 20 KB: {(int)response.StatusCode}, read {server.AppRead}, effective limit {server.EffectiveLimit}");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode); // bound, authorized and handled
        Assert.True(server.AppRead >= 20_000, $"the application read {server.AppRead} bytes");
        Assert.Equal(BodySizeFeatureShim.KestrelDefault, server.EffectiveLimit);
    }

    // ---------- the shim's self-test (§17.6) ----------

    [Fact]
    public async Task Shim_self_test_on_TestServer_a_body_over_the_limit_is_413_within_the_bound()
    {
        await using var host = await StartAsync();

        var atLimit = await PostAsync(host, Register.Path, PiecesBody.Of(PadTo(Legit(Register), Limit)));
        var declared = await PostAsync(host, Register.Path, PiecesBody.Of(PadTo(Legit(Register), Limit + 1)));
        var chunked = await PostAsync(host, Register.Path, PiecesBody.Of(PadTo(Legit(Register), 20_000), chunked: true));

        Report($"shim self-test: {Limit} → {(int)atLimit.Status}; {Limit + 1} → {(int)declared.Status} {declared.Code} (read {declared.Server.AppRead}); " +
               $"20 000 chunked → {(int)chunked.Status} {chunked.Code} (read {chunked.Server.AppRead})");
        Assert.Equal(HttpStatusCode.OK, atLimit.Status);
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, (string?)"PAYLOAD_TOO_LARGE"), (declared.Status, declared.Code));
        Assert.Equal(0, declared.Server.AppRead);
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, (string?)"PAYLOAD_TOO_LARGE"), (chunked.Status, chunked.Code));
        Assert.True(chunked.Server.AppRead <= Limit + 64 * 1024, $"the shim let {chunked.Server.AppRead} bytes through");
    }

    public static TheoryData<string> ReadPaths() => ["Body", "BodyReader"];

    [Theory]
    [MemberData(nameof(ReadPaths))]
    public async Task Shim_self_test_mirrors_kestrel_semantics_on_both_read_paths(string path)
    {
        // Reads past the limit fail with 413; the feature turns read-only on the first read and then refuses changes.
        var (context, feature) = Shimmed(new byte[Limit + 1], declared: null);
        feature.MaxRequestBodySize = Limit;
        var failure = await Assert.ThrowsAsync<BadHttpRequestException>(() => ReadAllAsync(context, path));
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, failure.StatusCode);
        Assert.True(feature.IsReadOnly);
        Assert.Throws<InvalidOperationException>(() => feature.MaxRequestBodySize = 1);

        // A declared length above the limit fails on the first read.
        var (declaredContext, declaredFeature) = Shimmed(new byte[16], declared: Limit + 1);
        declaredFeature.MaxRequestBodySize = Limit;
        Assert.Equal(StatusCodes.Status413PayloadTooLarge,
            (await Assert.ThrowsAsync<BadHttpRequestException>(() => ReadAllAsync(declaredContext, path))).StatusCode);

        // Exactly the limit is accepted; the default is Kestrel's 30 000 000; null disables the limit.
        var (exact, exactFeature) = Shimmed(new byte[Limit], declared: Limit);
        exactFeature.MaxRequestBodySize = Limit;
        Assert.Equal(Limit, await ReadAllAsync(exact, path));
        var (unlimited, unlimitedFeature) = Shimmed(new byte[100_000], declared: null);
        Assert.Equal(BodySizeFeatureShim.KestrelDefault, unlimitedFeature.MaxRequestBodySize);
        unlimitedFeature.MaxRequestBodySize = null;
        Assert.Equal(100_000, await ReadAllAsync(unlimited, path));
        Assert.Throws<ArgumentOutOfRangeException>(() => Shimmed([], null).Feature.MaxRequestBodySize = -1);
    }

    private static (HttpContext Context, IHttpMaxRequestBodySizeFeature Feature) Shimmed(byte[] body, long? declared)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = declared;
        BodySizeFeatureShim.Install(context);
        return (context, context.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>());
    }

    private static async Task<long> ReadAllAsync(HttpContext context, string path)
    {
        long total = 0;
        if (path == "Body")
        {
            var buffer = new byte[1024];
            int n;
            while ((n = await context.Request.Body.ReadAsync(buffer, Ct)) > 0)
            {
                total += n;
            }

            return total;
        }

        PipeReader reader = context.Request.BodyReader;
        while (true)
        {
            var result = await reader.ReadAsync(Ct);
            total += result.Buffer.Length;
            reader.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                return total;
            }
        }
    }

    // ---------- T-B25: the production entry point ----------

    [Fact]
    public async Task T_B25_the_production_entry_point_serves_on_kestrel_and_enforces_the_limit()
    {
        var keys = Directory.CreateTempSubdirectory("docrelay-secboot-entry-").FullName;
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } dotnet ? dotnet : "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            // The API's own content root: its shipped appsettings.json (log levels, allowed hosts) applies.
            WorkingDirectory = Path.Combine(PostgresFixture.RepositoryRoot(), "src", "Hosts", "DocRelay.Api"),
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "DocRelay.Api.dll"));
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        start.Environment["DOTNET_ENVIRONMENT"] = "Testing";
        start.Environment["ConnectionStrings__DocRelayRuntime"] = "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app;Timeout=1";
        start.Environment["Api__Csrf__AllowedOrigins__0"] = TestApiHost.PortalOrigin;
        start.Environment["Api__DataProtection__KeyDirectory"] = keys;
        start.Environment["Api__DataProtection__GenerateKeys"] = "true";
        start.Environment["Api__ForwardedHeaders__KnownProxies__0"] = "127.0.0.1";
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The API did not start.");
        var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var listening = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        child.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            output.Enqueue(e.Data);
            var match = Regex.Match(e.Data, @"Now listening on: (http://127\.0\.0\.1:\d+)");
            if (match.Success)
            {
                listening.TrySetResult(new Uri(match.Groups[1].Value));
            }
        };
        child.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                output.Enqueue(e.Data);
            }
        };
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        try
        {
            Uri address;
            try
            {
                address = await listening.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            }
            catch (TimeoutException)
            {
                Assert.Fail("The production entry point never listened on Kestrel. Output: " + string.Join(" | ", output.Take(40)));
                throw;
            }

            using var handler = new SocketsHttpHandler { UseCookies = false };
            using var http = new HttpClient(handler) { BaseAddress = address };
            using (var live = await http.GetAsync(new Uri("/health/live", UriKind.Relative), Ct))
            {
                Assert.Equal(HttpStatusCode.OK, live.StatusCode);
                Assert.Equal("Kestrel", live.Headers.Server.ToString());
            }

            using var csrfRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/csrf");
            csrfRequest.Headers.Add("X-Forwarded-Proto", "https"); // TLS ends at the trusted proxy (the test client)
            csrfRequest.Headers.Add("X-Forwarded-For", NextPeer());
            using var csrf = await http.SendAsync(csrfRequest, Ct);
            csrf.EnsureSuccessStatusCode();
            var token = (await csrf.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
            var cookie = csrf.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CsrfOptions.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/register") { Content = PiecesBody.Of(PadTo(Legit(Register), Limit + 1)) };
            request.Headers.Add("Origin", TestApiHost.PortalOrigin);
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-For", NextPeer());
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add(CsrfOptions.HeaderName, token);
            using var refused = await http.SendAsync(request, Ct);
            var problem = await ReadAsync(refused);
            Report($"T-B25: {address} Server {refused.Headers.Server}; 8 193 bytes → {(int)problem.Status} {problem.Code}");
            // The limit is effective in the real composition: 413 before the shared quota (this host has no control database,
            // so a request that reached the quota would be a 500, and the guard's refusal would be a 500 too).
            Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "PAYLOAD_TOO_LARGE"), (problem.Status, problem.Code));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }

            Directory.Delete(keys, recursive: true);
        }
    }
}

/// <summary>
/// T-B14: with every category captured at Debug, nothing of an oversized body (sentinels, the address it carries) and no
/// CSRF token appears in any log event or in the response, on real Kestrel.
/// </summary>
public sealed class BodyLimitLeakageTests(PostgresFixture fixture) : IAsyncLifetime
{
    private BodyLimitKestrelHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await BodyLimitKestrelHost.StartAsync(fixture, nameof(BodyLimitLeakageTests), debugLogs: true);

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    public static TheoryData<string> Names() => RouteNames();

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B14_an_oversized_body_leaks_into_no_log_or_response(string name)
    {
        var route = ByName(name);
        var sentinel = "SENTINEL-B14-" + Guid.NewGuid().ToString("N");
        var email = $"{sentinel.ToLowerInvariant()}@example.test";
        var text = Legit(route, email).Replace("synthetic", sentinel, StringComparison.Ordinal);
        using var client = await _host.ClientAsync();
        var mark = _host.Logs.Events.Count;

        var declared = await client.SendAsync(route.Path, PiecesBody.Of(PadTo(text, Limit + 1)));
        var chunked = await client.SendAsync(route.Path, PiecesBody.Of(PadTo(text, 20_000), chunked: true));

        Report($"T-B14 {name}: Content-Length {declared}; chunked {chunked}; {_host.Logs.Events.Count - mark} events captured at Debug");
        Assert.Equal((413, 413), (declared.Server.Status, chunked.Server.Status));
        var events = _host.Logs.Events.Skip(mark).ToList();
        Assert.NotEmpty(events); // Debug capture is active
        foreach (var secret in new[] { sentinel, email, client.Token })
        {
            Assert.All(events, e =>
            {
                Assert.DoesNotContain(secret, e.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(secret, e.Exception?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
                Assert.All(e.Fields.Values, v => Assert.DoesNotContain(secret, v, StringComparison.OrdinalIgnoreCase));
            });
            Assert.DoesNotContain(secret, declared.Client?.Body ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, chunked.Client?.Body ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }
}
