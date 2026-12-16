using System.Diagnostics;
using System.Globalization;
using System.Net;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.IntegrationTests.Database;
using static DocRelay.IntegrationTests.Api.BodyLimit.BodyLimitKit;

namespace DocRelay.IntegrationTests.Api.BodyLimit;

/// <summary>
/// SEC-BOOTSTRAP-01 transport enforcement on real Kestrel (design §12: T-B1 – T-B13, T-B17, T-B19 – T-B24, T-B26), each
/// of the four routes independently, healthy disposable database. The server's outcome is the criterion; what the
/// uploading client received is reported beside it (OD-B-9) and asserted only where the server's answer must reach it.
/// </summary>
public sealed class BodyLimitKestrelTests(PostgresFixture fixture) : IAsyncLifetime
{
    private BodyLimitKestrelHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await BodyLimitKestrelHost.StartAsync(fixture, nameof(BodyLimitKestrelTests));

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    public static TheoryData<string> Names() => RouteNames();

    /// <summary>A refused request reached nothing: no dispatch, no row, no permit, no more than the limit read.</summary>
    private async Task AssertRefusedAsync(BodyLimitKestrelHost.Exchange exchange, SideEffects before, int dispatched, string because,
        params int[] statuses)
    {
        Report($"{because}: {exchange}");
        Assert.True(statuses.Contains(exchange.Server.Status), $"{because}: server answered {exchange.Server.Status}, expected {string.Join("/", statuses)}");
        Assert.True(exchange.Server.AppRead <= Limit, $"{because}: the application read {exchange.Server.AppRead} bytes (limit {Limit})");
        Assert.Equal(dispatched, _host.Dispatched);
        (await _host.SideEffectsAsync()).AssertSameAs(before, because);
    }

    private static PiecesBody Padded(Route route, long total, bool chunked = false) => PiecesBody.Of(PadTo(Legit(route), total), chunked);

    // ---------- T-B1 – T-B4: legitimate traffic and the exact boundary ----------

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B1_legitimate_requests_keep_their_outcome_and_consume_exactly_one_permit(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        foreach (var chunked in new[] { false, true })
        {
            var before = await _host.SideEffectsAsync();
            var dispatched = _host.Dispatched;
            var exchange = await client.SendAsync(route.Path, PiecesBody.Of(Legit(route), chunked));
            Report($"T-B1 {name} chunked={chunked}: {exchange}");
            Assert.Equal((int)route.LegitStatus, exchange.Server.Status);
            Assert.Equal(route.LegitStatus, exchange.Client?.Status);
            Assert.Equal(dispatched + 1, _host.Dispatched);
            Assert.Equal(before.PermitsOf(route.Operation) + 1, (await _host.SideEffectsAsync()).PermitsOf(route.Operation));
        }

        // O2 preserved: an in-limit body that binds but fails validation still consumes exactly one permit.
        var beforeInvalid = await _host.SideEffectsAsync();
        var invalid = await client.SendAsync(route.Path, PiecesBody.Of(Invalid(route)));
        Report($"T-B1 {name} invalid: {invalid}");
        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION_FAILED"), (invalid.Client?.Status, invalid.Client?.Code));
        Assert.Equal(beforeInvalid.PermitsOf(route.Operation) + 1, (await _host.SideEffectsAsync()).PermitsOf(route.Operation));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B2_the_worst_case_legitimate_body_is_processed(string name)
    {
        var route = ByName(name);
        var body = WorstCase(route);
        Assert.Equal(WorstCaseBytes(route), Utf8(body).LongLength);
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;

        var exchange = await client.SendAsync(route.Path, PiecesBody.Of(body));

        Report($"T-B2 {name} ({Utf8(body).Length} bytes): {exchange}");
        Assert.DoesNotContain(exchange.Server.Status, new[] { 413, 500 });
        Assert.Equal(dispatched + 1, _host.Dispatched); // validated and handled normally
        Assert.Equal(before.PermitsOf(route.Operation) + 1, (await _host.SideEffectsAsync()).PermitsOf(route.Operation));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B3_the_limit_itself_is_accepted_and_one_byte_more_is_413(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();

        var atLimit = await client.SendAsync(route.Path, Padded(route, Limit));
        Report($"T-B3 {name} {Limit}: {atLimit}");
        Assert.Equal((int)route.LegitStatus, atLimit.Server.Status);

        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;
        var over = await client.SendAsync(route.Path, Padded(route, Limit + 1));
        await AssertRefusedAsync(over, before, dispatched, $"T-B3 {name} {Limit + 1}", 413);
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "PAYLOAD_TOO_LARGE"), (over.Client?.Status, over.Client?.Code));
        Assert.Equal(0, over.Server.AppRead); // a declared length above the limit fails on the first read
        Assert.Equal(Limit, over.Server.EffectiveLimit);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B4_chunked_bodies_are_counted_with_their_framing(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();

        // The route's worst case in 1 and in 64 chunks fits (VerifyEmail's is the largest: 5 198 bytes + framing).
        foreach (var writes in new[] { 1, 64 })
        {
            var dispatched = _host.Dispatched;
            var exchange = await client.SendAsync(route.Path, PiecesBody.Split(WorstCase(route), writes));
            Report($"T-B4 {name} worst case in {writes} chunk(s): {exchange}");
            Assert.DoesNotContain(exchange.Server.Status, new[] { 413, 500 });
            Assert.Equal(dispatched + 1, _host.Dispatched);
        }

        // A chunked body whose payload alone exceeds the limit.
        var before = await _host.SideEffectsAsync();
        var refused = _host.Dispatched;
        await AssertRefusedAsync(await client.SendAsync(route.Path, Padded(route, 9_000, chunked: true)), before, refused,
            $"T-B4 {name} 9 000 bytes chunked", 413);

        // NC-TestServer discriminator (§17.6): 8 190 payload bytes in three chunks exceed the limit only because Kestrel counts
        // the framing; the TestServer shim counts decoded bytes and would accept this body.
        await AssertRefusedAsync(await client.SendAsync(route.Path, PiecesBody.Split(PadTo(Legit(route), 8_190), 3)), before, refused,
            $"T-B4 {name} 8 190 bytes in three chunks", 413);
    }

    // ---------- T-B5 – T-B9: oversized bodies ----------

    public static TheoryData<string, string> RoutesAndSizes()
    {
        var data = new TheoryData<string, string>();
        foreach (var route in Routes)
        {
            foreach (var size in new[] { "29 MB declared", "40 MB declared", "29 MB chunked", "31 MB declared 16 KB sent" })
            {
                data.Add(route.Name, size);
            }
        }

        return data;
    }

    [Theory] // T-B5 (declared), T-B6 (chunked), T-B7 (declared larger than sent), T-B9 (no side effect)
    [MemberData(nameof(RoutesAndSizes))]
    public async Task T_B5_T_B7_oversized_bodies_are_refused_within_the_limit(string name, string size)
    {
        var route = ByName(name);
        var body = size switch
        {
            "29 MB declared" => PiecesBody.Large(Opening(route), 29_000_000, "@example.test\",\"locale\":\"en\"}"),
            "40 MB declared" => PiecesBody.Large(Opening(route), 40_000_000, "@example.test\",\"locale\":\"en\"}"),
            "29 MB chunked" => PiecesBody.Large(Opening(route), 29_000_000, "@example.test\",\"locale\":\"en\"}", chunked: true),
            // The client keeps the connection open after 16 KB (it does not abort): the server's answer is observable.
            "31 MB declared 16 KB sent" => StallAfterFirst(PiecesBody.Large(Opening(route), 16_000, "", declared: 31_000_000)),
            _ => throw new ArgumentOutOfRangeException(nameof(size)),
        };
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;
        var clock = Stopwatch.StartNew();

        var exchange = await client.SendAsync(route.Path, body);

        Report($"T-B5/6/7 {name} {size}: {exchange}; client wrote {await body.ConsumedAsync()} of {body.Length}; {clock.ElapsedMilliseconds} ms");
        await AssertRefusedAsync(exchange, before, dispatched, $"T-B5/6/7 {name} {size}", 413);
    }

    public static TheoryData<string, string, bool, bool> Shapes()
    {
        var data = new TheoryData<string, string, bool, bool>();
        foreach (var route in Routes)
        {
            foreach (var shape in new[] { "malformed", "unknown member", "duplicate member", "whitespace" })
            {
                foreach (var above in new[] { false, true })
                {
                    foreach (var chunked in new[] { false, true })
                    {
                        data.Add(route.Name, shape, above, chunked);
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task T_B8_body_shapes_below_and_above_the_limit(string name, string shape, bool above, bool chunked)
    {
        var route = ByName(name);
        var size = above ? 20_000 : 4_000;
        var legit = Legit(route);
        var firstMember = legit[1..legit.IndexOf(':', StringComparison.Ordinal)]; // e.g. "email" with its quotes
        var text = shape switch
        {
            "malformed" => "{\"email\":" + new string('a', size - 9),
            "unknown member" => PadTo("{\"zzz\":\"" + new string('a', 16) + "\"," + legit[1..], size),
            "duplicate member" => PadTo("{" + firstMember + ":\"dup\"," + legit[1..], size),
            "whitespace" => PadTo(legit, size),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;

        var exchange = await client.SendAsync(route.Path, PiecesBody.Of(text, chunked));

        var label = $"T-B8 {name} {shape} {(above ? "above" : "below")} {(chunked ? "chunked" : "Content-Length")}";
        if (!above)
        {
            Report($"{label}: {exchange}");
            // Today's outcome: binding refuses malformed JSON and unknown members; a duplicate member binds (last wins, O1).
            var expected = shape is "malformed" or "unknown member" ? 400 : (int)route.LegitStatus;
            Assert.Equal(expected, exchange.Server.Status);
            return;
        }

        // Above: never a permit, never a 500, never more than the limit read; with Content-Length always 413; chunked bodies
        // that are already malformed in the bytes read before the limit may get the binder's 400 (§8.1).
        await AssertRefusedAsync(exchange, before, dispatched, label, chunked ? [413, 400] : [413]);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B9_oversized_requests_reach_no_quota_handler_or_credential_check(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;

        foreach (var body in new[]
                 {
                     Padded(route, Limit + 1), Padded(route, 20_000, chunked: true), Padded(route, 100_000),
                     PiecesBody.Large(Opening(route), 2_000_000, "@example.test\"}", chunked: true),
                 })
        {
            Report($"T-B9 {name}: {await client.SendAsync(route.Path, body)}");
        }

        (await _host.SideEffectsAsync()).AssertSameAs(before, $"T-B9 {name}");
        Assert.Equal(dispatched, _host.Dispatched); // no validation, use case or credential check ran
    }

    // ---------- T-B10 – T-B12: precedence (the body is never read) ----------

    public static TheoryData<string, string> RoutesAndRefusals()
    {
        var data = new TheoryData<string, string>();
        foreach (var route in Routes)
        {
            foreach (var refusal in new[] { "no token", "forged token", "bad Origin", "plain HTTP" })
            {
                data.Add(route.Name, refusal);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RoutesAndRefusals))]
    public async Task T_B10_csrf_origin_and_https_refusals_come_first_and_read_nothing(string name, string refusal)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;
        var body = PiecesBody.Large(Opening(route), 1_000_000, "@example.test\"}");

        var exchange = refusal switch
        {
            "no token" => await client.SendAsync(route.Path, body, withToken: false),
            "forged token" => await client.SendAsync(route.Path, body, withToken: false,
                headers: new Dictionary<string, string> { ["X-CSRF-Token"] = "forged-" + Guid.NewGuid().ToString("N") }),
            "bad Origin" => await client.SendAsync(route.Path, body, origin: "https://attacker.example"),
            "plain HTTP" => await client.SendAsync(route.Path, body, https: false),
            _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
        };

        await AssertRefusedAsync(exchange, before, dispatched, $"T-B10 {name} {refusal}", 403);
        Assert.Equal(0, exchange.Server.AppRead);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B11_a_non_json_media_type_is_415_and_reads_nothing(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;

        var exchange = await client.SendAsync(route.Path, PiecesBody.Large(Opening(route), 1_000_000, "\"}", mediaType: "text/plain"));

        await AssertRefusedAsync(exchange, before, dispatched, $"T-B11 {name}", 415);
        Assert.Equal(0, exchange.Server.AppRead);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B12_the_per_replica_rate_limit_comes_first_and_reads_nothing(string name)
    {
        var route = ByName(name);
        var peer = NextPeer();
        using var client = await _host.ClientAsync();
        for (var i = 0; i < BodyLimitKestrelHost.PermitLimit; i++)
        {
            Assert.Equal((int)route.LegitStatus, (await client.SendAsync(route.Path, PiecesBody.Of(Legit(route)), peer: peer)).Server.Status);
        }

        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;
        var exchange = await client.SendAsync(route.Path, PiecesBody.Large(Opening(route), 1_000_000, "@example.test\"}"), peer: peer);

        await AssertRefusedAsync(exchange, before, dispatched, $"T-B12 {name}", 429);
        Assert.Equal(0, exchange.Server.AppRead);
    }

    // ---------- T-B13: the 413 contract ----------

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B13_the_413_is_a_stable_localized_problem(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var titles = new List<string?>();
        foreach (var (language, culture) in new[] { ((string?)null, "en"), ("tr-TR,tr;q=0.9", "tr"), ("en-US", "en") })
        {
            var exchange = await client.SendAsync(route.Path, Padded(route, Limit + 1), acceptLanguage: language);
            var problem = exchange.Client ?? throw new InvalidOperationException($"T-B13 {name}: no response ({exchange.TransportError})");
            Report($"T-B13 {name} {language ?? "(none)"}: {exchange}; title '{problem.Title}'");
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, problem.Status);
            Assert.Equal("PAYLOAD_TOO_LARGE", problem.Code);
            Assert.Equal("application/problem+json", problem.ContentType);
            Assert.Equal("urn:docrelay:problem:payload-too-large", problem.Type);
            Assert.Equal(culture, problem.ContentLanguage);
            Assert.Equal("no-store", problem.CacheControl);
            Assert.Equal(ProblemTexts.Title("PAYLOAD_TOO_LARGE", CultureInfo.GetCultureInfo(culture)), problem.Title);
            Assert.False(string.IsNullOrWhiteSpace(problem.Title));
            titles.Add(problem.Title);
        }

        Assert.NotEqual(titles[0], titles[1]); // TR and EN differ
    }

    // ---------- T-B17, T-B19: clients that stop or stall ----------

    public static TheoryData<string, string> RoutesAndAborts()
    {
        var data = new TheoryData<string, string>();
        foreach (var route in Routes)
        {
            foreach (var abort in new[] { "5 MB declared, cancelled", "5 MB chunked, cancelled", "in-limit chunked, cancelled" })
            {
                data.Add(route.Name, abort);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RoutesAndAborts))]
    public async Task T_B17_cancellation_and_disconnect_never_reach_the_quota_or_the_handler(string name, string abort)
    {
        var route = ByName(name);
        using var cancel = new CancellationTokenSource();
        var legit = PadTo(Legit(route), 6_000);
        var body = abort switch
        {
            "5 MB declared, cancelled" => PiecesBody.Large(Opening(route), 5_000_000, "@example.test\"}"),
            "5 MB chunked, cancelled" => PiecesBody.Large(Opening(route), 5_000_000, "@example.test\"}", chunked: true),
            "in-limit chunked, cancelled" => new PiecesBody([(Utf8(legit[..3_000]), 1), (Utf8(legit[3_000..]), 1)], chunked: true),
            _ => throw new ArgumentOutOfRangeException(nameof(abort)),
        };
        body = WithCancel(body, cancel);
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;

        var exchange = await client.SendAsync(route.Path, body, abort: cancel);

        Report($"T-B17 {name} {abort}: {exchange}");
        Assert.NotEqual(500, exchange.Server.Status);
        Assert.True(exchange.Server.AppRead <= Limit, $"T-B17: the application read {exchange.Server.AppRead} bytes");
        Assert.Equal(dispatched, _host.Dispatched);
        (await _host.SideEffectsAsync()).AssertSameAs(before, $"T-B17 {name} {abort}");
    }

    private static PiecesBody StallAfterFirst(PiecesBody body) =>
        new([(body.Pieces.SelectMany(static p => Enumerable.Repeat(p.Unit, (int)p.Repeat)).SelectMany(static u => u).ToArray(), 1)], body.Chunked, body.Declared)
        {
            StallAfterFirst = TimeSpan.FromSeconds(10),
        };

    private static PiecesBody WithCancel(PiecesBody body, CancellationTokenSource cancel) =>
        new(body.Pieces, body.Chunked, body.Declared) { CancelAfterFirst = cancel };

    [Fact] // characterization (O6, OD-B-4 deferred): only "no 500, no permit" is asserted
    public async Task T_B19_a_stalled_body_is_timed_out_by_the_server_without_a_permit()
    {
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;
        var started = Stopwatch.GetTimestamp();
        var stalled = new PiecesBody([(Utf8("{\"email\":\""), 1), (Utf8("x@example.test\",\"locale\":\"en\"}"), 1)]) { StallAfterFirst = TimeSpan.FromSeconds(20) };

        var exchange = await client.SendAsync(Register.Path, stalled);

        var serverSeconds = Stopwatch.GetElapsedTime(started, exchange.Server.FinishedAt).TotalSeconds;
        Report($"T-B19 stall: {exchange}; server outcome after {serverSeconds:F1} s");
        Assert.NotEqual(500, exchange.Server.Status);
        Assert.Equal(dispatched, _host.Dispatched);
        (await _host.SideEffectsAsync()).AssertSameAs(before, "T-B19 stall");

        var control = await client.SendAsync(Register.Path, PiecesBody.Of(Legit(Register)));
        var after = await _host.SideEffectsAsync();
        Report($"T-B19 control: {control}; {after}");
        Assert.Equal(200, control.Server.Status);
        Assert.Equal((before.Users + 1, before.PermitsOf("register") + 1), (after.Users, after.PermitsOf("register")));
    }

    // ---------- T-B20, T-B21: the shared quota is never consulted for an oversized body ----------

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B20_an_exhausted_shared_quota_does_not_preempt_the_413(string name)
    {
        var route = ByName(name);
        var peer = NextPeer();
        // A second replica (TestServer with the feature shim) on the same database and key exhausts the peer's shared quota.
        await using (var replica = await TestApiHost.StartAsync(settings: ReplicaSettings()))
        {
            using var other = replica.CreateClient();
            var (cookie, token) = await Csrf.FormBodyCsrfKit.AnonymousTokensAsync(replica);
            for (var i = 0; i < BodyLimitKestrelHost.PermitLimit; i++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, route.Path) { Content = PiecesBody.Of(Legit(route)) };
                request.Headers.Add(TestApiHost.PeerAddressHeader, peer);
                request.Headers.Add("Origin", TestApiHost.PortalOrigin);
                request.Headers.Add("Cookie", $"{BuildingBlocks.Endpoints.Security.CsrfOptions.CookieName}={cookie}");
                request.Headers.Add(BuildingBlocks.Endpoints.Security.CsrfOptions.HeaderName, token);
                using var response = await other.SendAsync(request, Ct);
                Assert.Equal(route.LegitStatus, response.StatusCode);
            }
        }

        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        Assert.Equal(BodyLimitKestrelHost.PermitLimit, before.PermitsOf(route.Operation));
        var dispatched = _host.Dispatched;

        var oversized = await client.SendAsync(route.Path, Padded(route, 20_000), peer: peer);
        await AssertRefusedAsync(oversized, before, dispatched, $"T-B20 {name} 20 KB", 413);

        // Control: the quota is indeed exhausted for this peer (an in-limit body gets the shared quota's 429).
        var control = await client.SendAsync(route.Path, PiecesBody.Of(Legit(route)), peer: peer);
        Report($"T-B20 {name} control: {control}");
        Assert.Equal((HttpStatusCode.TooManyRequests, "RATE_LIMITED"), (control.Client?.Status, control.Client?.Code));
    }

    private Dictionary<string, string?> ReplicaSettings()
    {
        var settings = new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = _host.Db.ControlConnectionString,
            ["Identity:RateLimits:GetBusinessCsrf:PermitLimit"] = "1000",
            [Identity.IdentityHarness.TermsVersionSetting] = Identity.IdentityHarness.TermsVersion,
            [Identity.IdentityHarness.MarketingVersionSetting] = Identity.IdentityHarness.MarketingVersion,
            [$"{DocRelay.Identity.Infrastructure.Verification.VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1",
            [$"{DocRelay.Identity.Infrastructure.Verification.VerificationTokenKeyOptions.SectionName}:Keys:1"] = _host.TokenKey,
            [$"{DocRelay.Identity.Infrastructure.Outbound.OutboundProtectionOptions.SectionName}:KeyDirectory"] = Directory.CreateTempSubdirectory("docrelay-secboot-replica-").FullName,
        };
        foreach (var operation in new[] { "Register", "VerifyEmail", "ResendVerification", "SignIn" })
        {
            settings[$"Identity:RateLimits:{operation}:PermitLimit"] = BodyLimitKestrelHost.PermitLimit.ToString(CultureInfo.InvariantCulture);
        }

        return settings;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B21_a_failing_quota_store_is_never_reached_by_an_oversized_body(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        await Identity.Admin.ExecAsync(_host.Db, "REVOKE INSERT ON identity.request_quotas FROM docrelay_control");
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;
        var mark = _host.Logs.Events.Count;

        var oversized = await client.SendAsync(route.Path, Padded(route, 20_000));

        await AssertRefusedAsync(oversized, before, dispatched, $"T-B21 {name} 20 KB", 413);
        var events = BodyLimitLogs.WarningsAndErrors(_host.Logs, mark);
        Assert.True(events.Count == 0, $"T-B21 {name}: {BodyLimitLogs.Describe(events)}");

        // Control: the fault is active (an in-limit body reaches the store and fails with 500 and an Error event).
        var control = await client.SendAsync(route.Path, PiecesBody.Of(Legit(route)));
        Report($"T-B21 {name} control: {control}");
        Assert.Equal((HttpStatusCode.InternalServerError, "INTERNAL_ERROR"), (control.Client?.Status, control.Client?.Code));
        Assert.Contains(_host.Logs.Events.Skip(mark), static e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error);
    }

    // ---------- T-B22 – T-B24, T-B26: logging, connections, concurrency, Expect ----------

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B22_a_413_writes_no_warning_or_error_at_the_shipped_levels(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var mark = _host.Logs.Events.Count;

        var declared = await client.SendAsync(route.Path, Padded(route, Limit + 1));
        var chunked = await client.SendAsync(route.Path, Padded(route, 9_000, chunked: true));

        Report($"T-B22 {name}: Content-Length {declared}; chunked {chunked}");
        Assert.Equal((413, 413), (declared.Server.Status, chunked.Server.Status));
        var events = BodyLimitLogs.WarningsAndErrors(_host.Logs, mark);
        Assert.True(events.Count == 0, $"T-B22 {name}: {BodyLimitLogs.Describe(events)}");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B23_an_unread_oversized_body_closes_the_connection_instead_of_draining(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();

        // Control: a small unread body is drained and the connection is reused.
        var small1 = await client.SendAsync(route.Path, PiecesBody.Of(Legit(route)), withToken: false);
        var small2 = await client.SendAsync(route.Path, PiecesBody.Of(Legit(route)), withToken: false);
        Report($"T-B23 {name} small: {small1.Server.ConnectionId} then {small2.Server.ConnectionId}");
        Assert.Equal((403, 403), (small1.Server.Status, small2.Server.Status));
        Assert.Equal(small1.Server.ConnectionId, small2.Server.ConnectionId);

        var large = await client.SendAsync(route.Path, PiecesBody.Large(Opening(route), 1_000_000, "@example.test\"}"), withToken: false);
        Assert.Equal(403, large.Server.Status);
        Assert.Equal(0, large.Server.AppRead);

        // The server closes the oversized request's connection instead of draining it: the close is observed (bounded wait)
        // and attributed to the server, which ended the connection before it saw any end (FIN or reset) from the client. The
        // first client stays undisposed until the end of the test, so its disposal cannot cause the close.
        var closedByServer = await _host.Recorder.ClosedWithinAsync(large.Server.ConnectionId, TimeSpan.FromSeconds(30));
        Assert.True(closedByServer is not null,
            $"T-B23 {name}: the server did not close the oversized request's connection {large.Server.ConnectionId} within 30 s");
        Assert.True(closedByServer == true,
            $"T-B23 {name}: the oversized request's connection {large.Server.ConnectionId} was ended by the client, not closed by the server");

        // The server then still serves: a follow-up request through a fresh, independent client (its own connection pool).
        // This verifies the server's close and its subsequent availability. It deliberately does not test when the first
        // client's pool evicts the closed connection: the 403 carries no "Connection: close", so that client can reuse the
        // connection before it has seen the close and lose the request (TEST-STABILITY-01; T02-T01 evidence §20.6).
        using var fresh = await _host.ClientAsync();
        var next = await fresh.SendAsync(route.Path, PiecesBody.Of(Legit(route)), withToken: false);
        Report($"T-B23 {name} 1 MB: {large}; connection {large.Server.ConnectionId} closed by the server, next request on {next.Server.ConnectionId}");
        Assert.Equal(403, next.Server.Status);
        Assert.NotEqual(large.Server.ConnectionId, next.Server.ConnectionId);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task T_B24_concurrent_oversized_bodies_are_each_bounded(string name)
    {
        const int Clients = 8;
        var route = ByName(name);
        var clients = new List<BodyLimitKestrelHost.Client>();
        for (var i = 0; i < Clients; i++)
        {
            clients.Add(await _host.ClientAsync());
        }

        try
        {
            var before = await _host.SideEffectsAsync();
            var dispatched = _host.Dispatched;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bodies = Enumerable.Range(0, Clients).Select(_ =>
            {
                var b = PiecesBody.Large(Opening(route), 1_000_000, "@example.test\"}", chunked: true);
                return new PiecesBody(b.Pieces, b.Chunked, b.Declared)
                {
                    FirstWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Release = release.Task,
                };
            }).ToList();

            var sends = clients.Zip(bodies).Select(p => p.First.SendAsync(route.Path, p.Second)).ToList();
            await Task.WhenAll(bodies.Select(static b => b.FirstWritten!.Task)).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            release.SetResult();
            var exchanges = await Task.WhenAll(sends);

            Report($"T-B24 {name}: {string.Join(" | ", exchanges.Select(static e => e.ToString()))}");
            Assert.All(exchanges, static e => Assert.Equal(413, e.Server.Status));
            Assert.True(exchanges.Sum(static e => e.Server.AppRead) <= Clients * Limit, "T-B24: total application read above the bound");
            Assert.Equal(dispatched, _host.Dispatched);
            (await _host.SideEffectsAsync()).AssertSameAs(before, $"T-B24 {name}");
        }
        finally
        {
            clients.ForEach(static c => c.Dispose());
        }
    }

    // ---------- security review RR-A – RR-C: raw HTTP/1.1 characterizations ----------

    /// <summary>
    /// One raw HTTP/1.1 request over its own TCP connection: <paramref name="head"/> (request line and headers, without the
    /// blank line), then <paramref name="body"/> written while the server may already be answering. Returns the server's
    /// recorded outcome and the status line the client read, if any.
    /// </summary>
    private async Task<(BodyServerSide Server, string? StatusLine)> RawAsync(BodyLimitKestrelHost.Client client, string head, Func<Stream, Task> body)
    {
        var id = Guid.NewGuid().ToString("N");
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(_host.BaseAddress.Host, _host.BaseAddress.Port, Ct);
        await using var stream = tcp.GetStream();
        var headers = $"{head}\r\nHost: 127.0.0.1\r\nOrigin: {TestApiHost.PortalOrigin}\r\nX-Forwarded-Proto: https\r\nX-Forwarded-For: {NextPeer()}\r\n" +
                      $"Cookie: {client.Cookie}\r\n{BuildingBlocks.Endpoints.Security.CsrfOptions.HeaderName}: {client.Token}\r\n{ProbeHeader}: {id}\r\n\r\n";
        await stream.WriteAsync(Utf8(headers), Ct);
        try
        {
            await body(stream);
        }
        catch (IOException)
        {
            // the server closed the connection while the body was still being sent
        }

        string? statusLine = null;
        try
        {
            using var reader = new StreamReader(stream, leaveOpen: true);
            statusLine = await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        catch (Exception e) when (e is IOException or TimeoutException)
        {
        }

        return (await _host.Recorder.WaitAsync(id), statusLine);
    }

    [Fact] // RR-A: chunk trailers are not counted toward the limit (framework source, §17.4); the header limits bound them
    public async Task RR_A_chunk_trailers_are_bounded_by_the_header_limits_not_by_the_body_limit()
    {
        using var client = await _host.ClientAsync();
        foreach (var fields in new[] { 10, 50, 80 })
        {
            var before = await _host.SideEffectsAsync();
            var json = Utf8(PadTo(Legit(Register), 7_000));
            var trailer = string.Concat(Enumerable.Range(0, fields).Select(i => $"X-Trailer-{i}: {new string('t', 500)}\r\n"));
            var (server, status) = await RawAsync(client, $"POST {Register.Path} HTTP/1.1\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked",
                async s =>
                {
                    await s.WriteAsync(Utf8($"{json.Length:x}\r\n"), Ct);
                    await s.WriteAsync(json, Ct);
                    await s.WriteAsync(Utf8("\r\n0\r\n" + trailer + "\r\n"), Ct);
                });
            var after = await _host.SideEffectsAsync();
            Report($"RR-A {fields} trailer fields of 500 bytes ({trailer.Length} bytes): server {server.Status}, read {server.AppRead}; client '{status}'; " +
                   $"permits {before.PermitsOf("register")} -> {after.PermitsOf("register")}");
            Assert.NotEqual(500, server.Status);
            Assert.True(server.AppRead <= Limit, $"the application read {server.AppRead} bytes");
            if (fields == 80)
            {
                // About 41 KB of trailers exceed Kestrel's request-header limits: refused, nothing reached.
                Assert.Equal(400, server.Status);
                Assert.Equal(before.PermitsOf("register"), after.PermitsOf("register"));
            }
        }
    }

    [Fact] // RR-B: an upgradable request exposes no body until it is upgraded; nothing is read, nothing is reached
    public async Task RR_B_an_upgrade_request_reads_no_body_and_reaches_nothing()
    {
        using var client = await _host.ClientAsync();
        var before = await _host.SideEffectsAsync();
        var dispatched = _host.Dispatched;

        var (server, status) = await RawAsync(client, $"POST {Register.Path} HTTP/1.1\r\nContent-Type: application/json\r\nConnection: Upgrade\r\nUpgrade: x-test",
            async s =>
            {
                await s.WriteAsync(Utf8("{\"email\":\""), Ct);
                var filler = Enumerable.Repeat((byte)'a', 64 * 1024).ToArray();
                for (var i = 0; i < 16; i++)
                {
                    await s.WriteAsync(filler, Ct);
                }
            });

        Report($"RR-B upgrade with 1 MB: server {server.Status}, read {server.AppRead}, effective limit {server.EffectiveLimit}; client '{status}'");
        Assert.NotEqual(500, server.Status);
        Assert.True(server.AppRead <= Limit, $"the application read {server.AppRead} bytes");
        Assert.Equal(dispatched, _host.Dispatched);
        (await _host.SideEffectsAsync()).AssertSameAs(before, "RR-B");
    }

    [Fact] // RR-C (characterization, pre-existing O7 residual): a 415 keeps the host-wide limit, so Kestrel may drain the unread body
    public async Task RR_C_a_415_reads_nothing_and_its_unread_body_is_drained_within_the_host_wide_limit()
    {
        using var client = await _host.ClientAsync();
        var first = await client.SendAsync(Register.Path, PiecesBody.Large(Opening(Register), 1_000_000, "\"}", mediaType: "text/plain"));
        var next = await client.SendAsync(Register.Path, PiecesBody.Of(Legit(Register)), withToken: false);
        Report($"RR-C 1 MB text/plain: {first}; connection {first.Server.ConnectionId}, next request on {next.Server.ConnectionId} " +
               $"({(first.Server.ConnectionId == next.Server.ConnectionId ? "drained and reused" : "closed")})");
        Assert.Equal(415, first.Server.Status);
        Assert.Equal(0, first.Server.AppRead);
        Assert.Equal(30_000_000, first.Server.EffectiveLimit); // the 415 endpoint carries no marker: the host-wide limit stays
    }

    [Theory] // optional in the design; run
    [MemberData(nameof(Names))]
    public async Task T_B26_expect_100_continue_gets_the_413_without_the_body(string name)
    {
        var route = ByName(name);
        using var client = await _host.ClientAsync();
        var body = Padded(route, 20_000);

        var exchange = await client.SendAsync(route.Path, body, expectContinue: true);

        Report($"T-B26 {name}: {exchange}; client wrote {body.Written} of {body.Length}");
        Assert.Equal(413, exchange.Server.Status);
        Assert.Equal(0, exchange.Server.AppRead);
    }
}
