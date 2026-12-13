using System.Net;
using System.Text.Json;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.IntegrationTests.Database;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Api.BodyLimit.BodyLimitKit;

namespace DocRelay.IntegrationTests.Api.BodyLimit;

/// <summary>
/// SEC-BOOTSTRAP-01 G1, the effective-limit guard (design §17.6, OD-B-10: T-B27 – T-B31 and the second non-vacuity check of
/// T-B22), on real Kestrel with a healthy disposable database. The pre-routing seams are test-only middleware that make the
/// server's size feature missing or read-only before routing; T-B30 uses a test-only module whose guarded routes carry a
/// later framework size metadata.
/// </summary>
public sealed class BodyLimitGuardTests(PostgresFixture fixture) : IAsyncLifetime
{
    private BodyLimitKestrelHost _host = null!;

    public async ValueTask InitializeAsync() =>
        _host = await BodyLimitKestrelHost.StartAsync(fixture, nameof(BodyLimitGuardTests), extraModules: [new BodyLimitProbeEndpoints()]);

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    public static TheoryData<string> Names() => RouteNames();

    private const string BodySentinel = "SENTINEL-G1-BODY";
    private const string HeaderSentinel = "SENTINEL-G1-HEADER";
    private const string QuerySentinel = "SENTINEL-G1-QUERY";

    private async Task<BodyLimitKestrelHost.Exchange> GuardedAsync(BodyLimitKestrelHost.Client client, BodyLimitKit.Route route, string seam, string? body = null,
        string? query = null, IReadOnlyDictionary<string, string>? headers = null) =>
        await client.SendAsync(route.Path + query, PiecesBody.Of(body ?? Legit(route)), seam: seam, headers: headers);

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B27_a_missing_size_feature_is_a_content_free_500_before_any_read(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;
        var mark = _host.Logs.Events.Count;
        var email = $"{BodySentinel.ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        var body = PadTo(Legit(route, email).Replace("synthetic", BodySentinel, StringComparison.Ordinal), 2_000);

        var exchange = await GuardedAsync(client, route, RemoveFeature, body, query: "?q=" + QuerySentinel,
            headers: new Dictionary<string, string> { ["X-Sentinel"] = HeaderSentinel });

        Report($"T-B27 {name}: {exchange}");
        Assert.Equal((HttpStatusCode.InternalServerError, "INTERNAL_ERROR"), (exchange.Client?.Status, exchange.Client?.Code));
        Assert.False(exchange.Server.FeaturePresent);
        Assert.Equal(0, exchange.Server.AppRead);
        Assert.Equal(dispatched, _host.Dispatched);
        (await _host.SideEffectsAsync()).AssertSameAs(before, $"T-B27 {name}");

        // Exactly one G1 Error event, carrying only the trusted route pattern; nothing else at Warning or above.
        var events = _host.Logs.Events.Skip(mark).ToList();
        var guard = Assert.Single(events, static e => e.EventId == GuardEventId);
        Assert.Equal(LogLevel.Error, guard.Level);
        Assert.Null(guard.Exception);
        Assert.Equal(["RoutePattern", "{OriginalFormat}"], guard.Fields.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(route.Path, guard.Fields["RoutePattern"]);
        Assert.Equal("DocRelay.BuildingBlocks.Endpoints.Http.RequestBodyLimitGuard", guard.Category);
        // The only other event at Warning or above is routing's own fail-open warning (event 9: the feature is missing).
        Assert.All(events.Where(static e => e.Level >= LogLevel.Warning && e.EventId != GuardEventId), static e =>
            Assert.Equal(("Microsoft.AspNetCore.Routing.EndpointRoutingMiddleware", 9), (e.Category, e.EventId)));
        foreach (var secret in new[] { BodySentinel, HeaderSentinel, QuerySentinel, email, client.Token, "198.19.", "?q=" })
        {
            Assert.All(events, e =>
            {
                Assert.DoesNotContain(secret, e.Message, StringComparison.OrdinalIgnoreCase);
                Assert.All(e.Fields.Values, v => Assert.DoesNotContain(secret, v, StringComparison.OrdinalIgnoreCase));
            });
            Assert.DoesNotContain(secret, exchange.Client!.Body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B28_a_read_only_feature_at_the_host_wide_limit_is_a_500(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;

        // The seam reads the leading space before routing: the feature is read-only at 30 000 000 and routing cannot lower it.
        var exchange = await GuardedAsync(client, route, ReadOneByte, " " + Legit(route));

        Report($"T-B28 {name}: {exchange}");
        Assert.Equal((HttpStatusCode.InternalServerError, "INTERNAL_ERROR"), (exchange.Client?.Status, exchange.Client?.Code));
        Assert.Equal(30_000_000, exchange.Server.EffectiveLimit);
        Assert.Equal(1, exchange.Server.AppRead); // the seam's byte only
        Assert.Equal(dispatched, _host.Dispatched);
        (await _host.SideEffectsAsync()).AssertSameAs(before, $"T-B28 {name}");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B29_a_read_only_feature_already_within_the_limit_passes(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;

        var passes = await GuardedAsync(client, route, LowerThenRead, " " + Legit(route));

        Report($"T-B29 {name} legitimate: {passes}");
        Assert.Equal((int)route.LegitStatus, passes.Server.Status);
        Assert.Equal(LoweredLimit, passes.Server.EffectiveLimit);
        Assert.Equal(dispatched + 1, _host.Dispatched);
        Assert.Equal(before.PermitsOf(route.Operation) + 1, (await _host.SideEffectsAsync()).PermitsOf(route.Operation));

        // The effective (lower) limit is enforced: 5 000 bytes exceed 4 096 (chunked, so the seam's own one-byte read is
        // within the limit and the server refuses the body while the binder reads it).
        var refused = await client.SendAsync(route.Path, PiecesBody.Of(" " + PadTo(Legit(route), 5_000), chunked: true), seam: LowerThenRead);
        Report($"T-B29 {name} 5 000 bytes: {refused}");
        Assert.Equal(413, refused.Server.Status);
    }

    public static TheoryData<string> LaterMetadata() => ["disabled", "larger"];

    [Theory] // T-B30 (a later null metadata disables the limit), T-B30b (a later larger one raises it)
    [MemberData(nameof(LaterMetadata))]
    public async Task T_B30_a_later_framework_metadata_that_weakens_the_limit_is_a_500(string variant)
    {
        using var client = await _host.ClientAsync();
        var probe = _host.Services.GetRequiredService<BodyLimitProbe>();
        var reached = probe.Reached;

        var weakened = await client.SendAsync($"/api/v1/probe/body-limit/{variant}", PiecesBody.Of("{\"value\":\"x\"}"));
        Report($"T-B30 {variant}: {weakened}");
        Assert.Equal((HttpStatusCode.InternalServerError, "INTERNAL_ERROR"), (weakened.Client?.Status, weakened.Client?.Code));
        Assert.Equal(reached, probe.Reached);
        Assert.Equal(0, weakened.Server.AppRead);

        // Control: the same probe with only the marker processes an in-limit body and refuses an oversized one.
        var guarded = await client.SendAsync("/api/v1/probe/body-limit/guarded", PiecesBody.Of("{\"value\":\"x\"}"));
        var over = await client.SendAsync("/api/v1/probe/body-limit/guarded", PiecesBody.Of(PadTo("{\"value\":\"x\"}", Limit + 1)));
        Report($"T-B30 control: {guarded}; oversized {over}");
        Assert.Equal((200, 413), (guarded.Server.Status, over.Server.Status));
        Assert.Equal(reached + 1, probe.Reached);
    }

    public static TheoryData<string, string> RoutesAndEarlierOutcomes()
    {
        var data = new TheoryData<string, string>();
        foreach (var route in Routes)
        {
            foreach (var earlier in new[] { "403", "429", "415" })
            {
                data.Add(route.Name, earlier);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RoutesAndEarlierOutcomes))]
    public async Task T_B31_the_guard_does_not_preempt_earlier_refusals(string name, string earlier)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        BodyLimitKestrelHost.Exchange exchange;
        switch (earlier)
        {
            case "403":
                exchange = await client.SendAsync(route.Path, PiecesBody.Of(Legit(route)), withToken: false, seam: RemoveFeature);
                break;
            case "429":
                var peer = NextPeer();
                for (var i = 0; i < BodyLimitKestrelHost.PermitLimit; i++)
                {
                    Assert.Equal(500, (await client.SendAsync(route.Path, PiecesBody.Of(Legit(route)), peer: peer, seam: RemoveFeature)).Server.Status);
                }

                exchange = await client.SendAsync(route.Path, PiecesBody.Of(Legit(route)), peer: peer, seam: RemoveFeature);
                break;
            case "415":
                exchange = await client.SendAsync(route.Path, PiecesBody.Of(Legit(route), mediaType: "text/plain"), seam: RemoveFeature);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(earlier));
        }

        Report($"T-B31 {name} {earlier}: {exchange}");
        Assert.Equal(int.Parse(earlier, System.Globalization.CultureInfo.InvariantCulture), exchange.Server.Status);
        Assert.False(exchange.Server.FeaturePresent);
    }

    [Fact] // T-B15 (Kestrel part): a route without the marker keeps the host-wide limit; the guard leaves it alone
    public async Task T_B15_a_route_without_the_marker_accepts_bodies_above_8_KiB()
    {
        using var client = await _host.ClientAsync();
        var probe = _host.Services.GetRequiredService<BodyLimitProbe>();
        var reached = probe.Reached;
        foreach (var size in new[] { 20_000L, 1_000_000L })
        {
            foreach (var chunked in new[] { false, true })
            {
                var exchange = await client.SendAsync("/api/v1/probe/body-limit/unguarded",
                    PiecesBody.Large("{\"value\":\"", size, "\"}", chunked: chunked));
                Report($"T-B15 unguarded {size} chunked={chunked}: {exchange}");
                Assert.Equal(200, exchange.Server.Status);
                Assert.Equal(30_000_000, exchange.Server.EffectiveLimit);
                Assert.True(exchange.Server.AppRead >= size, "the whole body was read");
            }
        }

        Assert.Equal(reached + 4, probe.Reached);
    }

    [Fact] // §17.9: the second non-vacuity check of T-B22 (its filter sees an Error event when one is written)
    public async Task T_B22_non_vacuity_the_same_filter_sees_the_guard_error()
    {
        using var client = await _host.ClientAsync();
        var mark = _host.Logs.Events.Count;

        var exchange = await client.SendAsync(Register.Path, PiecesBody.Of(Legit(Register)), seam: RemoveFeature);

        Assert.Equal(500, exchange.Server.Status);
        var events = BodyLimitLogs.WarningsAndErrors(_host.Logs, mark);
        Report($"T-B22 non-vacuity: {BodyLimitLogs.Describe(events)}");
        Assert.Contains(events, static e => e.EventId == GuardEventId && e.Level == LogLevel.Error);
    }
}

/// <summary>Counts how often a probe handler ran (the body was bound and the handler reached).</summary>
internal sealed class BodyLimitProbe
{
    private int _reached;

    public int Reached => Volatile.Read(ref _reached);

    public void Hit() => Interlocked.Increment(ref _reached);
}

/// <summary>A framework size metadata that is not the guard's marker (T-B30, NC3c).</summary>
internal sealed record FrameworkSizeLimit(long? MaxRequestBodySize) : IRequestSizeLimitMetadata;

/// <summary>
/// TEST-ONLY module (never in the production catalog): guarded probe routes, two of which carry a later framework size
/// metadata that disables (null) or raises the limit routing applies. CSRF-exempt and anonymous: they test G1 only.
/// </summary>
internal sealed class BodyLimitProbeEndpoints : IEndpointModule
{
    public string Name => "BodyLimitProbe";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var probe = api.MapGroup("/probe/body-limit").AllowAnonymous().DisableCsrf();
        static IResult Handle(JsonElement body, BodyLimitProbe counter)
        {
            counter.Hit();
            return TypedResults.Ok();
        }

        probe.MapPost("/guarded", Handle).WithRequestBodyLimit(Limit);
        probe.MapPost("/unguarded", Handle); // T-B15: a route without the marker keeps the host-wide limit
        probe.MapPost("/disabled", Handle).WithRequestBodyLimit(Limit).WithMetadata(new FrameworkSizeLimit(null));
        probe.MapPost("/larger", Handle).WithRequestBodyLimit(Limit).WithMetadata(new FrameworkSizeLimit(1_000_000));
    }
}
