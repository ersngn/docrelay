using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02 matrix rows on the real pipeline (TestServer; the transport rows run on real Kestrel elsewhere): AUZ-1, ISO-1, PER-1,
/// KEY-1, KEY-2, ETG-1, ETG-5, PRE-1(+), IDM-2, IDM-3, IDM-10, META-2, SCAN-1, RL-1, the TestServer part of ADM-1a/1c/1d,
/// AUZ-L, ADM-7/7b (lookup failure and hang), NM-1, NM-1b and ADM-8. Expectations come from design §7, §8, §20.7, §20.13,
/// §21.6, §22 and the contract.
/// </summary>
public sealed class TemplateMatrixTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private TemplateTestKit kit = null!;

    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplateMatrixTests), probe: true);

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------- AUZ-1, ISO-1 ----------

    public static TheoryData<string> Actors => new() { "owner", "admin", "member", "viewer", "non-member", "anonymous" };

    [Theory]
    [MemberData(nameof(Actors))]
    public async Task AUZ_1_nine_operations_by_role(string actor)
    {
        // A template with a published version P and an open draft D.
        var (id, _) = await kit.TemplateAsync("T", "D", Field("a", 0));
        var (published, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, published);
        using (var view = await kit.GetAsync(kit.Owner.Browser, id))
        using (var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var browser = actor switch
        {
            "owner" => kit.Owner.Browser,
            "admin" or "member" or "viewer" => (await kit.MemberAsync(actor)).Browser,
            "non-member" => (await kit.Workspaces.SignedInUserAsync(kit.Host)).Browser,
            _ => await AnonymousAsync(),
        };
        var (draft, draftTag, _) = await kit.DraftAsync(id);
        using var current = await kit.GetAsync(kit.Owner.Browser, id);
        var templateTag = ETag(current);

        var (read, readDraft, write) = actor switch
        {
            "owner" or "admin" or "member" => (HttpStatusCode.OK, HttpStatusCode.OK, true),
            "viewer" => (HttpStatusCode.OK, HttpStatusCode.Forbidden, false),
            "non-member" => (HttpStatusCode.NotFound, HttpStatusCode.NotFound, false),
            _ => (HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, false),
        };
        var denied = actor switch { "viewer" => HttpStatusCode.Forbidden, "non-member" => HttpStatusCode.NotFound, _ => HttpStatusCode.Unauthorized };

        async Task Expect(Task<HttpResponseMessage> call, HttpStatusCode expected, string operation)
        {
            using var response = await call;
            Assert.True(expected == response.StatusCode, $"{actor} {operation}: expected {(int)expected}, got {(int)response.StatusCode}");
        }

        await Expect(kit.ListAsync(browser), read, "listTemplates");
        await Expect(kit.GetAsync(browser, id), read, "getTemplate");
        await Expect(kit.ListVersionsAsync(browser, id), read, "listTemplateVersions");
        await Expect(kit.GetVersionAsync(browser, id, published), read, "getTemplateVersion (published)");
        await Expect(kit.GetDraftAsync(browser, id), readDraft, "getTemplateDraft");
        await Expect(kit.GetVersionAsync(browser, id, draft), readDraft, "getTemplateVersion (draft)");
        await Expect(kit.ReplaceAsync(browser, id, FieldsBody(Field("b", 0)), draftTag), write ? HttpStatusCode.OK : denied, "replaceTemplateFields");
        await Expect(kit.PatchAsync(browser, id, """{"name":"Renamed"}""", templateTag), write ? HttpStatusCode.OK : denied, "updateTemplateMetadata");
        using (var fresh = await kit.GetAsync(kit.Owner.Browser, id))
        {
            // An open draft exists: an authorized caller reaches the handler's 409; others are refused first.
            await Expect(kit.CreateDraftAsync(browser, id, ETag(fresh)), write ? HttpStatusCode.Conflict : denied, "createTemplateDraft");
        }

        await Expect(kit.CreateAsync(browser, CreateBody("New", null, Field("a", 0))), write ? HttpStatusCode.Created : denied, "createTemplate");
    }

    [Fact]
    public async Task ISO_1_another_workspace_never_reaches_these_templates_through_its_own_path()
    {
        var (id, templateTag) = await kit.TemplateAsync("Secret", "S", Field("a", 0));
        var (draft, draftTag, _) = await kit.DraftAsync(id);
        var (other, otherWorkspace) = await kit.OtherWorkspaceAsync();
        foreach (var (operation, call) in new (string, Func<Task<HttpResponseMessage>>)[]
        {
            ("get", () => kit.GetAsync(other.Browser, id, otherWorkspace)),
            ("patch", () => kit.PatchAsync(other.Browser, id, """{"name":"x"}""", templateTag, otherWorkspace)),
            ("draft", () => kit.GetDraftAsync(other.Browser, id, otherWorkspace)),
            ("replace", () => kit.ReplaceAsync(other.Browser, id, FieldsBody(), draftTag, otherWorkspace)),
            ("create draft", () => kit.CreateDraftAsync(other.Browser, id, templateTag, null, otherWorkspace)),
            ("versions", () => kit.ListVersionsAsync(other.Browser, id, "", otherWorkspace)),
            ("version", () => kit.GetVersionAsync(other.Browser, id, draft, otherWorkspace)),
        })
        {
            using var response = await call();
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{operation}: {(int)response.StatusCode}");
            Assert.DoesNotContain("Secret", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using var list = await kit.ListAsync(other.Browser, "", otherWorkspace);
        Assert.Equal(0, (await JsonAsync(list)).GetProperty("items").GetArrayLength());
        Assert.Equal("Secret", await Admin.ScalarAsync<string>(kit.Db, "SELECT name FROM templates.templates WHERE id = $1", id));
    }

    // ---------- PER-1, KEY-1, KEY-2 ----------

    private static readonly string[] SixTypes =
    [
        """{"fieldKey":"f","label":"File","isRequired":true,"position":0,"type":"file","config":{"schemaVersion":1,"maxFiles":2,"maxBytes":1000,"allowedMime":["application/pdf","text/csv"]}}""",
        """{"fieldKey":"s","label":"Short","helpText":"Help","isRequired":false,"position":1,"type":"short_text","config":{"schemaVersion":1,"minLength":0,"maxLength":200}}""",
        """{"fieldKey":"l","label":"Long","isRequired":true,"position":2,"type":"long_text","config":{"schemaVersion":1,"minLength":5,"maxLength":5000}}""",
        """{"fieldKey":"n","label":"Number","isRequired":true,"position":3,"type":"number","config":{"schemaVersion":1,"min":-1.50,"max":10,"scale":2}}""",
        """{"fieldKey":"d","label":"Date","isRequired":true,"position":4,"type":"date","config":{"schemaVersion":1,"min":"2024-02-29","max":"2026-12-31"}}""",
        """{"fieldKey":"c","label":"Choice","isRequired":true,"position":5,"type":"single_choice","config":{"schemaVersion":1,"options":[{"value":"a","label":"A"},{"value":"b","label":"B"}]}}""",
    ];

    [Fact]
    public async Task PER_1_six_types_round_trip_byte_equal_in_a_new_session_in_position_order()
    {
        var (id, _) = await kit.TemplateAsync("Six", null, [.. SixTypes.Reverse()]);
        var (_, tag, first) = await kit.DraftAsync(id);
        var reader = await kit.MemberAsync("member");
        using var again = await kit.GetDraftAsync(reader.Browser, id);
        var second = await JsonAsync(again);
        Assert.Equal(first.GetProperty("fields").GetRawText(), second.GetProperty("fields").GetRawText());
        Assert.Equal(["f", "s", "l", "n", "d", "c"], second.GetProperty("fields").EnumerateArray().Select(static f => f.GetProperty("fieldKey").GetString()).ToArray());

        // The emitted (canonical) list replaced back is a fixed point: the same bytes again.
        using var replaced = await kit.ReplaceAsync(kit.Owner.Browser, id, "{\"fields\":" + second.GetProperty("fields").GetRawText() + "}", tag);
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(second.GetProperty("fields").GetRawText(), (await JsonAsync(replaced)).GetProperty("fields").GetRawText());
    }

    [Theory]
    [InlineData("0,0", "fields[1].position")]
    [InlineData("0,2", "fields[1].position")]
    [InlineData("1,2", "fields[1].position")] // design §6 rule 2: position >= n at the later index
    public async Task KEY_1_positions_must_be_a_permutation_from_zero(string positions, string path)
    {
        var p = positions.Split(',').Select(int.Parse).ToArray();
        using var response = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", p[0]), Field("b", p[1])));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(path, (await JsonAsync(response)).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KEY_1_zero_and_one_hundred_fields_are_valid()
    {
        using (var none = await kit.CreateAsync(kit.Owner.Browser, CreateBody("Empty")))
        {
            Assert.Equal(HttpStatusCode.Created, none.StatusCode);
        }

        using var hundred = await kit.CreateAsync(kit.Owner.Browser, CreateBody("Full", null, [.. Enumerable.Range(0, 100).Select(static i => Field($"k{i}", i))]));
        Assert.Equal(HttpStatusCode.Created, hundred.StatusCode);
    }

    [Fact]
    public async Task KEY_2_a_relation_error_hides_the_list_rules()
    {
        var invalid = """{"fieldKey":"a","label":"N","isRequired":true,"position":0,"type":"number","config":{"schemaVersion":1,"min":5,"max":1,"scale":0}}""";
        using var response = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, invalid, Field("a", 1)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var text = (await JsonAsync(response)).GetRawText();
        Assert.Contains("fields[0].config", text, StringComparison.Ordinal);
        Assert.DoesNotContain("fields[1].fieldKey", text, StringComparison.Ordinal); // the duplicate key is not reported
    }

    // ---------- ETG-1, ETG-5 ----------

    [Fact]
    public async Task ETG_1_missing_or_wildcard_If_Match_is_428_before_any_lookup_or_reservation()
    {
        var template = await TemplateFixtures.SeedTemplateAsync(kit.Db, kit.WorkspaceId);
        await TemplateFixtures.SeedVersionAsync(kit.Db, kit.WorkspaceId, template, 1, published: false);
        foreach (var ifMatch in new string?[] { null, "*" })
        {
            using var patch = await kit.PatchAsync(kit.Owner.Browser, template, """{"name":"x"}""", ifMatch);
            using var replace = await kit.ReplaceAsync(kit.Owner.Browser, template, FieldsBody(), ifMatch);
            using var draft = await kit.CreateDraftAsync(kit.Owner.Browser, template, ifMatch);
            Assert.Equal((HttpStatusCode.PreconditionRequired, HttpStatusCode.PreconditionRequired, HttpStatusCode.PreconditionRequired),
                (patch.StatusCode, replace.StatusCode, draft.StatusCode));
        }

        Assert.Equal((0, 0L, 0), (kit.Probe.Lookups, kit.Probe.MaxBytes, kit.Probe.MaxSlots));
    }

    [Fact]
    public async Task ETG_5_and_6_7_draft_creation_keeps_the_view_and_a_cleared_draft_description_is_omitted()
    {
        var (id, _) = await kit.TemplateAsync("T", "Published text", Field("a", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        using var before = await kit.GetAsync(kit.Owner.Browser, id);
        var tag = ETag(before);
        var text = await before.Content.ReadAsStringAsync(Ct);

        using (var noDraft = await kit.PatchAsync(kit.Owner.Browser, id, """{"description":"Published text"}""", tag))
        {
            Assert.Equal(HttpStatusCode.Conflict, noDraft.StatusCode); // §6.7: a description needs an open draft
        }

        using (var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, tag))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        using (var after = await kit.GetAsync(kit.Owner.Browser, id))
        {
            Assert.Equal((tag, text), (ETag(after), await after.Content.ReadAsStringAsync(Ct))); // byte-identical, same tag
        }

        using var cleared = await kit.PatchAsync(kit.Owner.Browser, id, """{"description":""}""", tag);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.False((await JsonAsync(cleared)).TryGetProperty("description", out _)); // never falls back to the published text
    }

    // ---------- PRE-1 ----------

    [Fact]
    public async Task PRE_1_cheap_rejections_in_order_and_before_any_lookup()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var lookups = kit.Probe.Lookups;
        var plain = new Dictionary<string, string>();

        // createTemplate: 400 Idempotency-Key before the 400 media type.
        using (var r = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawJson(CreateBody(), "text/plain")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("Idempotency-Key", (await JsonAsync(r)).GetRawText(), StringComparison.Ordinal);
        }

        // replaceTemplateFields and updateTemplateMetadata: 428 before the 400 media type.
        using (var r = await kit.Owner.Browser.SendAsync(HttpMethod.Put, $"{kit.Path()}/{id:D}/draft", new RawJson(FieldsBody(), "text/plain")))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, r.StatusCode);
        }

        using (var r = await kit.Owner.Browser.SendAsync(HttpMethod.Patch, $"{kit.Path()}/{id:D}", new RawJson("{}", "text/plain")))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, r.StatusCode);
        }

        // The 400 media type before the 413 declared length (createTemplate) and before 400 TOO_LONG (metadata).
        var huge = new byte[16_777_217];
        using (var r = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawBytes(huge, "text/plain"),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("\"body\"", (await JsonAsync(r)).GetRawText(), StringComparison.Ordinal);
        }

        using (var r = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawBytes(huge),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode); // declared length over C-9
        }

        using (var r = await kit.Owner.Browser.SendAsync(HttpMethod.Patch, $"{kit.Path()}/{id:D}", new RawBytes(new byte[40_000], "text/plain"),
            headers: new Dictionary<string, string> { ["If-Match"] = templateTag }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("INVALID_FORMAT", (await JsonAsync(r)).GetRawText(), StringComparison.Ordinal);
        }

        Assert.Equal(lookups, kit.Probe.Lookups); // every cheap rejection before the membership lookup

        // An unsupported method: 403 without a token, 404 with a session and token (never 401 or 405).
        using (var r = await kit.Owner.Browser.SendAsync(HttpMethod.Delete, $"{kit.Path()}/{id:D}", null, withCsrf: false))
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        using (var r = await kit.Owner.Browser.SendAsync(HttpMethod.Delete, $"{kit.Path()}/{id:D}", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        // updateTemplateMetadata: a non-member with a whitespace-only name is 404 (authorization before member rules).
        var outsider = await kit.Workspaces.SignedInUserAsync(kit.Host);
        using (var r = await kit.PatchAsync(outsider.Browser, id, """{"name":"   "}""", templateTag))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        _ = draftTag;
        _ = plain;
    }

    [Fact]
    public async Task PRE_1_the_principal_slot_bound_429_precedes_a_non_members_404_and_a_same_key_replay()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var key = NewKey();
        using (var first = await kit.CreateAsync(kit.Owner.Browser, CreateBody("U", null, Field("a", 0)), key))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        var outsider = await kit.Workspaces.SignedInUserAsync(kit.Host);
        foreach (var (user, call) in new (Guid, Func<Task<HttpResponseMessage>>)[]
        {
            (outsider.UserId, () => kit.ReplaceAsync(outsider.Browser, id, FieldsBody(), "\"t\"")),
            (kit.Owner.UserId, () => kit.CreateAsync(kit.Owner.Browser, CreateBody("U", null, Field("a", 0)), key)),
        })
        {
            var gate = kit.Host.Services.GetRequiredService<IResourceAdmission>();
            var slots = new List<IDisposable>();
            for (var i = 0; i < 2; i++)
            {
                var (outcome, slot) = await gate.AcquireTransactionSlotAsync("templates", Principal(user), AccountingKey.Workspace(Guid.NewGuid()), SlotKind.Dispatch, Ct);
                Assert.Equal(AdmissionOutcome.Granted, outcome);
                slots.Add(slot!);
            }

            using (var response = await call())
            {
                Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);
            }

            slots.ForEach(static s => s.Dispose());
        }
    }

    // ---------- IDM-2, IDM-3, IDM-10 ----------

    [Fact]
    public async Task IDM_2_a_changed_If_Match_or_a_permuted_array_is_a_conflict()
    {
        var key = NewKey();
        var body = CreateBody("T", null, Field("a", 0), Field("b", 1));
        using (var first = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawJson(body),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = key, ["If-Match"] = "\"one\"" }))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        using (var changed = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawJson(body),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = key, ["If-Match"] = "\"two\"" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
            Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(changed));
        }

        using var permuted = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawJson(CreateBody("T", null, Field("b", 1), Field("a", 0))),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = key, ["If-Match"] = "\"one\"" });
        Assert.Equal(HttpStatusCode.Conflict, permuted.StatusCode);
    }

    [Fact]
    public async Task IDM_3_a_replay_returns_the_current_state_and_rechecks_access()
    {
        var member = await kit.MemberAsync("member");
        var key = NewKey();
        Guid id;
        string tag;
        using (var first = await kit.CreateAsync(member.Browser, CreateBody("Before", null, Field("a", 0)), key))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            id = (await JsonAsync(first)).GetProperty("id").GetGuid();
            tag = ETag(first);
        }

        using (var renamed = await kit.PatchAsync(kit.Owner.Browser, id, """{"name":"After"}""", tag))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        using (var replay = await kit.CreateAsync(member.Browser, CreateBody("Before", null, Field("a", 0)), key))
        {
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
            Assert.Equal("After", (await JsonAsync(replay)).GetProperty("name").GetString()); // the current representation
        }

        await Admin.ExecAsync(kit.Db, "UPDATE workspace.memberships SET role = 'viewer' WHERE user_id = $1", member.UserId);
        using (var downgraded = await kit.CreateAsync(member.Browser, CreateBody("Before", null, Field("a", 0)), key))
        {
            Assert.Equal(HttpStatusCode.Forbidden, downgraded.StatusCode);
        }

        await Admin.ExecAsync(kit.Db, "UPDATE workspace.memberships SET status = 'removed' WHERE user_id = $1", member.UserId);
        using var revoked = await kit.CreateAsync(member.Browser, CreateBody("Before", null, Field("a", 0)), key);
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
    }

    [Fact]
    public async Task IDM_10_If_Match_is_bound_after_normalization()
    {
        var key = NewKey();
        var body = CreateBody("T", null, Field("a", 0));
        using (var first = await kit.CreateAsync(kit.Owner.Browser, body, key))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        using (var wildcard = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawJson(body),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = key, ["If-Match"] = "*" }))
        {
            Assert.Equal(HttpStatusCode.Created, wildcard.StatusCode); // absent and * are equal
        }

        var other = NewKey();
        using (var x = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawJson(body),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = other, ["If-Match"] = "\"x\"" }))
        {
            Assert.Equal(HttpStatusCode.Created, x.StatusCode);
        }

        using var y = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawJson(body),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = other, ["If-Match"] = "\"y\"" });
        Assert.Equal(HttpStatusCode.Conflict, y.StatusCode); // different stray values differ
    }

    // ---------- META-2 ----------

    [Fact]
    public async Task META_2_the_metadata_body_is_bounded_with_and_without_a_declared_length()
    {
        var (id, tag) = await kit.TemplateAsync("T", "D", Field("a", 0));
        byte[] Padded(int size)
        {
            var core = Encoding.UTF8.GetBytes("""{"name":"Bounded"}""");
            var body = new byte[size];
            Array.Fill(body, (byte)' ');
            core.AsSpan(0, core.Length - 1).CopyTo(body);
            body[^1] = (byte)'}';
            return body;
        }

        async Task<HttpResponseMessage> Send(SessionBrowser browser, HttpContent content, string ifMatch) =>
            await browser.SendAsync(HttpMethod.Patch, $"{kit.Path()}/{id:D}", new RawContent(content), headers: new Dictionary<string, string> { ["If-Match"] = ifMatch });

        using (var atBound = await Send(kit.Owner.Browser, Json(Padded(32_768)), tag))
        {
            Assert.Equal(HttpStatusCode.OK, atBound.StatusCode);
            tag = ETag(atBound);
        }

        using (var chunkedAtBound = await Send(kit.Owner.Browser, Json(Padded(32_768), chunked: true), tag))
        {
            Assert.Equal(HttpStatusCode.OK, chunkedAtBound.StatusCode); // a no-op: same name
        }

        foreach (var chunked in new[] { false, true })
        {
            using var past = await Send(kit.Owner.Browser, Json(Padded(32_769), chunked), tag);
            Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
            Assert.Contains("TOO_LONG", (await JsonAsync(past)).GetRawText(), StringComparison.Ordinal);
        }

        foreach (var (raw, code) in new[] { ("not json", "INVALID_FORMAT"), ("""{"description":null}""", "INVALID_FORMAT"), ("{}", "INVALID") })
        {
            using var bad = await Send(kit.Owner.Browser, Json(Encoding.UTF8.GetBytes(raw)), tag);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains($"\"{code}\"", (await JsonAsync(bad)).GetRawText(), StringComparison.Ordinal);
        }

        var outsider = await kit.Workspaces.SignedInUserAsync(kit.Host);
        using var foreign = await Send(outsider.Browser, Json(Padded(40_000)), tag);
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode); // the bound applies regardless of workspace
    }

    // ---------- SCAN-1 ----------

    [Fact]
    public void SCAN_1_no_T02_endpoint_carries_size_or_accepts_metadata()
    {
        var endpoints = kit.Host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(static e => e.RoutePattern.RawText?.Contains("/workspaces/{workspaceId:guid}/templates", StringComparison.Ordinal) == true).ToList();
        Assert.Equal(12, endpoints.Count); // T02's nine plus T03's publish, archive and duplicate
        Assert.All(endpoints, static e =>
        {
            Assert.Empty(e.Metadata.GetOrderedMetadata<IRequestSizeLimitMetadata>());
            Assert.Empty(e.Metadata.GetOrderedMetadata<IAcceptsMetadata>());
        });
    }

    // ---------- RL-1, ADM-1a/1c/1d (TestServer part) ----------

    [Fact]
    public async Task RL_1_the_per_route_limit_refuses_before_any_lookup_or_admission()
    {
        await using var limited = await TemplateTestKit.CreateAsync(fixture, nameof(RL_1_the_per_route_limit_refuses_before_any_lookup_or_admission),
            new Dictionary<string, string?> { ["Templates:RateLimits:CreateTemplate:PermitLimit"] = "1", ["Templates:RateLimits:CreateTemplate:WindowSeconds"] = "3600" },
            probe: true);
        using (var first = await limited.CreateAsync(limited.Owner.Browser, CreateBody("T", null, Field("a", 0))))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        var lookups = limited.Probe.Lookups;
        var bytes = limited.Gate.Snapshot("templates").Bytes;
        using var refused = await limited.Owner.Browser.SendAsync(HttpMethod.Post, limited.Path(), new RawBytes(RequirementFieldBodies.Padded(16_777_216)),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() });
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.NotNull(refused.Headers.RetryAfter);
        Assert.Equal((lookups, bytes), (limited.Probe.Lookups, limited.Gate.Snapshot("templates").Bytes));
    }

    [Fact]
    public async Task ADM_1a_1c_1d_anonymous_callers_get_401_before_any_lookup_gate_or_slot()
    {
        var (id, tag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var lookups = kit.Probe.Lookups;
        var anonymous = await AnonymousAsync();
        var maximal = RequirementFieldBodies.Padded(16_777_216);
        var keyed = new Dictionary<string, string> { ["Idempotency-Key"] = NewKey(), ["If-Match"] = tag };
        foreach (var (method, path) in new[] { (HttpMethod.Post, kit.Path()), (HttpMethod.Put, $"{kit.Path()}/{id:D}/draft"), (HttpMethod.Patch, $"{kit.Path()}/{id:D}") })
        {
            using var json = await anonymous.SendAsync(method, path, new RawBytes(maximal), headers: keyed);
            Assert.Equal(HttpStatusCode.Unauthorized, json.StatusCode);
            using var form = await anonymous.SendAsync(method, path, new RawJson("a=b", "application/x-www-form-urlencoded"), headers: keyed);
            Assert.Equal(HttpStatusCode.Unauthorized, form.StatusCode); // not 415: no Accepts metadata
        }

        using (var draft = await anonymous.SendAsync(HttpMethod.Post, $"{kit.Path()}/{id:D}/draft", null, headers: keyed))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, draft.StatusCode);
        }

        foreach (var path in new[] { $"{kit.Path()}/{id:D}/draft", $"{kit.Path()}/{id:D}/versions", $"{kit.Path()}/{id:D}/versions/{Guid.NewGuid():D}", kit.Path(), $"{kit.Path()}/{id:D}" })
        {
            using var read = await anonymous.SendAsync(HttpMethod.Get, path, null);
            Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
        }

        Assert.Equal(lookups, kit.Probe.Lookups);
        var s = kit.Gate.Snapshot("templates");
        Assert.Equal((0L, 0, 0), (s.Bytes, s.Slots, s.MetadataSlots));
    }

    // ---------- AUZ-L, ADM-7, ADM-7b ----------

    [Fact]
    public async Task AUZ_L_the_lookup_never_authorizes()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);

        // The lookup says "member", the authorizer denies.
        kit.Probe.LookupOverride = _ => MembershipLookupResult.Member;
        var outsider = await kit.Workspaces.SignedInUserAsync(kit.Host);
        using (var r = await kit.GetDraftAsync(outsider.Browser, id))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        var viewer = await kit.MemberAsync("viewer");
        using (var r = await kit.ReplaceAsync(viewer.Browser, id, FieldsBody(), draftTag))
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        // The lookup says "non-member", the authorizer allows: 200. A write's reservation (taken before authorization) is
        // keyed U; a read keys its pre-authorization metadata slot U and its reservation to the authorized workspace (ACC-2).
        kit.Probe.LookupOverride = _ => MembershipLookupResult.NotMember;
        var writeParked = kit.Probe.Park(ProbePoint.BeforeWrite);
        var write = kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("b", 0)), draftTag);
        await writeParked.Reached.WaitAsync(Ct);
        var duringWrite = kit.Gate.Snapshot("templates");
        Assert.True(duringWrite.UnattributedBytes > 0 && duringWrite.WorkspaceBytes.Count == 0, "the write was not keyed U");
        writeParked.Release();
        using (var r = await write)
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        kit.Probe.Off(ProbePoint.BeforeWrite);
        var measured = kit.Probe.Park(ProbePoint.AfterMeasure);
        var loading = kit.Probe.Park(ProbePoint.BeforeLoad);
        var read = kit.GetDraftAsync(kit.Owner.Browser, id);
        await measured.Reached.WaitAsync(Ct);
        Assert.Equal(1, kit.Gate.Snapshot("templates").UnattributedMetadataSlots);
        measured.Release();
        await loading.Reached.WaitAsync(Ct);
        var duringRead = kit.Gate.Snapshot("templates");
        Assert.True(duringRead.UnattributedBytes == 0 && duringRead.WorkspaceBytes.ContainsKey(kit.WorkspaceId), "the read reservation was not keyed to the workspace");
        loading.Release();
        using (var r = await read)
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        kit.Probe.LookupOverride = null;
        _ = templateTag;
    }

    [Fact]
    public async Task ADM_7_a_failing_or_hanging_lookup_falls_back_to_U_with_an_unchanged_response()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        kit.Probe.On(ProbePoint.Lookup, static (_, _) => throw new InvalidOperationException("synthetic control-plane failure"));
        using (var failed = await kit.GetDraftAsync(kit.Owner.Browser, id))
        {
            Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        }

        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Probe.On(ProbePoint.Lookup, (_, _) => hang.Task); // ignores its own token: the permit stays held
        var coalescer = kit.Host.Services.GetRequiredService<MembershipLookupCoalescer>();
        using (var hung = await kit.GetDraftAsync(kit.Owner.Browser, id))
        {
            Assert.Equal(HttpStatusCode.OK, hung.StatusCode); // proceeded at the 250 ms request wait, keyed U
        }

        Assert.Equal(1, coalescer.Snapshot().Running); // the abandoned query keeps its permit until it ends
        kit.Probe.Off(ProbePoint.Lookup);
        hang.SetResult();
        for (var i = 0; i < 200 && coalescer.Snapshot().Running > 0; i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.Equal(0, coalescer.Snapshot().Running);
    }

    // ---------- NM-1, NM-1b, ADM-8 ----------

    [Fact]
    public async Task NM_1_and_1b_non_members_naming_a_victim_see_the_same_responses_and_never_charge_it()
    {
        var (id, tag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var outsider = await kit.Workspaces.SignedInUserAsync(kit.Host);
        async Task<(HttpStatusCode, string?)> ProbeAsync()
        {
            using var write = await kit.ReplaceAsync(outsider.Browser, id, FieldsBody(Field("b", 0)), "\"x\"");
            using var read = await kit.GetDraftAsync(outsider.Browser, id);
            Assert.Equal(write.StatusCode, read.StatusCode);
            return (read.StatusCode, read.Headers.RetryAfter?.ToString());
        }

        var idle = await ProbeAsync();
        Assert.Equal(HttpStatusCode.NotFound, idle.Item1);
        var victim = AccountingKey.Workspace(kit.WorkspaceId);
        using var a = await kit.HoldAsync(120 * MiB, "victim-member-a", victim);
        using var b = await kit.HoldAsync(120 * MiB, "victim-member-b", victim); // V at W_cap
        var gate = kit.Host.Services.GetRequiredService<IResourceAdmission>();
        var slots = new List<IDisposable>();
        foreach (var principal in new[] { "victim-member-a", "victim-member-b" })
        {
            for (var i = 0; i < 2; i++)
            {
                var (outcome, slot) = await gate.AcquireTransactionSlotAsync("templates", principal, victim, i == 0 ? SlotKind.Metadata : SlotKind.Dispatch, Ct);
                Assert.Equal(AdmissionOutcome.Granted, outcome);
                slots.Add(slot!);
            }
        }

        var before = kit.Gate.Snapshot("templates");
        var full = await ProbeAsync(); // V at its byte cap, slot cap and metadata share
        Assert.Equal(idle, full);
        var after = kit.Gate.Snapshot("templates");
        Assert.Equal(before.WorkspaceBytes[kit.WorkspaceId], after.WorkspaceBytes[kit.WorkspaceId]);
        Assert.Equal(before.WorkspaceSlots[kit.WorkspaceId], after.WorkspaceSlots[kit.WorkspaceId]);
        slots.ForEach(static s => s.Dispose());
        _ = tag;
    }

    [Fact]
    public async Task ADM_8_the_envelope_holds_across_all_gated_routes_at_once()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        var (other, otherTemplateTag) = await kit.TemplateAsync("U", null, Field("a", 0));
        var (_, otherTag, _) = await kit.DraftAsync(other);
        var users = new[] { kit.Owner, await kit.MemberAsync("member"), await kit.MemberAsync("member"), await kit.MemberAsync("admin") };
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        var calls = new List<Task<HttpResponseMessage>>
        {
            kit.CreateAsync(users[0].Browser, CreateBody("N", null, Field("a", 0))),
            kit.ReplaceAsync(users[1].Browser, other, FieldsBody(Field("z", 0)), otherTag),
            kit.CreateDraftAsync(users[2].Browser, id, ETag(view)),
            kit.GetVersionAsync(users[3].Browser, id, draftId),
            kit.ListVersionsAsync(users[0].Browser, id),
            kit.GetDraftAsync(users[1].Browser, other),
            // T03: publish and duplicate join the envelope (eight gated routes).
            kit.PublishAsync(users[2].Browser, other, otherTag, otherTemplateTag),
            kit.DuplicateAsync(users[3].Browser, id),
        };
        var responses = await Task.WhenAll(calls);
        Assert.All(responses, static r => Assert.True((int)r.StatusCode < 500, $"{(int)r.StatusCode}"));
        foreach (var r in responses)
        {
            r.Dispose();
        }

        Assert.True(kit.Probe.MaxBytes <= 600 * MiB);
    }

    // ---------- helpers ----------

    private async Task<SessionBrowser> AnonymousAsync()
    {
        var browser = await SessionBrowser.OpenAsync(kit.Host);
        await browser.RefreshCsrfAsync(); // a valid anonymous token, allowed Origin, HTTPS (ADM-1a)
        return browser;
    }

    private static string Principal(Guid userId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{BuildingBlocks.Application.Security.ActorAudience.Business}\n{userId}")));

    private static HttpContent Json(byte[] body, bool chunked = false)
    {
        HttpContent content = chunked ? new UnknownLengthContent(body) : new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    /// <summary>A body without <c>Content-Length</c> (sent chunked).</summary>
    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
