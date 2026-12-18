using System.Net;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using static DocRelay.IntegrationTests.Templates.TemplateLocks;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T03-T01 interleavings (design T03 §7, §8; matrix CNC-P1 to CNC-P6) with deterministic synchronization only: a request is
/// parked by the test probe after it holds its row locks, the competing request's lock wait is observed in
/// <c>pg_stat_activity</c>, then the first is released. Never sleeps. Outcomes must be truthful: one winner, the loser 404, 409
/// or 412, never a deadlock (40P01), a lost update or a published version that changed.
/// </summary>
public sealed class TemplatePublishingConcurrencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TemplateTestKit kit = null!;

    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplatePublishingConcurrencyTests), probe: true);

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CNC_P1_publish_and_replace_serialize_on_the_lock_order(bool publishFirst)
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        var member = await kit.MemberAsync("member");
        Task<HttpResponseMessage> Publish() => kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag);
        Task<HttpResponseMessage> Replace() => kit.ReplaceAsync(member.Browser, id, FieldsBody(Field("z", 0)), draftTag);

        var (first, second) = await SerializeAsync(id, publishFirst ? Publish : Replace, publishFirst ? Replace : Publish);
        using (first)
        using (second)
        {
            // Publish first: the draft is gone for the replace (404). Replace first: the draft tag is stale for publish (412).
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(publishFirst ? HttpStatusCode.NotFound : HttpStatusCode.PreconditionFailed, second.StatusCode);
        }
    }

    [Fact]
    public async Task CNC_P2_two_publishes_of_one_draft_publish_once()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        var member = await kit.MemberAsync("member");
        var (first, second) = await SerializeAsync(id,
            () => kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag),
            () => kit.PublishAsync(member.Browser, id, draftTag, templateTag));
        using (first)
        using (second)
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.NotFound), (first.StatusCode, second.StatusCode));
        }

        Assert.Equal(2L, await Admin.ScalarAsync<long>(kit.Db, "SELECT version FROM templates.template_versions WHERE id = $1", draftId));
        Assert.Equal(1L, await Admin.ScalarAsync<long>(kit.Db,
            "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1 AND payload->>'action' = 'template.published'", kit.WorkspaceId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CNC_P3_publish_and_rename_never_lose_an_update(bool publishFirst)
    {
        var (id, templateTag) = await kit.TemplateAsync("Before", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        var member = await kit.MemberAsync("member");
        Task<HttpResponseMessage> Publish() => kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag);
        Task<HttpResponseMessage> Rename() => kit.PatchAsync(member.Browser, id, """{"name":"After"}""", templateTag);

        var (first, second) = await SerializeAsync(id, publishFirst ? Publish : Rename, publishFirst ? Rename : Publish);
        using (first)
        using (second)
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.PreconditionFailed), (first.StatusCode, second.StatusCode));
        }

        // Exactly the winner's effect: the template counter moved once; a publish snapshots the name it was bound to.
        Assert.Equal(2L, await Admin.ScalarAsync<long>(kit.Db, "SELECT version FROM templates.templates WHERE id = $1", id));
        Assert.Equal(publishFirst ? "Before" : "After", await Admin.ScalarAsync<string>(kit.Db, "SELECT name FROM templates.templates WHERE id = $1", id));
        Assert.Equal(publishFirst ? "published" : "draft", await Admin.ScalarAsync<string>(kit.Db, "SELECT status FROM templates.template_versions WHERE id = $1", draftId));
    }

    [Fact]
    public async Task CNC_P4_publish_then_create_draft_never_makes_two_drafts()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        using (var early = await kit.CreateDraftAsync(kit.Owner.Browser, id, templateTag))
        {
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode); // the draft is open (and nothing is published yet)
        }

        var member = await kit.MemberAsync("member");
        var (first, second) = await SerializeAsync(id,
            () => kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag),
            () => kit.CreateDraftAsync(member.Browser, id, templateTag));
        using (first)
        using (second)
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.PreconditionFailed), (first.StatusCode, second.StatusCode)); // the stale template tag
        }

        Assert.Equal(0L, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.template_versions WHERE template_id = $1 AND status = 'draft'", id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CNC_P5_publish_and_archive_serialize(bool publishFirst)
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        var member = await kit.MemberAsync("member");
        Task<HttpResponseMessage> Publish() => kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag);
        Task<HttpResponseMessage> Archive() => kit.ArchiveAsync(member.Browser, id, templateTag);

        var (first, second) = await SerializeAsync(id, publishFirst ? Publish : Archive, publishFirst ? Archive : Publish);
        using (first)
        using (second)
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.PreconditionFailed), (first.StatusCode, second.StatusCode));
        }

        Assert.Equal(publishFirst ? "published" : "archived", await Admin.ScalarAsync<string>(kit.Db, "SELECT status FROM templates.templates WHERE id = $1", id));
        Assert.Equal(publishFirst ? "published" : "draft", await Admin.ScalarAsync<string>(kit.Db, "SELECT status FROM templates.template_versions WHERE id = $1", draftId));
    }

    [Fact]
    public async Task CNC_P6_a_read_racing_a_publish_is_truthful_for_both_routes()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (draftId, draftTag, _) = await kit.DraftAsync(id);
        var member = await kit.MemberAsync("member");

        // Both reads measured the draft (counter 1) and are parked before their conditioned loads; the publish commits.
        var parked = kit.Probe.Park(ProbePoint.BeforeLoad, count: 2);
        var draftRead = kit.GetDraftAsync(member.Browser, id);
        var versionRead = kit.GetVersionAsync(kit.Owner.Browser, id, draftId);
        await parked.Reached.WaitAsync(Ct);
        kit.Probe.Off(ProbePoint.BeforeLoad);
        using (var published = await kit.PublishAsync(kit.Owner.Browser, id, draftTag, templateTag))
        {
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        }

        parked.Release();
        using var draft = await draftRead;
        using var version = await versionRead;
        Assert.Equal(HttpStatusCode.NotFound, draft.StatusCode); // the draft route never returns a published version
        Assert.Equal(HttpStatusCode.OK, version.StatusCode);
        var body = await JsonAsync(version);
        Assert.Equal((true, "2"), (body.GetProperty("published").GetBoolean(), body.GetProperty("version").GetString()));
    }

    /// <summary>
    /// Starts <paramref name="first"/>, parks it at its first store write (after its row locks), starts
    /// <paramref name="second"/> and waits until a database backend is blocked behind the first, then releases the first.
    /// </summary>
    private async Task<(HttpResponseMessage First, HttpResponseMessage Second)> SerializeAsync(
        Guid templateId, Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
    {
        var parked = kit.Probe.Park(ProbePoint.BeforeWrite, when: id => id == templateId);
        var a = first();
        await parked.Reached.WaitAsync(Ct);
        var b = second();
        await BlockedAppPidAsync(kit.Db);
        parked.Release();
        var responses = (await a, await b);
        kit.Probe.Off(ProbePoint.BeforeWrite);
        return responses;
    }
}
