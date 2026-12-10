using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Database;
using static DocRelay.IntegrationTests.Contacts.ContactTestKit;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// C01-T03 gap closure (docs/evidence/C01-T03.md §4, G1): a list cursor is bound to the actor as well as to the workspace
/// and the filters (CursorBinding: workspace, audience, subject, list, filter digest, sort). API-XWS-01 proves the
/// cross-workspace case; this proves the same-workspace, different-actor case. PostgreSQL 17.8, real roles, synthetic data.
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
}
