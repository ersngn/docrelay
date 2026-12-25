using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;

namespace DocRelay.IntegrationTests.Audit;

/// <summary>
/// U01-T01 <c>listActivity</c> (design §5.5, CR-U01-01; test matrix §8 rows RD-1..RD-5 and the response half of RX-1) through the
/// real API host and business sessions on PostgreSQL 17.8: Workspaces-owned authorization, the filters, the workspace-, actor-,
/// filter- and sort-bound cursor, the non-snapshot ordering, tenant isolation, and the exact <c>AuditView</c> shape. Synthetic data.
/// </summary>
public sealed class ActivityApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly string[] ViewFields = ["id", "actorType", "actorId", "action", "resourceType", "resourceId", "occurredAt", "outcome", "correlationId"];
    private AuditTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await AuditTestKit.CreateAsync(fixture, nameof(ActivityApiTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static Task<JsonElement> JsonAsync(HttpResponseMessage response) => WorkspaceTestKit.JsonAsync(response);

    private static string Shape(JsonElement problem) => string.Join('|', problem.EnumerateObject()
        .Where(static p => p.Name != "traceId").Select(static p => $"{p.Name}={p.Value.GetRawText()}"));

    private static async Task<List<JsonElement>> ItemsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await JsonAsync(response)).GetProperty("items").EnumerateArray()];
    }

    /// <summary>Records <paramref name="count"/> rows (occurrence times a minute apart from <paramref name="start"/>); returns the audit row ids.</summary>
    private async Task<List<Guid>> RecordAsync(int count, DateTimeOffset start, Guid? resource = null)
    {
        var events = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.CreateVersion7();
            var payload = AuditTestKit.Event(_kit.WorkspaceId, _kit.Owner.UserId, start.AddMinutes(i)) with { ResourceId = resource ?? _kit.WorkspaceId };
            Assert.True((await _kit.DeliverAsync(_kit.WorkspaceId, payload, id)).IsSuccess);
            events.Add(await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT id FROM audit.audit_events WHERE source_event_id = $1", id)); // the row id
        }

        return events;
    }

    /// <summary>
    /// RD-1, RD-2 (OD-U01-2): Owner and Admin read; Member and Viewer get 403 <c>FORBIDDEN</c>; a suspended or removed member, an
    /// outsider and an unknown workspace get the same 404; an anonymous caller 401.
    /// </summary>
    [Fact]
    public async Task RD_1_RD_2_owner_and_admin_read_member_and_viewer_are_forbidden_and_outsiders_get_an_identical_404()
    {
        await _kit.DrainAsync();
        foreach (var browser in new[] { _kit.Owner.Browser, (await _kit.Settings.MemberAsync("admin")).Browser })
        {
            using var read = await _kit.ListAsync(browser);
            Assert.Single(await ItemsAsync(read)); // the W01 creation
        }

        foreach (var role in new[] { "member", "viewer" })
        {
            using var denied = await _kit.ListAsync((await _kit.Settings.MemberAsync(role)).Browser);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("FORBIDDEN", await WorkspaceTestKit.CodeAsync(denied));
        }

        var bodies = new List<string>();
        foreach (var status in new[] { "suspended", "removed" })
        {
            using var hidden = await _kit.ListAsync((await _kit.Settings.MemberAsync("admin", status)).Browser);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            bodies.Add(Shape(await JsonAsync(hidden)));
        }

        var (outsider, foreign) = await _kit.Settings.OtherWorkspaceAsync();
        using (var outsiderRead = await _kit.ListAsync(outsider.Browser))
        using (var unknown = await _kit.ListAsync(_kit.Owner.Browser, workspace: Guid.CreateVersion7()))
        using (var foreignRead = await _kit.ListAsync(_kit.Owner.Browser, workspace: foreign))
        {
            foreach (var response in new[] { outsiderRead, unknown, foreignRead })
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                bodies.Add(Shape(await JsonAsync(response)));
            }
        }

        Assert.Single(bodies.Distinct());
        var anonymous = await SessionBrowser.OpenAsync(_kit.Host);
        using var unauthenticated = await anonymous.SendAsync(HttpMethod.Get, _kit.ActivityPath(), null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    /// <summary>
    /// RD-3: <c>resourceId</c> and <c>action</c> match exactly; <c>from</c> is inclusive and <c>to</c> exclusive, offsets are honoured,
    /// <c>from == to</c> is an empty page and <c>from &gt; to</c> a 400; malformed values are 400s with field codes; <c>collectionId</c>
    /// is refused identically for an own and a foreign id (OD-U01-12); no filter is ever ignored.
    /// </summary>
    [Fact]
    public async Task RD_3_filters_match_exactly_and_invalid_values_are_refused()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var resource = Guid.CreateVersion7();
        await RecordAsync(3, start);
        await RecordAsync(1, start.AddMinutes(10), resource);

        using (var byResource = await _kit.ListAsync(_kit.Owner.Browser, $"?resourceId={resource:D}"))
        {
            var item = Assert.Single(await ItemsAsync(byResource));
            Assert.Equal(resource, item.GetProperty("resourceId").GetGuid());
        }

        using (var byAction = await _kit.ListAsync(_kit.Owner.Browser, "?action=workspace.updated"))
        {
            Assert.Equal(4, (await ItemsAsync(byAction)).Count);
        }

        using (var unknownAction = await _kit.ListAsync(_kit.Owner.Browser, "?action=workspace.never_emitted"))
        {
            Assert.Empty(await ItemsAsync(unknownAction));
        }

        // 09:01 inclusive to 09:02 exclusive, written as 12:01 at +03:00 (the offset is honoured).
        using (var range = await _kit.ListAsync(_kit.Owner.Browser, "?from=2026-12-01T12:01:00%2B03:00&to=2026-12-01T09:02:00Z"))
        {
            var item = Assert.Single(await ItemsAsync(range));
            Assert.Equal(start.AddMinutes(1), item.GetProperty("occurredAt").GetDateTimeOffset());
        }

        using (var empty = await _kit.ListAsync(_kit.Owner.Browser, "?from=2026-12-01T09:01:00Z&to=2026-12-01T09:01:00Z"))
        {
            Assert.Empty(await ItemsAsync(empty));
        }

        var (_, foreign) = await _kit.Settings.OtherWorkspaceAsync();
        var refused = new (string Query, string Error)[]
        {
            ("?from=2026-12-01T09:02:00Z&to=2026-12-01T09:01:00Z", "from:OUT_OF_RANGE"),
            ("?from=2026-12-01T09:02:00", "from:INVALID_FORMAT"),
            ("?to=yesterday", "to:INVALID_FORMAT"),
            ("?action=Workspace.Updated", "action:INVALID_FORMAT"),
            ("?action=workspace", "action:INVALID_FORMAT"),
            ("?resourceId=not-a-uuid", "resourceId:INVALID_FORMAT"),
            ($"?collectionId={_kit.WorkspaceId:D}", "collectionId:INVALID"),
            ($"?collectionId={foreign:D}", "collectionId:INVALID"),
            ("?collectionId=anything", "collectionId:INVALID"),
            ("?limit=0", "limit:OUT_OF_RANGE"),
            ("?limit=101", "limit:OUT_OF_RANGE"),
        };
        var collectionBodies = new List<string>();
        foreach (var (query, error) in refused)
        {
            using var response = await _kit.ListAsync(_kit.Owner.Browser, query);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("VALIDATION_FAILED", await WorkspaceTestKit.CodeAsync(response));
            Assert.Equal(error, await WorkspaceSettingsKit.FieldErrorAsync(response));
            if (query.StartsWith("?collectionId", StringComparison.Ordinal))
            {
                collectionBodies.Add(Shape(await JsonAsync(response)));
            }
        }

        Assert.Single(collectionBodies.Distinct());
    }

    /// <summary>
    /// RD-4: keyset pages over (occurred_at DESC, id DESC); a row recorded later with an older occurrence appears on a later page,
    /// a newer one does not (non-snapshot rule); a cursor reused in another workspace, by another actor, with other filters, or
    /// tampered is 400 <c>INVALID_CURSOR</c>.
    /// </summary>
    [Fact]
    public async Task RD_4_cursor_pages_are_bound_to_workspace_actor_and_filters_and_follow_the_non_snapshot_rule()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var recorded = await RecordAsync(5, start); // 09:00 .. 09:04
        string cursor;
        using (var first = await _kit.ListAsync(_kit.Owner.Browser, "?limit=2&action=workspace.updated"))
        {
            var page = await JsonAsync(first);
            Assert.Equal([recorded[4], recorded[3]], await IdsAsync(page));
            cursor = page.GetProperty("nextCursor").GetString()!;
        }

        var older = (await RecordAsync(1, start.AddSeconds(30)))[0]; // late, between 09:00 and 09:01
        await RecordAsync(1, start.AddHours(1)); // newer than the first page: never shown on later pages
        var seen = new List<Guid>();
        var next = cursor;
        while (next is not null)
        {
            using var page = await _kit.ListAsync(_kit.Owner.Browser, $"?limit=2&action=workspace.updated&cursor={Uri.EscapeDataString(next)}");
            var json = await JsonAsync(page);
            seen.AddRange(await IdsAsync(json));
            next = json.TryGetProperty("nextCursor", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        }

        Assert.Equal([recorded[2], recorded[1], older, recorded[0]], seen);

        var admin = await _kit.Settings.MemberAsync("admin");
        var (otherOwner, other) = await _kit.Settings.OtherWorkspaceAsync();
        await WorkspaceFixtures.AddMemberAsync(_kit.Db, other, _kit.Owner.UserId, "admin"); // same actor, another workspace
        var reuse = new (SessionBrowser Browser, string Query, Guid? Workspace)[]
        {
            (_kit.Owner.Browser, $"?limit=2&action=workspace.updated&cursor={Uri.EscapeDataString(cursor)}", other),
            (otherOwner.Browser, $"?limit=2&action=workspace.updated&cursor={Uri.EscapeDataString(cursor)}", other),
            (admin.Browser, $"?limit=2&action=workspace.updated&cursor={Uri.EscapeDataString(cursor)}", null),
            (_kit.Owner.Browser, $"?limit=2&cursor={Uri.EscapeDataString(cursor)}", null),
            (_kit.Owner.Browser, $"?limit=2&action=workspace.created&cursor={Uri.EscapeDataString(cursor)}", null),
            (_kit.Owner.Browser, $"?limit=2&action=workspace.updated&cursor={Uri.EscapeDataString(cursor[..^2] + (cursor[^2] == 'A' ? "B" : "A") + cursor[^1])}", null),
        };
        foreach (var (browser, query, workspace) in reuse)
        {
            using var response = await _kit.ListAsync(browser, query, workspace);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("INVALID_CURSOR", await WorkspaceTestKit.CodeAsync(response));
        }

        static Task<List<Guid>> IdsAsync(JsonElement page) =>
            Task.FromResult(page.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid()).ToList());
    }

    /// <summary>
    /// ADR019-T01 M43: the edges of a page, which the count of the rows from the port decides. No row, exactly one page, one row more, and the page after it.
    /// </summary>
    [Fact]
    public async Task M43_only_a_page_with_a_row_behind_it_has_a_cursor()
    {
        const string query = "?limit=2&action=workspace.updated";
        var start = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        await AssertLastPageAsync(query);

        var recorded = await RecordAsync(2, start);
        await AssertLastPageAsync(query, recorded[1], recorded[0]);

        var newest = (await RecordAsync(1, start.AddHours(1)))[0];
        var (items, cursor) = await PageAsync(query);
        Assert.Equal([newest, recorded[1]], items);
        Assert.NotNull(cursor);
        await AssertLastPageAsync($"{query}&cursor={Uri.EscapeDataString(cursor)}", recorded[0]);

        async Task AssertLastPageAsync(string page, params Guid[] expected)
        {
            var (found, next) = await PageAsync(page);
            Assert.Equal(expected, found);
            Assert.Null(next);
        }

        async Task<(List<Guid> Items, string? Cursor)> PageAsync(string page)
        {
            using var response = await _kit.ListAsync(_kit.Owner.Browser, page);
            var json = await JsonAsync(response);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return ([.. json.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid())],
                json.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null);
        }
    }

    /// <summary>
    /// RD-5 and the response half of RX-1: workspace A's resource id queried in B is an empty page of the same shape; every item
    /// carries exactly the <c>AuditView</c> fields (<c>reasonCode</c> only when set), the stored source and correlation ids are the
    /// row's, and nothing else is serialized.
    /// </summary>
    [Fact]
    public async Task RD_5_RX_1_isolation_and_the_exact_audit_view_shape()
    {
        var resource = Guid.CreateVersion7();
        var start = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        await RecordAsync(1, start, resource);
        var (otherOwner, other) = await _kit.Settings.OtherWorkspaceAsync();

        using (var foreign = await _kit.ListAsync(otherOwner.Browser, $"?resourceId={resource:D}", other))
        using (var unknown = await _kit.ListAsync(otherOwner.Browser, $"?resourceId={Guid.CreateVersion7():D}", other))
        {
            var a = await JsonAsync(foreign);
            var b = await JsonAsync(unknown);
            Assert.Empty(a.GetProperty("items").EnumerateArray());
            Assert.Equal(a.GetRawText(), b.GetRawText());
        }

        using var list = await _kit.ListAsync(_kit.Owner.Browser, $"?resourceId={resource:D}");
        var page = await JsonAsync(list);
        Assert.Equal(["items", "nextCursor"], page.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(ViewFields.Order(StringComparer.Ordinal), item.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal($"user|{_kit.Owner.UserId}|workspace.updated|workspace|{resource}|success", string.Join('|',
            item.GetProperty("actorType").GetString(), item.GetProperty("actorId").GetGuid(), item.GetProperty("action").GetString(),
            item.GetProperty("resourceType").GetString(), item.GetProperty("resourceId").GetGuid(), item.GetProperty("outcome").GetString()));
        Assert.Equal(await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT correlation_id FROM audit.audit_events WHERE id = $1", item.GetProperty("id").GetGuid()),
            item.GetProperty("correlationId").GetGuid());
    }
}
