using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocRelay.Api;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocRelay.IntegrationTests.Api.Csrf;

/// <summary>
/// SEC-CSRF-01 test kit (design §13). Oracles: a byte-counting request body (bytes the server accepted from the client) and
/// an outermost startup filter that records, at the end of each request, whether the request's form was read
/// (<c>IFormFeature.Form</c> non-null), the status the server answered and the endpoint that handled it. A form read that
/// <em>throws</em> never sets <c>Form</c>; such a read is visible as the 500 it produced (T6), and for large bodies also
/// through the byte count. All bodies are synthetic.
/// </summary>
internal static class FormBodyCsrfKit
{
    /// <summary>Bytes a request may have consumed when the application read nothing (transport buffering only).</summary>
    public const long Ceiling = 256 * 1024;

    /// <summary>The A1v validator (internal to <c>DocRelay.BuildingBlocks.Endpoints</c>), located by its full name.</summary>
    public const string ValidatorTypeName = "DocRelay.BuildingBlocks.Endpoints.Security.AntiforgeryHeaderOnlyOptionsValidator";

    public const string ProbeHeader = "X-Test-Form-Probe";

    private static int _peer;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A peer address no other request of this test run uses, so per-client rate limits never answer first.</summary>
    public static string NextPeer()
    {
        var n = Interlocked.Increment(ref _peer);
        return $"198.18.{(n >> 8) & 0xFF}.{n & 0xFF}";
    }

    /// <summary>
    /// The composition seam for every SEC-CSRF-01 host: the form-read recorder, and the negative control selected for this run
    /// (<see cref="FormBodyCsrfControl"/>; none by default).
    /// </summary>
    public static void Compose(IServiceCollection services)
    {
        services.AddSingleton<FormReadRecorder>();
        services.AddSingleton<IStartupFilter, FormReadStartupFilter>();
        FormBodyCsrfControl.Apply(services);
    }

    /// <summary>
    /// A control host must prove its control applied (the resolved <see cref="IOptions{TOptions}"/> instance the token
    /// store uses), so a control that failed to apply cannot pass. The shipped value itself is asserted by T15 and enforced
    /// by A1v; the oracles, not this check, decide the other tests.
    /// </summary>
    public static void AssertConfiguration(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;
        Assert.Equal(CsrfOptions.HeaderName, options.HeaderName);
        if (FormBodyCsrfControl.RestoresFallback)
        {
            Assert.False(options.SuppressReadingTokenFromFormBody, "the fallback control did not apply");
        }
    }

    public static async Task<TestApiHost> StartAsync(IDictionary<string, string?>? settings = null, Action<WebApplicationBuilder>? configure = null)
    {
        var host = await TestApiHost.StartAsync(settings: settings, configure: configure, afterComposition: Compose);
        AssertConfiguration(host.Services);
        return host;
    }

    /// <summary>Removes exactly the A1v validator registration (control hosts and the T15 startup tests only).</summary>
    public static void RemoveValidator(IServiceCollection services)
    {
        var type = typeof(ApiPipeline).Assembly.GetType(ValidatorTypeName, throwOnError: true)!; // throwOnError: never null
        var registrations = services
            .Where(d => d.ServiceType == typeof(IValidateOptions<AntiforgeryOptions>) && d.ImplementationType == type)
            .ToList();
        Assert.Single(registrations);
        services.Remove(registrations[0]);
    }

    // ---------- the production endpoints (T1, fail closed) ----------

    public sealed record Target(string Method, string Path, string Endpoint)
    {
        public override string ToString() => $"{Method} {Path} ({Endpoint})";
    }

    /// <summary>
    /// Every unsafe method of every production endpoint (positively selected by the module tags of
    /// <see cref="ApiModuleCatalog.Endpoints"/>), with synthetic route values. An endpoint without method metadata counts as
    /// unsafe for every unsafe method; a route parameter that cannot be filled fails the test.
    /// </summary>
    public static IReadOnlyList<Target> UnsafeProductionTargets(IServiceProvider services)
    {
        var targets = new List<Target>();
        foreach (var endpoint in ProductionEndpoints(services.GetRequiredService<EndpointDataSource>().Endpoints).OfType<RouteEndpoint>())
        {
            // An endpoint without method metadata, or with an empty method list, accepts every method.
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } declared
                ? declared
                : [HttpMethods.Post, HttpMethods.Put, HttpMethods.Patch, HttpMethods.Delete];
            foreach (var method in methods.Where(static m => !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m) && !HttpMethods.IsOptions(m) && !HttpMethods.IsTrace(m)))
            {
                targets.Add(new Target(method, Fill(endpoint.RoutePattern), endpoint.DisplayName ?? endpoint.RoutePattern.RawText ?? "?"));
            }
        }

        return targets;
    }

    /// <summary>
    /// The production endpoints among <paramref name="endpoints"/>: those of a production module (by the module tag
    /// <see cref="ApiPipeline.MapDocRelayApi"/> adds) and those mapped by the host outside any module (no tag at all, e.g.
    /// <c>/health/live</c>). The test host's probe modules carry their own tags and are therefore never selected.
    /// </summary>
    public static IEnumerable<Endpoint> ProductionEndpoints(IEnumerable<Endpoint> endpoints)
    {
        var modules = ApiModuleCatalog.Endpoints.Select(static m => m.Name).ToHashSet(StringComparer.Ordinal);
        return endpoints.Where(e =>
        {
            var tags = e.Metadata.GetOrderedMetadata<ITagsMetadata>().SelectMany(static t => t.Tags).ToList();
            return tags.Count == 0 || tags.Any(modules.Contains);
        });
    }

    /// <summary>Owner-reviewed list of production endpoints mapped outside any module (host level). Changes need review.</summary>
    public static readonly IReadOnlySet<string> HostLevelEndpoints = new HashSet<string>(StringComparer.Ordinal) { "/health/live" };

    /// <summary>The route values of a pattern; only <c>guid</c>-constrained parameters are known (anything else fails).</summary>
    public static string Fill(RoutePattern pattern)
    {
        var path = new StringBuilder();
        foreach (var segment in pattern.PathSegments)
        {
            path.Append('/');
            foreach (var part in segment.Parts)
            {
                switch (part)
                {
                    case RoutePatternLiteralPart literal:
                        path.Append(literal.Content);
                        break;
                    case RoutePatternSeparatorPart separator:
                        path.Append(separator.Content);
                        break;
                    case RoutePatternParameterPart parameter
                        when !parameter.IsCatchAll && !parameter.IsOptional
                             && parameter.ParameterPolicies.Select(static p => p.Content).SequenceEqual(["guid"]):
                        path.Append(Guid.NewGuid().ToString("D"));
                        break;
                    default:
                        Assert.Fail($"SEC-CSRF-01 T1 cannot fill route part '{part}' of '{pattern.RawText}': extend the generator, never skip.");
                        break;
                }
            }
        }

        return path.ToString();
    }

    // ---------- requests ----------

    /// <summary>An anonymous CSRF token set from the public bootstrap endpoint: (cookie value, header token).</summary>
    public static async Task<(string Cookie, string Token)> AnonymousTokensAsync(TestApiHost host)
    {
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/csrf");
        request.Headers.Add(TestApiHost.PeerAddressHeader, NextPeer());
        using var response = await client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()
                    ?? throw new InvalidOperationException("The CSRF bootstrap returned no token.");
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CsrfOptions.CookieName + "=", StringComparison.Ordinal));
        return (cookie.Split(';')[0][(CsrfOptions.CookieName.Length + 1)..], token);
    }

    /// <summary>One request as an attacker's page (or any client) would send it: by default HTTPS, allowed Origin, no cookie or header.</summary>
    public sealed class Probe
    {
        public required string Method { get; init; }

        public required string Path { get; init; }

        public HttpContent? Content { get; init; }

        public string? Origin { get; init; } = TestApiHost.PortalOrigin;

        public IReadOnlyList<string> ExtraOrigins { get; init; } = [];

        public bool Https { get; init; } = true;

        public IReadOnlyList<string> Cookies { get; init; } = [];

        /// <summary>Other cookies sent as they are (for example a real business session cookie).</summary>
        public IReadOnlyDictionary<string, string> OtherCookies { get; init; } = new Dictionary<string, string>();

        public IReadOnlyList<string> Tokens { get; init; } = [];

        public string? AcceptLanguage { get; init; }

        public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    }

    public sealed record Outcome(HttpStatusCode Status, string? Code, string? Title, string? ContentLanguage, bool FormRead, string Body, string? Endpoint);

    public static async Task<Outcome> SendAsync(TestApiHost host, Probe probe)
    {
        using var client = host.CreateClient();
        client.BaseAddress = new Uri(probe.Https ? "https://localhost" : "http://localhost");
        var id = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(new HttpMethod(probe.Method), probe.Path) { Content = probe.Content };
        request.Headers.Add(ProbeHeader, id);
        request.Headers.Add(TestApiHost.PeerAddressHeader, NextPeer());
        if (probe.Origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", probe.Origin);
        }

        foreach (var extra in probe.ExtraOrigins)
        {
            request.Headers.TryAddWithoutValidation("Origin", extra);
        }

        var cookies = probe.Cookies.Select(static c => $"{CsrfOptions.CookieName}={c}")
            .Concat(probe.OtherCookies.Select(static c => $"{c.Key}={c.Value}")).ToList();
        if (cookies.Count > 0)
        {
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        }

        foreach (var token in probe.Tokens)
        {
            request.Headers.TryAddWithoutValidation(CsrfOptions.HeaderName, token);
        }

        if (probe.AcceptLanguage is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept-Language", probe.AcceptLanguage);
        }

        foreach (var (name, value) in probe.Headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        var server = await host.Services.GetRequiredService<FormReadRecorder>().WaitAsync(id);
        string? code = null, title = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            using var problem = JsonDocument.Parse(body);
            code = problem.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
            title = problem.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
        }

        return new Outcome(response.StatusCode, code, title, response.Content.Headers.ContentLanguage.SingleOrDefault(), server.FormRead, body, server.Endpoint);
    }

    /// <summary>
    /// The principal assertion (design §12 criterion 1): 403 <c>CSRF_INVALID</c>, the form never read, and no more than the
    /// transport ceiling consumed from a body that was at least 4 MiB.
    /// </summary>
    public static async Task AssertRejectedUnreadAsync(Outcome outcome, CountingBody? body, string because)
    {
        Assert.True(HttpStatusCode.Forbidden == outcome.Status && outcome.Code == "CSRF_INVALID",
            $"{because}: expected 403 CSRF_INVALID, got {(int)outcome.Status} {outcome.Code}");
        Assert.False(outcome.FormRead, $"{because}: the application read the form");
        if (body is not null)
        {
            var consumed = await body.ConsumedAsync();
            Assert.True(consumed <= Ceiling, $"{because}: {consumed} of {body.Length} bytes consumed (ceiling {Ceiling})");
        }
    }
}

/// <summary>
/// The negative control selected for this test run by <c>DOCRELAY_SEC_CSRF_01_CONTROL</c> (test-only; never read by
/// <c>src</c>). Unset: the shipped configuration. <c>fallback</c>: the old form-body token fallback restored (A1v removed).
/// <c>accept-tokens</c>: every antiforgery check succeeds (T10, T10b, T11 controls).
/// </summary>
internal static class FormBodyCsrfControl
{
    public const string Variable = "DOCRELAY_SEC_CSRF_01_CONTROL";

    public static string? Current => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } value ? value : null;

    public static bool RestoresFallback => Current == "fallback";

    public static void Apply(IServiceCollection services)
    {
        switch (Current)
        {
            case null:
                return;
            case "fallback":
                FormBodyCsrfKit.RemoveValidator(services);
                services.PostConfigure<AntiforgeryOptions>(static o => o.SuppressReadingTokenFromFormBody = false);
                return;
            case "accept-tokens":
                var original = services.Single(static d => d.ServiceType == typeof(IAntiforgery));
                services.Remove(original);
                var implementation = original.ImplementationType
                    ?? throw new InvalidOperationException("IAntiforgery is expected to be registered by type (AddAntiforgery).");
                services.AddSingleton<IAntiforgery>(sp => new AcceptingAntiforgery((IAntiforgery)ActivatorUtilities.CreateInstance(sp, implementation)));
                return;
            default:
                throw new InvalidOperationException($"Unknown {Variable} value '{Current}'.");
        }
    }

    private sealed class AcceptingAntiforgery(IAntiforgery inner) : IAntiforgery
    {
        public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => inner.GetAndStoreTokens(httpContext);

        public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => inner.GetTokens(httpContext);

        public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);

        public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;

        public void SetCookieTokenAndHeader(HttpContext httpContext) => inner.SetCookieTokenAndHeader(httpContext);
    }
}

/// <summary>What the server did with a probed request: whether its form was read, and the status it answered.</summary>
internal readonly record struct ServerSide(bool FormRead, int Status, string? Endpoint);

/// <summary>Records <see cref="ServerSide"/> for each probed request when the request has finished.</summary>
internal sealed class FormReadRecorder
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ServerSide>> _results = new(StringComparer.Ordinal);

    public void Record(string id, ServerSide result) => Slot(id).TrySetResult(result);

    public Task<ServerSide> WaitAsync(string id) => Slot(id).Task.WaitAsync(TimeSpan.FromSeconds(30), FormBodyCsrfKit.Ct);

    private TaskCompletionSource<ServerSide> Slot(string id) =>
        _results.GetOrAdd(id, static _ => new TaskCompletionSource<ServerSide>(TaskCreationOptions.RunContinuationsAsynchronously));
}

/// <summary>Registered before the test host's own filters, so it wraps the whole production pipeline.</summary>
internal sealed class FormReadStartupFilter(FormReadRecorder recorder) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            var id = context.Request.Headers[FormBodyCsrfKit.ProbeHeader].ToString();
            try
            {
                await nextMiddleware(context);
            }
            finally
            {
                if (id.Length > 0)
                {
                    recorder.Record(id, new ServerSide(context.Features.Get<IFormFeature>()?.Form is not null, context.Response.StatusCode,
                        context.GetEndpoint()?.DisplayName));
                }
            }
        });
        next(app);
    };
}

/// <summary>
/// A synthetic request body generated while it is sent, counting the bytes the server accepted. With <c>chunked</c> it
/// declares no length (chunked transfer). When the server stops consuming (the request ended, the pipe was disposed, the
/// connection closed), the sender stops and records how far it got; that is the measurement, not an error.
/// </summary>
internal sealed class CountingBody : HttpContent
{
    private readonly IReadOnlyList<(byte[] Unit, long Repeat)> _segments;
    private readonly bool _chunked;
    private readonly long? _declaredLength;
    private readonly TaskCompletionSource<long> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _written;

    public CountingBody(string mediaType, IReadOnlyList<(byte[] Unit, long Repeat)> segments, bool chunked = false, long? declaredLength = null)
    {
        _segments = segments;
        _chunked = chunked;
        _declaredLength = declaredLength;
        Length = segments.Sum(static s => s.Unit.LongLength * s.Repeat);
        Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
    }

    public long Length { get; }

    public long Written => Interlocked.Read(ref _written);

    /// <summary>Bytes consumed once the sender has finished (completed, or stopped because the server stopped reading).</summary>
    public Task<long> ConsumedAsync() => _done.Task.WaitAsync(TimeSpan.FromSeconds(30), FormBodyCsrfKit.Ct);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        var buffer = new byte[64 * 1024];
        var filled = 0;
        try
        {
            foreach (var (unit, repeat) in _segments)
            {
                for (long r = 0; r < repeat; r++)
                {
                    var offset = 0;
                    while (offset < unit.Length)
                    {
                        var n = Math.Min(buffer.Length - filled, unit.Length - offset);
                        unit.AsSpan(offset, n).CopyTo(buffer.AsSpan(filled));
                        filled += n;
                        offset += n;
                        if (filled == buffer.Length)
                        {
                            await stream.WriteAsync(buffer.AsMemory(0, filled));
                            await stream.FlushAsync();
                            Interlocked.Add(ref _written, filled);
                            filled = 0;
                        }
                    }
                }
            }

            if (filled > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, filled));
                await stream.FlushAsync();
                Interlocked.Add(ref _written, filled);
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or IOException or OperationCanceledException or InvalidOperationException
                                      or HttpRequestException)
        {
            // The server stopped consuming: the measurement ends here.
        }
        finally
        {
            _done.TrySetResult(Written);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _declaredLength ?? Length;
        return !_chunked;
    }

    // ---------- shapes ----------

    private static byte[] A(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Fill(char c, int count) => Enumerable.Repeat((byte)c, count).ToArray();

    /// <summary>1 000 pairs of 4 KiB (about 4 MiB), under every framework form limit, so a reading control reads it all.</summary>
    public static CountingBody UrlEncoded(bool chunked = false, int pairs = 1000, int valueLength = 4096, string? canary = null) =>
        new("application/x-www-form-urlencoded",
        [
            (A($"canary={canary ?? "none"}&"), 1),
            ([.. A("k="), .. Fill('v', valueLength), .. A("&")], pairs),
            (A("end=1"), 1),
        ], chunked);

    public const string Boundary = "sec-csrf-01-boundary";

    /// <summary>Multipart with one 4 MiB file part.</summary>
    public static CountingBody MultipartFile(bool chunked = false) =>
        new($"multipart/form-data; boundary={Boundary}",
        [
            (A($"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"synthetic.bin\"\r\nContent-Type: application/octet-stream\r\n\r\n"), 1),
            (Fill('a', 64 * 1024), 64),
            (A($"\r\n--{Boundary}--\r\n"), 1),
        ], chunked);

    /// <summary>Multipart with 1 000 small fields of 4 KiB each (under the value-count limit).</summary>
    public static CountingBody MultipartFields(bool chunked = false) =>
        new($"multipart/form-data; boundary={Boundary}",
        [
            ([.. A($"--{Boundary}\r\nContent-Disposition: form-data; name=\"f\"\r\n\r\n"), .. Fill('v', 4096), .. A("\r\n")], 1000),
            (A($"--{Boundary}--\r\n"), 1),
        ], chunked);

    /// <summary>A small JSON body (header-path and Origin cases).</summary>
    public static CountingBody Json(string json = "{}") => new("application/json", [(A(json), 1)]);
}
