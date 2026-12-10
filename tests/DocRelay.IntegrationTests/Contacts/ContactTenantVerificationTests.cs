using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using static DocRelay.IntegrationTests.Contacts.ContactTestKit;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// C01-T03 gap closure (the C01-T03 evidence record, §4 and §5): real PostgreSQL 17.8, real runtime roles, synthetic data.
/// <list type="bullet">
/// <item>CUR-04 / CUR-05: a list cursor is bound to the actor and to the workspace (CursorBinding: workspace, audience,
/// subject, list, filter digest, sort): another actor of the same workspace, and the same actor in another workspace, are
/// refused separately (API-XWS-01 changed both at once).</item>
/// <item>AUTHZ-03: every one of the six operations for every principal (security review M-1: AUTHZ-01 covered only some
/// cells). AUTHZ-04: a workspace being deleted or deleted. API-XWS-02: another workspace's contact id on every mutation.
/// IDEM-12: archive and restore replays after a revocation (404, no receipt) and a downgrade (403).</item>
/// </list>
/// Every denial leaves the contact, its version, the audit intents and the receipts unchanged.
/// </summary>
public sealed class ContactTenantVerificationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private ContactTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await ContactTestKit.CreateAsync(fixture, nameof(ContactTenantVerificationTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private async Task<string> FirstCursorAsync(Identity.SessionBrowser browser)
    {
        using var page = await _kit.ListAsync(browser, "?limit=1");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var json = await JsonAsync(page);
        Assert.Equal(JsonValueKind.String, json.GetProperty("nextCursor").ValueKind);
        return json.GetProperty("nextCursor").GetString()!;
    }

    [Fact]
    public async Task CUR_04_a_cursor_is_refused_for_another_member_of_the_same_workspace_and_each_actor_pages_with_its_own()
    {
        for (var i = 0; i < 3; i++)
        {
            await _kit.ContactAsync(email: $"cur04-{i}@example.test", displayName: $"Cursor Kişi {i}");
        }

        var member = await _kit.MemberAsync("member");
        var viewer = await _kit.MemberAsync("viewer");
        var ownerCursor = await FirstCursorAsync(_kit.Owner.Browser);

        // Same workspace, same filters, same list: another actor's cursor is not valid for this actor.
        foreach (var other in new[] { member, viewer })
        {
            using var reused = await _kit.ListAsync(other.Browser, $"?limit=1&cursor={Uri.EscapeDataString(ownerCursor)}");
            Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
            Assert.Equal("INVALID_CURSOR", await CodeAsync(reused));

            // Its own cursor works, and pages through exactly the same three contacts.
            var seen = new List<Guid>();
            string? cursor = null;
            do
            {
                using var page = await _kit.ListAsync(other.Browser, cursor is null ? "?limit=1" : $"?limit=1&cursor={Uri.EscapeDataString(cursor)}");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                var json = await JsonAsync(page);
                seen.AddRange(json.GetProperty("items").EnumerateArray().Select(static item => item.GetProperty("id").GetGuid()));
                cursor = json.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : json.GetProperty("nextCursor").GetString();
            }
            while (cursor is not null);

            Assert.Equal(3, seen.Count);
            Assert.Equal(3, seen.Distinct().Count());
        }

        // The owner's own cursor is still valid for the owner (the refusals above changed nothing).
        using var mine = await _kit.ListAsync(_kit.Owner.Browser, $"?limit=1&cursor={Uri.EscapeDataString(ownerCursor)}");
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
    }

    // ---------- helpers ----------

    private static async Task<string> ShapeAsync(HttpResponseMessage response)
    {
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!.AsObject();
        node.Remove("traceId");
        return $"{(int)response.StatusCode} {node.ToJsonString()}";
    }

    private static Dictionary<string, object?> Patch(string locale = "en") => new() { ["locale"] = locale };

    /// <summary>All six operations against one contact and its tag, in a fixed order, for one principal.</summary>
    private IEnumerable<(string Operation, Func<Task<HttpResponseMessage>> Call)> SixOperations(SessionBrowser browser, Guid id, string etag, string email, Guid? workspaceId = null) =>
    [
        ("list", () => _kit.ListAsync(browser, workspaceId: workspaceId)),
        ("get", () => _kit.GetAsync(browser, id, workspaceId)),
        ("create", () => _kit.CreateAsync(browser, Body(email: email), workspaceId: workspaceId)),
        ("update", () => _kit.PatchAsync(browser, id, Patch(), etag, workspaceId)),
        ("archive", () => _kit.ArchiveAsync(browser, id, etag, workspaceId: workspaceId)),
        ("restore", () => _kit.RestoreAsync(browser, id, etag, workspaceId: workspaceId)),
    ];

    // ---------- AUTHZ-03: the full matrix ----------

    [Fact]
    public async Task AUTHZ_03_every_operation_for_every_principal_answers_as_the_matrix_says_and_denials_write_nothing()
    {
        // Writers: each runs create → update → archive → restore on its own contact with the tags the API returns.
        foreach (var role in new[] { "admin", "member" })
        {
            var writer = await _kit.MemberAsync(role);
            var (target, _) = await _kit.ContactAsync(email: $"authz03-{role}-read@example.test");
            using (var list = await _kit.ListAsync(writer.Browser)) Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using (var get = await _kit.GetAsync(writer.Browser, target)) Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            using var created = await _kit.CreateAsync(writer.Browser, Body(email: $"authz03-{role}@example.test"));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var id = (await JsonAsync(created)).GetProperty("id").GetGuid();
            using var updated = await _kit.PatchAsync(writer.Browser, id, Patch(), created.Headers.ETag!.ToString());
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            using var archived = await _kit.ArchiveAsync(writer.Browser, id, updated.Headers.ETag!.ToString());
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
            using var restored = await _kit.RestoreAsync(writer.Browser, id, archived.Headers.ETag!.ToString());
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        }

        var (contact, etag) = await _kit.ContactAsync(email: "authz03-target@example.test");
        var viewer = await _kit.MemberAsync("viewer");
        var suspended = await _kit.MemberAsync("member", "suspended");
        var removed = await _kit.MemberAsync("member", "removed");
        var outsider = await _kit.Workspaces.SignedInUserAsync(_kit.Host);
        var anonymous = await SessionBrowser.OpenAsync(_kit.Host); // a valid CSRF token, no session
        var before = await _kit.EffectsAsync();

        // Viewer: reads, never writes (403 FORBIDDEN on all four mutations).
        foreach (var (operation, call) in SixOperations(viewer.Browser, contact, etag, "authz03-viewer@example.test"))
        {
            using var response = await call();
            var expected = operation is "list" or "get" ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
            Assert.True(response.StatusCode == expected, $"viewer {operation}: {(int)response.StatusCode}");
            if (expected == HttpStatusCode.Forbidden) Assert.Equal("FORBIDDEN", await CodeAsync(response));
        }

        // Suspended member, removed member, signed-in outsider: the same 404 for every operation, nothing disclosed.
        var shapes = new HashSet<string>();
        foreach (var (who, browser) in new[] { ("suspended", suspended.Browser), ("removed", removed.Browser), ("outsider", outsider.Browser) })
        {
            foreach (var (operation, call) in SixOperations(browser, contact, etag, $"authz03-{who}@example.test"))
            {
                using var response = await call();
                Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{who} {operation}: {(int)response.StatusCode}");
                shapes.Add(await ShapeAsync(response));
            }
        }

        Assert.Single(shapes); // identical apart from the per-request trace id

        // Anonymous with a valid CSRF token: 401 AUTH_REQUIRED for every operation.
        foreach (var (operation, call) in SixOperations(anonymous, contact, etag, "authz03-anonymous@example.test"))
        {
            using var response = await call();
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"anonymous {operation}: {(int)response.StatusCode}");
            Assert.Equal("AUTH_REQUIRED", await CodeAsync(response));
        }

        Assert.Equal(before, await _kit.EffectsAsync()); // no contact, audit intent or receipt from any denial
        Assert.Equal(1L, await _kit.VersionAsync(contact));
    }

    // ---------- AUTHZ-04: a workspace being deleted, or deleted ----------

    [Theory]
    [InlineData("deletion_pending")]
    [InlineData("deleted")]
    public async Task AUTHZ_04_a_workspace_being_deleted_or_deleted_answers_404_to_its_owner_for_every_operation(string status)
    {
        var (contact, etag) = await _kit.ContactAsync(email: $"authz04-{status}@example.test");
        var before = await _kit.EffectsAsync();
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.workspaces SET status = $2 WHERE id = $1", _kit.WorkspaceId, status);
        foreach (var (operation, call) in SixOperations(_kit.Owner.Browser, contact, etag, $"authz04-new-{status}@example.test"))
        {
            using var response = await call();
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{status} {operation}: {(int)response.StatusCode}");
        }

        Assert.Equal(before, await _kit.EffectsAsync());
        Assert.Equal(1L, await _kit.VersionAsync(contact));
    }

    // ---------- API-XWS-02: another workspace's contact id on every mutation ----------

    [Fact]
    public async Task API_XWS_02_another_workspaces_contact_id_on_update_archive_and_restore_is_404_and_changes_nothing()
    {
        var (other, otherWorkspace) = await _kit.OtherWorkspaceAsync();
        using var created = await _kit.CreateAsync(other.Browser, Body(email: "xws02@example.test"), workspaceId: otherWorkspace);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var foreign = (await JsonAsync(created)).GetProperty("id").GetGuid();
        var foreignTag = created.Headers.ETag!.ToString();
        var before = await _kit.EffectsAsync(otherWorkspace);

        foreach (var call in new Func<Task<HttpResponseMessage>>[]
        {
            () => _kit.PatchAsync(_kit.Owner.Browser, foreign, Patch(), foreignTag),
            () => _kit.ArchiveAsync(_kit.Owner.Browser, foreign, foreignTag),
            () => _kit.RestoreAsync(_kit.Owner.Browser, foreign, foreignTag),
        })
        {
            using var response = await call(); // B's id through A's route, with B's real tag
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        Assert.Equal(before, await _kit.EffectsAsync(otherWorkspace));
        using var still = await _kit.GetAsync(other.Browser, foreign, otherWorkspace);
        Assert.Equal(foreignTag, still.Headers.ETag!.ToString());
    }

    // ---------- IDEM-12: archive and restore replays after losing authorization ----------

    [Fact]
    public async Task IDEM_12_archive_and_restore_replays_after_a_revocation_are_404_without_a_receipt_and_after_a_downgrade_403()
    {
        var revoked = await _kit.MemberAsync("member");
        var downgraded = await _kit.MemberAsync("admin");
        var (a, aTag) = await _kit.ContactAsync(email: "idem12-a@example.test");
        var (b, bTag) = await _kit.ContactAsync(email: "idem12-b@example.test");
        var archiveKey = NewKey();
        var restoreKey = NewKey();

        // The revoked member archives A; the downgraded admin archives B, then restores it.
        using (var archived = await _kit.ArchiveAsync(revoked.Browser, a, aTag, archiveKey)) Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        string bArchivedTag;
        using (var archivedB = await _kit.ArchiveAsync(downgraded.Browser, b, bTag))
        {
            Assert.Equal(HttpStatusCode.OK, archivedB.StatusCode);
            bArchivedTag = archivedB.Headers.ETag!.ToString();
        }

        using (var restored = await _kit.RestoreAsync(downgraded.Browser, b, bArchivedTag, restoreKey)) Assert.Equal(HttpStatusCode.OK, restored.StatusCode);

        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET status = 'removed' WHERE user_id = $1", revoked.UserId);
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET role = 'viewer' WHERE user_id = $1", downgraded.UserId);
        var before = await _kit.EffectsAsync();

        using (var replayRevoked = await _kit.ArchiveAsync(revoked.Browser, a, aTag, archiveKey))
        {
            Assert.Equal(HttpStatusCode.NotFound, replayRevoked.StatusCode);
            Assert.False((await JsonAsync(replayRevoked)).TryGetProperty("id", out _)); // no receipt disclosed
        }

        using (var replayDowngraded = await _kit.RestoreAsync(downgraded.Browser, b, bArchivedTag, restoreKey))
        {
            Assert.Equal(HttpStatusCode.Forbidden, replayDowngraded.StatusCode);
            Assert.False((await JsonAsync(replayDowngraded)).TryGetProperty("id", out _));
        }

        Assert.Equal(before, await _kit.EffectsAsync());
    }

    // ---------- CUR-05: the same actor in another workspace ----------

    [Fact]
    public async Task CUR_05_a_cursor_is_refused_in_another_workspace_for_the_same_actor_and_the_same_filters()
    {
        var (otherOwner, otherWorkspace) = await _kit.OtherWorkspaceAsync();
        await WorkspaceFixtures.AddMemberAsync(_kit.Db, otherWorkspace, _kit.Owner.UserId, "member");
        for (var i = 0; i < 2; i++)
        {
            await _kit.ContactAsync(email: $"cur05-a{i}@example.test");
            using var theirs = await _kit.CreateAsync(otherOwner.Browser, Body(email: $"cur05-b{i}@example.test"), workspaceId: otherWorkspace);
            Assert.Equal(HttpStatusCode.Created, theirs.StatusCode);
        }

        var cursor = await FirstCursorAsync(_kit.Owner.Browser);
        using var crossed = await _kit.ListAsync(_kit.Owner.Browser, $"?limit=1&cursor={Uri.EscapeDataString(cursor)}", otherWorkspace);
        Assert.Equal(HttpStatusCode.BadRequest, crossed.StatusCode);
        Assert.Equal("INVALID_CURSOR", await CodeAsync(crossed));

        using var ownPage = await _kit.ListAsync(_kit.Owner.Browser, "?limit=1", otherWorkspace);
        Assert.Equal(HttpStatusCode.OK, ownPage.StatusCode); // the same actor pages B with B's own cursor
    }
}
