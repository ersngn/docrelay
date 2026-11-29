using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace DocRelay.IntegrationTests.Api;

/// <summary>
/// F03 acceptance through the real API pipeline (ADR-014): Problem Details + TR/EN (API-24), 401/403 without
/// redirects, CSRF (API-04), If-Match 428/412 (API-09), idempotency 409 (API-08, test double only) and
/// tenant/filter-bound cursors (API-23). Synthetic data only.
/// </summary>
public sealed class ApiPipelineTests : IAsyncLifetime
{
    private static readonly string[] ProblemMembers = ["type", "title", "status", "code", "traceId", "detail", "instance", "errors"];

    private TestApiHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _host = await TestApiHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static Uri U(string path) => new(path, UriKind.Relative);

    private static string Items(Guid workspace) => $"/api/v1/probe/workspaces/{workspace}/items";

    private static async Task<JsonElement> AssertProblem(HttpResponseMessage response, HttpStatusCode status, string code, string? language = "en")
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore, "problem responses must be no-store");
        if (language is not null)
        {
            Assert.Equal([language], response.Content.Headers.ContentLanguage);
        }

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.All(body.EnumerateObject(), p => Assert.Contains(p.Name, ProblemMembers));
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal("urn:docrelay:problem:" + code.ToLowerInvariant().Replace('_', '-'), body.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("traceId").GetString()));
        return body;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static HttpRequestMessage Create(Guid workspace, string json, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, U(Items(workspace))) { Content = Json(json) };
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private async Task<JsonElement> CreateItem(HttpClient client, Guid workspace, string name, string status = "active")
    {
        using var response = await client.SendAsync(Create(workspace, $"{{\"name\":\"{name}\",\"status\":\"{status}\"}}", "k-" + Guid.CreateVersion7().ToString("N")), Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    // ---------- Problem Details and localization (API-24) ----------

    [Theory]
    [InlineData(null, "en", "Resource not found.")]
    [InlineData("tr-TR,tr;q=0.9", "tr", "Kaynak bulunamadı.")]
    [InlineData("en", "en", "Resource not found.")]
    [InlineData("fr", "en", "Resource not found.")]
    public async Task Unknown_route_is_a_localized_not_found_problem(string? acceptLanguage, string language, string title)
    {
        using var client = _host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, U("/api/v1/nope"));
        if (acceptLanguage is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept-Language", acceptLanguage);
        }

        using var response = await client.SendAsync(request, Ct);

        var body = await AssertProblem(response, HttpStatusCode.NotFound, "NOT_FOUND", language);
        Assert.Equal(title, body.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Wrong_method_does_not_disclose_the_route()
    {
        using var plain = _host.CreateClient("member-ab");
        using var browser = await _host.CreateBrowserClientAsync();

        using var withoutCsrf = await plain.DeleteAsync(U("/api/v1/probe/me"), Ct);
        using var withCsrf = await browser.DeleteAsync(U("/api/v1/probe/me"), Ct);

        // Unsafe methods are CSRF-checked first; a valid request to an existing path with the wrong method is
        // reported as 404 (never 405), so the route's method set is not disclosed.
        await AssertProblem(withoutCsrf, HttpStatusCode.Forbidden, "CSRF_INVALID");
        await AssertProblem(withCsrf, HttpStatusCode.NotFound, "NOT_FOUND");
    }

    [Fact]
    public async Task Unhandled_exception_is_an_internal_error_without_detail()
    {
        using var client = _host.CreateClient();

        using var response = await client.GetAsync(U("/api/v1/probe/boom"), Ct);

        var body = await AssertProblem(response, HttpStatusCode.InternalServerError, "INTERNAL_ERROR");
        Assert.DoesNotContain("secret internal detail", body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", body.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"name\":\"a\",\"status\":\"active\",\"workspaceId\":\"0193f000-0000-7000-8000-0000000000b1\"}")]
    [InlineData("{\"name\":\"a\",\"status\":\"Active\"}")]
    [InlineData("{\"name\":\"a\",")]
    public async Task Unknown_members_bad_enums_and_malformed_json_are_validation_problems(string json)
    {
        using var client = await _host.CreateBrowserClientAsync();

        using var response = await client.SendAsync(Create(ProbeData.WorkspaceA, json, "k-0000000000000001"), Ct);

        await AssertProblem(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Equal(0, _host.Data.CreateCount);
    }

    [Theory]
    [InlineData("en", "Check the provided fields.", "The value is too long.")]
    [InlineData("tr", "Girdileri kontrol edin.", "Değer çok uzun.")]
    public async Task Field_errors_carry_stable_codes_and_localized_messages(string language, string title, string message)
    {
        using var client = await _host.CreateBrowserClientAsync();
        using var request = Create(ProbeData.WorkspaceA, "{\"name\":\"this-name-is-far-too-long\",\"status\":\"active\"}", "k-0000000000000002");
        request.Headers.Add("Accept-Language", language);

        using var response = await client.SendAsync(request, Ct);

        var body = await AssertProblem(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED", language);
        Assert.Equal(title, body.GetProperty("title").GetString());
        var error = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal("name", error.GetProperty("field").GetString());
        Assert.Equal("TOO_LONG", error.GetProperty("code").GetString());
        Assert.Equal(message, error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Success_payloads_use_camel_case_snake_case_enums_and_string_versions()
    {
        using var client = await _host.CreateBrowserClientAsync();

        var item = await CreateItem(client, ProbeData.WorkspaceA, "x", "ready_for_review");

        Assert.Equal("ready_for_review", item.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.String, item.GetProperty("version").ValueKind);
    }

    // ---------- 401/403 as JSON, never redirects ----------

    [Fact]
    public async Task Anonymous_call_gets_401_problem_not_a_login_redirect()
    {
        using var client = _host.CreateClient();

        using var response = await client.GetAsync(U("/api/v1/probe/me"), Ct);

        await AssertProblem(response, HttpStatusCode.Unauthorized, "AUTH_REQUIRED");
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task Authenticated_call_without_permission_gets_403_problem_not_a_redirect()
    {
        using var client = _host.CreateClient("member-a");

        using var response = await client.GetAsync(U("/api/v1/probe/admin"), Ct);

        await AssertProblem(response, HttpStatusCode.Forbidden, "FORBIDDEN");
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task Authorized_caller_passes()
    {
        using var client = _host.CreateClient("member-a", role: "admin");

        using var me = await client.GetAsync(U("/api/v1/probe/me"), Ct);
        using var admin = await client.GetAsync(U("/api/v1/probe/admin"), Ct);

        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
    }

    [Fact]
    public async Task Workspace_route_id_is_a_selector_not_authority()
    {
        using var client = await _host.CreateBrowserClientAsync("member-a");

        using var response = await client.GetAsync(U(Items(ProbeData.WorkspaceB)), Ct);

        await AssertProblem(response, HttpStatusCode.NotFound, "NOT_FOUND");
    }

    // ---------- CSRF (API-04) ----------

    [Fact]
    public async Task Mutation_without_csrf_token_is_rejected_before_any_change()
    {
        using var client = _host.CreateClient("member-ab");
        using var request = Create(ProbeData.WorkspaceA, "{\"name\":\"a\",\"status\":\"active\"}", "k-0000000000000003");
        request.Headers.Add("Origin", TestApiHost.PortalOrigin);

        using var response = await client.SendAsync(request, Ct);

        await AssertProblem(response, HttpStatusCode.Forbidden, "CSRF_INVALID");
        Assert.Equal(0, _host.Data.CreateCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://evil.example")]
    [InlineData("null")]
    [InlineData("https://portal.docrelay.test.evil.example")]
    [InlineData("http://portal.docrelay.test")]
    public async Task Mutation_from_a_missing_or_foreign_origin_is_rejected(string? origin)
    {
        using var client = await _host.CreateBrowserClientAsync();
        client.DefaultRequestHeaders.Remove("Origin");
        using var request = Create(ProbeData.WorkspaceA, "{\"name\":\"a\",\"status\":\"active\"}", "k-0000000000000004");
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        using var response = await client.SendAsync(request, Ct);

        await AssertProblem(response, HttpStatusCode.Forbidden, "CSRF_INVALID");
        Assert.Equal(0, _host.Data.CreateCount);
    }

    [Theory]
    [InlineData("/API/V1/probe/anonymous-mutation")]
    [InlineData("/Api/v1/probe/anonymous-mutation")]
    [InlineData("/api/V1/PROBE/anonymous-mutation")]
    public async Task Path_casing_does_not_bypass_csrf(string path)
    {
        using var client = _host.CreateClient("member-ab");

        using var response = await client.PostAsync(U(path), null, Ct);

        await AssertProblem(response, HttpStatusCode.Forbidden, "CSRF_INVALID");
    }

    [Fact]
    public async Task Tampered_csrf_token_is_rejected()
    {
        using var client = await _host.CreateBrowserClientAsync();
        client.DefaultRequestHeaders.Remove("X-CSRF-Token");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", "forged-token");

        using var response = await client.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"a\",\"status\":\"active\"}", "k-0000000000000005"), Ct);

        await AssertProblem(response, HttpStatusCode.Forbidden, "CSRF_INVALID");
    }

    [Fact]
    public async Task Token_issued_to_another_subject_is_rejected()
    {
        using var victim = await _host.CreateBrowserClientAsync("member-a");
        using var attacker = await _host.CreateBrowserClientAsync("member-ab");
        attacker.DefaultRequestHeaders.Remove("X-CSRF-Token");
        attacker.DefaultRequestHeaders.Add("X-CSRF-Token", victim.DefaultRequestHeaders.GetValues("X-CSRF-Token").Single());

        using var response = await attacker.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"a\",\"status\":\"active\"}", "k-0000000000000006"), Ct);

        await AssertProblem(response, HttpStatusCode.Forbidden, "CSRF_INVALID");
    }

    [Fact]
    public async Task Anonymous_mutations_need_csrf_too_and_exempt_webhooks_do_not()
    {
        using var plain = _host.CreateClient();
        using var browser = await _host.CreateBrowserClientAsync(subject: null);

        using var rejected = await plain.PostAsync(U("/api/v1/probe/anonymous-mutation"), null, Ct);
        using var accepted = await browser.PostAsync(U("/api/v1/probe/anonymous-mutation"), null, Ct);
        using var webhook = await plain.PostAsync(U("/api/v1/probe/webhook"), null, Ct);

        await AssertProblem(rejected, HttpStatusCode.Forbidden, "CSRF_INVALID");
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
    }

    // ---------- If-Match / ETag (API-09) ----------

    private async Task<(string Location, string ETag)> CreateWithTag(HttpClient client)
    {
        using var response = await client.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"v1\",\"status\":\"active\"}", "k-" + Guid.CreateVersion7().ToString("N")), Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (response.Headers.Location!.OriginalString, response.Headers.ETag!.Tag);
    }

    private static HttpRequestMessage Rename(string location, string name, string? ifMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, U(location)) { Content = Json($"{{\"name\":\"{name}\"}}") };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return request;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*")]
    [InlineData("\"x\", *")]
    public async Task Missing_or_wildcard_if_match_is_428(string? ifMatch)
    {
        using var client = await _host.CreateBrowserClientAsync();
        var (location, _) = await CreateWithTag(client);

        using var response = await client.SendAsync(Rename(location, "v2", ifMatch), Ct);

        await AssertProblem(response, HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
    }

    [Fact]
    public async Task Current_tag_succeeds_and_returns_the_new_tag_then_the_old_tag_is_412()
    {
        using var client = await _host.CreateBrowserClientAsync();
        var (location, etag) = await CreateWithTag(client);

        using var first = await client.SendAsync(Rename(location, "v2", etag), Ct);
        using var stale = await client.SendAsync(Rename(location, "v3", etag), Ct);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotEqual(etag, first.Headers.ETag!.Tag);
        await AssertProblem(stale, HttpStatusCode.PreconditionFailed, "VERSION_MISMATCH");

        using var get = await client.GetAsync(U(location), Ct);
        Assert.Equal(first.Headers.ETag!.Tag, get.Headers.ETag!.Tag);
        Assert.Equal("v2", (await get.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("W/{0}")]
    [InlineData("{0}, \"other\"")]
    [InlineData("\"garbage\"")]
    public async Task Weak_listed_or_unknown_tags_are_412(string format)
    {
        using var client = await _host.CreateBrowserClientAsync();
        var (location, etag) = await CreateWithTag(client);

        using var response = await client.SendAsync(Rename(location, "v2", string.Format(System.Globalization.CultureInfo.InvariantCulture, format, etag)), Ct);

        await AssertProblem(response, HttpStatusCode.PreconditionFailed, "VERSION_MISMATCH");
    }

    [Fact]
    public async Task Parallel_updates_with_the_same_tag_let_exactly_one_win()
    {
        using var client = await _host.CreateBrowserClientAsync();
        var (location, etag) = await CreateWithTag(client);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => client.SendAsync(Rename(location, $"p{i}", etag), Ct)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.PreconditionFailed, r.StatusCode));
        foreach (var r in responses)
        {
            r.Dispose();
        }
    }

    // ---------- Idempotency (API-08; in-memory test double, owner decision 3) ----------

    [Theory]
    [InlineData(null)]
    [InlineData("short")]
    [InlineData("has spaces in the key value")]
    public async Task Missing_or_malformed_idempotency_key_is_rejected(string? key)
    {
        using var client = await _host.CreateBrowserClientAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, U(Items(ProbeData.WorkspaceA))) { Content = Json("{\"name\":\"a\",\"status\":\"active\"}") };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        using var response = await client.SendAsync(request, Ct);

        var body = await AssertProblem(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Equal("Idempotency-Key", body.GetProperty("errors")[0].GetProperty("field").GetString());
    }

    [Fact]
    public async Task Same_key_same_payload_returns_the_same_resource_and_different_payload_is_409()
    {
        using var client = await _host.CreateBrowserClientAsync();
        const string key = "same-key-0000000001";

        using var first = await client.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"a\",\"status\":\"active\"}", key), Ct);
        // Same canonical payload, different member order and whitespace.
        using var retry = await client.SendAsync(Create(ProbeData.WorkspaceA, "{ \"status\": \"active\", \"name\": \"a\" }", key), Ct);
        using var changed = await client.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"b\",\"status\":\"active\"}", key), Ct);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(
            (await first.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid(),
            (await retry.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid());
        await AssertProblem(changed, HttpStatusCode.Conflict, "IDEMPOTENCY_CONFLICT");
        Assert.Equal(1, _host.Data.CreateCount);
    }

    [Fact]
    public async Task Keys_are_isolated_per_workspace_and_per_actor()
    {
        using var memberAb = await _host.CreateBrowserClientAsync("member-ab");
        using var memberA = await _host.CreateBrowserClientAsync("member-a");
        const string key = "shared-key-00000001";

        using var a = await memberAb.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"a\",\"status\":\"active\"}", key), Ct);
        using var b = await memberAb.SendAsync(Create(ProbeData.WorkspaceB, "{\"name\":\"other\",\"status\":\"active\"}", key), Ct);
        using var otherActor = await memberA.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"other\",\"status\":\"active\"}", key), Ct);

        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.Equal(HttpStatusCode.Created, b.StatusCode);
        Assert.Equal(HttpStatusCode.Created, otherActor.StatusCode);
        Assert.Equal(3, _host.Data.CreateCount);
    }

    [Fact]
    public async Task Replay_into_an_unauthorized_workspace_is_not_found_not_a_receipt()
    {
        using var memberAb = await _host.CreateBrowserClientAsync("member-ab");
        using var memberA = await _host.CreateBrowserClientAsync("member-a");
        const string key = "replay-key-00000001";
        using var created = await memberAb.SendAsync(Create(ProbeData.WorkspaceB, "{\"name\":\"a\",\"status\":\"active\"}", key), Ct);

        using var response = await memberA.SendAsync(Create(ProbeData.WorkspaceB, "{\"name\":\"a\",\"status\":\"active\"}", key), Ct);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await AssertProblem(response, HttpStatusCode.NotFound, "NOT_FOUND");
    }

    [Fact]
    public async Task Concurrent_requests_with_one_key_create_exactly_once()
    {
        using var client = await _host.CreateBrowserClientAsync();
        const string key = "concurrent-key-0001";

        var responses = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            client.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"a\",\"status\":\"active\"}", key), Ct)));

        Assert.Equal(1, _host.Data.CreateCount);
        Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.Created);
        foreach (var response in responses.Where(r => r.StatusCode != HttpStatusCode.Created))
        {
            await AssertProblem(response, HttpStatusCode.Conflict, "OPERATION_IN_PROGRESS");
        }

        foreach (var r in responses)
        {
            r.Dispose();
        }
    }

    [Fact]
    public async Task Without_an_active_postgres_unit_of_work_idempotent_writes_fail_closed()
    {
        // The shipped API host now uses the durable store (ADR-014 A3 switch). Here the PostgreSQL unit of work is
        // never active (the in-memory probe uses a double), so the durable store reports Unavailable: 503, no effect.
        await using var production = await TestApiHost.StartAsync(withIdempotencyDouble: false);
        using var client = await production.CreateBrowserClientAsync();

        using var response = await client.SendAsync(Create(ProbeData.WorkspaceA, "{\"name\":\"a\",\"status\":\"active\"}", "fail-closed-key-0001"), Ct);

        await AssertProblem(response, HttpStatusCode.ServiceUnavailable, "SERVICE_UNAVAILABLE");
        Assert.Equal(0, production.Data.CreateCount);
    }

    // ---------- Cursor pagination (API-23) ----------

    private async Task<JsonElement> List(HttpClient client, Guid workspace, string query)
    {
        using var response = await client.GetAsync(U(Items(workspace) + query), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    [Fact]
    public async Task Pages_walk_the_whole_list_without_duplicates()
    {
        using var client = await _host.CreateBrowserClientAsync();
        for (var i = 0; i < 5; i++)
        {
            await CreateItem(client, ProbeData.WorkspaceA, $"a{i}");
        }

        await CreateItem(client, ProbeData.WorkspaceB, "b0");

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await List(client, ProbeData.WorkspaceA, "?limit=2" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!));
            cursor = page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(["a0", "a1", "a2", "a3", "a4"], seen);
    }

    public static TheoryData<string> Substitutions => ["workspace", "filter", "actor", "tampered"];

    [Theory]
    [MemberData(nameof(Substitutions))]
    public async Task Cursor_substituted_between_tenants_filters_or_actors_is_rejected(string substitution)
    {
        using var memberAb = await _host.CreateBrowserClientAsync("member-ab");
        using var memberA = await _host.CreateBrowserClientAsync("member-a");
        for (var i = 0; i < 3; i++)
        {
            await CreateItem(memberAb, ProbeData.WorkspaceA, $"a{i}");
            await CreateItem(memberAb, ProbeData.WorkspaceB, $"b{i}");
        }

        var cursor = (await List(memberAb, ProbeData.WorkspaceA, "?limit=1&status=active")).GetProperty("nextCursor").GetString()!;
        var (client, path) = substitution switch
        {
            // member-ab may read B, but not with A's cursor.
            "workspace" => (memberAb, Items(ProbeData.WorkspaceB) + "?limit=1&status=active&cursor="),
            "filter" => (memberAb, Items(ProbeData.WorkspaceA) + "?limit=1&cursor="),
            "actor" => (memberA, Items(ProbeData.WorkspaceA) + "?limit=1&status=active&cursor="),
            _ => (memberAb, Items(ProbeData.WorkspaceA) + "?limit=1&status=active&cursor=x"),
        };

        using var response = await client.GetAsync(U(path + Uri.EscapeDataString(cursor)), Ct);

        // AssertProblem also proves the body has only Problem members: no items leak.
        await AssertProblem(response, HttpStatusCode.BadRequest, "INVALID_CURSOR");
    }

    [Theory]
    [InlineData("?limit=0")]
    [InlineData("?limit=101")]
    [InlineData("?limit=abc")]
    public async Task Out_of_range_limits_are_validation_problems(string query)
    {
        using var client = await _host.CreateBrowserClientAsync();

        using var response = await client.GetAsync(U(Items(ProbeData.WorkspaceA) + query), Ct);

        await AssertProblem(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    [Fact]
    public async Task Unauthorized_workspace_list_is_not_found_even_with_a_valid_cursor_shape()
    {
        using var client = await _host.CreateBrowserClientAsync("member-a");

        using var response = await client.GetAsync(U(Items(ProbeData.WorkspaceC) + "?cursor=abc"), Ct);

        await AssertProblem(response, HttpStatusCode.NotFound, "NOT_FOUND");
    }
}
