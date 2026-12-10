using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Contacts.ContactTestKit;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// Owner decisions of 2026-12-10 over HTTP, on PostgreSQL 17.8 with real roles and synthetic data.
/// A: externalRef rejects control (Cc) and format (Cf) characters on create and update, with the canonical 400 and no echo.
/// B: malformed bodies get the same bounded 400 whatever the workspace: member, non-member, or nonexistent.
/// </summary>
public sealed class ContactOwnerDecisionApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private ContactTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await ContactTestKit.CreateAsync(fixture, nameof(ContactOwnerDecisionApiTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static async Task AssertExternalRefRejectedAsync(HttpResponseMessage response, string prohibited)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync(Ct);
        var problem = JsonDocument.Parse(text).RootElement;
        Assert.Equal("VALIDATION_FAILED", problem.GetProperty("code").GetString());
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal("externalRef", error.GetProperty("field").GetString());
        Assert.Equal("INVALID", error.GetProperty("code").GetString());
        Assert.DoesNotContain(prohibited, text, StringComparison.Ordinal); // never echoed, raw or escaped
        Assert.DoesNotContain(JsonSerializer.Serialize(prohibited).Trim('"'), text, StringComparison.Ordinal);
        Assert.DoesNotContain("SENTINEL", text, StringComparison.Ordinal);
    }

    // ---------- A ----------

    [Theory]
    [InlineData("\u202E")] // RIGHT-TO-LEFT OVERRIDE
    [InlineData("\u2067")] // RIGHT-TO-LEFT ISOLATE
    [InlineData("\u200B")] // ZERO WIDTH SPACE
    [InlineData("\u200D")] // ZERO WIDTH JOINER
    [InlineData("\uFEFF")] // BOM
    [InlineData("\U000E0041")] // TAG (astral Cf)
    [InlineData("\u0085")] // C1 control
    public async Task A_create_and_update_reject_format_and_control_characters_in_external_ref(string prohibited)
    {
        var body = Body(email: $"a{Guid.NewGuid():N}@example.test", externalRef: "SENTINEL" + prohibited + "42");
        var empty = await _kit.EffectsAsync();
        using (var create = await _kit.CreateAsync(_kit.Owner.Browser, body, NewKey()))
        {
            await AssertExternalRefRejectedAsync(create, prohibited);
        }

        Assert.Equal(empty, await _kit.EffectsAsync()); // the rejected create wrote nothing

        var (id, etag) = await _kit.ContactAsync(email: $"b{Guid.NewGuid():N}@example.test", externalRef: "CRM-1");
        var before = await _kit.EffectsAsync();
        using (var patch = await _kit.PatchAsync(_kit.Owner.Browser, id,
            new Dictionary<string, object?> { ["externalRef"] = "SENTINEL" + prohibited + "42" }, etag))
        {
            await AssertExternalRefRejectedAsync(patch, prohibited);
        }

        Assert.Equal(before, await _kit.EffectsAsync()); // nothing written, no audit, no idempotency record
        Assert.Equal(1L, await _kit.VersionAsync(id));
        using var get = await _kit.GetAsync(_kit.Owner.Browser, id);
        Assert.Equal("CRM-1", (await JsonAsync(get)).GetProperty("externalRef").GetString());
    }

    [Fact]
    public async Task A_international_references_round_trip_and_explicit_null_still_clears()
    {
        var (id, etag) = await _kit.ContactAsync(email: "intl@example.test", externalRef: "MÜŞTERİ-ığüşöç-42");
        using (var get = await _kit.GetAsync(_kit.Owner.Browser, id))
        {
            Assert.Equal("MÜŞTERİ-ığüşöç-42", (await JsonAsync(get)).GetProperty("externalRef").GetString());
        }

        foreach (var value in new[] { "عميل-٤٢", "顧客-42", "ग्राहक-४२", "клиент-42" })
        {
            using var patch = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["externalRef"] = value }, etag);
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
            Assert.Equal(value, (await JsonAsync(patch)).GetProperty("externalRef").GetString());
            etag = patch.Headers.ETag!.ToString();
        }

        using (var omitted = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag))
        {
            Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
            Assert.Equal("клиент-42", (await JsonAsync(omitted)).GetProperty("externalRef").GetString()); // omitted: unchanged
            etag = omitted.Headers.ETag!.ToString();
        }

        using var cleared = await _kit.PatchAsync(_kit.Owner.Browser, id, new RawJson("""{"externalRef":null}"""), etag);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.False((await JsonAsync(cleared)).TryGetProperty("externalRef", out _)); // cleared: omitted from the view
    }

    // ---------- B ----------

    private static IEnumerable<(string Name, object Body)> MalformedBodies()
    {
        var invalidUtf8 = Encoding.UTF8.GetBytes("""{"displayName":"A?","email":"pii-b@example.test"}""");
        invalidUtf8[Array.IndexOf(invalidUtf8, (byte)'?')] = 0xFF;
        yield return ("unknown member with a PII value", new RawJson("""{"secretMember":"pii-a@example.test"}"""));
        yield return ("invalid UTF-8", new RawBytes(invalidUtf8));
        yield return ("lone surrogate", new RawJson("""{"displayName":"\ud800","email":"pii-c@example.test"}"""));
        yield return ("deeper than four", new RawJson("""{"type":{"a":{"b":{"c":{"d":"pii-d@example.test"}}}}}"""));
        yield return ("truncated", new RawJson("""{"email":"pii-e@example.test","""));
        yield return ("not an object", new RawJson("""["pii-f@example.test"]"""));
        yield return ("non-string member", new RawJson("""{"displayName":42}"""));
        yield return ("over 16 KiB", new RawJson("{\"displayName\":\"" + new string('p', ContactsLimit) + "\"}"));
        yield return ("not JSON content", new RawJson("pii-g@example.test", "text/plain"));
    }

    private const int ContactsLimit = 16 * 1024;

    /// <summary>The response with the per-request trace id removed, so responses can be compared byte for byte.</summary>
    private static async Task<string> NormalizedAsync(HttpResponseMessage response)
    {
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();
        Assert.True(node.Remove("traceId"));
        return $"{(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} {node.ToJsonString()}";
    }

    [Fact]
    public async Task B_malformed_bodies_get_the_same_answer_for_member_non_member_and_nonexistent_workspaces()
    {
        var (contactId, etag) = await _kit.ContactAsync(email: "target@example.test");
        var outsider = await _kit.Workspaces.SignedInUserAsync(_kit.Host);
        var viewer = await _kit.MemberAsync("viewer");
        var nonexistent = Guid.NewGuid();
        var before = await _kit.EffectsAsync();

        foreach (var (name, body) in MalformedBodies())
        {
            var answers = new List<string>();
            foreach (var (browser, workspace) in new[]
                     {
                         (_kit.Owner.Browser, _kit.WorkspaceId), // authorized writer
                         (viewer.Browser, _kit.WorkspaceId), // member without write access
                         (outsider.Browser, _kit.WorkspaceId), // not a member
                         (_kit.Owner.Browser, nonexistent), // workspace that does not exist
                     })
            {
                using var create = await _kit.CreateAsync(browser, body, NewKey(), workspace);
                using var update = await _kit.PatchAsync(browser, contactId, body, etag, workspace);
                Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
                var created = await NormalizedAsync(create);
                Assert.DoesNotContain("pii-", created, StringComparison.Ordinal); // no raw body or PII echo
                Assert.DoesNotContain("secretMember", created, StringComparison.Ordinal);
                answers.Add(created);
                answers.Add(await NormalizedAsync(update));
            }

            Assert.True(answers.Distinct().Count() == 1, $"{name}: {string.Join(" | ", answers.Distinct())}");
        }

        Assert.Equal(before, await _kit.EffectsAsync());
        Assert.Equal(1L, await _kit.VersionAsync(contactId));
    }

    [Fact]
    public async Task B_a_well_formed_body_still_meets_authorization_so_the_equivalence_is_not_vacuous()
    {
        // The same four principals as the equivalence test, with well-formed create and update bodies: each row answers
        // differently, so identical malformed answers can only come from validation that ran before authorization.
        var (contactId, etag) = await _kit.ContactAsync(email: "target@example.test");
        var outsider = await _kit.Workspaces.SignedInUserAsync(_kit.Host);
        var viewer = await _kit.MemberAsync("viewer");
        var update = new Dictionary<string, object?> { ["locale"] = "en" };

        using (var member = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "ok@example.test"), NewKey()))
        using (var reader = await _kit.CreateAsync(viewer.Browser, Body(email: "ok1@example.test"), NewKey()))
        using (var stranger = await _kit.CreateAsync(outsider.Browser, Body(email: "ok2@example.test"), NewKey()))
        using (var missing = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "ok3@example.test"), NewKey(), Guid.NewGuid()))
        {
            Assert.Equal(HttpStatusCode.Created, member.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, reader.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        using (var reader = await _kit.PatchAsync(viewer.Browser, contactId, update, etag))
        using (var stranger = await _kit.PatchAsync(outsider.Browser, contactId, update, etag))
        using (var missing = await _kit.PatchAsync(_kit.Owner.Browser, contactId, update, etag, Guid.NewGuid()))
        {
            Assert.Equal(HttpStatusCode.Forbidden, reader.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        using var owner = await _kit.PatchAsync(_kit.Owner.Browser, contactId, update, etag);
        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
    }
}
