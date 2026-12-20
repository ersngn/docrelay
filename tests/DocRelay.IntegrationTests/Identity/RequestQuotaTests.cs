using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Endpoints;
using DocRelay.Identity.Infrastructure.Abuse;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I01-T03 shared per-client quota (ADR-015 Amendment A6; design §4–§5, test matrix Q1–Q15 and P1–P5) through the
/// production API pipeline on a real per-test database with the real control role. "Two hosts" are two independent API
/// compositions (separate DI containers, data sources, limiters and key rings) sharing one database, as two replicas do.
/// </summary>
public sealed class RequestQuotaTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string TrustedProxy = "10.9.9.9";
    private IsolatedDatabase db = null!;
    private string _keyDirectory = "";
    private readonly string _tokenKey = IdentityHarness.NewKey();
    private readonly EventCapture _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(RequestQuotaTests));
        _keyDirectory = Directory.CreateTempSubdirectory("docrelay-dp-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await TestCleanup.DisposeAllAsync(db);
        Directory.Delete(_keyDirectory, recursive: true);
    }

    private Task<TestApiHost> StartAsync(int registerPermits = 3, int windowSeconds = 900, bool configured = true,
        string? controlConnectionString = null, string? knownProxy = TrustedProxy)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = controlConnectionString ?? db.ControlConnectionString,
            ["Identity:RateLimits:Register:PermitLimit"] = registerPermits.ToString(CultureInfo.InvariantCulture),
            ["Identity:RateLimits:Register:WindowSeconds"] = windowSeconds.ToString(CultureInfo.InvariantCulture),
            ["Identity:RateLimits:VerifyEmail:PermitLimit"] = "100",
            ["Identity:RateLimits:ResendVerification:PermitLimit"] = "100",
            ["Identity:RateLimits:GetBusinessCsrf:PermitLimit"] = "1000",
            [IdentityHarness.TermsVersionSetting] = IdentityHarness.TermsVersion,
            [IdentityHarness.MarketingVersionSetting] = IdentityHarness.MarketingVersion,
            ["Logging:LogLevel:DocRelay.Identity.Endpoints"] = "Debug", // event 42101
        };
        if (knownProxy is not null)
        {
            settings[ApiPipeline.ForwardedHeadersSection + ":KnownProxies:0"] = knownProxy;
        }

        if (configured)
        {
            settings[$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1";
            settings[$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = _tokenKey;
            settings[$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = _keyDirectory;
        }

        return TestApiHost.StartAsync(settings: settings, configure: b => b.Logging.AddProvider(_logs));
    }

    /// <summary>A browser-like client of one host from one peer address (CSRF pair from that host).</summary>
    private static async Task<HttpClient> BrowserAsync(TestApiHost host, string peer, string? forwardedFor = null, Uri? baseAddress = null)
    {
        var client = host.CreateClient();
        if (baseAddress is not null)
        {
            client.BaseAddress = baseAddress;
        }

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

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient client, string? email = null) =>
        client.PostAsync(new Uri("/api/v1/auth/register", UriKind.Relative),
            new StringContent(JsonSerializer.Serialize(new { email = email ?? NewEmail(), locale = "en" }), Encoding.UTF8, "application/json"), Ct);

    private static string NewEmail() => $"quota-{Guid.NewGuid():N}@example.test";

    private static async Task<HttpStatusCode[]> StatusesAsync(IEnumerable<Task<HttpResponseMessage>> requests)
    {
        var responses = await Task.WhenAll(requests);
        try
        {
            return [.. responses.Select(static r => r.StatusCode)];
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    private byte[] PartitionHash(string operation, string partition) =>
        QuotaPartitionKey.Hash(Convert.FromBase64String(_tokenKey), operation, partition);

    private Task<long> RowsAsync() => Admin.CountAsync(db, "identity.request_quotas");

    private Task<int> PermitsUsedAsync(string partition, string operation = "register") =>
        Admin.ScalarAsync<int>(db, "SELECT permits_used FROM identity.request_quotas WHERE operation = $1 AND partition_hash = $2",
            operation, PartitionHash(operation, partition));

    [Fact]
    public async Task Q1_the_limit_is_global_across_two_hosts_sharing_the_database()
    {
        await using var first = await StartAsync(registerPermits: 3);
        await using var second = await StartAsync(registerPermits: 3);
        using var a = await BrowserAsync(first, "203.0.113.7");
        using var b = await BrowserAsync(second, "203.0.113.7");

        var statuses = new List<HttpStatusCode>();
        foreach (var client in new[] { a, b, a, b, a, b })
        {
            using var response = await RegisterAsync(client);
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Assert.Equal("RATE_LIMITED", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
                Assert.InRange(int.Parse(response.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture), 1, 900);
            }
        }

        // Each host's own limiter would allow 3 (6 in total); the shared quota allows 3 in total.
        Assert.Equal(3, statuses.Count(static s => s == HttpStatusCode.OK));
        Assert.Equal(3, statuses.Count(static s => s == HttpStatusCode.TooManyRequests));
        Assert.Equal(3L, await Admin.CountAsync(db, "identity.users"));
    }

    [Fact]
    public async Task Q3_concurrent_first_requests_across_hosts_never_exceed_the_limit()
    {
        await using var first = await StartAsync(registerPermits: 4);
        await using var second = await StartAsync(registerPermits: 4);

        // Probabilistic by nature (labelled): each iteration uses a fresh partition, so every burst races on the first
        // insert of its row; 4 requests per host stay inside each host's own limiter.
        for (var iteration = 0; iteration < 50; iteration++)
        {
            var peer = $"198.51.{100 + (iteration / 200)}.{(iteration % 200) + 1}";
            using var a = await BrowserAsync(first, peer);
            using var b = await BrowserAsync(second, peer);
            using var start = new SemaphoreSlim(0);
            var requests = Enumerable.Range(0, 8).Select(async i =>
            {
                await start.WaitAsync(Ct);
                return await RegisterAsync(i % 2 == 0 ? a : b);
            }).ToList();
            start.Release(8);

            var statuses = await StatusesAsync(requests);

            Assert.Equal(4, statuses.Count(static s => s == HttpStatusCode.OK));
            Assert.Equal(4, statuses.Count(static s => s == HttpStatusCode.TooManyRequests));
        }
    }

    [Fact]
    public async Task Q2_requests_waiting_on_a_locked_window_are_admitted_exactly_up_to_the_limit()
    {
        await using var first = await StartAsync(registerPermits: 4);
        await using var second = await StartAsync(registerPermits: 4);
        using var a = await BrowserAsync(first, "203.0.113.20");
        using var b = await BrowserAsync(second, "203.0.113.20");
        (await RegisterAsync(a)).Dispose(); // the row exists with one permit used

        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using (var transaction = await admin.BeginTransactionAsync(Ct))
        {
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM identity.request_quotas WHERE partition_hash = $1 FOR UPDATE", admin, transaction))
            {
                lockRow.Parameters.Add(new NpgsqlParameter { Value = PartitionHash("register", "203.0.113.20") });
                await lockRow.ExecuteNonQueryAsync(Ct);
            }

            var requests = Enumerable.Range(0, 6).Select(i => RegisterAsync(i % 2 == 0 ? a : b)).ToList();
            // Deterministic: every request is waiting on the row lock before it is released.
            for (var attempt = 0; attempt < 200 && await WaitingOnLocksAsync() < 6; attempt++)
            {
                await Task.Delay(25, Ct);
            }

            Assert.Equal(6, await WaitingOnLocksAsync());
            await transaction.CommitAsync(Ct);

            var statuses = await StatusesAsync(requests);
            Assert.Equal(3, statuses.Count(static s => s == HttpStatusCode.OK));
            Assert.Equal(3, statuses.Count(static s => s == HttpStatusCode.TooManyRequests));
        }

        Assert.Equal(5, await PermitsUsedAsync("203.0.113.20")); // saturated at limit + 1
    }

    private Task<long> WaitingOnLocksAsync() => Admin.ScalarAsync<long>(db,
        "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'docrelay_control' AND wait_event_type = 'Lock'");

    [Fact]
    public async Task Q4_restarting_every_host_does_not_reset_the_window()
    {
        await using (var before = await StartAsync(registerPermits: 2))
        {
            using var client = await BrowserAsync(before, "203.0.113.30");
            (await RegisterAsync(client)).Dispose();
            (await RegisterAsync(client)).Dispose();
        }

        await using var after = await StartAsync(registerPermits: 2);
        using var again = await BrowserAsync(after, "203.0.113.30");
        using var response = await RegisterAsync(again);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(2L, await Admin.CountAsync(db, "identity.users"));
    }

    [Fact]
    public async Task Q5_requests_past_the_limit_never_extend_the_window_and_an_ended_window_starts_again_at_one()
    {
        await using var host = await StartAsync(registerPermits: 2);
        await using var other = await StartAsync(registerPermits: 2);
        using var client = await BrowserAsync(host, "203.0.113.40");
        (await RegisterAsync(client)).Dispose();
        (await RegisterAsync(client)).Dispose();
        var endsAt = await WindowEndsAtAsync("203.0.113.40");

        // Through the other host, whose own per-replica limiter has not counted this client: only the shared quota refuses.
        // One request there (its own budget of 2 must leave room for the request after the window ends).
        using var replica = await BrowserAsync(other, "203.0.113.40");
        for (var i = 0; i < 1; i++)
        {
            using var limited = await RegisterAsync(replica);
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        }

        Assert.Equal(endsAt, await WindowEndsAtAsync("203.0.113.40"));
        Assert.Equal(3, await PermitsUsedAsync("203.0.113.40"));

        // The window ends by the database clock (deterministic: moved into the past by the administrator).
        await Admin.ExecAsync(db, "UPDATE identity.request_quotas SET window_ends_at = clock_timestamp() - interval '1 second' WHERE partition_hash = $1",
            PartitionHash("register", "203.0.113.40"));
        using var allowed = await RegisterAsync(replica);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(1, await PermitsUsedAsync("203.0.113.40"));
        Assert.True(await WindowEndsAtAsync("203.0.113.40") > DateTimeOffset.UtcNow.AddSeconds(800));
    }

    private Task<DateTimeOffset> WindowEndsAtAsync(string partition) => Admin.ScalarAsync<DateTimeOffset>(db,
        "SELECT window_ends_at FROM identity.request_quotas WHERE operation = 'register' AND partition_hash = $1", PartitionHash("register", partition));

    [Fact]
    public async Task Q6_retry_after_is_the_rest_of_the_window_by_the_database_clock()
    {
        await using var host = await StartAsync(registerPermits: 1);
        await using var other = await StartAsync(registerPermits: 1);
        using var client = await BrowserAsync(host, "203.0.113.50");
        (await RegisterAsync(client)).Dispose();
        await Admin.ExecAsync(db, "UPDATE identity.request_quotas SET window_ends_at = clock_timestamp() + interval '100 seconds' WHERE partition_hash = $1",
            PartitionHash("register", "203.0.113.50"));

        // The other host's per-replica limiter has not counted this client, so the answer comes from the shared quota.
        using var replica = await BrowserAsync(other, "203.0.113.50");
        using var limited = await RegisterAsync(replica);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.InRange(int.Parse(limited.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture), 99, 101);
    }

    [Fact]
    public async Task Q7_the_table_holds_keyed_hashes_and_never_an_address()
    {
        await using var host = await StartAsync(registerPermits: 10);
        foreach (var peer in new[] { "203.0.113.7", "::ffff:203.0.113.7", "2001:db8:1:2::1", "2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:3::1" })
        {
            using var client = await BrowserAsync(host, peer);
            (await RegisterAsync(client)).Dispose();
        }

        var rows = await Admin.ColumnAsync<byte[]>(db, "SELECT partition_hash FROM identity.request_quotas WHERE operation = 'register'");
        var expected = new[] { "203.0.113.7", "2001:db8:1:2::/64", "2001:db8:1:3::/64" }.Select(p => Convert.ToHexString(PartitionHash("register", p)));
        Assert.Equal(expected.Order(StringComparer.Ordinal), rows.Select(Convert.ToHexString).Order(StringComparer.Ordinal));
        Assert.Equal(2, await PermitsUsedAsync("203.0.113.7")); // IPv4 and IPv4-mapped share one partition
        Assert.Equal(2, await PermitsUsedAsync("2001:db8:1:2::/64")); // one /64

        var text = await Admin.ScalarAsync<string>(db, "SELECT coalesce(string_agg(t::text, '|'), '') FROM identity.request_quotas t");
        foreach (var fragment in new[] { "203.0.113", "2001:db8", "cb007107" /* 203.0.113.7 as bytes */ })
        {
            Assert.DoesNotContain(fragment, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Q8_the_purge_removes_at_most_eight_expired_rows_of_other_partitions_oldest_first_and_skips_locked_ones()
    {
        await using var host = await StartAsync(registerPermits: 5);
        using var client = await BrowserAsync(host, "203.0.113.60");
        (await RegisterAsync(client)).Dispose();
        // Own window ended too: the consume statement restarts it (count 1) before the purge runs; the purge's own-row
        // exclusion is defensive (it matters only if more than a whole window passed between the two statements).
        await Admin.ExecAsync(db, "UPDATE identity.request_quotas SET window_ends_at = clock_timestamp() - interval '1 hour', permits_used = 6");
        await Admin.ExecAsync(db, """
            INSERT INTO identity.request_quotas (operation, partition_hash, window_ends_at, permits_used)
            SELECT 'resend_verification', sha256(i::text::bytea), clock_timestamp() - make_interval(mins => i), 1 FROM generate_series(1, 20) i
            """);

        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var transaction = await admin.BeginTransactionAsync(Ct);
        await using (var lockOldest = new NpgsqlCommand("SELECT 1 FROM identity.request_quotas WHERE partition_hash = sha256('20'::bytea) FOR UPDATE", admin, transaction))
        {
            await lockOldest.ExecuteNonQueryAsync(Ct);
        }

        using var response = await RegisterAsync(client);
        await transaction.CommitAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await PermitsUsedAsync("203.0.113.60"));
        var remaining = await Admin.ColumnAsync<int>(db, """
            SELECT i FROM generate_series(1, 20) i
            WHERE EXISTS (SELECT 1 FROM identity.request_quotas WHERE partition_hash = sha256(i::text::bytea)) ORDER BY i
            """);
        // Oldest is i = 20 (locked, skipped); the next eight oldest (19..12) are gone.
        Assert.Equal([.. Enumerable.Range(1, 11), 20], remaining);
    }

    [Fact]
    public async Task Q9_concurrent_partitions_purging_each_other_never_deadlock()
    {
        await using var first = await StartAsync(registerPermits: 1000);
        await using var second = await StartAsync(registerPermits: 1000);
        using var a = await BrowserAsync(first, "203.0.113.70");
        using var b = await BrowserAsync(second, "203.0.113.71");
        for (var iteration = 0; iteration < 25; iteration++)
        {
            // Both windows ended, so each request's purge may target the other's row while that one upserts its own.
            await Admin.ExecAsync(db, "UPDATE identity.request_quotas SET window_ends_at = clock_timestamp() - interval '1 second'");
            var statuses = await StatusesAsync(Enumerable.Range(0, 6).Select(i => RegisterAsync(i % 2 == 0 ? a : b)));
            Assert.All(statuses, static s => Assert.Equal(HttpStatusCode.OK, s));
        }
    }

    [Fact]
    public async Task Q10_a_store_fault_is_a_500_and_the_use_case_never_runs()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host, "203.0.113.80");
        await Admin.ExecAsync(db, "REVOKE INSERT ON identity.request_quotas FROM docrelay_control");

        using var response = await RegisterAsync(client, "fault@example.test");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("INTERNAL_ERROR", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.outbound_messages"));
    }

    [Fact]
    public async Task Q10_an_unreachable_database_is_a_500_not_an_acknowledgement()
    {
        await using var host = await StartAsync(controlConnectionString: "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_control;Timeout=1");
        using var client = await BrowserAsync(host, "203.0.113.81");

        using var response = await RegisterAsync(client);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/auth/register")]
    [InlineData("/api/v1/auth/email/resend")]
    [InlineData("/api/v1/auth/email/verify")]
    public async Task Q11_an_operation_that_is_not_ready_answers_503_without_touching_the_store(string path)
    {
        await using var host = await StartAsync(configured: false);
        using var client = await BrowserAsync(host, "203.0.113.90");
        object body = path.EndsWith("verify", StringComparison.Ordinal)
            ? new { token = new string('A', 64), displayName = "Synthetic", password = "synthetic owner phrase", acceptTerms = true, termsVersion = IdentityHarness.TermsVersion, locale = "en" }
            : new { email = NewEmail(), locale = "en" };

        using var response = await client.PostAsync(new Uri(path, UriKind.Relative),
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(0L, await RowsAsync());
    }

    [Fact]
    public async Task Q12_only_requests_that_passed_csrf_and_binding_consume_a_permit()
    {
        await using var host = await StartAsync(registerPermits: 10);
        using var noCsrf = host.CreateClient();
        noCsrf.DefaultRequestHeaders.Add(TestApiHost.PeerAddressHeader, "203.0.113.100");
        noCsrf.DefaultRequestHeaders.Add("Origin", TestApiHost.PortalOrigin);
        using (var refused = await RegisterAsync(noCsrf))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        using var client = await BrowserAsync(host, "203.0.113.100");
        using (var malformed = await client.PostAsync(new Uri("/api/v1/auth/register", UriKind.Relative),
                   new StringContent("{\"email\":", Encoding.UTF8, "application/json"), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        }

        using (var empty = await client.PostAsync(new Uri("/api/v1/auth/register", UriKind.Relative),
                   new StringContent("null", Encoding.UTF8, "application/json"), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode); // a body that binds to nothing
        }

        Assert.Equal(0L, await RowsAsync());

        using var invalid = await RegisterAsync(client, "not-an-address");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(1, await PermitsUsedAsync("203.0.113.100")); // validation runs after the quota (documented)
    }

    /// <summary>
    /// The four anonymous mutations carry the shared client quota (I01-T03; sign-in since I02, ADR-015 A8.3); the token
    /// bootstrap and the authenticated session routes do not.
    /// </summary>
    [Fact]
    public async Task Q13_exactly_the_anonymous_mutations_carry_the_shared_quota()
    {
        await using var host = await StartAsync();
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(static e => e.RoutePattern.RawText?.StartsWith("/api/v1/auth", StringComparison.Ordinal) == true)
            .ToDictionary(
                static e => string.Join(",", e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? []) + " " + e.RoutePattern.RawText,
                static e => e.Metadata.GetMetadata<SharedClientQuotaMetadata>()?.Operation.ToString());

        Assert.Equal(new Dictionary<string, string?>
        {
            ["GET /api/v1/auth/csrf"] = null,
            ["POST /api/v1/auth/register"] = "Register",
            ["POST /api/v1/auth/email/verify"] = "VerifyEmail",
            ["POST /api/v1/auth/email/resend"] = "ResendVerification",
            ["POST /api/v1/auth/session"] = "SignIn",
            ["POST /api/v1/auth/mfa/verify"] = "MfaVerify", // I04: the anonymous second sign-in step (QT-1)
            ["DELETE /api/v1/auth/session"] = null,
            ["GET /api/v1/auth/session"] = null,
        }, endpoints);
    }

    [Fact]
    public async Task Q15_expired_rows_drain_under_traffic()
    {
        await using var host = await StartAsync(registerPermits: 100);
        await Admin.ExecAsync(db, """
            INSERT INTO identity.request_quotas (operation, partition_hash, window_ends_at, permits_used)
            SELECT 'register', sha256(i::text::bytea), clock_timestamp() - interval '1 minute', 1 FROM generate_series(1, 100) i
            """);
        using var client = await BrowserAsync(host, "203.0.113.110");

        for (var i = 0; i < 13; i++)
        {
            (await RegisterAsync(client)).Dispose();
        }

        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.request_quotas WHERE window_ends_at <= clock_timestamp()"));
        Assert.Equal(1L, await RowsAsync());
    }

    [Fact]
    public async Task P2_from_the_trusted_proxy_the_right_most_forwarded_address_is_the_partition()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host, TrustedProxy, forwardedFor: "198.51.100.66, 203.0.113.120");

        (await RegisterAsync(client)).Dispose();

        Assert.Equal(1, await PermitsUsedAsync("203.0.113.120"));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.request_quotas WHERE partition_hash = $1",
            PartitionHash("register", "198.51.100.66")));
    }

    [Fact]
    public async Task P1_an_untrusted_peer_cannot_choose_its_partition_or_scheme()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host, "198.51.100.77", forwardedFor: "203.0.113.130");
        (await RegisterAsync(client)).Dispose();

        Assert.Equal(1, await PermitsUsedAsync("198.51.100.77"));

        // Plain HTTP with a spoofed X-Forwarded-Proto from an untrusted peer: the CSRF HTTPS rule still refuses it.
        using var plain = host.CreateClient();
        plain.BaseAddress = new Uri("http://localhost");
        plain.DefaultRequestHeaders.Add(TestApiHost.PeerAddressHeader, "198.51.100.78");
        plain.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        plain.DefaultRequestHeaders.Add("Origin", TestApiHost.PortalOrigin);
        using var refused = await RegisterAsync(plain);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-an-address")]
    public async Task P3_a_request_from_the_proxy_without_a_usable_client_address_is_unattributed_and_reported_once(string? forwardedFor)
    {
        await using var host = await StartAsync(registerPermits: 10);
        using var client = await BrowserAsync(host, TrustedProxy, forwardedFor);

        for (var i = 0; i < 3; i++)
        {
            (await RegisterAsync(client)).Dispose();
        }

        Assert.Equal(3, await PermitsUsedAsync(ApiRateLimiting.Unattributed));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.request_quotas WHERE partition_hash = $1",
            PartitionHash("register", TrustedProxy)));
        var reported = Assert.Single(_logs.Of(42102));
        Assert.DoesNotContain(TrustedProxy, reported.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P3_an_ipv4_mapped_proxy_address_is_recognized_as_the_proxy()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host, "::ffff:" + TrustedProxy);

        (await RegisterAsync(client)).Dispose();

        Assert.Equal(1, await PermitsUsedAsync(ApiRateLimiting.Unattributed));
    }

    [Fact]
    public async Task P5_an_unparsable_trusted_proxy_entry_stops_the_host()
    {
        // The forwarded-headers middleware reads its options while the pipeline is built, so start-up itself fails.
        await Assert.ThrowsAnyAsync<FormatException>(() => StartAsync(knownProxy: "not-an-address"));
    }

    [Fact]
    public async Task Q10_a_statement_that_exceeds_the_server_limit_is_a_500_and_the_use_case_never_runs()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host, "203.0.113.82");
        (await RegisterAsync(client)).Dispose(); // the row exists

        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var transaction = await admin.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM identity.request_quotas WHERE partition_hash = $1 FOR UPDATE", admin, transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter { Value = PartitionHash("register", "203.0.113.82") });
            await lockRow.ExecuteNonQueryAsync(Ct);
        }

        // Held past the control data source's server-side statement limit (15 s, DataSourceLimits.Pinned).
        using var response = await RegisterAsync(client, "statement-limit@example.test");
        await transaction.RollbackAsync(Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.users WHERE email = 'statement-limit@example.test'"));
        Assert.Equal(1, await PermitsUsedAsync("203.0.113.82"));
    }

    [Fact]
    public async Task Q10_a_request_cancelled_while_waiting_for_the_window_consumes_nothing_and_runs_nothing()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host, "203.0.113.83");
        (await RegisterAsync(client)).Dispose();

        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using (var transaction = await admin.BeginTransactionAsync(Ct))
        {
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM identity.request_quotas WHERE partition_hash = $1 FOR UPDATE", admin, transaction))
            {
                lockRow.Parameters.Add(new NpgsqlParameter { Value = PartitionHash("register", "203.0.113.83") });
                await lockRow.ExecuteNonQueryAsync(Ct);
            }

            using var abort = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var request = client.PostAsync(new Uri("/api/v1/auth/register", UriKind.Relative),
                new StringContent(JsonSerializer.Serialize(new { email = "cancelled@example.test", locale = "en" }), Encoding.UTF8, "application/json"), abort.Token);
            for (var attempt = 0; attempt < 200 && await WaitingOnLocksAsync() < 1; attempt++)
            {
                await Task.Delay(25, Ct);
            }

            Assert.Equal(1, await WaitingOnLocksAsync());
            await abort.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            for (var attempt = 0; attempt < 200 && await WaitingOnLocksAsync() > 0; attempt++)
            {
                await Task.Delay(25, Ct); // the cancelled statement leaves the lock queue
            }

            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(0L, await WaitingOnLocksAsync());
        Assert.Equal(1, await PermitsUsedAsync("203.0.113.83"));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM identity.users WHERE email = 'cancelled@example.test'"));
    }

    [Fact]
    public async Task Q10_a_connection_lost_during_the_quota_commit_is_a_500_and_the_use_case_never_runs()
    {
        await using var host = await StartAsync();
        using var client = await BrowserAsync(host, "203.0.113.84");
        // Test-only, as in ControlPlaneVerifiedCommitTests: a deferred constraint trigger makes the quota transaction's
        // COMMIT wait on an advisory lock held by the administrator, who then ends that session during the commit.
        await Admin.ExecAsync(db, """
            CREATE FUNCTION identity.test_quota_commit_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              PERFORM pg_advisory_lock(616161);
              PERFORM pg_advisory_unlock(616161);
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER test_quota_commit_hook AFTER INSERT OR UPDATE ON identity.request_quotas
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION identity.test_quota_commit_hook();
            """);
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(616161)", admin))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        var request = RegisterAsync(client, "ambiguous@example.test");
        for (var attempt = 0; attempt < 200 && await WaitingOnLocksAsync() < 1; attempt++)
        {
            await Task.Delay(25, Ct);
        }

        await using (var kill = new NpgsqlCommand("""
            SELECT count(pg_terminate_backend(a.pid)) FROM pg_stat_activity a
            WHERE a.datname = current_database() AND a.usename = 'docrelay_control' AND a.wait_event_type = 'Lock'
            """, admin))
        {
            Assert.Equal(1L, (long)(await kill.ExecuteScalarAsync(Ct))!);
        }

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(616161)", admin))
        {
            await release.ExecuteNonQueryAsync(Ct);
        }

        using var response = await request;

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.users"));
        Assert.Equal(0L, await Admin.CountAsync(db, "identity.outbound_messages"));
        Assert.NotEmpty(_logs.Of(EventCapture.ControlOutcome)); // the executor reports the unconfirmed outcome
        Assert.All(_logs.Lines, static line => Assert.DoesNotContain("ambiguous@example.test", line, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Over_the_limit_is_logged_at_debug_with_the_operation_only()
    {
        await using var first = await StartAsync(registerPermits: 1);
        await using var second = await StartAsync(registerPermits: 1);
        using var a = await BrowserAsync(first, "203.0.113.85");
        using var b = await BrowserAsync(second, "203.0.113.85");
        (await RegisterAsync(a)).Dispose();

        using var limited = await RegisterAsync(b, "limited@example.test");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var logged = Assert.Single(_logs.Of(42101));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Debug, logged.Level);
        Assert.Equal("Register", logged.Fields["Operation"]);
        Assert.Empty(logged.Fields.Keys.Except(["Operation", "{OriginalFormat}"]));
        Assert.DoesNotContain("203.0.113.85", logged.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_quota_transaction_runs_at_read_committed()
    {
        await using var host = await StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Transactions.IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<DocRelay.Identity.Infrastructure.Persistence.IdentityModuleDbContext>();

        var isolation = await transaction.ExecuteAsync(DocRelay.BuildingBlocks.Application.Transactions.ControlPlaneTransactionOptions.Unscoped, async ct =>
            DocRelay.BuildingBlocks.Application.Transactions.TransactionOutcome.Rollback(
                (await context.Database.SqlQuery<string>($"SELECT current_setting('transaction_isolation') AS \"Value\"").ToListAsync(ct)).Single()), Ct);

        Assert.Equal("read committed", isolation);
    }
}
