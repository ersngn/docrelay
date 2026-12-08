using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Domain.Verification;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.Options;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// I01-T03 response equivalence of register and resend across every account state (design §6, A7; matrix E1, E2, E4),
/// in Turkish and English: status, every header except <c>Date</c>, and the body bytes; for Problem Details answers the
/// body with <c>traceId</c> masked and <c>Retry-After</c> present and inside the window. The states are built exactly:
/// accounts are registered through the API, then the administrator replaces the token state with a correctly signed one
/// (the technique of the E2E fixtures), so no state depends on wall-clock waits.
/// </summary>
public sealed class EnumerationEquivalenceTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private string _keyDirectory = "";
    private readonly string _tokenKey = IdentityHarness.NewKey();
    private int _peer;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(EnumerationEquivalenceTests));
        _keyDirectory = Directory.CreateTempSubdirectory("docrelay-dp-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await TestCleanup.DisposeAllAsync(db);
        Directory.Delete(_keyDirectory, recursive: true);
    }

    private Task<TestApiHost> StartAsync(int permits = 1000, bool configured = true) => TestApiHost.StartAsync(settings: new Dictionary<string, string?>
    {
        [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = db.ControlConnectionString,
        ["Identity:RateLimits:Register:PermitLimit"] = permits.ToString(CultureInfo.InvariantCulture),
        ["Identity:RateLimits:ResendVerification:PermitLimit"] = permits.ToString(CultureInfo.InvariantCulture),
        ["Identity:RateLimits:VerifyEmail:PermitLimit"] = "1000",
        ["Identity:RateLimits:GetBusinessCsrf:PermitLimit"] = "1000",
        [$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = configured ? "1" : null,
        [$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = configured ? _tokenKey : null,
        [$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = configured ? _keyDirectory : null,
        [IdentityHarness.TermsVersionSetting] = IdentityHarness.TermsVersion,
        [IdentityHarness.MarketingVersionSetting] = IdentityHarness.MarketingVersion,
    });

    /// <summary>A browser from a fresh synthetic peer address (its own quota partition).</summary>
    private async Task<HttpClient> BrowserAsync(TestApiHost host, string? language = null, string? peer = null)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestApiHost.PeerAddressHeader, peer ?? $"198.51.100.{Interlocked.Increment(ref _peer)}");
        using var response = await client.GetAsync(new Uri("/api/v1/auth/csrf", UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CsrfOptions.CookieName + "=", StringComparison.Ordinal));
        client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        client.DefaultRequestHeaders.Add(CsrfOptions.HeaderName, token);
        client.DefaultRequestHeaders.Add("Origin", TestApiHost.PortalOrigin);
        if (language is not null)
        {
            client.DefaultRequestHeaders.Add("Accept-Language", language);
        }

        return client;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body) =>
        client.PostAsync(new Uri("/api/v1" + path, UriKind.Relative),
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), Ct);

    /// <summary>The prepared states: name → email (null: an address nobody registered).</summary>
    private async Task<Dictionary<string, string>> PrepareStatesAsync(TestApiHost host)
    {
        using var prep = await BrowserAsync(host);
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "pending_valid", "pending_expired", "pending_eligible", "pending_cooldown", "pending_capped", "confirmed" })
        {
            var email = $"{name}-{Guid.NewGuid():N}@example.test";
            (await PostAsync(prep, "/auth/register", new { email, locale = "en" })).Dispose();
            states[name] = email;
        }

        await using (var harness = IdentityHarness.Create(db, keyDirectory: _keyDirectory))
        {
            var token = (await harness.QueuedTokensAsync(states["confirmed"])).Last();
            using var verified = await PostAsync(prep, "/auth/email/verify", new
            {
                token, displayName = "Synthetic Owner", password = "synthetic owner phrase", acceptTerms = true,
                termsVersion = IdentityHarness.TermsVersion, locale = "en",
            });
            Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        }

        var now = await Admin.ScalarAsync<DateTimeOffset>(db, "SELECT date_trunc('milliseconds', clock_timestamp())");
        await ReplaceTokenAsync(states["pending_expired"], new IssuancePlan(now.AddHours(-25), now.AddHours(-1), [now.AddHours(-25)]));
        await ReplaceTokenAsync(states["pending_eligible"], new IssuancePlan(now.AddMinutes(-2), now.AddHours(22), [now.AddMinutes(-2)]));
        await ReplaceTokenAsync(states["pending_cooldown"], new IssuancePlan(now.AddSeconds(-10), now.AddHours(24), [now.AddSeconds(-10)]));
        await ReplaceTokenAsync(states["pending_capped"], new IssuancePlan(now.AddMinutes(-6), now.AddHours(23),
            [now.AddMinutes(-10), now.AddMinutes(-8), now.AddMinutes(-6)]));
        return states;
    }

    private async Task ReplaceTokenAsync(string email, IssuancePlan plan)
    {
        var id = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users WHERE normalized_email = upper($1)", email);
        var keys = new VerificationTokenKeys(Options.Create(new VerificationTokenKeyOptions { ActiveKeyVersion = 1, Keys = { ["1"] = _tokenKey } }));
        var issued = new VerificationTokenService(keys).Issue(id, plan);
        await Admin.ExecAsync(db, "UPDATE identity.user_tokens SET value = $2 WHERE user_id = $1 AND name = 'EmailVerification'",
            id, VerificationTokenStateCodec.Format(issued.State));
    }

    /// <summary>Status, every header except Date (names lower-cased, sorted) and the body; Problem Details normalized.</summary>
    private static async Task<string> SignatureAsync(HttpResponseMessage response)
    {
        var headers = response.Headers.Concat(response.Content.Headers)
            .Where(static h => !h.Key.Equals("Date", StringComparison.OrdinalIgnoreCase))
            .Select(static h => (Name: h.Key.ToLowerInvariant(), Value: string.Join(",", h.Value)))
            .ToList();
        var body = await response.Content.ReadAsStringAsync(Ct);
        if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            var problem = JsonNode.Parse(body)!.AsObject();
            Assert.True(problem.Remove("traceId"), "a Problem Details answer carries a traceId");
            body = problem.ToJsonString();
            if (headers.FirstOrDefault(static h => h.Name == "retry-after") is { Value: { } retryAfter } && retryAfter.Length > 0)
            {
                Assert.InRange(int.Parse(retryAfter, CultureInfo.InvariantCulture), 1, 900);
                headers = [.. headers.Where(static h => h.Name != "retry-after"), ("retry-after", "present")];
            }
        }

        return $"{(int)response.StatusCode}\n{string.Join("\n", headers.Order().Select(static h => $"{h.Name}: {h.Value}"))}\n{body}";
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    public async Task E1_register_and_resend_answer_identically_in_every_account_state(string language)
    {
        await using var host = await StartAsync();
        var states = await PrepareStatesAsync(host);
        using var client = await BrowserAsync(host, language);

        foreach (var (path, fresh) in new[] { ("/auth/register", "new"), ("/auth/email/resend", "unknown") })
        {
            var signatures = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (state, email) in states.Append(new(fresh, $"{fresh}-{Guid.NewGuid():N}@example.test")))
            {
                using var response = await PostAsync(client, path, new { email, locale = language });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                signatures[state] = await SignatureAsync(response);
            }

            Assert.True(signatures.Values.Distinct().Count() == 1,
                $"{path} differs between states: {string.Join(", ", signatures.GroupBy(static s => s.Value).Select(static g => string.Join("+", g.Select(static s => s.Key))))}");
        }

        // Ground truth: the identical answers covered genuinely different internal decisions (issued or refused).
        var expected = new Dictionary<string, long>
        {
            ["pending_valid"] = 1, // registration keeps the valid token; resend inside the cooldown
            ["pending_expired"] = 2, // registration issues again; resend then inside the cooldown
            ["pending_eligible"] = 2, // resend issues
            ["pending_cooldown"] = 1,
            ["pending_capped"] = 1,
            ["confirmed"] = 1, // the original verification message only
        };
        foreach (var (state, count) in expected)
        {
            Assert.Equal(count, await Admin.ScalarAsync<long>(db, """
                SELECT count(*) FROM identity.outbound_messages o JOIN identity.users u ON u.id = o.user_id WHERE u.normalized_email = upper($1)
                """, states[state]));
        }
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    public async Task E2_answers_at_the_limit_do_not_depend_on_the_account(string language)
    {
        await using var host = await StartAsync(permits: 1);
        await using var replica = await StartAsync(permits: 1);
        await using var prepHost = await StartAsync();
        var states = await PrepareStatesAsync(prepHost);

        foreach (var path in new[] { "/auth/register", "/auth/email/resend" })
        {
            var perReplica = new HashSet<string>(StringComparer.Ordinal);
            var shared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var email in states.Values.Append($"absent-{Guid.NewGuid():N}@example.test"))
            {
                var peer = $"203.0.113.{Interlocked.Increment(ref _peer)}";
                using var client = await BrowserAsync(host, language, peer);
                (await PostAsync(client, path, new { email, locale = language })).Dispose(); // the only permit
                using (var local = await PostAsync(client, path, new { email, locale = language }))
                {
                    Assert.Equal(HttpStatusCode.TooManyRequests, local.StatusCode); // this host's limiter
                    perReplica.Add(await SignatureAsync(local));
                }

                using var other = await BrowserAsync(replica, language, peer);
                using var global = await PostAsync(other, path, new { email, locale = language });
                Assert.Equal(HttpStatusCode.TooManyRequests, global.StatusCode); // the shared quota
                shared.Add(await SignatureAsync(global));
            }

            Assert.Single(perReplica);
            Assert.Single(shared);
        }
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    public async Task E4_a_store_fault_answers_identically_in_every_account_state(string language)
    {
        await using var host = await StartAsync();
        var states = await PrepareStatesAsync(host);
        await Admin.ExecAsync(db, "REVOKE INSERT ON identity.request_quotas FROM docrelay_control");
        using var client = await BrowserAsync(host, language);

        foreach (var path in new[] { "/auth/register", "/auth/email/resend" })
        {
            var signatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var email in states.Values.Append($"absent-{Guid.NewGuid():N}@example.test"))
            {
                using var response = await PostAsync(client, path, new { email, locale = language });
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
                signatures.Add(await SignatureAsync(response));
            }

            Assert.Single(signatures);
        }
    }

    /// <summary>E3: with the operation not ready (no keys) every state gets the same 503, before any lookup or quota.</summary>
    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    public async Task E3_the_not_ready_answer_is_identical_in_every_account_state(string language)
    {
        await using (var configuredHost = await StartAsync())
        {
            _states = await PrepareStatesAsync(configuredHost);
        }

        var quotaRows = await Admin.ScalarAsync<long>(db, "SELECT coalesce(sum(permits_used), 0) FROM identity.request_quotas");
        await using var host = await StartAsync(configured: false);
        using var client = await BrowserAsync(host, language);
        foreach (var path in new[] { "/auth/register", "/auth/email/resend" })
        {
            var signatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var email in _states.Values.Append($"absent-{Guid.NewGuid():N}@example.test"))
            {
                using var response = await PostAsync(client, path, new { email, locale = language });
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                signatures.Add(await SignatureAsync(response));
            }

            Assert.Single(signatures);
        }

        // Answered before the quota store, so no permit was consumed.
        Assert.Equal(quotaRows, await Admin.ScalarAsync<long>(db, "SELECT coalesce(sum(permits_used), 0) FROM identity.request_quotas"));
    }

    private Dictionary<string, string> _states = [];
}
