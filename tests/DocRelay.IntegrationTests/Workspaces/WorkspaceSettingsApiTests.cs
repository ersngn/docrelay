using System.Net;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceSettingsKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W02-T01 API rows of the approved matrix (design W02.md §8): WS-1..WS-6, NO-1, PR-1, ST-1..ST-6, ST-8, RP-1. The API runs as
/// <c>docrelay_app</c>/<c>docrelay_control</c> on PostgreSQL 17.8 with real business sessions; synthetic data only.
/// </summary>
public sealed class WorkspaceSettingsApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private WorkspaceSettingsKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await WorkspaceSettingsKit.CreateAsync(fixture, nameof(WorkspaceSettingsApiTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    // ---------- updateWorkspace ----------

    [Fact]
    public async Task WS_1_owner_and_admin_change_name_locale_and_time_zone_only_with_one_version_step_and_one_audit()
    {
        var before = await _kit.StateAsync();
        var tag = await _kit.TagAsync(_kit.Owner.Browser);
        using var updated = await _kit.PatchAsync(_kit.Owner.Browser,
            new Dictionary<string, object?> { ["name"] = "  Renamed Studio  ", ["locale"] = "en", ["timeZone"] = "America/New_York" }, tag);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var view = await JsonAsync(updated);
        Assert.Equal(("Renamed Studio", "en", "America/New_York", "2", "owner"),
            (view.GetProperty("name").GetString(), view.GetProperty("locale").GetString(), view.GetProperty("timeZone").GetString(),
                view.GetProperty("version").GetString(), view.GetProperty("role").GetString()));
        Assert.Equal(("TR", "TRY", "active"), (view.GetProperty("billingCountry").GetString(), view.GetProperty("currency").GetString(), view.GetProperty("status").GetString()));
        var newTag = ETag(updated);
        Assert.NotEqual(tag, newTag);
        Assert.Equal(newTag, await _kit.TagAsync(_kit.Owner.Browser)); // the PATCH answer is the current representation
        Assert.Equal(["workspace.updated"], await _kit.AuditActionsAsync());

        var after = await _kit.StateAsync();
        Assert.Equal(before["memberships"], after["memberships"]);
        Assert.Equal(before["settings"], after["settings"]);
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM workspace.workspaces WHERE id = $1 AND country_verified_at IS NOT NULL", _kit.WorkspaceId));
        Assert.Equal(2L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT version FROM workspace.workspaces WHERE id = $1", _kit.WorkspaceId));

        // An Admin may write too (workspace.manage); the slug never follows the name.
        var admin = await _kit.MemberAsync("admin");
        var slug = await Admin.ScalarAsync<string>(_kit.Db, "SELECT slug FROM workspace.workspaces WHERE id = $1", _kit.WorkspaceId);
        using var byAdmin = await _kit.PatchAsync(admin.Browser, new Dictionary<string, object?> { ["name"] = "Admin Named" }, await _kit.TagAsync(admin.Browser));
        Assert.Equal(HttpStatusCode.OK, byAdmin.StatusCode);
        Assert.Equal(slug, await Admin.ScalarAsync<string>(_kit.Db, "SELECT slug FROM workspace.workspaces WHERE id = $1", _kit.WorkspaceId));
        Assert.Equal(["workspace.updated", "workspace.updated"], await _kit.AuditActionsAsync());
        var audit = await Admin.ScalarAsync<string>(_kit.Db,
            "SELECT payload::text FROM messaging.outbox_messages WHERE workspace_id = $1 AND payload->>'action' = 'workspace.updated' ORDER BY id DESC LIMIT 1", _kit.WorkspaceId);
        Assert.DoesNotContain("Admin Named", audit, StringComparison.Ordinal); // ids only
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*")]
    public async Task WS_2_a_missing_or_wildcard_if_match_is_428_and_changes_nothing(string? ifMatch)
    {
        var before = await _kit.StateAsync();
        using var response = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "X" }, ifMatch);
        Assert.Equal(HttpStatusCode.PreconditionRequired, response.StatusCode);
        Assert.Equal("PRECONDITION_REQUIRED", await CodeAsync(response));
        Assert.Equal(before, await _kit.StateAsync());
    }

    [Fact]
    public async Task WS_2_RP_1_a_stale_or_foreign_tag_is_412_and_a_repeat_after_a_lost_answer_changes_nothing()
    {
        var tag = await _kit.TagAsync(_kit.Owner.Browser);
        using (var first = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "First" }, tag))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        var before = await _kit.StateAsync();
        // RP-1: the same request again (its answer was "lost"): 412, the state stays as the first write left it.
        using (var repeat = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "First" }, tag))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, repeat.StatusCode);
            Assert.Equal("VERSION_MISMATCH", await CodeAsync(repeat));
        }

        var (other, otherId) = await _kit.OtherWorkspaceAsync();
        var foreign = await _kit.TagAsync(other.Browser, otherId);
        using (var crossed = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Second" }, foreign))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, crossed.StatusCode);
        }

        using (var weak = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Second" }, "W/" + await _kit.TagAsync(_kit.Owner.Browser)))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, weak.StatusCode);
        }

        Assert.Equal(before, await _kit.StateAsync());
    }

    [Fact]
    public async Task WS_3_the_tag_binds_the_callers_membership_id_and_version()
    {
        // Owner and Admin at equal registry and membership versions (both 1) see different representations (role): different tags.
        var admin = await _kit.MemberAsync("admin");
        var ownerTag = await _kit.TagAsync(_kit.Owner.Browser);
        var adminTag = await _kit.TagAsync(admin.Browser);
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT version FROM workspace.memberships WHERE workspace_id = $1 AND user_id = $2", _kit.WorkspaceId, admin.UserId));
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT version FROM workspace.memberships WHERE workspace_id = $1 AND user_id = $2", _kit.WorkspaceId, _kit.Owner.UserId));
        Assert.NotEqual(ownerTag, adminTag);
        using (var withOwnersTag = await _kit.PatchAsync(admin.Browser, new Dictionary<string, object?> { ["name"] = "X" }, ownerTag))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, withOwnersTag.StatusCode);
        }

        // A membership-only change (the version moves) makes the caller's old tag stale.
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET can_download = true, version = version + 1 WHERE workspace_id = $1 AND user_id = $2", _kit.WorkspaceId, admin.UserId);
        using (var stale = await _kit.PatchAsync(admin.Browser, new Dictionary<string, object?> { ["name"] = "X" }, adminTag))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }

        var fresh = await _kit.TagAsync(admin.Browser);
        Assert.NotEqual(adminTag, fresh);
        using var ok = await _kit.PatchAsync(admin.Browser, new Dictionary<string, object?> { ["name"] = "X" }, fresh);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task WS_4_member_and_viewer_are_403_non_members_404_anonymous_401_and_missing_csrf_403_nothing_changes()
    {
        var member = await _kit.MemberAsync("member");
        var viewer = await _kit.MemberAsync("viewer");
        var suspended = await _kit.MemberAsync("admin", "suspended");
        var (stranger, strangerWorkspace) = await _kit.OtherWorkspaceAsync();
        var before = await _kit.StateAsync();
        var body = new Dictionary<string, object?> { ["name"] = "Taken" };

        foreach (var user in new[] { member, viewer })
        {
            using var refused = await _kit.PatchAsync(user.Browser, body, await _kit.TagAsync(user.Browser));
            Assert.Equal((HttpStatusCode.Forbidden, "FORBIDDEN"), (refused.StatusCode, await CodeAsync(refused)));
            using var settings = await _kit.PatchSettingsAsync(user.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
                await _kit.SettingsTagAsync(user.Browser));
            Assert.Equal((HttpStatusCode.Forbidden, "FORBIDDEN"), (settings.StatusCode, await CodeAsync(settings)));
        }

        var ownerTag = await _kit.TagAsync(_kit.Owner.Browser);
        foreach (var outsider in new[] { suspended, stranger })
        {
            using var hidden = await _kit.PatchAsync(outsider.Browser, body, ownerTag);
            Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (hidden.StatusCode, await CodeAsync(hidden)));
        }

        // Another workspace's id through the stranger's own session, and the owner's id from the stranger: both 404.
        using (var crossTenant = await _kit.PatchSettingsAsync(stranger.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
                   await _kit.SettingsTagAsync(_kit.Owner.Browser)))
        {
            Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        }

        using (var noCsrf = await _kit.PatchAsync(_kit.Owner.Browser, body, ownerTag, withCsrf: false))
        {
            Assert.Equal((HttpStatusCode.Forbidden, "CSRF_INVALID"), (noCsrf.StatusCode, await CodeAsync(noCsrf)));
        }

        var anonymous = await SessionBrowser.OpenAsync(_kit.Host);
        using (var unauthenticated = await anonymous.SendAsync(HttpMethod.Get, _kit.SettingsPath(), null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        }

        Assert.Equal(before, await _kit.StateAsync());
        Assert.Empty(await _kit.AuditActionsAsync());
        Assert.NotEqual(Guid.Empty, strangerWorkspace);
    }

    [Theory]
    [InlineData("""{"timeZone":"Turkey"}""", "timeZone:INVALID")]
    [InlineData("""{"timeZone":"UTC"}""", "timeZone:INVALID")]
    [InlineData("""{"timeZone":"europe/istanbul"}""", "timeZone:INVALID")]
    [InlineData("""{"timeZone":"Turkey Standard Time"}""", "timeZone:INVALID")]
    [InlineData("""{"timeZone":"Europe/Istanbul "}""", "timeZone:INVALID")]
    [InlineData("""{"timeZone":""}""", "timeZone:INVALID")]
    [InlineData("""{"locale":"de"}""", "locale:INVALID")]
    [InlineData("""{"name":""}""", "name:REQUIRED")]
    [InlineData("""{"name":"   "}""", "name:REQUIRED")] // W01 rule: whitespace-only is a missing name
    [InlineData("""{"name":"\u0007bell"}""", "name:INVALID")]
    [InlineData("""{"name":null}""", "name:INVALID_FORMAT")]
    [InlineData("""{"name":7}""", "name:INVALID_FORMAT")]
    [InlineData("""{"name":"A","name":"B"}""", "name:INVALID")]
    [InlineData("""{"billingCountry":"US"}""", "body:INVALID")]
    [InlineData("""{"currency":"USD"}""", "body:INVALID")]
    [InlineData("""{}""", "body:REQUIRED")]
    [InlineData("""[]""", "body:INVALID_FORMAT")]
    [InlineData("""{"name":""", "body:INVALID_FORMAT")]
    public async Task WS_6_invalid_values_and_shapes_are_400_with_the_fields_code_and_change_nothing(string json, string expected)
    {
        var before = await _kit.StateAsync();
        using var response = await _kit.PatchAsync(_kit.Owner.Browser, Raw(json), await _kit.TagAsync(_kit.Owner.Browser));
        Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION_FAILED"), (response.StatusCode, await CodeAsync(response)));
        Assert.Equal(expected, await FieldErrorAsync(response));
        Assert.Equal(before, await _kit.StateAsync());
    }

    /// <summary>OD-W02-6 on every path (code review m-1): the tag of the create answer is the one a PATCH accepts.</summary>
    [Fact]
    public async Task WS_3_the_create_answers_tag_is_the_current_tag_and_a_patch_accepts_it()
    {
        using var created = await WorkspaceTestKit.CreateAsync(_kit.Owner.Browser, WorkspaceTestKit.NewKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = await WorkspaceTestKit.CreatedIdAsync(created);
        var createdTag = ETag(created);
        Assert.Equal(createdTag, await _kit.TagAsync(_kit.Owner.Browser, id));
        using var patched = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Renamed After Create" }, createdTag, id);
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
    }

    /// <summary>The strict reader's edges (code review m-5): each is one 400, never a 500, and nothing changes.</summary>
    [Fact]
    public async Task WS_6_ST_2_oversized_non_json_invalid_utf8_lone_surrogate_and_deep_bodies_are_400()
    {
        var before = await _kit.StateAsync();
        var workspaceTag = await _kit.TagAsync(_kit.Owner.Browser);
        var settingsTag = await _kit.SettingsTagAsync(_kit.Owner.Browser);
        var cases = new (RawBytes Body, string Expected)[]
        {
            (Raw("{\"name\":\"" + new string('a', 9000) + "\"}"), "body:TOO_LONG"),
            (new RawBytes(System.Text.Encoding.UTF8.GetBytes("{\"name\":\"X\"}"), "text/plain"), "body:INVALID_FORMAT"),
            (new RawBytes([0x7B, 0x22, 0x6E, 0x61, 0x6D, 0x65, 0x22, 0x3A, 0x22, 0xC3, 0x28, 0x22, 0x7D]), "body:INVALID_FORMAT"),
            (Raw("{\"name\":\"\\ud800\"}"), "body:INVALID_FORMAT"),
            (Raw("{\"name\":{\"a\":{\"b\":{\"c\":{\"d\":1}}}}}"), "body:INVALID_FORMAT"),
            (Raw(""), "body:INVALID_FORMAT"),
        };
        foreach (var (body, expected) in cases)
        {
            using var workspace = await _kit.PatchAsync(_kit.Owner.Browser, body, workspaceTag);
            Assert.Equal((HttpStatusCode.BadRequest, expected), (workspace.StatusCode, await FieldErrorAsync(workspace)));
            using var settings = await _kit.PatchSettingsAsync(_kit.Owner.Browser, body, settingsTag);
            Assert.Equal(HttpStatusCode.BadRequest, settings.StatusCode);
            Assert.Single((await JsonAsync(settings)).GetProperty("errors").EnumerateArray());
        }

        Assert.Equal(before, await _kit.StateAsync());
    }

    [Fact]
    public async Task WS_6_a_name_over_160_characters_is_too_long()
    {
        using var response = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = new string('a', 161) }, await _kit.TagAsync(_kit.Owner.Browser));
        Assert.Equal("name:TOO_LONG", await FieldErrorAsync(response));
    }

    [Fact]
    public async Task NO_1_a_patch_with_the_current_values_is_200_with_the_same_tag_and_writes_nothing()
    {
        var tag = await _kit.TagAsync(_kit.Owner.Browser);
        using (var named = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Café Studio" }, tag))
        {
            tag = ETag(named);
        }

        var before = await _kit.StateAsync();
        // The decomposed form normalizes (NFC) to the stored name; locale and zone unchanged: no write, no audit, no updated_at.
        using var same = await _kit.PatchAsync(_kit.Owner.Browser,
            new Dictionary<string, object?> { ["name"] = "Café Studio", ["locale"] = "tr", ["timeZone"] = "Europe/Istanbul" }, tag);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.Equal(tag, ETag(same));
        Assert.Equal(before, await _kit.StateAsync());

        var settingsTag = await _kit.SettingsTagAsync(_kit.Owner.Browser);
        using var sameSettings = await _kit.PatchSettingsAsync(_kit.Owner.Browser,
            new Dictionary<string, object?> { ["defaultAccessPolicy"] = "link_only", ["defaultReminderPolicyId"] = null }, settingsTag);
        Assert.Equal((HttpStatusCode.OK, settingsTag), (sameSettings.StatusCode, ETag(sameSettings)));
        Assert.Equal(before, await _kit.StateAsync());
    }

    [Fact]
    public async Task PR_1_authorization_precedes_the_tag_and_428_precedes_authorization()
    {
        var viewer = await _kit.MemberAsync("viewer");
        var (stranger, _) = await _kit.OtherWorkspaceAsync();
        const string Stale = "\"v1.AAAAAAAAAAAAAAAAAAAAAAAA\"";
        var body = new Dictionary<string, object?> { ["name"] = "X" };
        using (var viewerStale = await _kit.PatchAsync(viewer.Browser, body, Stale))
        {
            Assert.Equal(HttpStatusCode.Forbidden, viewerStale.StatusCode);
        }

        using (var strangerStale = await _kit.PatchAsync(stranger.Browser, body, Stale))
        {
            Assert.Equal(HttpStatusCode.NotFound, strangerStale.StatusCode); // never 412: existence is not revealed
        }

        using (var strangerNoTag = await _kit.PatchAsync(stranger.Browser, body, null))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, strangerNoTag.StatusCode);
        }

        // A value error is answered only after authorization: a Viewer's invalid zone is 403, not 400.
        using var viewerInvalid = await _kit.PatchAsync(viewer.Browser, new Dictionary<string, object?> { ["timeZone"] = "Turkey" }, Stale);
        Assert.Equal(HttpStatusCode.Forbidden, viewerInvalid.StatusCode);
    }

    /// <summary>
    /// Security review L-1..L-3: the settings PATCH has the same edge and precedence as the workspace PATCH. No CSRF is 403,
    /// anonymous 401, a suspended or other-tenant caller 404 (never 412 or 422), a Viewer 403 (never 412 or 422); the
    /// reminder rule's 422 is reachable only after authorization, so it reveals nothing to a non-manager.
    /// </summary>
    [Fact]
    public async Task PR_1_the_settings_patch_has_the_same_edge_and_precedence()
    {
        var viewer = await _kit.MemberAsync("viewer");
        var suspended = await _kit.MemberAsync("admin", "suspended");
        var (stranger, _) = await _kit.OtherWorkspaceAsync();
        const string Stale = "\"v1.AAAAAAAAAAAAAAAAAAAAAAAA\"";
        var before = await _kit.StateAsync();
        var withReminder = new Dictionary<string, object?> { ["defaultReminderPolicyId"] = Guid.CreateVersion7().ToString("D") };
        var tag = await _kit.SettingsTagAsync(_kit.Owner.Browser);

        using (var noCsrf = await _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, tag, withCsrf: false))
        {
            Assert.Equal((HttpStatusCode.Forbidden, "CSRF_INVALID"), (noCsrf.StatusCode, await CodeAsync(noCsrf)));
        }

        var anonymous = await SessionBrowser.OpenAsync(_kit.Host);
        using (var unauthenticated = await anonymous.SendAsync(HttpMethod.Patch, _kit.SettingsPath(), new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
                   headers: new Dictionary<string, string> { ["If-Match"] = tag }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        }

        foreach (var outsider in new[] { suspended, stranger })
        {
            foreach (var body in new object[] { withReminder, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" } })
            {
                using var hidden = await _kit.PatchSettingsAsync(outsider.Browser, body, Stale);
                Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (hidden.StatusCode, await CodeAsync(hidden)));
            }
        }

        foreach (var body in new object[] { withReminder, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" } })
        {
            using var refused = await _kit.PatchSettingsAsync(viewer.Browser, body, Stale);
            Assert.Equal((HttpStatusCode.Forbidden, "FORBIDDEN"), (refused.StatusCode, await CodeAsync(refused)));
        }

        Assert.Equal(before, await _kit.StateAsync());
    }

    // ---------- settings ----------

    [Fact]
    public async Task ST_1_every_member_reads_the_settings_with_null_for_unconfigured_values_and_a_tag()
    {
        foreach (var role in new[] { "admin", "member", "viewer" })
        {
            var user = await _kit.MemberAsync(role);
            using var response = await _kit.GetSettingsAsync(user.Browser);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var owner = await _kit.GetSettingsAsync(_kit.Owner.Browser);
        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
        Assert.Matches("^\"v1\\.[A-Za-z0-9_-]{24}\"$", ETag(owner));
        var text = await owner.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"retentionDays\":null", text, StringComparison.Ordinal); // required and nullable: never omitted
        Assert.Contains("\"defaultReminderPolicyId\":null", text, StringComparison.Ordinal);
        var view = await JsonAsync(owner);
        Assert.Equal((_kit.WorkspaceId, "link_only", "1"),
            (view.GetProperty("workspaceId").GetGuid(), view.GetProperty("defaultAccessPolicy").GetString(), view.GetProperty("version").GetString()));
        Assert.Equal(5, view.EnumerateObject().Count());

        var (stranger, _) = await _kit.OtherWorkspaceAsync();
        using var hidden = await _kit.GetSettingsAsync(stranger.Browser);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Fact]
    public async Task ST_2_an_admin_changes_the_access_policy_with_one_version_step_and_preconditions_hold()
    {
        var admin = await _kit.MemberAsync("admin");
        var tag = await _kit.SettingsTagAsync(admin.Browser);
        var before = await _kit.StateAsync();
        using (var missing = await _kit.PatchSettingsAsync(admin.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, null))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        }

        using (var stale = await _kit.PatchSettingsAsync(admin.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, await _kit.TagAsync(admin.Browser)))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode); // the workspace tag is not the settings tag
        }

        Assert.Equal(before, await _kit.StateAsync());
        using var updated = await _kit.PatchSettingsAsync(admin.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, tag);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var view = await JsonAsync(updated);
        Assert.Equal(("email_otp", "2"), (view.GetProperty("defaultAccessPolicy").GetString(), view.GetProperty("version").GetString()));
        Assert.Equal(ETag(updated), await _kit.SettingsTagAsync(admin.Browser));
        Assert.Equal(["workspace.settings_updated"], await _kit.AuditActionsAsync());
        using var again = await _kit.PatchSettingsAsync(admin.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "link_only" }, tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, again.StatusCode);
    }

    [Theory]
    [InlineData("""{"defaultAccessPolicy":"public"}""", "defaultAccessPolicy:INVALID")]
    [InlineData("""{"defaultAccessPolicy":null}""", "defaultAccessPolicy:INVALID_FORMAT")]
    [InlineData("""{"defaultReminderPolicyId":"not-a-uuid"}""", "defaultReminderPolicyId:INVALID_FORMAT")]
    [InlineData("""{"defaultReminderPolicyId":7}""", "defaultReminderPolicyId:INVALID_FORMAT")]
    [InlineData("""{"retentionDays":30}""", "body:INVALID")]
    [InlineData("""{"locale":"en"}""", "body:INVALID")]
    [InlineData("""{}""", "body:REQUIRED")]
    public async Task ST_2_invalid_settings_bodies_are_400_and_change_nothing(string json, string expected)
    {
        var before = await _kit.StateAsync();
        using var response = await _kit.PatchSettingsAsync(_kit.Owner.Browser, Raw(json), await _kit.SettingsTagAsync(_kit.Owner.Browser));
        Assert.Equal((HttpStatusCode.BadRequest, expected), (response.StatusCode, await FieldErrorAsync(response)));
        Assert.Equal(before, await _kit.StateAsync());
    }

    [Fact]
    public async Task ST_3_a_reminder_policy_id_is_422_invalid_until_N02_and_null_is_accepted()
    {
        var before = await _kit.StateAsync();
        var tag = await _kit.SettingsTagAsync(_kit.Owner.Browser);
        foreach (var id in new[] { Guid.CreateVersion7(), Guid.NewGuid() })
        {
            using var refused = await _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultReminderPolicyId"] = id.ToString("D") }, tag);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "DOMAIN_VALIDATION_FAILED"), (refused.StatusCode, await CodeAsync(refused)));
            Assert.Equal("defaultReminderPolicyId:INVALID", await FieldErrorAsync(refused));
        }

        Assert.Equal(before, await _kit.StateAsync());
        using var cleared = await _kit.PatchSettingsAsync(_kit.Owner.Browser,
            new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp", ["defaultReminderPolicyId"] = null }, tag);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await JsonAsync(cleared)).GetProperty("defaultReminderPolicyId").ValueKind);
    }

    [Fact]
    public async Task ST_4_each_write_changes_exactly_its_own_row_plus_one_outbox_row()
    {
        var (_, otherId) = await _kit.OtherWorkspaceAsync();
        var other = await _kit.StateAsync(otherId);
        var before = await _kit.StateAsync();

        using (var settings = await _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
                   await _kit.SettingsTagAsync(_kit.Owner.Browser)))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        var afterSettings = await _kit.StateAsync();
        Assert.Equal((before["registry"], before["memberships"]), (afterSettings["registry"], afterSettings["memberships"]));
        Assert.NotEqual(before["settings"], afterSettings["settings"]);
        Assert.Equal(long.Parse(before["outbox"], System.Globalization.CultureInfo.InvariantCulture) + 1,
            long.Parse(afterSettings["outbox"], System.Globalization.CultureInfo.InvariantCulture));

        using (var workspace = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["timeZone"] = "Asia/Tokyo" }, await _kit.TagAsync(_kit.Owner.Browser)))
        {
            Assert.Equal(HttpStatusCode.OK, workspace.StatusCode);
        }

        var afterWorkspace = await _kit.StateAsync();
        Assert.Equal((afterSettings["settings"], afterSettings["memberships"]), (afterWorkspace["settings"], afterWorkspace["memberships"]));
        Assert.NotEqual(afterSettings["registry"], afterWorkspace["registry"]);
        Assert.Equal(other, await _kit.StateAsync(otherId)); // another workspace is untouched
        // No other schema holds a row of this workspace beyond the outbox (no collection, contact or template was created).
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM contacts.contacts WHERE workspace_id = $1", _kit.WorkspaceId));
    }

    [Fact]
    public async Task ST_6_the_workspace_and_settings_tags_are_independent()
    {
        var workspaceTag = await _kit.TagAsync(_kit.Owner.Browser);
        var settingsTag = await _kit.SettingsTagAsync(_kit.Owner.Browser);
        using (var workspace = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["locale"] = "en" }, workspaceTag))
        {
            Assert.Equal(HttpStatusCode.OK, workspace.StatusCode);
        }

        using (var settings = await _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, settingsTag))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        // Reverse order: a settings write does not stale the workspace tag.
        var current = await _kit.TagAsync(_kit.Owner.Browser);
        using (var settings = await _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "link_only" },
                   await _kit.SettingsTagAsync(_kit.Owner.Browser)))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        using var workspaceAgain = await _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["locale"] = "tr" }, current);
        Assert.Equal(HttpStatusCode.OK, workspaceAgain.StatusCode);
    }

    [Fact]
    public async Task ST_8_a_missing_settings_row_is_an_integrity_fault_500_and_nothing_is_written()
    {
        var tag = await _kit.SettingsTagAsync(_kit.Owner.Browser);
        await Admin.ExecAsync(_kit.Db, "DELETE FROM workspace.settings WHERE workspace_id = $1", _kit.WorkspaceId);
        var before = await _kit.StateAsync();
        using (var read = await _kit.GetSettingsAsync(_kit.Owner.Browser))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, read.StatusCode);
            Assert.False(read.Headers.Contains("ETag"));
        }

        using (var write = await _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, tag))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, write.StatusCode);
        }

        Assert.Equal(before, await _kit.StateAsync());
        Assert.Equal(HttpStatusCode.OK, (await _kit.GetAsync(_kit.Owner.Browser)).StatusCode); // the workspace itself still reads
    }
}
