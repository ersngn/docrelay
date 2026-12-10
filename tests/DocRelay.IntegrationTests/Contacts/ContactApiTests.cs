using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using static DocRelay.IntegrationTests.Contacts.ContactTestKit;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// C01-T01 end to end through the HTTP API (design §5, §11): real business sessions, CSRF, the pipeline, the Workspaces.Contracts
/// ports and PostgreSQL 17.8 with the real runtime and control roles. Synthetic data only.
/// </summary>
public sealed class ContactApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private ContactTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await ContactTestKit.CreateAsync(fixture, nameof(ContactApiTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    // ---------- representation, ETag, audit (criterion 1; D11, D12) ----------

    [Fact]
    public async Task Create_returns_201_with_location_etag_and_the_exact_view_and_writes_one_audit_intent()
    {
        using var created = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "  Ayse.Yilmaz@Example.TEST ", displayName: "  Ayşe Yılmaz  "));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await JsonAsync(created);
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/workspaces/{_kit.WorkspaceId:D}/contacts/{id:D}", created.Headers.Location?.OriginalString);
        Assert.Equal(["id", "type", "displayName", "email", "locale", "archived", "version", "createdAt"], body.EnumerateObject().Select(static p => p.Name));
        Assert.Equal("Ayşe Yılmaz", body.GetProperty("displayName").GetString());
        Assert.Equal("Ayse.Yilmaz@Example.TEST", body.GetProperty("email").GetString()); // kept as typed, trimmed (D01)
        Assert.Equal("1", body.GetProperty("version").GetString());
        Assert.False(body.GetProperty("archived").GetBoolean());
        Assert.Equal("ayse.yilmaz@example.test", await Admin.ScalarAsync<string>(_kit.Db, "SELECT email_normalized FROM contacts.contacts WHERE id = $1", id));
        Assert.Equal("ayse yilmaz", await Admin.ScalarAsync<string>(_kit.Db, "SELECT search_key FROM contacts.contacts WHERE id = $1", id));
        Assert.Equal(["contact.created"], await _kit.AuditActionsAsync(id));

        using var read = await _kit.GetAsync(_kit.Owner.Browser, id);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(ETag(created), ETag(read));
        Assert.Equal("no-store", read.Headers.CacheControl?.ToString());
    }

    // ---------- validation (criterion 1, DOM-01..03 at the API; design §5.10) ----------

    [Theory]
    [InlineData("type", "company", "INVALID")]
    [InlineData("type", "Person", "INVALID")]
    [InlineData("email", "ayşe@example.test", "INVALID")]
    [InlineData("email", "a b@example.test", "INVALID")]
    [InlineData("email", "   ", "REQUIRED")]
    [InlineData("displayName", "   ", "REQUIRED")]
    [InlineData("locale", "de", "INVALID")]
    [InlineData("externalRef", "  ", "REQUIRED")]
    public async Task Invalid_fields_are_400_with_a_stable_field_code_and_write_nothing(string field, string value, string code)
    {
        var body = Body(externalRef: "CRM-1");
        body[field] = value;
        using var response = await _kit.CreateAsync(_kit.Owner.Browser, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await JsonAsync(response);
        Assert.Equal("VALIDATION_FAILED", problem.GetProperty("code").GetString());
        Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == field && e.GetProperty("code").GetString() == code);
        Assert.Equal((0L, 0L, 0L), await _kit.EffectsAsync());
    }

    [Fact]
    public async Task DOM_02_limits_are_code_points_at_the_api()
    {
        var astral = char.ConvertFromUtf32(0x1D11E);
        using (var ok = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "a1@example.test", displayName: string.Concat(Enumerable.Repeat(astral, 160)))))
        {
            Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        }

        using var tooLong = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "a2@example.test", displayName: new string('a', 161)));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    // ---------- CR-C01-01 and strict body shape (CR-01, architect m-7) ----------

    [Fact]
    public async Task CR_01_external_reference_is_kept_replaced_cleared_and_a_cleared_value_is_omitted()
    {
        var (id, etag) = await _kit.ContactAsync(externalRef: "CRM-1");

        using (var replaced = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["externalRef"] = "  CRM-2 " }, etag))
        {
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            Assert.Equal("CRM-2", (await JsonAsync(replaced)).GetProperty("externalRef").GetString());
            etag = ETag(replaced);
        }

        using (var kept = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag))
        {
            Assert.Equal("CRM-2", (await JsonAsync(kept)).GetProperty("externalRef").GetString());
            etag = ETag(kept);
        }

        using (var cleared = await _kit.PatchAsync(_kit.Owner.Browser, id, new RawJson("""{"externalRef":null}"""), etag))
        {
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
            Assert.False((await JsonAsync(cleared)).TryGetProperty("externalRef", out _)); // omitted, never null
            etag = ETag(cleared);
        }

        Assert.Null(await Admin.ScalarAsync<string?>(_kit.Db, "SELECT external_ref FROM contacts.contacts WHERE id = $1", id));
        var version = await _kit.VersionAsync(id);
        using (var again = await _kit.PatchAsync(_kit.Owner.Browser, id, new RawJson("""{"externalRef":null}"""), etag))
        {
            Assert.Equal(HttpStatusCode.OK, again.StatusCode); // null when already null: a no-op
            Assert.Equal(etag, ETag(again));
        }

        Assert.Equal(version, await _kit.VersionAsync(id));
        Assert.Equal(["contact.created", "contact.updated", "contact.updated", "contact.updated"], await _kit.AuditActionsAsync(id));
    }

    [Theory]
    [InlineData("""{"externalRef":""}""", "externalRef")]
    [InlineData("""{"displayName":null}""", "displayName")]
    [InlineData("""{"locale":"en","locale":"tr"}""", "locale")]
    [InlineData("""{"nickname":"x"}""", "body")] // unknown member names are never echoed
    [InlineData("""{"type":1}""", "type")]
    [InlineData("""{}""", "body")]
    [InlineData("""[]""", "body")]
    [InlineData("""{"displayName":""", "body")]
    public async Task CR_01_malformed_update_bodies_are_400_and_change_nothing(string json, string field)
    {
        var (id, etag) = await _kit.ContactAsync(externalRef: "CRM-1");
        using var response = await _kit.PatchAsync(_kit.Owner.Browser, id, new RawJson(json), etag);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await JsonAsync(response);
        Assert.Equal("VALIDATION_FAILED", problem.GetProperty("code").GetString());
        Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == field);
        Assert.Equal(1L, await _kit.VersionAsync(id));
    }

    [Fact]
    public async Task CR_01_create_rejects_null_and_duplicate_members_and_non_json_content()
    {
        using (var nullRef = await _kit.CreateAsync(_kit.Owner.Browser,
            new RawJson("""{"type":"person","displayName":"A","email":"a@example.test","locale":"tr","externalRef":null}""")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, nullRef.StatusCode);
        }

        using (var duplicate = await _kit.CreateAsync(_kit.Owner.Browser,
            new RawJson("""{"type":"person","displayName":"A","email":"a@example.test","email":"b@example.test","locale":"tr"}""")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        }

        using (var text = await _kit.CreateAsync(_kit.Owner.Browser, new RawJson("type=person", "text/plain")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, text.StatusCode); // within the published contract (no 415 on contacts)
            Assert.Equal("VALIDATION_FAILED", await CodeAsync(text));
        }

        Assert.Equal((0L, 0L, 0L), await _kit.EffectsAsync());
    }

    // ---------- preconditions and headers (D11; API-HDR-01) ----------

    [Fact]
    public async Task API_HDR_01_missing_or_wildcard_if_match_is_428_stale_is_412_and_a_missing_key_is_400()
    {
        var (id, etag) = await _kit.ContactAsync();
        var patch = new Dictionary<string, object?> { ["displayName"] = "Other" };
        using (var missing = await _kit.PatchAsync(_kit.Owner.Browser, id, patch, ifMatch: null))
        {
            Assert.Equal((HttpStatusCode)428, missing.StatusCode);
            Assert.Equal("PRECONDITION_REQUIRED", await CodeAsync(missing));
        }

        using (var wildcard = await _kit.ArchiveAsync(_kit.Owner.Browser, id, "*"))
        {
            Assert.Equal((HttpStatusCode)428, wildcard.StatusCode);
        }

        using (var noKey = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, $"{_kit.Path()}/{id:D}/archive", null,
            headers: new Dictionary<string, string> { ["If-Match"] = etag }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
        }

        using (var updated = await _kit.PatchAsync(_kit.Owner.Browser, id, patch, etag))
        {
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        }

        using (var stale = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Third" }, etag))
        {
            Assert.Equal((HttpStatusCode)412, stale.StatusCode);
            Assert.Equal("VERSION_MISMATCH", await CodeAsync(stale));
        }

        Assert.Equal("Other", await Admin.ScalarAsync<string>(_kit.Db, "SELECT display_name FROM contacts.contacts WHERE id = $1", id));

        using (var noCsrf = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, _kit.Path(), Body(email: "x@example.test"), withCsrf: false,
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
            Assert.Equal("CSRF_INVALID", await CodeAsync(noCsrf));
        }

        using (var foreignOrigin = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, _kit.Path(), Body(email: "y@example.test"),
            origin: "https://evil.example.test", headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, foreignOrigin.StatusCode);
        }
    }

    // ---------- lifecycle (D10; DOM-06/07 at the API) ----------

    [Fact]
    public async Task Lifecycle_conflicts_are_409_and_a_no_op_patch_keeps_version_etag_and_writes_no_audit()
    {
        var (id, etag) = await _kit.ContactAsync();
        using (var noOp = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Ayşe Yılmaz", ["locale"] = "tr" }, etag))
        {
            Assert.Equal(HttpStatusCode.OK, noOp.StatusCode);
            Assert.Equal(etag, ETag(noOp));
        }

        using (var restoreActive = await _kit.RestoreAsync(_kit.Owner.Browser, id, etag))
        {
            Assert.Equal(HttpStatusCode.Conflict, restoreActive.StatusCode);
            Assert.Equal("STATE_CONFLICT", await CodeAsync(restoreActive));
        }

        string archivedTag;
        using (var archived = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag))
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
            Assert.True((await JsonAsync(archived)).GetProperty("archived").GetBoolean());
            archivedTag = ETag(archived);
        }

        using (var archiveAgain = await _kit.ArchiveAsync(_kit.Owner.Browser, id, archivedTag))
        {
            Assert.Equal("STATE_CONFLICT", await CodeAsync(archiveAgain));
        }

        using (var updateArchived = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Ayşe Yılmaz" }, archivedTag))
        {
            Assert.Equal(HttpStatusCode.Conflict, updateArchived.StatusCode); // even an otherwise no-op update (owner decision 5)
            Assert.Equal("STATE_CONFLICT", await CodeAsync(updateArchived));
        }

        using (var restored = await _kit.RestoreAsync(_kit.Owner.Browser, id, archivedTag))
        {
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
            Assert.Equal("3", (await JsonAsync(restored)).GetProperty("version").GetString());
        }

        Assert.Equal(["contact.created", "contact.archived", "contact.restored"], await _kit.AuditActionsAsync(id));
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM contacts.contacts WHERE id = $1", id)); // never deleted
    }

    // ---------- duplicates (D02–D04; DUP-02..05, 07, 08 sequential) ----------

    [Fact]
    public async Task Duplicate_rules_follow_option_a()
    {
        var (a, aTag) = await _kit.ContactAsync(email: "dup@example.test");
        using (var sameCase = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "DUP@Example.Test", type: "organization")))
        {
            Assert.Equal(HttpStatusCode.Conflict, sameCase.StatusCode); // any type, case-insensitive (DUP-07)
            Assert.Equal("DUPLICATE_CONTACT", await CodeAsync(sameCase));
        }

        using (var caseOnly = await _kit.PatchAsync(_kit.Owner.Browser, a, new Dictionary<string, object?> { ["email"] = "Dup@example.test" }, aTag))
        {
            Assert.Equal(HttpStatusCode.OK, caseOnly.StatusCode); // no self-conflict (DUP-08)
            aTag = ETag(caseOnly);
        }

        var (b, bTag) = await _kit.ContactAsync(email: "other@example.test");
        using (var toTaken = await _kit.PatchAsync(_kit.Owner.Browser, b, new Dictionary<string, object?> { ["email"] = "dup@example.test" }, bTag))
        {
            Assert.Equal("DUPLICATE_CONTACT", await CodeAsync(toTaken)); // DUP-02 (committed holder)
        }

        Assert.Equal(1L, await _kit.VersionAsync(b));

        using (var archiveA = await _kit.ArchiveAsync(_kit.Owner.Browser, a, aTag))
        {
            aTag = ETag(archiveA);
        }

        var (c, _) = await _kit.ContactAsync(email: "dup@example.test"); // archived contacts do not block reuse (DUP-05)
        var restoreKey = NewKey();
        using (var restoreA = await _kit.RestoreAsync(_kit.Owner.Browser, a, aTag, restoreKey))
        {
            Assert.Equal("DUPLICATE_CONTACT", await CodeAsync(restoreA));
        }

        using (var cRead = await _kit.GetAsync(_kit.Owner.Browser, c))
        using (var archiveC = await _kit.ArchiveAsync(_kit.Owner.Browser, c, ETag(cRead)))
        {
            Assert.Equal(HttpStatusCode.OK, archiveC.StatusCode);
        }

        using (var retry = await _kit.RestoreAsync(_kit.Owner.Browser, a, aTag, restoreKey))
        {
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode); // the failed attempt released its key (DUP-03, IDEM-10)
        }

        var (other, otherWorkspace) = await _kit.OtherWorkspaceAsync();
        using var elsewhere = await _kit.CreateAsync(other.Browser, Body(email: "dup@example.test"), workspaceId: otherWorkspace);
        Assert.Equal(HttpStatusCode.Created, elsewhere.StatusCode); // DUP-04
    }

    // ---------- idempotency (D11; design §5.5) ----------

    [Fact]
    public async Task IDEM_01_04_a_create_replay_returns_201_location_and_the_current_state_without_a_second_effect()
    {
        var key = NewKey();
        Guid id;
        using (var created = await _kit.CreateAsync(_kit.Owner.Browser, Body(), key))
        {
            id = (await JsonAsync(created)).GetProperty("id").GetGuid();
        }

        string updatedTag;
        using (var read = await _kit.GetAsync(_kit.Owner.Browser, id))
        using (var updated = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Ayşe Kaya" }, ETag(read)))
        {
            updatedTag = ETag(updated);
        }

        var before = await _kit.EffectsAsync();
        using var replay = await _kit.CreateAsync(_kit.Owner.Browser, Body(), key);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal($"/api/v1/workspaces/{_kit.WorkspaceId:D}/contacts/{id:D}", replay.Headers.Location?.OriginalString);
        Assert.Equal(updatedTag, ETag(replay)); // the current ETag, not the original one
        Assert.Equal("Ayşe Kaya", (await JsonAsync(replay)).GetProperty("displayName").GetString());
        Assert.Equal(before, await _kit.EffectsAsync()); // no new contact, audit intent or key
        Assert.Equal(2L, await _kit.VersionAsync(id));
    }

    [Fact]
    public async Task IDEM_02_07_10_11_conflicts_replays_after_changes_and_independent_scopes()
    {
        var key = NewKey();
        using (var created = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "k1@example.test"), key))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        using (var conflict = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "k2@example.test"), key))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(conflict));
        }

        var member = await _kit.MemberAsync("member");
        using (var otherActor = await _kit.CreateAsync(member.Browser, Body(email: "k3@example.test"), key))
        {
            Assert.Equal(HttpStatusCode.Created, otherActor.StatusCode); // IDEM-11: the key is scoped to the actor
        }

        var (id, etag) = await _kit.ContactAsync(email: "k4@example.test");
        var archiveKey = NewKey();
        string archivedTag;
        using (var archived = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag, archiveKey))
        {
            archivedTag = ETag(archived);
        }

        using (var restored = await _kit.RestoreAsync(_kit.Owner.Browser, id, archivedTag))
        {
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        }

        var audits = (await _kit.AuditActionsAsync(id)).Count;
        using (var replay = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag, archiveKey))
        {
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode); // IDEM-07: the receipt's status with the current (restored) state
            Assert.False((await JsonAsync(replay)).GetProperty("archived").GetBoolean());
            Assert.Equal("3", (await JsonAsync(replay)).GetProperty("version").GetString());
        }

        using (var otherIfMatch = await _kit.ArchiveAsync(_kit.Owner.Browser, id, archivedTag, archiveKey))
        {
            Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(otherIfMatch)); // the fingerprint includes If-Match
        }

        Assert.Equal(audits, (await _kit.AuditActionsAsync(id)).Count);
    }

    [Fact]
    public async Task IDEM_05_06_a_replay_after_revocation_is_404_and_after_a_downgrade_403()
    {
        var revoked = await _kit.MemberAsync("member");
        var downgraded = await _kit.MemberAsync("admin");
        var revokedKey = NewKey();
        var downgradedKey = NewKey();
        using (var first = await _kit.CreateAsync(revoked.Browser, Body(email: "r1@example.test"), revokedKey))
        using (var second = await _kit.CreateAsync(downgraded.Browser, Body(email: "r2@example.test"), downgradedKey))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        }

        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET status = 'removed' WHERE user_id = $1", revoked.UserId);
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET role = 'viewer' WHERE user_id = $1", downgraded.UserId);

        using (var replayRevoked = await _kit.CreateAsync(revoked.Browser, Body(email: "r1@example.test"), revokedKey))
        {
            Assert.Equal(HttpStatusCode.NotFound, replayRevoked.StatusCode);
            Assert.False((await JsonAsync(replayRevoked)).TryGetProperty("id", out _)); // no receipt disclosed
        }

        using var replayDowngraded = await _kit.CreateAsync(downgraded.Browser, Body(email: "r2@example.test"), downgradedKey);
        Assert.Equal(HttpStatusCode.Forbidden, replayDowngraded.StatusCode);
    }

    // ---------- permissions (design §4; AUTHZ-01/02, API-XWS-01) ----------

    [Fact]
    public async Task AUTHZ_01_the_c01_matrix_holds_for_every_role_and_outsiders_get_an_identical_404()
    {
        var (id, etag) = await _kit.ContactAsync();
        foreach (var role in new[] { "admin", "member" })
        {
            var user = await _kit.MemberAsync(role);
            using var read = await _kit.GetAsync(user.Browser, id);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            using var create = await _kit.CreateAsync(user.Browser, Body(email: $"{role}@example.test"));
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        }

        var viewer = await _kit.MemberAsync("viewer");
        using (var viewerList = await _kit.ListAsync(viewer.Browser))
        {
            Assert.Equal(HttpStatusCode.OK, viewerList.StatusCode); // names and emails by product decision
        }

        foreach (var write in new Func<Task<HttpResponseMessage>>[]
        {
            () => _kit.CreateAsync(viewer.Browser, Body(email: "viewer@example.test")),
            () => _kit.PatchAsync(viewer.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag),
            () => _kit.ArchiveAsync(viewer.Browser, id, etag),
            () => _kit.RestoreAsync(viewer.Browser, id, etag),
        })
        {
            using var denied = await write();
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("FORBIDDEN", await CodeAsync(denied));
        }

        var bodies = new List<string>();
        foreach (var status in new[] { "suspended", "removed" })
        {
            var user = await _kit.MemberAsync("member", status);
            using var read = await _kit.GetAsync(user.Browser, id);
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            bodies.Add(Shape(await JsonAsync(read)));
        }

        var outsider = await _kit.Workspaces.SignedInUserAsync(_kit.Host);
        using (var outsiderRead = await _kit.GetAsync(outsider.Browser, id))
        using (var outsiderList = await _kit.ListAsync(outsider.Browser))
        using (var unknownWorkspace = await _kit.ListAsync(_kit.Owner.Browser, workspaceId: Guid.CreateVersion7()))
        {
            Assert.All(new[] { outsiderRead, outsiderList, unknownWorkspace }, static r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
            bodies.Add(Shape(await JsonAsync(outsiderRead)));
        }

        Assert.Single(bodies.Distinct()); // identical apart from the per-request trace id

        var anonymous = await SessionBrowser.OpenAsync(_kit.Host);
        using var unauthenticated = await anonymous.SendAsync(HttpMethod.Get, _kit.Path(), null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    [Fact]
    public async Task AUTHZ_02_a_suspended_workspace_answers_404_for_every_operation()
    {
        var (id, etag) = await _kit.ContactAsync();
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.workspaces SET status = 'suspended' WHERE id = $1", _kit.WorkspaceId);
        foreach (var call in new Func<Task<HttpResponseMessage>>[]
        {
            () => _kit.ListAsync(_kit.Owner.Browser),
            () => _kit.GetAsync(_kit.Owner.Browser, id),
            () => _kit.CreateAsync(_kit.Owner.Browser, Body(email: "s@example.test")),
            () => _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag),
            () => _kit.ArchiveAsync(_kit.Owner.Browser, id, etag),
            () => _kit.RestoreAsync(_kit.Owner.Browser, id, etag),
        })
        {
            using var response = await call();
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task API_XWS_01_a_contact_and_a_cursor_never_cross_workspaces()
    {
        var (other, otherWorkspace) = await _kit.OtherWorkspaceAsync();
        Guid foreign;
        using (var created = await _kit.CreateAsync(other.Browser, Body(email: "foreign@example.test"), workspaceId: otherWorkspace))
        {
            foreign = (await JsonAsync(created)).GetProperty("id").GetGuid();
        }

        using (var viaMine = await _kit.GetAsync(_kit.Owner.Browser, foreign))
        {
            Assert.Equal(HttpStatusCode.NotFound, viaMine.StatusCode); // B's id through A's route
        }

        for (var i = 0; i < 3; i++)
        {
            await _kit.ContactAsync(email: $"mine{i}@example.test");
            using var theirs = await _kit.CreateAsync(other.Browser, Body(email: $"theirs{i}@example.test"), workspaceId: otherWorkspace);
        }

        string cursor;
        using (var page = await _kit.ListAsync(_kit.Owner.Browser, "?limit=1"))
        {
            cursor = (await JsonAsync(page)).GetProperty("nextCursor").GetString()!;
        }

        using var crossed = await _kit.ListAsync(other.Browser, $"?limit=1&cursor={Uri.EscapeDataString(cursor)}", otherWorkspace);
        Assert.Equal(HttpStatusCode.BadRequest, crossed.StatusCode);
        Assert.Equal("INVALID_CURSOR", await CodeAsync(crossed));
    }

    // ---------- search, filters, paging (D07, D08, D09; criterion 3) ----------

    [Fact]
    public async Task SRCH_01_turkish_folding_email_substrings_and_literal_metacharacters()
    {
        await _kit.ContactAsync(email: "cagri@example.test", displayName: "Çağrı Ünlü");
        await _kit.ContactAsync(email: "ibo@example.test", displayName: "İbrahim Işık");
        await _kit.ContactAsync(email: "per_cent@example.test", displayName: "Yüzde %50 Ltd");
        await _kit.ContactAsync(email: "plain@example.test", displayName: "Plain Name");

        async Task<List<string>> Names(string query)
        {
            using var response = await _kit.ListAsync(_kit.Owner.Browser, query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await JsonAsync(response)).GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("displayName").GetString()!).Order().ToList();
        }

        Assert.Equal(["Çağrı Ünlü"], await Names("?search=cagri"));
        Assert.Equal(["Çağrı Ünlü"], await Names("?search=%C3%87A%C4%9ERI")); // ÇAĞRI
        Assert.Equal(["İbrahim Işık"], await Names("?search=ibrahim%20isik"));
        Assert.Equal(["İbrahim Işık"], await Names("?search=IBO%40")); // email substring, ASCII case-insensitive
        Assert.Equal(["Yüzde %50 Ltd"], await Names("?search=%2550")); // a literal %
        Assert.Equal(["Yüzde %50 Ltd"], await Names("?search=per_")); // a literal _
        Assert.Empty(await Names("?search=%5C")); // a literal backslash matches nothing
        Assert.Equal(4, (await Names("")).Count); // omitted: no search predicate

        // Decisive literal checks: an unescaped LIKE would let '_' and '%' match any character or sequence.
        await _kit.ContactAsync(email: "axb@example.test", displayName: "Axb Studio");
        await _kit.ContactAsync(email: "a_b@example.test", displayName: "A_b Studio");
        await _kit.ContactAsync(email: "t1000@example.test", displayName: "Grade 1000");
        await _kit.ContactAsync(email: "t100p@example.test", displayName: "Grade 100%");
        Assert.Equal(["A_b Studio"], await Names("?search=a_b"));
        Assert.Equal(["Grade 100%"], await Names("?search=100%25"));
        Assert.Equal(["A_b Studio", "Yüzde %50 Ltd"], await Names("?search=_")); // the second one by its email per_cent@…
        Assert.Equal(["Grade 100%", "Yüzde %50 Ltd"], await Names("?search=%25"));
    }

    /// <summary>I-7: the search key is rewritten in the same statement as the display name, so a rename is found only by its new name.</summary>
    [Fact]
    public async Task SRCH_03_a_renamed_contact_is_found_by_its_new_name_only()
    {
        var (id, etag) = await _kit.ContactAsync(email: "rename@example.test", displayName: "Gökçe Öztürk");
        using (var renamed = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Işıl Çelik" }, etag))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        async Task<int> Count(string query)
        {
            using var response = await _kit.ListAsync(_kit.Owner.Browser, query);
            return (await JsonAsync(response)).GetProperty("items").GetArrayLength();
        }

        Assert.Equal(1, await Count("?search=isil%20celik"));
        Assert.Equal(0, await Count("?search=gokce"));
        Assert.Equal("isil celik", await Admin.ScalarAsync<string>(_kit.Db, "SELECT search_key FROM contacts.contacts WHERE id = $1", id));
    }

    [Theory]
    [InlineData("?search=", "search")]
    [InlineData("?search=%20%20", "search")]
    [InlineData("?search=%CC%81%CC%88", "search")] // only combining marks: no effective term
    [InlineData("?archived=yes", "archived")]
    [InlineData("?groupId=not-a-uuid", "groupId")]
    [InlineData("?limit=0", "limit")]
    public async Task SRCH_02_invalid_list_parameters_are_400(string query, string field)
    {
        using var response = await _kit.ListAsync(_kit.Owner.Browser, query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await JsonAsync(response);
        Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == field);
    }

    [Fact]
    public async Task GRP_01_a_valid_group_id_is_404_after_authorization_and_archived_filters_apply()
    {
        var (id, etag) = await _kit.ContactAsync(email: "arch@example.test");
        await _kit.ContactAsync(email: "act@example.test");
        using (var archived = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag))
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        }

        async Task<int> Count(string query)
        {
            using var response = await _kit.ListAsync(_kit.Owner.Browser, query);
            return (await JsonAsync(response)).GetProperty("items").GetArrayLength();
        }

        Assert.Equal(1, await Count("")); // active only by default (D14)
        Assert.Equal(1, await Count("?archived=false"));
        Assert.Equal(1, await Count("?archived=true"));

        var group = Guid.CreateVersion7();
        using (var withGroup = await _kit.ListAsync(_kit.Owner.Browser, $"?groupId={group:D}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, withGroup.StatusCode);
        }

        var viewer = await _kit.MemberAsync("viewer");
        using (var viewerGroup = await _kit.ListAsync(viewer.Browser, $"?groupId={group:D}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, viewerGroup.StatusCode);
        }
    }

    [Fact]
    public async Task CUR_01_03_paging_is_exact_on_static_data_including_ties_and_cursors_bind_every_predicate()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            ids.Add((await _kit.ContactAsync(email: $"page{i}@example.test", displayName: $"Page {i}")).Id);
        }

        // Ties on updated_at for four rows: the id breaks them.
        await Admin.ExecAsync(_kit.Db, "UPDATE contacts.contacts SET updated_at = '2026-12-10T10:00:00Z' WHERE id = ANY($1)", ids.Take(4).ToArray());

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            using var page = await _kit.ListAsync(_kit.Owner.Browser, "?limit=2" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"));
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var json = await JsonAsync(page);
            seen.AddRange(json.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid()));
            cursor = json.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : json.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(7, seen.Count);
        Assert.Equal(7, seen.Distinct().Count());
        Assert.Equal(ids.OrderBy(static i => i).ToHashSet(), seen.ToHashSet());

        string first;
        using (var page = await _kit.ListAsync(_kit.Owner.Browser, "?limit=1&search=page"))
        {
            first = (await JsonAsync(page)).GetProperty("nextCursor").GetString()!;
        }

        foreach (var other in new[] { "?limit=1&search=PAGE%200", "?limit=1&search=page&archived=true", "?limit=1", "?limit=1&search=pag" })
        {
            using var mismatch = await _kit.ListAsync(_kit.Owner.Browser, $"{other}&cursor={Uri.EscapeDataString(first)}");
            Assert.Equal("INVALID_CURSOR", await CodeAsync(mismatch));
        }

        using (var equivalent = await _kit.ListAsync(_kit.Owner.Browser, $"?limit=1&search=PAGE&cursor={Uri.EscapeDataString(first)}"))
        {
            Assert.Equal(HttpStatusCode.OK, equivalent.StatusCode); // the same effective predicates
        }

        var tampered = first[..^2] + (first[^2] == 'A' ? "B" : "A") + first[^1];
        using var bad = await _kit.ListAsync(_kit.Owner.Browser, $"?limit=1&search=page&cursor={Uri.EscapeDataString(tampered)}");
        Assert.Equal("INVALID_CURSOR", await CodeAsync(bad));
        Assert.DoesNotContain("page", first, StringComparison.OrdinalIgnoreCase); // no raw term in the cursor text
    }

    private static string Shape(JsonElement problem) => string.Join('|', problem.EnumerateObject()
        .Where(static p => p.Name != "traceId").Select(static p => $"{p.Name}={p.Value.GetRawText()}"));
}
