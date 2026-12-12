using System.Net;
using System.Text;
using DocRelay.Api;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.IntegrationTests.Database;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static DocRelay.IntegrationTests.Api.Csrf.FormBodyCsrfKit;

namespace DocRelay.IntegrationTests.Api.Csrf;

/// <summary>
/// SEC-CSRF-01 (design §13) on the production pipeline and the production routes (TestServer): CSRF validation never reads or
/// parses a form body; the header is the only token transport; precedence, Origin, HTTPS, localization and the startup
/// invariant. Negative controls: <see cref="FormBodyCsrfControl"/>.
/// </summary>
public sealed class FormBodyCsrfTests : IAsyncLifetime
{
    private const string Register = "/api/v1/auth/register";
    private TestApiHost _host = null!;
    private readonly EventCapture _logs = new();

    public async ValueTask InitializeAsync() =>
        _host = await StartAsync(configure: b =>
        {
            b.Logging.AddProvider(_logs);
            b.Logging.AddFilter<EventCapture>(null, LogLevel.Trace);
            b.Logging.SetMinimumLevel(LogLevel.Trace);
        });

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _logs.Dispose();
    }

    public static TheoryData<string> Shapes() => ["T1 urlencoded", "T2a multipart file", "T2b multipart fields",
        "T3 chunked urlencoded", "T3 chunked multipart file", "T3 chunked multipart fields"];

    private static CountingBody Body(string shape) => shape switch
    {
        "T1 urlencoded" => CountingBody.UrlEncoded(),
        "T2a multipart file" => CountingBody.MultipartFile(),
        "T2b multipart fields" => CountingBody.MultipartFields(),
        "T3 chunked urlencoded" => CountingBody.UrlEncoded(chunked: true),
        "T3 chunked multipart file" => CountingBody.MultipartFile(chunked: true),
        "T3 chunked multipart fields" => CountingBody.MultipartFields(chunked: true),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    private static async Task<List<string>> CollectAsync(IEnumerable<(string Name, Func<Task> Check)> checks)
    {
        var failures = new List<string>();
        foreach (var (name, check) in checks)
        {
            try
            {
                await check();
            }
            catch (Exception e) when (e is Xunit.Sdk.XunitException)
            {
                failures.Add($"{name}: {e.Message}");
            }
        }

        return failures;
    }

    // ---------- T1–T3: every unsafe production endpoint, anonymous, no token ----------

    [Fact]
    public void T1_enumeration_finds_every_unsafe_production_endpoint()
    {
        var targets = UnsafeProductionTargets(_host.Services);
        Assert.True(targets.Count >= 10, $"only {targets.Count} unsafe production endpoints were enumerated");
        var templates = targets.Select(static t => t.Method + " " + System.Text.RegularExpressions.Regex.Replace(t.Path, "[0-9a-f-]{36}", "{id}")).ToHashSet();
        foreach (var expected in new[]
                 {
                     "POST /api/v1/auth/register", "POST /api/v1/auth/email/verify", "POST /api/v1/auth/email/resend",
                     "POST /api/v1/auth/session", "DELETE /api/v1/auth/session", "POST /api/v1/workspaces",
                     "POST /api/v1/workspaces/{id}/contacts", "PATCH /api/v1/workspaces/{id}/contacts/{id}",
                     "POST /api/v1/workspaces/{id}/contacts/{id}/archive", "POST /api/v1/workspaces/{id}/contacts/{id}/restore",
                     "POST /health/live", "DELETE /health/live",
                 })
        {
            Assert.Contains(expected, templates);
        }

        // Endpoints mapped outside any module are production endpoints too; they must match the owner-reviewed list.
        var hostLevel = ProductionEndpoints(_host.Services.GetRequiredService<EndpointDataSource>().Endpoints)
            .Where(static e => !e.Metadata.GetOrderedMetadata<ITagsMetadata>().SelectMany(static t => t.Tags).Any())
            .OfType<RouteEndpoint>().Select(static e => "/" + e.RoutePattern.RawText?.TrimStart('/')).ToHashSet();
        Assert.Equal(HostLevelEndpoints.Order(), hostLevel.Order());

        // Probe modules mapped by the test host are never selected (positive selection by production module tag).
        Assert.DoesNotContain(targets, static t => t.Path.Contains("/probe", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task T1_T3_no_production_endpoint_reads_an_anonymous_form_body(string shape)
    {
        var targets = UnsafeProductionTargets(_host.Services);
        var failures = await CollectAsync(targets.Select(target => ($"{shape} → {target}", (Func<Task>)(async () =>
        {
            var body = Body(shape);
            var outcome = await SendAsync(_host, new Probe { Method = target.Method, Path = target.Path, Content = body });
            await AssertRejectedUnreadAsync(outcome, body, $"{shape} {target}");
        }))));
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    // ---------- T4: unsafe methods on paths mapped for other methods (framework 405 endpoints), and /health/live ----------

    /// <summary>
    /// <c>POST /auth/csrf</c> and <c>PUT /workspaces</c> are routed to the framework 405 endpoint. <c>/health/live</c> is
    /// mapped for every method (<c>MapHealthChecks</c>), so an unsafe method reaches the health endpoint itself; either way
    /// the endpoint is not CSRF-exempt and the check runs first.
    /// </summary>
    [Theory]
    [InlineData("POST", "/api/v1/auth/csrf", "405")]
    [InlineData("PUT", "/api/v1/workspaces", "405")]
    [InlineData("POST", "/health/live", "health")]
    public async Task T4_unmapped_methods_and_the_health_endpoint_reject_without_reading(string method, string path, string kind)
    {
        foreach (var body in new[] { CountingBody.UrlEncoded(), CountingBody.MultipartFile(), CountingBody.UrlEncoded(chunked: true) })
        {
            var outcome = await SendAsync(_host, new Probe { Method = method, Path = path, Content = body });
            await AssertRejectedUnreadAsync(outcome, body, $"{method} {path}");
            Assert.NotNull(outcome.Endpoint);
            Assert.Equal(kind == "405", outcome.Endpoint.Contains("405", StringComparison.Ordinal));
        }
    }

    // ---------- T6, T6b: shapes that made the old form read fail ----------

    private static readonly string[] MalformedShapes = ["value over 4 MiB", "key over 2048", "over 1024 pairs", "multipart without boundary",
        "multipart boundary over 128"];

    public static TheoryData<string> Malformed() => [.. MalformedShapes];

    private static CountingBody MalformedBody(string shape) => shape switch
    {
        "value over 4 MiB" => new CountingBody("application/x-www-form-urlencoded", [(Encoding.ASCII.GetBytes("a="), 1), (Encoding.ASCII.GetBytes(new string('x', 8192)), 1024)]),
        "key over 2048" => new CountingBody("application/x-www-form-urlencoded", [(Encoding.ASCII.GetBytes(new string('k', 3000) + "=v"), 1)]),
        "over 1024 pairs" => new CountingBody("application/x-www-form-urlencoded", [(Encoding.ASCII.GetBytes("k=v&"), 1100)]),
        "multipart without boundary" => new CountingBody("multipart/form-data", [(Encoding.ASCII.GetBytes(new string('z', 4096)), 64)]),
        "multipart boundary over 128" => new CountingBody("multipart/form-data; boundary=" + new string('b', 200),
            [(Encoding.ASCII.GetBytes(new string('z', 4096)), 64)]),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task T6_form_limit_and_malformed_multipart_bodies_get_403_never_500(string shape)
    {
        foreach (var path in new[] { Register, $"/api/v1/workspaces/{Guid.NewGuid():D}/contacts" })
        {
            var body = MalformedBody(shape);
            var outcome = await SendAsync(_host, new Probe { Method = "POST", Path = path, Content = body });
            await AssertRejectedUnreadAsync(outcome, body.Length >= 1024 * 1024 ? body : null, $"{shape} → {path}");
        }

        Assert.DoesNotContain(_logs.Events, static e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task T6b_malformed_url_encoding_is_not_read()
    {
        // 1 000 pairs with invalid percent escapes (the framework decodes them leniently), about 4 MiB, under every limit.
        var pair = Encoding.ASCII.GetBytes("%zz=" + string.Concat(Enumerable.Repeat("%%G1%E0%A4", 410)) + "&");
        var body = new CountingBody("application/x-www-form-urlencoded", [(pair, 1000)]);
        var outcome = await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = body });
        await AssertRejectedUnreadAsync(outcome, body, "malformed encoding");
    }

    // ---------- T7: the form field is not a token transport ----------

    [Fact]
    public async Task T7_a_valid_token_in_the_form_field_without_the_header_is_rejected()
    {
        var (cookie, token) = await AnonymousTokensAsync(_host);
        var form = new StringContent($"__dr_csrf={Uri.EscapeDataString(token)}&email=t7%40example.test&locale=en", Encoding.ASCII, "application/x-www-form-urlencoded");
        var outcome = await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = form, Cookies = [cookie] });
        await AssertRejectedUnreadAsync(outcome, null, "form-field token only");
    }

    // ---------- T9: precedence 403 → 401/415 → endpoint ----------

    /// <summary>
    /// 403 before 401 on routes that require authentication. The JSON body and the route without body metadata matter: a form
    /// body on a JSON route is routed to the framework 415 endpoint, which has no authorization requirement and so cannot
    /// show the order by itself.
    /// </summary>
    [Theory]
    [InlineData("POST", "/api/v1/workspaces", "form")]
    [InlineData("POST", "/api/v1/workspaces", "json")]
    [InlineData("DELETE", "/api/v1/auth/session", "form")]
    [InlineData("POST", "/api/v1/workspaces/00000000-0000-7000-8000-000000000001/contacts", "json")]
    public async Task T9a0_without_a_token_csrf_answers_before_authorization(string method, string path, string media)
    {
        var body = media == "form" ? CountingBody.UrlEncoded() : CountingBody.Json();
        var outcome = await SendAsync(_host, new Probe { Method = method, Path = path, Content = body });
        await AssertRejectedUnreadAsync(outcome, media == "form" ? body : null, $"(a0) no token, {media} → {method} {path}");
    }

    [Fact]
    public async Task T9a_valid_anonymous_token_with_json_on_an_authenticated_route_is_401()
    {
        var (cookie, token) = await AnonymousTokensAsync(_host);
        var outcome = await SendAsync(_host, new Probe
            { Method = "POST", Path = "/api/v1/workspaces", Content = CountingBody.Json(), Cookies = [cookie], Tokens = [token] });
        Assert.Equal(HttpStatusCode.Unauthorized, outcome.Status);
    }

    /// <summary>
    /// Pre-existing precedence, recorded rather than changed: for a body media type the endpoint does not accept, routing's
    /// content-type policy selects the framework 415 endpoint, which carries no authorization requirement, so an anonymous
    /// caller with a valid token gets 415 before 401. A valid header token never made the token store read the form, so
    /// this is the same with and without SEC-CSRF-01 (the fallback control gives the same result).
    /// </summary>
    [Fact]
    public async Task T9a_valid_anonymous_token_with_a_form_on_an_authenticated_route_is_415_unread()
    {
        var (cookie, token) = await AnonymousTokensAsync(_host);
        var body = CountingBody.UrlEncoded();
        var outcome = await SendAsync(_host, new Probe
            { Method = "POST", Path = "/api/v1/workspaces", Content = body, Cookies = [cookie], Tokens = [token] });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, outcome.Status);
        Assert.False(outcome.FormRead);
        Assert.True(await body.ConsumedAsync() <= Ceiling);
    }

    [Fact]
    public async Task T9b_valid_header_with_a_form_on_register_is_415_unread()
    {
        var (cookie, token) = await AnonymousTokensAsync(_host);
        var body = CountingBody.UrlEncoded();
        var outcome = await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = body, Cookies = [cookie], Tokens = [token] });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, outcome.Status);
        Assert.False(outcome.FormRead);
        Assert.True(await body.ConsumedAsync() <= Ceiling);
    }

    // ---------- T10, T10b: invalid tokens and header/cookie shapes, with and without a form ----------

    [Fact]
    public async Task T10_forged_token_with_a_form_is_rejected_unread()
    {
        var (cookie, _) = await AnonymousTokensAsync(_host);
        var body = CountingBody.UrlEncoded();
        var outcome = await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = body, Cookies = [cookie], Tokens = ["forged-token"] });
        await AssertRejectedUnreadAsync(outcome, body, "forged token");
    }

    public static TheoryData<string, bool> HeaderShapes()
    {
        var data = new TheoryData<string, bool>();
        foreach (var shape in new[] { "two header tokens", "two cookies, no header", "two cookies, forged header", "empty header", "non-base64url header",
                     "16 KiB header token", "cookie token in the header", "request token in the cookie" })
        {
            data.Add(shape, true);
            data.Add(shape, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(HeaderShapes))]
    public async Task T10b_header_and_cookie_shapes_are_403_never_500(string shape, bool withForm)
    {
        var (cookie, token) = await AnonymousTokensAsync(_host);
        var (cookie2, token2) = await AnonymousTokensAsync(_host);
        var (cookies, tokens) = shape switch
        {
            "two header tokens" => ((string[])[cookie], (string[])[token, token2]),
            "two cookies, no header" => ([cookie2, cookie], []),
            "two cookies, forged header" => ([cookie2, cookie], ["forged-token"]),
            "empty header" => ([cookie], [""]),
            "non-base64url header" => ([cookie], ["!!not*base64url??"]),
            "16 KiB header token" => ([cookie], [new string('A', 16 * 1024)]), // TestServer has no header limit; K1 runs on Kestrel
            "cookie token in the header" => ([cookie], [cookie]),
            "request token in the cookie" => ([token], [token]),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var body = withForm ? CountingBody.UrlEncoded() : CountingBody.Json();
        var outcome = await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = body, Cookies = cookies, Tokens = tokens });
        await AssertRejectedUnreadAsync(outcome, withForm ? body : null, $"{shape}, {(withForm ? "form" : "JSON")}");
        Assert.DoesNotContain(_logs.Events, static e => e.Level >= LogLevel.Error);
    }

    // ---------- T11: Origin and HTTPS stay first ----------

    public static TheoryData<string, bool> OriginShapes()
    {
        var data = new TheoryData<string, bool>();
        foreach (var shape in new[] { "no Origin", "foreign Origin", "Origin list", "duplicate Origin", "null Origin", "plain HTTP" })
        {
            data.Add(shape, true);
            data.Add(shape, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OriginShapes))]
    public async Task T11_origin_and_https_failures_are_403_unread_even_with_a_valid_token(string shape, bool withForm)
    {
        var (cookie, token) = await AnonymousTokensAsync(_host);
        var body = withForm ? CountingBody.UrlEncoded() : CountingBody.Json();
        var probe = shape switch
        {
            "no Origin" => new Probe { Method = "POST", Path = Register, Content = body, Origin = null, Cookies = [cookie], Tokens = [token] },
            "foreign Origin" => new Probe { Method = "POST", Path = Register, Content = body, Origin = "https://evil.example", Cookies = [cookie], Tokens = [token] },
            "Origin list" => new Probe { Method = "POST", Path = Register, Content = body, Origin = TestApiHost.PortalOrigin + ", https://evil.example", Cookies = [cookie], Tokens = [token] },
            "duplicate Origin" => new Probe { Method = "POST", Path = Register, Content = body, ExtraOrigins = [TestApiHost.PortalOrigin], Cookies = [cookie], Tokens = [token] },
            "null Origin" => new Probe { Method = "POST", Path = Register, Content = body, Origin = "null", Cookies = [cookie], Tokens = [token] },
            "plain HTTP" => new Probe { Method = "POST", Path = Register, Content = body, Https = false, Cookies = [cookie], Tokens = [token] },
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var outcome = await SendAsync(_host, probe);
        await AssertRejectedUnreadAsync(outcome, withForm ? body : null, $"{shape}, {(withForm ? "form" : "JSON")}");
    }

    // ---------- T13: no token, cookie, body content or PII in logs or problem bodies ----------

    [Fact]
    public async Task T13_no_canary_token_or_cookie_reaches_logs_or_problem_bodies()
    {
        var canary = "seccsrf01canary" + Guid.NewGuid().ToString("N");
        var (cookie, token) = await AnonymousTokensAsync(_host);
        var outcomes = new List<Outcome>();
        foreach (var target in UnsafeProductionTargets(_host.Services))
        {
            outcomes.Add(await SendAsync(_host, new Probe { Method = target.Method, Path = target.Path, Content = CountingBody.UrlEncoded(canary: canary) }));
        }

        foreach (var shape in MalformedShapes)
        {
            outcomes.Add(await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = MalformedBody(shape), Cookies = [cookie] }));
        }

        var t7 = new StringContent($"__dr_csrf={Uri.EscapeDataString(token)}&canary={canary}", Encoding.ASCII, "application/x-www-form-urlencoded");
        outcomes.Add(await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = t7, Cookies = [cookie] }));

        // Every request really reached the CSRF rejection (not a 429 or 404 short cut), so the scan below covers it.
        Assert.All(outcomes, static o => Assert.Equal((HttpStatusCode.Forbidden, "CSRF_INVALID"), (o.Status, o.Code)));
        var bodies = outcomes.Select(static o => o.Body).ToList();

        // The capture really ran at Trace over the framework categories, so an absence proves something.
        Assert.Contains(_logs.Events, static e => e.Level == LogLevel.Trace || e.Level == LogLevel.Debug);
        Assert.Contains(_logs.Events, static e => e.Category.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal));
        var secrets = new Dictionary<string, string> { ["body canary"] = canary, ["token"] = token, ["cookie"] = cookie };
        Assert.Empty(Leaks(_logs, bodies, secrets)); // reports labels only, never the values

        // Positive control: a log statement that echoes the canary is detected by the same scan.
        using var control = new EventCapture();
        control.CreateLogger("control").LogWarning("echo {Value}", canary);
        Assert.Equal(["body canary"], Leaks(control, [], secrets));
    }

    private static List<string> Leaks(EventCapture logs, IEnumerable<string> bodies, IReadOnlyDictionary<string, string> secrets)
    {
        var texts = logs.Events.Select(static e => $"{e.Category} {e.Message} {e.Exception} {string.Join(' ', e.Fields.Values)}").Concat(bodies).ToList();
        return [.. secrets.Where(s => texts.Any(t => t.Contains(s.Value, StringComparison.Ordinal))).Select(static s => s.Key)];
    }

    // ---------- T14: localized problem details ----------

    [Theory]
    [InlineData("tr", "Oturumu yenileyin.")]
    [InlineData("en", "Refresh your session.")]
    public async Task T14_rejections_stay_localized(string language, string title)
    {
        var (cookie, token) = await AnonymousTokensAsync(_host);
        var t1 = await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = CountingBody.UrlEncoded(), AcceptLanguage = language });
        var form = new StringContent($"__dr_csrf={Uri.EscapeDataString(token)}", Encoding.ASCII, "application/x-www-form-urlencoded");
        var t7 = await SendAsync(_host, new Probe { Method = "POST", Path = Register, Content = form, Cookies = [cookie], AcceptLanguage = language });
        foreach (var outcome in new[] { t1, t7 })
        {
            Assert.Equal((HttpStatusCode.Forbidden, "CSRF_INVALID", title, language), (outcome.Status, outcome.Code, outcome.Title, outcome.ContentLanguage));
        }
    }

    // ---------- T15: the host refuses to start with the fallback enabled (A1v), on the effective value ----------

    [Fact]
    public async Task T15a_a_late_post_configure_enabling_the_fallback_stops_startup() =>
        await AssertStartupRefusedAsync(static s => s.PostConfigure<AntiforgeryOptions>(static o => o.SuppressReadingTokenFromFormBody = false));

    [Fact]
    public async Task T15b_a_late_configure_enabling_the_fallback_stops_startup() =>
        await AssertStartupRefusedAsync(static s => s.Configure<AntiforgeryOptions>(static o => o.SuppressReadingTokenFromFormBody = false));

    [Fact]
    public async Task T15c_an_early_configure_is_overridden_and_the_effective_value_is_checked()
    {
        var keys = Directory.CreateTempSubdirectory("docrelay-sec-csrf-01-").FullName;
        try
        {
            await using var host = await TestApiHost.StartAsync(settings: KeySettings(keys),
                configure: static b => b.Services.Configure<AntiforgeryOptions>(static o => o.SuppressReadingTokenFromFormBody = false));
            Assert.True(host.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.SuppressReadingTokenFromFormBody);
        }
        finally
        {
            Directory.Delete(keys, recursive: true);
        }
    }

    [Fact]
    public async Task T15_control_without_the_validator_the_same_host_starts_with_the_fallback()
    {
        var keys = Directory.CreateTempSubdirectory("docrelay-sec-csrf-01-").FullName;
        try
        {
            await using var host = await TestApiHost.StartAsync(settings: KeySettings(keys), afterComposition: static s =>
            {
                RemoveValidator(s);
                s.PostConfigure<AntiforgeryOptions>(static o => o.SuppressReadingTokenFromFormBody = false);
            });
            Assert.False(host.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.SuppressReadingTokenFromFormBody);
        }
        finally
        {
            Directory.Delete(keys, recursive: true);
        }
    }

    [Fact]
    public void T15_the_production_composition_registers_the_validator_exactly_once()
    {
        var builder = ProductionBuilder();
        var type = typeof(BuildingBlocks.Endpoints.ApiPipeline).Assembly.GetType(ValidatorTypeName, throwOnError: true)!; // throwOnError: never null
        Assert.Single(builder.Services, d => d.ServiceType == typeof(IValidateOptions<AntiforgeryOptions>) && d.ImplementationType == type);
    }

    /// <summary>
    /// The A1v mechanism itself: <c>ValidateOnStart</c> registers the antiforgery options with the host's startup validator,
    /// which rejects a late override before any pipeline is built (refusal does not depend on the antiforgery services
    /// being constructed). The shipped composition passes the same validator.
    /// </summary>
    [Fact]
    public async Task T15d_the_startup_validator_rejects_the_effective_fallback_before_the_pipeline_is_built()
    {
        var shipped = ProductionBuilder();
        await using (var app = shipped.Build())
        {
            app.Services.GetRequiredService<IStartupValidator>().Validate();
        }

        var overridden = ProductionBuilder();
        overridden.Services.PostConfigure<AntiforgeryOptions>(static o => o.SuppressReadingTokenFromFormBody = false);
        await using (var app = overridden.Build())
        {
            var failure = Assert.Throws<OptionsValidationException>(() => app.Services.GetRequiredService<IStartupValidator>().Validate());
            Assert.Equal(typeof(AntiforgeryOptions), failure.OptionsType);
            Assert.Contains(nameof(AntiforgeryOptions.SuppressReadingTokenFromFormBody), failure.Message, StringComparison.Ordinal);
        }
    }

    private static WebApplicationBuilder ProductionBuilder()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["ConnectionStrings:" + BuildingBlocks.Infrastructure.Persistence.PersistenceServiceCollectionExtensions.RuntimeConnectionStringName] =
            "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app;Timeout=1";
        ApiHost.ConfigureServices(builder);
        return builder;
    }

    private static Dictionary<string, string?> KeySettings(string keys) => new()
    {
        [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = keys,
        [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "true",
    };

    private static async Task AssertStartupRefusedAsync(Action<IServiceCollection> afterComposition)
    {
        var keys = Directory.CreateTempSubdirectory("docrelay-sec-csrf-01-").FullName;
        try
        {
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var host = await TestApiHost.StartAsync(settings: KeySettings(keys), afterComposition: afterComposition);
            });
            var validation = failure switch
            {
                OptionsValidationException direct => direct,
                AggregateException aggregate => aggregate.InnerExceptions.OfType<OptionsValidationException>().Single(),
                _ => throw new Xunit.Sdk.XunitException($"expected the host to refuse to start, got {failure?.GetType().Name ?? "a started host"}"),
            };
            Assert.Equal(typeof(AntiforgeryOptions), validation.OptionsType);
            Assert.Contains(nameof(AntiforgeryOptions.SuppressReadingTokenFromFormBody), validation.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(keys, recursive: true);
        }
    }

    // ---------- T16: no production endpoint uses framework form binding ----------

    /// <summary>Owner-reviewed allow-list of production endpoints that may carry form or antiforgery metadata. Empty.</summary>
    private static readonly HashSet<string> FormBindingAllowList = [];

    /// <summary>Owner-reviewed allow-list of production endpoints exempt from CSRF (webhooks). Empty.</summary>
    private static readonly HashSet<string> CsrfExemptAllowList = [];

    private static List<string> FormBindingViolations(IEnumerable<Endpoint> endpoints) =>
    [
        .. endpoints.SelectMany(static e =>
        {
            var name = e.DisplayName ?? "?";
            var found = new List<string>();
            if (e.Metadata.GetMetadata<IAntiforgeryMetadata>() is not null && !FormBindingAllowList.Contains(name))
            {
                found.Add($"{name}: antiforgery metadata");
            }

            if (e.Metadata.GetOrderedMetadata<IAcceptsMetadata>().SelectMany(static a => a.ContentTypes)
                    .Any(static t => t.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
                                     || t.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
                && !FormBindingAllowList.Contains(name))
            {
                found.Add($"{name}: accepts a form media type");
            }

            if (e.Metadata.GetMetadata<CsrfExemptMetadata>() is not null && !CsrfExemptAllowList.Contains(name))
            {
                found.Add($"{name}: CSRF exempt");
            }

            return found;
        }),
    ];

    [Fact]
    public void T16_no_production_endpoint_binds_forms_or_is_csrf_exempt()
    {
        var production = ProductionEndpoints(_host.Services.GetRequiredService<EndpointDataSource>().Endpoints).ToList();
        Assert.True(production.Count >= 14, $"only {production.Count} production endpoints scanned");
        Assert.Empty(FormBindingViolations(production));
    }

    [Fact]
    public async Task T16_control_test_only_form_binding_endpoints_are_each_detected()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddAntiforgery();
        await using var app = builder.Build();
        app.MapPost("/file", static (IFormFile file) => file.Length).WithDisplayName("file");
        app.MapPost("/collection", static (IFormCollection form) => form.Count).WithDisplayName("collection");
        app.MapPost("/from-form", static ([FromForm] string value) => value).WithDisplayName("from-form");
        app.MapPost("/file-disabled", static (IFormFile file) => file.Length).DisableAntiforgery().WithDisplayName("file-disabled");
        app.MapPost("/collection-disabled", static (IFormCollection form) => form.Count).DisableAntiforgery().WithDisplayName("collection-disabled");
        app.MapPost("/from-form-disabled", static ([FromForm] string value) => value).DisableAntiforgery().WithDisplayName("from-form-disabled");
        app.MapPost("/webhook", static () => Results.NoContent()).DisableCsrf().WithDisplayName("webhook");
        app.MapPost("/json", static (JsonProbeBody body) => body.Name).WithDisplayName("json");
        app.MapPost("/module-file", static (IFormFile file) => file.Length).WithTags("Contacts").WithDisplayName("module-file");
        app.MapPost("/probe-file", static (IFormFile file) => file.Length).WithTags("Probe").WithDisplayName("probe-file");
        // The same production selection as T1 and the production scan: host-level (untagged) and module-tagged endpoints.
        var endpoints = ProductionEndpoints(((IEndpointRouteBuilder)app).DataSources.SelectMany(static d => d.Endpoints)).ToList();
        Assert.DoesNotContain(endpoints, static e => e.DisplayName == "probe-file");

        var violations = FormBindingViolations(endpoints);
        foreach (var name in new[] { "file", "collection", "from-form", "file-disabled", "collection-disabled", "from-form-disabled", "webhook", "module-file" })
        {
            Assert.Contains(violations, v => v.StartsWith(name + ":", StringComparison.Ordinal));
        }

        Assert.DoesNotContain(violations, static v => v.StartsWith("json:", StringComparison.Ordinal));
    }

    public sealed record JsonProbeBody(string Name);

    // ---------- the oracle itself detects a read (a permanent check of the measurement) ----------

    [Fact]
    public async Task Oracle_detects_a_form_read_and_a_consumed_body()
    {
        var keys = Directory.CreateTempSubdirectory("docrelay-sec-csrf-01-").FullName;
        try
        {
            await using var reading = await TestApiHost.StartAsync(settings: KeySettings(keys), afterComposition: static s =>
            {
                s.AddSingleton<FormReadRecorder>();
                s.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, FormReadStartupFilter>();
                RemoveValidator(s);
                s.PostConfigure<AntiforgeryOptions>(static o => o.SuppressReadingTokenFromFormBody = false);
            });
            Assert.False(reading.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.SuppressReadingTokenFromFormBody);
            var body = CountingBody.UrlEncoded();
            var outcome = await SendAsync(reading, new Probe { Method = "POST", Path = Register, Content = body });
            Assert.Equal(HttpStatusCode.Forbidden, outcome.Status);
            Assert.True(outcome.FormRead, "the recorder missed a form read");
            Assert.Equal(body.Length, await body.ConsumedAsync());
        }
        finally
        {
            Directory.Delete(keys, recursive: true);
        }
    }
}
