using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02 acceptance criteria end to end on the real pipeline (business sessions, CSRF, RLS as the runtime role, durable
/// idempotency): criterion 1 (a draft is saved and reopened), 2 (field keys and positions unique), 3 (authorization and
/// stale versions), with the contract shapes of design \u00a75. Expectations come from the design and the contract.
/// </summary>
public sealed class TemplateApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private TemplateTestKit kit = null!;

    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplateApiTests));

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    [Fact]
    public async Task Criterion_1_a_created_template_and_its_draft_are_saved_and_reopened()
    {
        using var created = await kit.CreateAsync(kit.Owner.Browser, CreateBody("Onboarding", "Bring documents", Field("b", 1), Field("a", 0)));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var view = await JsonAsync(created);
        var id = view.GetProperty("id").GetGuid();
        Assert.Equal(($"/api/v1/workspaces/{kit.WorkspaceId:D}/templates/{id:D}"), created.Headers.Location?.ToString());
        Assert.Equal(("Onboarding", "Bring documents", "draft", JsonValueKind.Null, "1"),
            (view.GetProperty("name").GetString(), view.GetProperty("description").GetString(), view.GetProperty("status").GetString(),
             view.GetProperty("latestPublishedVersionId").ValueKind, view.GetProperty("version").GetString()));
        Assert.Equal("no-store", created.Headers.CacheControl?.ToString());

        // A later request, a new session: the template and its draft are returned unchanged (criterion 1).
        var reader = await kit.MemberAsync("member");
        using var get = await kit.GetAsync(reader.Browser, id);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(ETag(created), ETag(get));
        using var draft = await kit.GetDraftAsync(reader.Browser, id);
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        var body = await JsonAsync(draft);
        Assert.Equal((1, false), (body.GetProperty("revision").GetInt32(), body.GetProperty("published").GetBoolean()));
        Assert.Equal(["a", "b"], body.GetProperty("fields").EnumerateArray().Select(static f => f.GetProperty("fieldKey").GetString()).ToArray()); // position order
    }

    [Fact]
    public async Task Criterion_1_replace_saves_the_list_and_bumps_only_the_draft_tag()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        using var replaced = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("x", 0), Field("y", 1)), draftTag);
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.NotEqual(draftTag, ETag(replaced));
        var body = await JsonAsync(replaced);
        Assert.Equal(draftId, body.GetProperty("id").GetGuid());
        Assert.Equal("2", body.GetProperty("version").GetString());

        using var again = await kit.GetDraftAsync(kit.Owner.Browser, id);
        Assert.Equal(ETag(replaced), ETag(again)); // getTemplateDraft and replace share the version tag
        using var byId = await kit.GetVersionAsync(kit.Owner.Browser, id, draftId);
        Assert.Equal(HttpStatusCode.OK, byId.StatusCode);
        Assert.Equal(ETag(replaced), ETag(byId)); // ETG-4: /draft and /versions/{draft} share the tag
        using var template = await kit.GetAsync(kit.Owner.Browser, id);
        Assert.Equal(templateTag, ETag(template)); // ETG-4: the template tag is unchanged
    }

    [Fact]
    public async Task Criterion_2_duplicate_keys_and_bad_positions_are_422_at_their_paths()
    {
        using var duplicate = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", 0), Field("a", 1)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, duplicate.StatusCode);
        Assert.Equal("DOMAIN_VALIDATION_FAILED", await CodeAsync(duplicate));
        Assert.Contains("fields[1].fieldKey", (await JsonAsync(duplicate)).GetRawText(), StringComparison.Ordinal);

        using var gap = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", 0), Field("b", 2)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, gap.StatusCode);
        Assert.Contains("fields[1].position", (await JsonAsync(gap)).GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.templates WHERE workspace_id = $1", kit.WorkspaceId));
    }

    [Fact]
    public async Task Criterion_3_stale_and_missing_preconditions()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        using var missing = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(), null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        using var wildcard = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(), "*");
        Assert.Equal(HttpStatusCode.PreconditionRequired, wildcard.StatusCode);
        using var wrongKind = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(), templateTag); // ETG-3
        Assert.Equal(HttpStatusCode.PreconditionFailed, wrongKind.StatusCode);
        using var first = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("b", 0)), draftTag);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var stale = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(), draftTag); // ETG-2
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var after = await kit.GetDraftAsync(kit.Owner.Browser, id);
        Assert.Equal(["b"], (await JsonAsync(after)).GetProperty("fields").EnumerateArray().Select(static f => f.GetProperty("fieldKey").GetString()).ToArray());
    }

    [Fact]
    public async Task Criterion_3_permissions_viewer_non_member_and_anonymous()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var viewer = await kit.MemberAsync("viewer");
        using (var list = await kit.ListAsync(viewer.Browser))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        }

        using (var draft = await kit.GetDraftAsync(viewer.Browser, id))
        {
            Assert.Equal(HttpStatusCode.Forbidden, draft.StatusCode);
        }

        using (var create = await kit.CreateAsync(viewer.Browser, CreateBody("V")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        }

        var (other, _) = await kit.OtherWorkspaceAsync();
        using (var foreign = await kit.GetAsync(other.Browser, id))
        {
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }

        using (var foreignPatch = await kit.PatchAsync(other.Browser, id, """{"name":"x"}""", templateTag))
        {
            Assert.Equal(HttpStatusCode.NotFound, foreignPatch.StatusCode);
        }

        var anonymous = await SessionBrowser.OpenAsync(kit.Host);
        using var anonymousGet = await kit.GetDraftAsync(anonymous, id);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousGet.StatusCode);
    }

    [Fact]
    public async Task Metadata_rename_bumps_the_template_tag_and_a_no_op_does_not()
    {
        var (id, tag) = await kit.TemplateAsync("Old", "D");
        using var noOp = await kit.PatchAsync(kit.Owner.Browser, id, """{"name":"Old"}""", tag);
        Assert.Equal(HttpStatusCode.OK, noOp.StatusCode);
        Assert.Equal(tag, ETag(noOp)); // META-1: no bump, no audit
        using var renamed = await kit.PatchAsync(kit.Owner.Browser, id, """{"name":"  New  ","description":"   "}""", tag);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var body = await JsonAsync(renamed);
        Assert.Equal("New", body.GetProperty("name").GetString());
        Assert.False(body.TryGetProperty("description", out _)); // a whitespace-only description clears it (omitted)
        Assert.NotEqual(tag, ETag(renamed));
    }

    [Fact]
    public async Task Metadata_body_rules_OD_T02_19()
    {
        var (id, tag) = await kit.TemplateAsync("T");
        foreach (var (json, code) in new[]
        {
            ("{}", "INVALID"), ("""{"name":null}""", "INVALID_FORMAT"), ("""{"name":"a","name":"b"}""", "INVALID"), ("""{"other":1}""", "INVALID"), ("[]", "INVALID_FORMAT"),
        })
        {
            using var response = await kit.PatchAsync(kit.Owner.Browser, id, json, tag);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains($"\"code\":\"{code}\"", (await JsonAsync(response)).GetRawText(), StringComparison.Ordinal);
        }

        using var tooLong = await kit.Owner.Browser.SendAsync(HttpMethod.Patch, $"{kit.Path()}/{id:D}",
            new RawBytes(System.Text.Encoding.UTF8.GetBytes("{\"name\":\"" + new string(' ', 32760) + "x\"}")), headers: new Dictionary<string, string> { ["If-Match"] = tag });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("\"TOO_LONG\"", (await JsonAsync(tooLong)).GetRawText(), StringComparison.Ordinal);
        using var textPlain = await kit.Owner.Browser.SendAsync(HttpMethod.Patch, $"{kit.Path()}/{id:D}", new RawJson("""{"name":"x"}""", "text/plain"),
            headers: new Dictionary<string, string> { ["If-Match"] = tag });
        Assert.Equal(HttpStatusCode.BadRequest, textPlain.StatusCode);
    }

    [Fact]
    public async Task MT_1_the_media_type_rule_on_field_bodies()
    {
        foreach (var contentType in new[] { "text/plain", "application/x-www-form-urlencoded", "application/merge-patch+json" })
        {
            var body = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(CreateBody("T")));
            body.Headers.TryAddWithoutValidation("Content-Type", contentType);
            using var rejected = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawContent(body),
                headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Contains("\"body\"", (await JsonAsync(rejected)).GetRawText(), StringComparison.Ordinal);
        }

        foreach (var contentType in new[] { "application/json; charset=utf-8", "APPLICATION/JSON" })
        {
            var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(CreateBody("T")));
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            using var accepted = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawContent(content),
                headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() });
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }
    }

    [Fact]
    public async Task IDM_1_equivalent_requests_replay_and_different_ones_conflict()
    {
        var key = NewKey();
        var fieldA = """{"fieldKey":"n","label":"N","isRequired":true,"position":0,"type":"number","config":{"schemaVersion":1,"scale":2,"max":1.50}}""";
        var fieldB = """{"type":"number","position":0,"isRequired":true,"label":"N","fieldKey":"n","config":{"max":1.5,"scale":2,"schemaVersion":1}}""";
        using var first = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, fieldA), key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var replay = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, fieldB), key); // 1.50 = 1.5, reordered members
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal((await JsonAsync(first)).GetProperty("id").GetGuid(), (await JsonAsync(replay)).GetProperty("id").GetGuid());
        using var different = await kit.CreateAsync(kit.Owner.Browser, CreateBody("Other", null, fieldA), key); // IDM-2
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(different));
        Assert.Equal(1, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.templates WHERE workspace_id = $1", kit.WorkspaceId));
    }

    [Fact]
    public async Task IDM_4_a_422_stores_no_receipt_and_a_corrected_retry_with_the_same_key_creates()
    {
        var key = NewKey();
        using var invalid = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", 0), Field("a", 1)), key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(0, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1", kit.WorkspaceId));
        using var corrected = await kit.CreateAsync(kit.Owner.Browser, CreateBody("T", null, Field("a", 0), Field("b", 1)), key);
        Assert.Equal(HttpStatusCode.Created, corrected.StatusCode);
    }

    [Fact]
    public async Task CreateTemplateDraft_needs_a_published_version_and_copies_it()
    {
        var (id, tag) = await kit.TemplateAsync("T", "Described", Field("a", 0));
        using var withDraft = await kit.CreateDraftAsync(kit.Owner.Browser, id, tag);
        Assert.Equal(HttpStatusCode.Conflict, withDraft.StatusCode); // an open draft exists (and nothing is published)

        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        using var template = await kit.GetAsync(kit.Owner.Browser, id);
        var key = NewKey();
        using var created = await kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(template), key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal($"/api/v1/workspaces/{kit.WorkspaceId:D}/templates/{id:D}/draft", created.Headers.Location?.ToString());
        var body = await JsonAsync(created);
        Assert.Equal((2, false), (body.GetProperty("revision").GetInt32(), body.GetProperty("published").GetBoolean()));
        Assert.Equal(["a"], body.GetProperty("fields").EnumerateArray().Select(static f => f.GetProperty("fieldKey").GetString()).ToArray());
        using var replay = await kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(template), key);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(body.GetProperty("id").GetGuid(), (await JsonAsync(replay)).GetProperty("id").GetGuid());
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        Assert.Equal(ETag(template), ETag(view)); // ETG-5: draft creation leaves TemplateView unchanged
        Assert.Equal("Described", (await JsonAsync(view)).GetProperty("description").GetString());
    }

    [Fact]
    public async Task Versions_list_published_only_and_a_viewer_reads_them()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        var viewer = await kit.MemberAsync("viewer");
        using var list = await kit.ListVersionsAsync(viewer.Browser, id);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var page = await JsonAsync(list);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal((draftId, true), (item.GetProperty("id").GetGuid(), item.GetProperty("published").GetBoolean()));
        using var version = await kit.GetVersionAsync(viewer.Browser, id, draftId);
        Assert.Equal(HttpStatusCode.OK, version.StatusCode);
    }

    [Fact]
    public async Task VBM_9_an_empty_draft_is_a_200_with_no_fields()
    {
        var (id, _) = await kit.TemplateAsync("Empty");
        var (_, _, body) = await kit.DraftAsync(id);
        Assert.Empty(body.GetProperty("fields").EnumerateArray());
    }

    [Fact]
    public async Task PER_2_a_corrupted_stored_config_is_a_500_without_content()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("a", 0));
        await Admin.ExecAsync(kit.Db, "UPDATE templates.template_fields SET config = '{\"schemaVersion\":9}'::jsonb WHERE workspace_id = $1", kit.WorkspaceId);
        using var draft = await kit.GetDraftAsync(kit.Owner.Browser, id);
        Assert.Equal(HttpStatusCode.InternalServerError, draft.StatusCode);
        Assert.DoesNotContain("schemaVersion", await draft.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_excludes_archived_by_default_and_searches_names()
    {
        await kit.TemplateAsync("Onboarding pack");
        await kit.TemplateAsync("Tax forms");
        using var all = await kit.ListAsync(kit.Owner.Browser);
        Assert.Equal(2, (await JsonAsync(all)).GetProperty("items").GetArrayLength());
        using var search = await kit.ListAsync(kit.Owner.Browser, "?search=ONBOARD");
        var items = (await JsonAsync(search)).GetProperty("items");
        Assert.Equal("Onboarding pack", Assert.Single(items.EnumerateArray()).GetProperty("name").GetString());
        using var archived = await kit.ListAsync(kit.Owner.Browser, "?status=archived");
        Assert.Equal(0, (await JsonAsync(archived)).GetProperty("items").GetArrayLength());
        using var bad = await kit.ListAsync(kit.Owner.Browser, "?status=nope");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    /// <summary>
    /// SRCH-1 (owner closeout, decision F): pins the current <c>search</c> semantics. Contract: a string of 1–160 characters
    /// (openapi.yaml, JSON Schema counts code points); no matching rule is specified by the contract or the design. Current:
    /// an ASCII case-folded substring of the template name, the term matched as received (no Unicode folding or
    /// normalization), bound into the cursor digest.
    /// </summary>
    [Fact]
    public async Task SRCH_1_search_is_an_ascii_case_folded_substring_of_the_name_within_the_contract_limits()
    {
        await kit.TemplateAsync("Çağrı onboarding");
        await kit.TemplateAsync("Tax forms");
        async Task<List<string?>> Names(string query)
        {
            using var r = await kit.ListAsync(kit.Owner.Browser, query);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            return [.. (await JsonAsync(r)).GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("name").GetString())];
        }

        Assert.Equal(["Çağrı onboarding"], await Names("?search=BOARD")); // ASCII letters fold
        Assert.Equal(["Çağrı onboarding"], await Names("?search=%C3%87a%C4%9F")); // "Çağ" exact
        Assert.Empty(await Names("?search=%C3%A7a%C4%9F")); // "çağ": non-ASCII letters do not fold (differs from the Contacts D07 fold)
        Assert.Empty(await Names("?search=Cagri")); // no diacritic folding
        Assert.Empty(await Names("?search=C%CC%A7a%C4%9F")); // decomposed "Ç" is not normalized to the stored NFC form
        Assert.Equal(["Tax forms"], await Names("?search=x%20f")); // a substring, spaces included

        var astral160 = string.Concat(Enumerable.Repeat("\U0001F600", 160)); // 160 code points, 320 UTF-16 units
        Assert.Empty(await Names("?search=" + Uri.EscapeDataString(astral160)));
        using (var tooLong = await kit.ListAsync(kit.Owner.Browser, "?search=" + Uri.EscapeDataString(astral160 + "a")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode); // 161 code points
        }

        using (var empty = await kit.ListAsync(kit.Owner.Browser, "?search="))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode); // minLength 1
        }

        // The term is bound into the cursor: a cursor of one search is not valid for another.
        await kit.TemplateAsync("Tax two");
        using var first = await kit.ListAsync(kit.Owner.Browser, "?search=tax&limit=1");
        var cursor = (await JsonAsync(first)).GetProperty("nextCursor").GetString();
        using var other = await kit.ListAsync(kit.Owner.Browser, "?search=two&limit=1&cursor=" + Uri.EscapeDataString(cursor!));
        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        Assert.Equal("INVALID_CURSOR", await CodeAsync(other));
    }

    [Fact]
    public async Task CAP_1_at_most_ten_problems_name_first()
    {
        var fields = Enumerable.Range(0, 20).Select(static i => """{"fieldKey":"BAD KEY","label":"","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}""").ToArray();
        using var response = await kit.CreateAsync(kit.Owner.Browser, CreateBody("   ", null, fields));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await JsonAsync(response)).GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal(10, errors.Count);
        Assert.Equal("name", errors[0].GetProperty("field").GetString());
    }
}
